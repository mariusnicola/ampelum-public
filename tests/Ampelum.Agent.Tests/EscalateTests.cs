using SignalGrid.Ampelum.Agent.Contracts;
using SignalGrid.Ampelum.Agent.Orchestration;
using SignalGrid.Ampelum.Agent.Yaml;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests;

/// <summary>
/// The Escalate step kind (plan 0008, step 1, cases E1 to E8): a step that needs a human. It compiles from
/// <c>kind: escalate</c> with a required reason, parks the run like WaitForSignal, and is settled by SignalAsync.
/// In-memory store and scripted handlers only; no network and no model.
/// </summary>
public sealed class EscalateTests
{
    const string Reason = "Refund limit not set, a person decides";

    static WorkflowExecutionRequest Request(string id, WorkflowDefinition definition) => new(id, definition, "tester", DateTimeOffset.UnixEpoch);

    static WorkflowStepDefinition Ask(string id, string? reason, params string[] dependsOn) =>
        new(id, id, dependsOn, reason is null ? null : new Dictionary<string, string> { ["reason"] = reason }, Kind: WorkflowStepKind.Escalate);

    static WorkflowStepDefinition Gate(string id, string first, string second, params string[] dependsOn) =>
        new(id, id, dependsOn, Kind: WorkflowStepKind.Branch, BranchTargets: [first, second]);

    // gate -> (ask | auto); after depends on ask only.
    static WorkflowDefinition OneBranch() => new("wf", "v1", "Escalate",
    [
        Gate("gate", "ask", "auto"),
        Ask("ask", Reason, "gate"),
        new("auto", "auto", ["gate"]),
        new("after", "after", ["ask"]),
    ]);

    // Selects the first target of every branch and records each step the handler is called for.
    static Func<DurableWorkflowNodeContext, CancellationToken, Task<DurableWorkflowNodeResult>> Handler(List<string> calls) =>
        (context, _) =>
        {
            lock (calls) calls.Add(context.Step.StepId);
            return Task.FromResult(context.Step.BranchTargets is { Count: > 0 } targets
                ? new DurableWorkflowNodeResult(true, SelectedNextStepId: targets[0])
                : DurableWorkflowNodeResult.Success());
        };

    static DurableWorkflowRuntime Runtime(IWorkflowStateStore store) => new(store, new InMemoryWorkflowRuntimeAuditSink());

    static string Yaml(string inputsLine) =>
        "id: wf\nversion: 1.0.0\nsteps:\n  - id: human_exception\n    kind: escalate\n" + inputsLine;

    // ---- E1 to E3: compile, park, settle -------------------------------------------------------------------

    [Fact]
    public void E1_Compile_EscalateWithAReason_KeepsTheKindAndTheReason()
    {
        var result = WorkflowYamlCompiler.Compile(Yaml("    inputs: { reason: \"" + Reason + "\" }"));

        result.Success.ShouldBeTrue(string.Join("; ", result.Errors));
        var step = result.Artifact!.Definition.Steps.Single();
        step.StepId.ShouldBe("human_exception");
        step.Kind.ShouldBe(WorkflowStepKind.Escalate);
        step.Inputs!["reason"].ShouldBe(Reason);
    }

    [Fact]
    public async Task E2_Run_ReachingAnEscalateStep_ParksAndListsItAsPending()
    {
        var ct = TestContext.Current.CancellationToken;
        var calls = new List<string>();

        var parked = await Runtime(new InMemoryWorkflowStateStore()).RunAsync(Request("e2", OneBranch()), Handler(calls), ct);

        parked.Status.ShouldBe(WorkflowExecutionStatus.AwaitingConfirmation);
        parked.Nodes["ask"].Status.ShouldBe(DurableWorkflowNodeStatus.Waiting);
        calls.ShouldBe(["gate"]);
        WorkflowEscalations.Pending(parked).ShouldBe([new WorkflowEscalation("ask", Reason)]);
    }

    [Fact]
    public async Task E3_SignalAsync_WithTheStepId_SettlesTheStepAndTheRunGoesOn()
    {
        var ct = TestContext.Current.CancellationToken;
        var runtime = Runtime(new InMemoryWorkflowStateStore());
        var request = Request("e3", OneBranch());
        var calls = new List<string>();
        await runtime.RunAsync(request, Handler(calls), ct);

        var signalled = await runtime.SignalAsync("e3", "ask", null, "person", ct);
        var done = await runtime.ResumeAsync(request, Handler(calls), ct);

        signalled.Nodes["ask"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded);
        WorkflowEscalations.Pending(signalled).ShouldBeEmpty();
        done.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        WorkflowEscalations.Pending(done).ShouldBeEmpty();
        calls.ShouldBe(["gate", "after"]);
    }

    // ---- E4 and E5: the reason is required, a wrong signal name throws --------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("    inputs: { signal: go }")]
    [InlineData("    inputs: { reason: \"  \" }")]
    [InlineData("    inputs: { reason: \"\" }")]
    public void E4_Compile_WithoutANonBlankReason_FailsNamingTheStep(string inputsLine)
    {
        var result = WorkflowYamlCompiler.Compile(Yaml(inputsLine));

        result.Success.ShouldBeFalse();
        result.Errors.ShouldContain("Step 'human_exception' of kind escalate needs a non-blank 'reason' input.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void E4_ValidateDefinition_WithoutANonBlankReason_ThrowsArgumentException(string? reason)
    {
        var definition = new WorkflowDefinition("wf", "v1", "Escalate", [Ask("human_exception", reason)]);

        var error = Should.Throw<ArgumentException>(() => DurableWorkflowRuntime.ValidateDefinition(definition));

        error.Message.ShouldContain("Step 'human_exception' of kind escalate needs a non-blank 'reason' input.");
    }

    [Fact]
    public void E4_ValidateDefinition_WithOnlyAnotherInput_ThrowsArgumentException()
    {
        var step = new WorkflowStepDefinition("human_exception", "human_exception", [],
            new Dictionary<string, string> { ["signal"] = "go" }, Kind: WorkflowStepKind.Escalate);

        var error = Should.Throw<ArgumentException>(() =>
            DurableWorkflowRuntime.ValidateDefinition(new WorkflowDefinition("wf", "v1", "Escalate", [step])));

        error.Message.ShouldContain("Step 'human_exception' of kind escalate needs a non-blank 'reason' input.");
    }

    [Fact]
    public async Task E5_SignalAsync_WithAWrongName_ThrowsAndLeavesTheStepWaiting()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryWorkflowStateStore();
        var runtime = Runtime(store);
        await runtime.RunAsync(Request("e5", OneBranch()), Handler([]), ct);

        await Should.ThrowAsync<InvalidOperationException>(() => runtime.SignalAsync("e5", "other-name", null, "person", ct));
        // The branch step is not an Escalate step, so its id matches nothing either.
        await Should.ThrowAsync<InvalidOperationException>(() => runtime.SignalAsync("e5", "gate", null, "person", ct));

        (await store.LoadAsync("e5", ct))!.Nodes["ask"].Status.ShouldBe(DurableWorkflowNodeStatus.Waiting);
    }

    // ---- E6: two escalate steps on two branches ------------------------------------------------------------

    [Fact]
    public async Task E6_TwoEscalateStepsOnTwoBranches_ListBothInDefinitionOrder_AndOneSignalLeavesTheOther()
    {
        var ct = TestContext.Current.CancellationToken;
        var runtime = Runtime(new InMemoryWorkflowStateStore());
        // ask_b is declared before ask_a, so definition order is not alphabetical order.
        var definition = new WorkflowDefinition("wf", "v1", "Two asks",
        [
            Gate("gate_b", "ask_b", "ok_b"), Ask("ask_b", "Reason B", "gate_b"), new("ok_b", "ok_b", ["gate_b"]),
            Gate("gate_a", "ask_a", "ok_a"), Ask("ask_a", "Reason A", "gate_a"), new("ok_a", "ok_a", ["gate_a"]),
        ]);

        var parked = await runtime.RunAsync(Request("e6", definition), Handler([]), ct);
        var afterOne = await runtime.SignalAsync("e6", "ask_b", null, "person", ct);

        parked.Status.ShouldBe(WorkflowExecutionStatus.AwaitingConfirmation);
        WorkflowEscalations.Pending(parked).ShouldBe([new WorkflowEscalation("ask_b", "Reason B"), new WorkflowEscalation("ask_a", "Reason A")]);
        WorkflowEscalations.Pending(afterOne).ShouldBe([new WorkflowEscalation("ask_a", "Reason A")]);
        afterOne.Nodes["ask_a"].Status.ShouldBe(DurableWorkflowNodeStatus.Waiting);
    }

    // ---- E7: signal before the step is ready, rebuild while parked -----------------------------------------

    [Fact]
    public async Task E7_SignalBeforeTheStepIsReady_IsKept_AndTheStepSucceedsWithoutParking()
    {
        var ct = TestContext.Current.CancellationToken;
        var sink = new InMemoryWorkflowRuntimeAuditSink();
        var runtime = new DurableWorkflowRuntime(new InMemoryWorkflowStateStore(), sink);
        var definition = new WorkflowDefinition("wf", "v1", "Early",
        [
            new("gate", "gate", []),
            Ask("ask", Reason, "gate"),
            new("after", "after", ["ask"]),
        ]);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        async Task<DurableWorkflowNodeResult> Held(DurableWorkflowNodeContext context, CancellationToken token)
        {
            lock (calls) calls.Add(context.Step.StepId);
            if (context.Step.StepId == "gate")
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return DurableWorkflowNodeResult.Success();
        }

        var run = runtime.RunAsync(Request("e7a", definition), Held, ct);
        await entered.Task.WaitAsync(ct);
        var signalled = await runtime.SignalAsync("e7a", "ask", null, "person", ct);
        release.SetResult();
        var finished = await run.WaitAsync(ct);

        signalled.Nodes["ask"].Status.ShouldBe(DurableWorkflowNodeStatus.Pending);
        finished.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        finished.Nodes["ask"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded);
        calls.ShouldBe(["gate", "after"]);
        sink.Events.ShouldNotContain(e => e.EventType == "node.waiting" && e.StepId == "ask");
    }

    [Fact]
    public async Task E7_RuntimeRebuiltFromTheStoreWhileParked_ListsTheSamePending_AndStillSettles()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryWorkflowStateStore();
        var request = Request("e7b", OneBranch());
        var parked = await Runtime(store).RunAsync(request, Handler([]), ct);

        var rebuilt = Runtime(store);
        var calls = new List<string>();
        var resumed = await rebuilt.ResumeAsync(request, Handler(calls), ct);
        await rebuilt.SignalAsync("e7b", "ask", null, "person", ct);
        var done = await rebuilt.ResumeAsync(request, Handler(calls), ct);

        WorkflowEscalations.Pending(resumed).ShouldBe(WorkflowEscalations.Pending(parked));
        resumed.Status.ShouldBe(WorkflowExecutionStatus.AwaitingConfirmation);
        done.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        calls.ShouldBe(["after"]);
    }

    // ---- E8: terminal run, enum numbers ---------------------------------------------------------------------

    [Fact]
    public async Task E8_TerminalRun_WithAWaitingEscalateNode_HasNoPending()
    {
        var ct = TestContext.Current.CancellationToken;
        var definition = new WorkflowDefinition("wf", "v1", "Fails while parked",
        [
            Ask("ask", Reason),
            new("bad", "bad", []),
        ]);

        var failed = await Runtime(new InMemoryWorkflowStateStore()).RunAsync(
            Request("e8", definition),
            (_, _) => Task.FromResult(DurableWorkflowNodeResult.Failure("boom")),
            ct);

        failed.Status.ShouldBe(WorkflowExecutionStatus.Failed);
        failed.Nodes["ask"].Status.ShouldBe(DurableWorkflowNodeStatus.Waiting);
        WorkflowEscalations.Pending(failed).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(WorkflowStepKind.Sequential, 0)]
    [InlineData(WorkflowStepKind.Branch, 1)]
    [InlineData(WorkflowStepKind.Loop, 2)]
    [InlineData(WorkflowStepKind.Tool, 3)]
    [InlineData(WorkflowStepKind.Approval, 4)]
    [InlineData(WorkflowStepKind.Wait, 5)]
    [InlineData(WorkflowStepKind.FanOut, 6)]
    [InlineData(WorkflowStepKind.Join, 7)]
    [InlineData(WorkflowStepKind.WaitForSignal, 8)]
    [InlineData(WorkflowStepKind.Evaluate, 9)]
    [InlineData(WorkflowStepKind.EmitEvent, 10)]
    [InlineData(WorkflowStepKind.Compensate, 11)]
    [InlineData(WorkflowStepKind.Timer, 12)]
    public void E8_OlderStepKinds_KeepTheirNumbers(WorkflowStepKind kind, int number) =>
        ((int)kind).ShouldBe(number);

    [Fact]
    public void E8_Escalate_KeepsItsNumber_AndSubWorkflowIsTheLastMember()
    {
        ((int)WorkflowStepKind.Escalate).ShouldBe(13);
        Enum.GetValues<WorkflowStepKind>().Max().ShouldBe(WorkflowStepKind.SubWorkflow);
    }
}

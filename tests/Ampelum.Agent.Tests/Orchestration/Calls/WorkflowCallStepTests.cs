using SignalGrid.Ampelum.Agent.Contracts;
using SignalGrid.Ampelum.Agent.Orchestration;
using SignalGrid.Ampelum.Agent.Yaml;
using Shouldly;
using Xunit;
using static SignalGrid.Ampelum.Agent.Tests.Orchestration.Calls.CallHost;

namespace SignalGrid.Ampelum.Agent.Tests.Orchestration.Calls;

/// <summary>A step that calls another workflow and waits for it.</summary>
public sealed class WorkflowCallStepTests : IDisposable
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    // The database file of the tests that restart a host.
    readonly string _db = Path.Combine(Path.GetTempPath(), $"calls-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_db);
    }

    static readonly WorkflowDefinition Echo = Workflow("echo", Step("read", null, ("topic", "{trigger.topic}")));

    static readonly WorkflowDefinition Gated = Workflow("gated", Signal("hear", "go"), Step("answer", ["hear"], ("text", "heard")));

    static readonly WorkflowDefinition AskGated = Workflow("main", Call("ask", "gated"), Step("after", ["ask"]));

    static string Completed(string execution, string result) =>
        $$"""{"status":"completed","execution":"{{execution}}","result":"{{result}}"}""";

    // Makes the step 'after' record what it reads from its dependency.
    static List<string?> ReadsFrom(CallHost host, string dependency)
    {
        var read = new List<string?>();
        var work = host.Work;
        host.Work = (context, ct) =>
        {
            if (context.Step.StepId == "after") read.Add(context.Dependencies[dependency].Detail);
            return work(context, ct);
        };
        return read;
    }

    [Fact]
    public async Task Caller_reads_the_called_result()
    {
        var main = Workflow("main", Call("ask", "echo", ("topic", "cats")), Step("after", ["ask"]));
        var host = new CallHost(null, main, Echo);
        var read = ReadsFrom(host, "ask");

        var result = await host.RunAsync("r1", "main", Token);

        result.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        read.ShouldBe([Completed("r1:ask", "cats")]);
        result.Nodes["ask"].ChildExecutionId.ShouldBe("r1:ask");
        var called = await host.LoadAsync("r1:ask");
        called.Request.Parent.ShouldBe(new WorkflowParentRef("r1", "ask"));
        called.Request.CorrelationId.ShouldBe("r1");
    }

    [Fact]
    public async Task Waiting_callee_is_resumed_by_the_caller_id()
    {
        var host = new CallHost(new SqliteWorkflowPersistence(_db), AskGated, Gated);
        var read = ReadsFrom(host, "ask");

        var waiting = await host.RunAsync("r1", "main", Token);

        waiting.Status.ShouldBe(WorkflowExecutionStatus.AwaitingConfirmation);
        waiting.Nodes["ask"].ChildExecutionId.ShouldBe("r1:ask");
        waiting.Nodes["ask"].Detail.ShouldNotBeNull().ShouldContain("'r1:ask'");
        (await host.ResumeAsync("r1", Token)).Status.ShouldBe(WorkflowExecutionStatus.AwaitingConfirmation);

        await host.Runtime.SignalAsync("r1:ask", "go", null, "tester", Token);
        (await host.ResumeAsync("r1:ask", Token)).Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        var woken = await host.LoadAsync("r1");
        woken.Nodes["ask"].Status.ShouldBe(DurableWorkflowNodeStatus.Pending);
        woken.Nodes["ask"].Decision.ShouldNotBeNull().DecidedBy.ShouldBe("child.completed");
        var done = await host.ResumeAsync("r1", Token);

        done.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        read.ShouldBe([Completed("r1:ask", "heard")]);
    }

    // Refuses the first write that matches, as a process killed right before it would.
    sealed class DiesBefore(Func<DurableWorkflowSnapshot, bool> write) : IWorkflowStateStore
    {
        readonly InMemoryWorkflowStateStore _inner = new();
        bool _died;

        public Task<DurableWorkflowSnapshot?> LoadAsync(string executionId, CancellationToken ct = default) => _inner.LoadAsync(executionId, ct);

        public Task<bool> TryCreateAsync(DurableWorkflowSnapshot snapshot, CancellationToken ct = default) => _inner.TryCreateAsync(snapshot, ct);

        public Task<bool> TryUpdateAsync(string executionId, DurableWorkflowSnapshot expected, DurableWorkflowSnapshot next, CancellationToken ct = default)
        {
            if (_died || !write(next))
                return _inner.TryUpdateAsync(executionId, expected, next, ct);
            _died = true;
            throw new IOException("killed");
        }
    }

    [Fact]
    public async Task A_lost_wake_is_healed_by_resume()
    {
        var store = new DiesBefore(next => next.Nodes.Values.Any(node => node.Decision?.DecidedBy == "child.completed"));
        var host = new CallHost(store, AskGated, Gated);
        await host.RunAsync("r1", "main", Token);
        await host.Runtime.SignalAsync("r1:ask", "go", null, "tester", Token);
        await Should.ThrowAsync<IOException>(() => host.ResumeAsync("r1:ask", Token));
        (await host.LoadAsync("r1:ask")).Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        (await host.LoadAsync("r1")).Nodes["ask"].Status.ShouldBe(DurableWorkflowNodeStatus.Waiting);

        var healed = await host.ResumeAsync("r1", Token);

        healed.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        healed.Nodes["ask"].Detail.ShouldBe(Completed("r1:ask", "heard"));
    }

    [Fact]
    public async Task A_callee_ending_while_a_sibling_runs_still_wakes_the_caller()
    {
        var host = new CallHost(null, Workflow("main", Call("ask", "gated"), Step("slow"), Step("after", ["ask", "slow"])), Gated);
        var work = host.Work;
        host.Work = async (context, ct) =>
        {
            // The called run ends while the call step is still Running: its sibling is not finished.
            if (context.Step.StepId == "slow")
            {
                await host.Runtime.SignalAsync("r1:ask", "go", null, "tester", ct);
                await host.ResumeAsync("r1:ask", ct);
            }

            return await work(context, ct);
        };

        var result = await host.RunAsync("r1", "main", Token);

        result.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        host.Ran.Count(ran => ran.Step == "slow").ShouldBe(1);
    }

    [Fact]
    public async Task A_step_that_waits_after_its_called_run_ended_is_woken_once_per_pass()
    {
        var host = new CallHost(null, Workflow("main", Call("ask", "echo", ("topic", "cats"))), Echo);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var calls = 0;
        // A host that has a person look at the result: the step waits although the called run has ended.
        async Task<DurableWorkflowNodeResult> Review(DurableWorkflowNodeContext context, CancellationToken ct)
        {
            if (++calls == 10) await stop.CancelAsync(); // ends an endless wake, which would hang the test
            await host.Calls.HandleAsync(context, ct);
            return DurableWorkflowNodeResult.Wait("a person reviews the result");
        }

        var held = await host.Runtime.RunAsync(host.Request("r1", "main"), Review, stop.Token);

        held.Status.ShouldBe(WorkflowExecutionStatus.AwaitingConfirmation);
        calls.ShouldBe(2);
        var resumed = await host.Runtime.ResumeAsync(held.Request, Review, stop.Token);
        resumed.Status.ShouldBe(WorkflowExecutionStatus.AwaitingConfirmation);
        calls.ShouldBe(3);
    }

    [Fact]
    public async Task A_crash_while_cancelling_leaves_no_runnable_callee()
    {
        var signed = Workflow("signed", Step("sign") with { Kind = WorkflowStepKind.Approval }, Call("ask", "gated"));
        var store = new DiesBefore(next => next.Request.ExecutionId == "r1:ask" && next.Status == WorkflowExecutionStatus.Cancelled);
        var host = new CallHost(store, signed, Gated);
        await host.RunAsync("r1", "signed", Token);
        await Should.ThrowAsync<IOException>(() => host.Runtime.DecideAsync("r1", "sign", false, "tester", "no", Token));
        (await host.LoadAsync("r1")).Status.ShouldBe(WorkflowExecutionStatus.Failed);

        await host.Runtime.SignalAsync("r1:ask", "go", null, "tester", Token);
        var resumed = await host.ResumeAsync("r1:ask", Token);

        resumed.Status.ShouldBe(WorkflowExecutionStatus.Cancelled);
        resumed.FailureReason.ShouldNotBeNull().ShouldContain("'r1'");
        host.Ran.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_workflow_calling_itself_stops_at_the_depth_limit()
    {
        var host = new CallHost(null, Workflow("self", Call("ask", "self")));

        var result = await host.RunAsync("r1", "self", Token);

        // The first run and 16 called runs exist; the one after them is refused.
        var chain = Enumerable.Range(0, 18).Select(depth => "r1" + string.Concat(Enumerable.Repeat(":ask", depth))).ToList();
        result.Status.ShouldBe(WorkflowExecutionStatus.Failed);
        result.FailureReason.ShouldNotBeNull().ShouldContain(string.Join(" -> ", chain));
        (await host.Store.LoadAsync(chain[16], Token)).ShouldNotBeNull();
        (await host.Store.LoadAsync(chain[17], Token)).ShouldBeNull();
    }

    [Fact]
    public async Task Unknown_target_or_missing_input_fails_with_the_reason()
    {
        var host = new CallHost(null, Workflow("lost", Call("ask", "nowhere")), Workflow("bare", Call("ask", "echo")), Echo);

        var unknown = await host.RunAsync("r1", "lost", Token);
        var missing = await host.RunAsync("r2", "bare", Token);

        unknown.Status.ShouldBe(WorkflowExecutionStatus.Failed);
        unknown.FailureReason.ShouldBe("workflow 'nowhere' is not loaded.");
        (await host.Store.LoadAsync("r1:ask", Token)).ShouldBeNull();
        missing.Status.ShouldBe(WorkflowExecutionStatus.Failed);
        missing.FailureReason.ShouldNotBeNull().ShouldStartWith("workflow 'echo' failed: ");
        missing.FailureReason.ShouldContain("trigger.topic");
    }

    [Theory]
    [InlineData("kind: sub_workflow", "workflow: ' '", "non-blank 'workflow'")]
    [InlineData("kind: sub_workflow", "topic: cats", "non-blank 'workflow'")]
    [InlineData("kind: loop\n    max_iterations: 2", "workflow: ''\n      until: done", "non-blank 'workflow'")]
    [InlineData("kind: loop\n    max_iterations: 2", "workflow: echo", "non-blank 'until'")]
    public void Blank_workflow_input_is_refused(string kind, string inputs, string expected)
    {
        var compiled = WorkflowYamlCompiler.Compile($"id: main\nversion: v1\nsteps:\n  - id: ask\n    {kind}\n    inputs:\n      {inputs}\n");

        compiled.Success.ShouldBeFalse();
        compiled.Errors.ShouldHaveSingleItem().ShouldContain(expected);
        var step = Step("ask") with { Kind = WorkflowStepKind.SubWorkflow };
        Should.Throw<ArgumentException>(() => DurableWorkflowRuntime.ValidateDefinition(Workflow("main", step))).Message.ShouldContain("'workflow'");
    }

    [Fact]
    public void Sub_workflow_kind_compiles_and_keeps_its_workflow_input()
    {
        var compiled = WorkflowYamlCompiler.Compile("id: main\nversion: v1\nsteps:\n  - id: ask\n    kind: sub_workflow\n    inputs:\n      workflow: echo\n");

        compiled.Errors.ShouldBeEmpty();
        var step = compiled.Artifact.ShouldNotBeNull().Definition.Steps.ShouldHaveSingleItem();
        step.Kind.ShouldBe(WorkflowStepKind.SubWorkflow);
        step.Inputs.ShouldNotBeNull()["workflow"].ShouldBe("echo");
    }

    [Fact]
    public async Task Failed_callee_fails_the_step()
    {
        var main = Workflow("main", Call("ask", "echo", ("topic", "cats")), Step("after", ["ask"]));
        var host = new CallHost(null, main, Echo)
        {
            Work = (_, _) => Task.FromResult(DurableWorkflowNodeResult.Failure("boom")),
        };

        var result = await host.RunAsync("r1", "main", Token);

        result.Status.ShouldBe(WorkflowExecutionStatus.Failed);
        result.Nodes["ask"].Attempts.ShouldBe(1);
        result.Nodes["ask"].Detail.ShouldBe("workflow 'echo' failed: boom");
        host.Ran.ShouldHaveSingleItem().Step.ShouldBe("read");
    }

    [Fact]
    public async Task Rejection_and_cancel_end_the_waiting_callee()
    {
        // The rejected step is not the call: DecideAsync fails the run itself, with the call still waiting.
        var signed = Workflow("signed", Step("sign") with { Kind = WorkflowStepKind.Approval }, Call("ask", "gated"));
        var middle = Workflow("middle", Call("deeper", "gated"));
        var host = new CallHost(null, signed, Workflow("outer", Call("ask", "middle")), middle, Gated);
        await host.RunAsync("r1", "signed", Token);
        (await host.LoadAsync("r1:ask")).Status.ShouldBe(WorkflowExecutionStatus.AwaitingConfirmation);

        var rejected = await host.Runtime.DecideAsync("r1", "sign", false, "tester", "no", Token);
        await host.RunAsync("r2", "outer", Token);
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        var ended = await host.ResumeAsync("r2", cancel.Token);

        rejected.Status.ShouldBe(WorkflowExecutionStatus.Failed);
        var rejectedCallee = await host.LoadAsync("r1:ask");
        rejectedCallee.Status.ShouldBe(WorkflowExecutionStatus.Cancelled);
        rejectedCallee.FailureReason.ShouldNotBeNull().ShouldContain("'r1'");
        ended.Status.ShouldBe(WorkflowExecutionStatus.Cancelled);
        (await host.LoadAsync("r2:ask")).Status.ShouldBe(WorkflowExecutionStatus.Cancelled);
        (await host.LoadAsync("r2:ask:deeper")).Status.ShouldBe(WorkflowExecutionStatus.Cancelled);
        host.Audit.Events.ShouldContain(e => e.ExecutionId == "r1" && e.EventType == "child.completed" && e.Detail!.Contains("status=Cancelled"));
    }

    [Fact]
    public async Task Cancel_reaches_a_running_callee()
    {
        var host = new CallHost(null, Workflow("main", Call("ask", "echo", ("topic", "cats"))), Echo);
        using var cancel = new CancellationTokenSource();
        host.Work = async (_, ct) =>
        {
            await cancel.CancelAsync();
            ct.ThrowIfCancellationRequested();
            return DurableWorkflowNodeResult.Success();
        };

        var result = await host.RunAsync("r1", "main", cancel.Token);

        result.Status.ShouldBe(WorkflowExecutionStatus.Cancelled);
        (await host.LoadAsync("r1:ask")).Status.ShouldBe(WorkflowExecutionStatus.Cancelled);
    }

    [Fact]
    public async Task Resume_leaves_a_wait_without_a_called_run_alone()
    {
        var host = new CallHost(null, AskGated, Gated);
        static Task<DurableWorkflowNodeResult> Hold(DurableWorkflowNodeContext context, CancellationToken ct) =>
            Task.FromResult(DurableWorkflowNodeResult.Wait("the host wants an approval first"));
        var held = await host.Runtime.RunAsync(host.Request("r1", "main"), Hold, Token);

        var resumed = await host.Runtime.ResumeAsync(held.Request, Hold, Token);

        resumed.Status.ShouldBe(WorkflowExecutionStatus.AwaitingConfirmation);
        resumed.Nodes["ask"].Decision.ShouldBeNull();
    }

    [Fact]
    public async Task Restart_mid_callee_keeps_finished_steps()
    {
        var two = Workflow("two", Step("first", null, ("v", "1")), Step("second", ["first"], ("v", "2")));
        var main = Workflow("main", Call("ask", "two"));
        // The first host stops answering inside the called run's second step, as a killed process would.
        var dead = new CallHost(new SqliteWorkflowPersistence(_db), main, two);
        var entered = new TaskCompletionSource();
        var work = dead.Work;
        dead.Work = async (context, ct) =>
        {
            if (context.Step.StepId != "second") return await work(context, ct);
            entered.SetResult();
            return await new TaskCompletionSource<DurableWorkflowNodeResult>().Task;
        };
        var abandoned = dead.RunAsync("r1", "main", Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);

        var restarted = new CallHost(new SqliteWorkflowPersistence(_db), main, two);
        var done = await restarted.ResumeAsync("r1", Token);

        done.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        restarted.Ran.ShouldHaveSingleItem().Step.ShouldBe("second");
        restarted.Ran[0].Key.ShouldBe(dead.Ran.Single(ran => ran.Step == "second").Key);
        abandoned.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task Second_start_is_the_same_run()
    {
        var main = Workflow("main", Call("ask", "echo", ("topic", "cats")));
        var host = new CallHost(null, main, Echo);
        var first = await host.RunAsync("r1", "main", Token);
        var context = new DurableWorkflowNodeContext(first.Request, main.Steps[0], first.Nodes["ask"].IdempotencyKey, 2);

        var again = await host.Calls.HandleAsync(context, Token);

        again.Detail.ShouldBe(Completed("r1:ask", "cats"));
        host.Ran.ShouldHaveSingleItem();
        host.Audit.Events.Count(e => e.EventType == "child.started").ShouldBe(1);

        // A run that only happens to have the id of a call is not taken for the called one.
        await host.RunAsync("r2:ask", "echo", Token);
        var clash = await host.RunAsync("r2", "main", Token);
        clash.FailureReason.ShouldNotBeNull().ShouldContain("'r2:ask' exists and is not the called run");
    }

    [Fact]
    public async Task Events_link_the_runs()
    {
        var host = new CallHost(null, AskGated, Gated);
        await host.RunAsync("r1", "main", Token);
        host.Clock.Advance(TimeSpan.FromSeconds(5));
        await host.Runtime.SignalAsync("r1:ask", "go", null, "tester", Token);

        await host.ResumeAsync("r1:ask", Token);

        var events = host.Audit.Events.Where(e => e.ExecutionId == "r1" && e.EventType.StartsWith("child.", StringComparison.Ordinal)).ToList();
        events.Select(e => (e.EventType, e.StepId)).ShouldBe([("child.started", "ask"), ("child.completed", "ask")]);
        events[0].Detail.ShouldBe("caller=r1 called=r1:ask workflow=gated");
        events[1].Detail.ShouldBe("caller=r1 called=r1:ask workflow=gated status=Succeeded duration_ms=5000");
    }
}

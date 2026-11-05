using System.Text.Json;
using SignalGrid.Ampelum.Agent.Contracts;
using SignalGrid.Ampelum.Agent.Orchestration;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.Orchestration;

/// <summary>Timer steps on the in-memory store, driven by a manual clock. No test sleeps.</summary>
public sealed class TimerStepTests
{
    sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    static readonly DateTimeOffset Start = new(2030, 1, 1, 9, 0, 0, TimeSpan.Zero);
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    static DurableWorkflowRuntime Runtime(IWorkflowStateStore store, TimeProvider clock) =>
        new(store, new InMemoryWorkflowRuntimeAuditSink(), timeProvider: clock);

    static WorkflowExecutionRequest Request(string id, WorkflowDefinition definition) => new(id, definition, "tester", Start);

    static WorkflowDefinition After(IReadOnlyDictionary<string, string>? timerInputs, string? delayFromStep = null)
    {
        var steps = new List<WorkflowStepDefinition>();
        if (delayFromStep is not null) steps.Add(new WorkflowStepDefinition(delayFromStep, delayFromStep, []));
        steps.Add(new WorkflowStepDefinition("pause", "pause", delayFromStep is null ? [] : [delayFromStep], Inputs: timerInputs, Kind: WorkflowStepKind.Timer));
        steps.Add(new WorkflowStepDefinition("after", "after", ["pause"]));
        return new WorkflowDefinition("wf", "v1", "Timer", steps);
    }

    static IReadOnlyDictionary<string, string> Inputs(string key, string value) => new Dictionary<string, string> { [key] = value };

    static Func<DurableWorkflowNodeContext, CancellationToken, Task<DurableWorkflowNodeResult>> Recorder(List<string> calls, string? detailOfFirst = null) =>
        (context, _) =>
        {
            lock (calls) calls.Add(context.Step.StepId);
            return Task.FromResult(DurableWorkflowNodeResult.Success(calls.Count == 1 ? detailOfFirst : null));
        };

    [Fact]
    public async Task Delay_NotDue_StaysWaitingAndDoesNotRunTheNextStep()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(Start);
        var runtime = Runtime(new InMemoryWorkflowStateStore(), clock);
        var calls = new List<string>();
        var request = Request("e1", After(Inputs("delay", "P5D")));

        var first = await runtime.RunAsync(request, Recorder(calls), ct);
        clock.Advance(TimeSpan.FromDays(1));
        var second = await runtime.ResumeAsync(request, Recorder(calls), ct);

        first.Status.ShouldBe(WorkflowExecutionStatus.AwaitingConfirmation);
        first.Nodes["pause"].Status.ShouldBe(DurableWorkflowNodeStatus.Waiting);
        first.Nodes["pause"].DueAt.ShouldBe(Start.AddDays(5));
        second.Nodes["pause"].Status.ShouldBe(DurableWorkflowNodeStatus.Waiting);
        calls.ShouldBeEmpty();
        DurableWorkflowRuntime.NextTimerDue(second).ShouldBe(Start.AddDays(5));
    }

    [Fact]
    public async Task Delay_Due_ResumesAndRunsTheNextStep()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(Start);
        var runtime = Runtime(new InMemoryWorkflowStateStore(), clock);
        var calls = new List<string>();
        var request = Request("e2", After(Inputs("delay", "PT1H")));
        await runtime.RunAsync(request, Recorder(calls), ct);

        clock.Advance(TimeSpan.FromHours(1));
        var done = await runtime.ResumeAsync(request, Recorder(calls), ct);

        done.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        done.Nodes["pause"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded);
        calls.ShouldBe(["after"]);
        DurableWorkflowRuntime.NextTimerDue(done).ShouldBeNull();
    }

    [Fact]
    public async Task Restart_FromPersistence_ResumesAtTheRightTime()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryWorkflowStateStore();
        var request = Request("e3", After(Inputs("delay", "PT2H")));
        var calls = new List<string>();
        await Runtime(store, new ManualClock(Start)).RunAsync(request, Recorder(calls), ct);

        // The checkpoint survives as JSON, the way the SQLite and PostgreSQL stores keep it.
        var saved = (await store.LoadAsync("e3", ct))!;
        var reloaded = JsonSerializer.Deserialize<DurableWorkflowSnapshot>(JsonSerializer.Serialize(saved, Web), Web)!;
        reloaded.Nodes["pause"].DueAt.ShouldBe(Start.AddHours(2));
        var restartedStore = new InMemoryWorkflowStateStore();
        (await restartedStore.TryCreateAsync(reloaded, ct)).ShouldBeTrue();

        var early = await Runtime(restartedStore, new ManualClock(Start.AddHours(1))).ResumeAsync(request, Recorder(calls), ct);
        var due = await Runtime(restartedStore, new ManualClock(Start.AddHours(2))).ResumeAsync(request, Recorder(calls), ct);

        early.Nodes["pause"].Status.ShouldBe(DurableWorkflowNodeStatus.Waiting);
        due.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        calls.ShouldBe(["after"]);
    }

    [Fact]
    public async Task Until_AbsoluteTime_WaitsThenFires_AndAPastTimeDoesNotWait()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(Start);
        var calls = new List<string>();
        var runtime = Runtime(new InMemoryWorkflowStateStore(), clock);

        var future = Request("e4a", After(Inputs("until", Start.AddDays(2).ToString("O"))));
        (await runtime.RunAsync(future, Recorder(calls), ct)).Nodes["pause"].Status.ShouldBe(DurableWorkflowNodeStatus.Waiting);
        clock.Advance(TimeSpan.FromDays(2));
        (await runtime.ResumeAsync(future, Recorder(calls), ct)).Status.ShouldBe(WorkflowExecutionStatus.Succeeded);

        var past = Request("e4b", After(Inputs("until", Start.AddDays(-1).ToString("O"))));
        (await runtime.RunAsync(past, Recorder(calls), ct)).Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
    }

    [Theory]
    [InlineData("delay", "soon")]
    [InlineData("delay", "-PT1H")]
    [InlineData("delay", "")]
    [InlineData("until", "tomorrow")]
    public async Task InvalidTimerInput_IsATypedError(string key, string value)
    {
        var runtime = Runtime(new InMemoryWorkflowStateStore(), new ManualClock(Start));
        var error = await Should.ThrowAsync<WorkflowTimerException>(() =>
            runtime.RunAsync(Request("bad", After(Inputs(key, value))), Recorder([]), TestContext.Current.CancellationToken));
        error.StepId.ShouldBe("pause");
    }

    [Fact]
    public async Task TimerWithoutOrWithBothInputs_IsATypedError()
    {
        var ct = TestContext.Current.CancellationToken;
        var runtime = Runtime(new InMemoryWorkflowStateStore(), new ManualClock(Start));
        var both = new Dictionary<string, string> { ["delay"] = "PT1H", ["until"] = Start.AddDays(1).ToString("O") };
        await Should.ThrowAsync<WorkflowTimerException>(() => runtime.RunAsync(Request("none", After(null)), Recorder([]), ct));
        await Should.ThrowAsync<WorkflowTimerException>(() => runtime.RunAsync(Request("both", After(both)), Recorder([]), ct));
        // delayFrom must name a declared dependency.
        await Should.ThrowAsync<WorkflowTimerException>(() => runtime.RunAsync(Request("dep", After(Inputs("delayFrom", "ghost"))), Recorder([]), ct));
    }

    [Fact]
    public async Task DelayFromAPriorStepOutput_UsesThatDuration()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(Start);
        var runtime = Runtime(new InMemoryWorkflowStateStore(), clock);
        var calls = new List<string>();
        var request = Request("e6", After(Inputs("delayFrom", "plan"), delayFromStep: "plan"));

        var waiting = await runtime.RunAsync(request, Recorder(calls, detailOfFirst: "PT3H"), ct);
        waiting.Nodes["pause"].DueAt.ShouldBe(Start.AddHours(3));
        clock.Advance(TimeSpan.FromHours(3));
        var done = await runtime.ResumeAsync(request, Recorder(calls), ct);

        done.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        calls.ShouldBe(["plan", "after"]);
    }

    [Fact]
    public async Task DelayFromAnInvalidOutput_FailsTheTimerStepWithAReason()
    {
        var runtime = Runtime(new InMemoryWorkflowStateStore(), new ManualClock(Start));
        var request = Request("e7", After(Inputs("delayFrom", "plan"), delayFromStep: "plan"));

        var result = await runtime.RunAsync(request, Recorder([], detailOfFirst: "not a duration"), TestContext.Current.CancellationToken);

        result.Status.ShouldBe(WorkflowExecutionStatus.Failed);
        result.Nodes["pause"].Status.ShouldBe(DurableWorkflowNodeStatus.Failed);
        result.FailureReason!.ShouldContain("pause");
    }
}

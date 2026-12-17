using System.Text.Json;
using SignalGrid.Ampelum.Agent.Contracts;
using SignalGrid.Ampelum.Agent.Orchestration;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.Orchestration;

/// <summary>Timer steps on the in-memory store, driven by a manual clock. No test sleeps.</summary>
public sealed class TimerStepTests
{
    internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    static readonly DateTimeOffset Start = new(2030, 1, 1, 9, 0, 0, TimeSpan.Zero);
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    static DurableWorkflowRuntime Runtime(IWorkflowStateStore store, TimeProvider clock) =>
        new(store, new InMemoryWorkflowRuntimeAuditSink(), timeProvider: clock);

    static DurableWorkflowRuntime Runtime(IWorkflowStateStore store, TimeProvider clock, IWorkflowRuntimeAuditSink sink) =>
        new(store, sink, timeProvider: clock);

    // Loses one compare-and-swap for a node transition into <paramref name="to"/>, the way a concurrent writer does,
    // then delegates everything to the store it wraps.
    sealed class LoseOnce(IWorkflowStateStore inner, DurableWorkflowNodeStatus to) : IWorkflowStateStore
    {
        int _refused;

        /// <summary>How many updates tried to move the timer step 'pause' into the target status.</summary>
        public int TargetAttempts { get; private set; }

        public Task<DurableWorkflowSnapshot?> LoadAsync(string executionId, CancellationToken ct = default) =>
            inner.LoadAsync(executionId, ct);

        public Task<bool> TryCreateAsync(DurableWorkflowSnapshot snapshot, CancellationToken ct = default) =>
            inner.TryCreateAsync(snapshot, ct);

        public async Task<bool> TryUpdateAsync(string executionId, DurableWorkflowSnapshot expected, DurableWorkflowSnapshot next, CancellationToken ct = default)
        {
            if (next.Nodes.TryGetValue("pause", out var entering) && entering.Status == to
                && (!expected.Nodes.TryGetValue("pause", out var leaving) || leaving.Status != to))
            {
                TargetAttempts++;
                if (Interlocked.Exchange(ref _refused, 1) == 0)
                    return false;
            }
            return await inner.TryUpdateAsync(executionId, expected, next, ct);
        }
    }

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

    [Fact]
    public async Task Delay_P0D_succeeds_at_once_and_runs_the_next_step()
    {
        var ct = TestContext.Current.CancellationToken;
        var runtime = Runtime(new InMemoryWorkflowStateStore(), new ManualClock(Start));
        var calls = new List<string>();

        var result = await runtime.RunAsync(Request("p0d", After(Inputs("delay", "P0D"))), Recorder(calls), ct);

        result.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        result.Nodes["pause"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded);
        result.Nodes["pause"].DueAt.ShouldBeNull();
        result.Nodes["pause"].Detail!.ShouldStartWith("Timer was already due at");
        calls.ShouldBe(["after"]);
        DurableWorkflowRuntime.NextTimerDue(result).ShouldBeNull();
    }

    [Fact]
    public async Task A_lost_swap_when_parking_reloads_and_parks_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(Start);
        var sink = new InMemoryWorkflowRuntimeAuditSink();
        var store = new LoseOnce(new InMemoryWorkflowStateStore(), DurableWorkflowNodeStatus.Waiting);
        var runtime = Runtime(store, clock, sink);
        var calls = new List<string>();

        var result = await runtime.RunAsync(Request("park-lost", After(Inputs("delay", "PT1H"))), Recorder(calls), ct);

        result.Nodes["pause"].Status.ShouldBe(DurableWorkflowNodeStatus.Waiting);
        result.Nodes["pause"].DueAt.ShouldBe(Start.AddHours(1));
        sink.Events.Count(e => e.EventType == "node.waiting").ShouldBe(1);
        store.TargetAttempts.ShouldBe(2);
        calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_lost_swap_when_firing_reloads_and_fires_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(Start);
        var sink = new InMemoryWorkflowRuntimeAuditSink();
        var inner = new InMemoryWorkflowStateStore();
        var request = Request("fire-lost", After(Inputs("delay", "PT1H")));
        var calls = new List<string>();
        await Runtime(inner, clock, sink).RunAsync(request, Recorder(calls), ct);

        var store = new LoseOnce(inner, DurableWorkflowNodeStatus.Succeeded);
        var runtime = Runtime(store, clock, sink);
        clock.Advance(TimeSpan.FromHours(1));
        DurableWorkflowNodeStatus? timerSeenByNextStep = null;
        var done = await runtime.ResumeAsync(request, async (context, token) =>
        {
            lock (calls) calls.Add(context.Step.StepId);
            if (context.Step.StepId == "after")
                timerSeenByNextStep = (await store.LoadAsync(context.Request.ExecutionId, token))!.Nodes["pause"].Status;
            return DurableWorkflowNodeResult.Success();
        }, ct);

        done.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        done.Nodes["pause"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded);
        done.Nodes["pause"].DueAt.ShouldBeNull();
        calls.ShouldBe(["after"]);
        sink.Events.Count(e => e.EventType == "timer.fired").ShouldBe(1);
        store.TargetAttempts.ShouldBe(2);
        // The next step runs only after the firing is durably stored, not off the snapshot that lost the swap.
        timerSeenByNextStep.ShouldBe(DurableWorkflowNodeStatus.Succeeded);
    }

    [Fact]
    public async Task Two_runtimes_resuming_a_due_timer_fire_it_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(Start);
        var sink = new InMemoryWorkflowRuntimeAuditSink();
        var store = new InMemoryWorkflowStateStore();
        var request = Request("two-runtimes", After(Inputs("delay", "PT1H")));
        var calls = new List<string>();
        await Runtime(store, clock, sink).RunAsync(request, Recorder(calls), ct);
        clock.Advance(TimeSpan.FromHours(1));
        var recorder = Recorder(calls);
        var first = Runtime(store, clock, sink);
        var second = Runtime(store, clock, sink);

        await Task.WhenAll(
            first.ResumeAsync(request, recorder, ct),
            second.ResumeAsync(request, recorder, ct)).WaitAsync(TimeSpan.FromSeconds(10), ct);

        var settled = (await store.LoadAsync("two-runtimes", ct))!;
        settled.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        settled.Nodes["pause"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded);
        sink.Events.Count(e => e.EventType == "timer.fired").ShouldBe(1);
        calls.ShouldBe(["after"]);
    }

    [Fact]
    public async Task Cancel_while_waiting_ends_cancelled_and_never_runs_the_next_step()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(Start);
        var runtime = Runtime(new InMemoryWorkflowStateStore(), clock);
        var request = Request("cancel-wait", After(Inputs("delay", "PT5H")));
        var calls = new List<string>();
        await runtime.RunAsync(request, Recorder(calls), ct);
        clock.Advance(TimeSpan.FromHours(5));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var ended = await runtime.ResumeAsync(request, Recorder(calls), cancelled.Token);

        ended.Status.ShouldBe(WorkflowExecutionStatus.Cancelled);
        calls.ShouldBeEmpty();
        var again = await runtime.ResumeAsync(request, Recorder(calls), ct);
        again.Status.ShouldBe(WorkflowExecutionStatus.Cancelled);
        calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Two_timers_fire_in_due_order_and_the_next_step_waits_for_both()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(Start);
        var runtime = Runtime(new InMemoryWorkflowStateStore(), clock);
        var calls = new List<string>();
        var definition = new WorkflowDefinition("wf", "v1", "TwoTimers",
        [
            new WorkflowStepDefinition("pause1", "pause1", [], Inputs: Inputs("delay", "PT1H"), Kind: WorkflowStepKind.Timer),
            new WorkflowStepDefinition("pause2", "pause2", [], Inputs: Inputs("delay", "PT2H"), Kind: WorkflowStepKind.Timer),
            new WorkflowStepDefinition("after", "after", ["pause1", "pause2"]),
        ]);
        var request = Request("two-timers", definition);
        await runtime.RunAsync(request, Recorder(calls), ct);

        clock.Advance(TimeSpan.FromHours(1));
        var one = await runtime.ResumeAsync(request, Recorder(calls), ct).WaitAsync(TimeSpan.FromSeconds(10), ct);

        one.Nodes["pause1"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded);
        one.Nodes["pause2"].Status.ShouldBe(DurableWorkflowNodeStatus.Waiting);
        DurableWorkflowRuntime.NextTimerDue(one).ShouldBe(Start.AddHours(2));
        calls.ShouldBeEmpty();

        clock.Advance(TimeSpan.FromHours(1));
        var both = await runtime.ResumeAsync(request, Recorder(calls), ct).WaitAsync(TimeSpan.FromSeconds(10), ct);

        both.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        both.Nodes["pause2"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded);
        DurableWorkflowRuntime.NextTimerDue(both).ShouldBeNull();
        calls.ShouldBe(["after"]);
    }
}

using SignalGrid.Ampelum.Agent.Contracts;
using SignalGrid.Ampelum.Agent.Orchestration;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.Orchestration;

public sealed class RetryDelayTests
{
    // Records the length of every timer asked for. A timer fires at once, or never when fire is false.
    sealed class RecordingTime(bool fire = true) : TimeProvider
    {
        readonly object _gate = new();
        readonly List<TimeSpan> _timers = [];

        public IReadOnlyList<TimeSpan> Timers
        {
            get
            {
                lock (_gate) return [.. _timers];
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate) _timers.Add(dueTime);
            if (fire) ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new NoTimer();
        }

        sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    static WorkflowDefinition Single(string id = "work") => new("wf", "v1", "Retry", [new(id, id, [])]);

    static WorkflowExecutionRequest Request(WorkflowDefinition definition) => new("run", definition, "tester", DateTimeOffset.UnixEpoch);

    static DurableWorkflowRuntime Runtime(InMemoryWorkflowStateStore store, RecordingTime time, Func<int, TimeSpan>? delay, int maxAttempts = 3) =>
        new(store, new InMemoryWorkflowRuntimeAuditSink(), maxAttempts, timeProvider: time) { RetryDelay = delay };

    // Fails retryably the first times calls and then succeeds.
    static Func<DurableWorkflowNodeContext, CancellationToken, Task<DurableWorkflowNodeResult>> FailsFirst(int times, Action? onCall = null)
    {
        var calls = 0;
        return (_, _) =>
        {
            onCall?.Invoke();
            return Task.FromResult(Interlocked.Increment(ref calls) <= times ? DurableWorkflowNodeResult.Failure("again", retryable: true) : DurableWorkflowNodeResult.Success());
        };
    }

    [Fact]
    public async Task Each_retry_waits_for_the_delay_of_the_failed_try()
    {
        var time = new RecordingTime();
        var asked = new List<int>();
        var runtime = Runtime(new InMemoryWorkflowStateStore(), time, attempt =>
        {
            asked.Add(attempt);
            return TimeSpan.FromSeconds(attempt);
        });

        var snapshot = await runtime.RunAsync(Request(Single()), FailsFirst(2), TestContext.Current.CancellationToken);

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Succeeded, snapshot.FailureReason);
        asked.ShouldBe([1, 2]);
        time.Timers.ShouldBe([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)]);
    }

    [Fact]
    public async Task A_compensation_retry_waits_too()
    {
        var definition = new WorkflowDefinition("wf", "v1", "Saga",
        [
            new("undo", "undo", [], Kind: WorkflowStepKind.Compensate),
            new("book", "book", [], CompensationStepId: "undo"),
            new("ship", "ship", ["book"]),
        ]);
        var time = new RecordingTime();
        var undoCalls = 0;
        var runtime = Runtime(new InMemoryWorkflowStateStore(), time, _ => TimeSpan.FromSeconds(5));

        var snapshot = await runtime.RunAsync(Request(definition), (context, _) => Task.FromResult(context.Step.StepId switch
        {
            "ship" => DurableWorkflowNodeResult.Failure("no stock"),
            "undo" => ++undoCalls == 1 ? DurableWorkflowNodeResult.Failure("busy", retryable: true) : DurableWorkflowNodeResult.Success(),
            _ => DurableWorkflowNodeResult.Success(),
        }), TestContext.Current.CancellationToken);

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Failed);
        undoCalls.ShouldBe(2);
        time.Timers.ShouldBe([TimeSpan.FromSeconds(5)]);
    }

    [Fact]
    public async Task A_non_retryable_failure_does_not_wait()
    {
        var time = new RecordingTime();
        var asked = 0;
        var runtime = Runtime(new InMemoryWorkflowStateStore(), time, _ =>
        {
            asked++;
            return TimeSpan.FromSeconds(1);
        });

        var snapshot = await runtime.RunAsync(Request(Single()), (_, _) => Task.FromResult(DurableWorkflowNodeResult.Failure("x")), TestContext.Current.CancellationToken);

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Failed);
        asked.ShouldBe(0);
        time.Timers.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_throwing_delay_leaves_the_node_pending()
    {
        var store = new InMemoryWorkflowStateStore();
        var ct = TestContext.Current.CancellationToken;
        var request = Request(Single());
        var handler = FailsFirst(1);

        await Should.ThrowAsync<InvalidOperationException>(() =>
            Runtime(store, new RecordingTime(), _ => throw new InvalidOperationException("no delay")).RunAsync(request, handler, ct));
        var stored = await store.LoadAsync("run", ct);
        var resumed = await Runtime(store, new RecordingTime(), null).ResumeAsync(request, handler, ct);

        stored!.Nodes["work"].Status.ShouldBe(DurableWorkflowNodeStatus.Pending);
        resumed.Status.ShouldBe(WorkflowExecutionStatus.Succeeded, resumed.FailureReason);
    }

    [Fact]
    public async Task The_last_try_does_not_wait()
    {
        var time = new RecordingTime();
        var asked = new List<int>();
        var runtime = Runtime(new InMemoryWorkflowStateStore(), time, attempt =>
        {
            asked.Add(attempt);
            return TimeSpan.FromSeconds(1);
        }, maxAttempts: 2);

        var snapshot = await runtime.RunAsync(Request(Single()), FailsFirst(5), TestContext.Current.CancellationToken);

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Failed);
        asked.ShouldBe([1]);
        time.Timers.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Zero_or_negative_delay_does_not_wait()
    {
        var time = new RecordingTime();
        var runtime = Runtime(new InMemoryWorkflowStateStore(), time, attempt => attempt == 1 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(-1));

        var snapshot = await runtime.RunAsync(Request(Single()), FailsFirst(2), TestContext.Current.CancellationToken);

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Succeeded, snapshot.FailureReason);
        time.Timers.ShouldBeEmpty();
    }

    [Fact]
    public async Task Two_retried_siblings_wait_once_for_the_longest()
    {
        var definition = new WorkflowDefinition("wf", "v1", "Siblings", [new("a", "a", []), new("b", "b", [])]);
        var time = new RecordingTime();
        var asked = 0;
        var runtime = Runtime(new InMemoryWorkflowStateStore(), time, _ => TimeSpan.FromSeconds(Interlocked.Increment(ref asked) == 1 ? 1 : 3));
        var calls = new Dictionary<string, int> { ["a"] = 0, ["b"] = 0 };

        var snapshot = await runtime.RunAsync(Request(definition), (context, _) =>
        {
            lock (calls) calls[context.Step.StepId]++;
            return Task.FromResult(calls[context.Step.StepId] == 1 ? DurableWorkflowNodeResult.Failure("again", retryable: true) : DurableWorkflowNodeResult.Success());
        }, TestContext.Current.CancellationToken);

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Succeeded, snapshot.FailureReason);
        time.Timers.ShouldBe([TimeSpan.FromSeconds(3)]);
    }

    [Fact]
    public async Task Cancel_while_waiting_cancels_the_run()
    {
        var time = new RecordingTime(fire: false);
        using var cancel = new CancellationTokenSource();
        var runtime = Runtime(new InMemoryWorkflowStateStore(), time, _ => TimeSpan.FromSeconds(30));

        var run = runtime.RunAsync(Request(Single()), FailsFirst(1), cancel.Token);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (time.Timers.Count == 0 && DateTime.UtcNow < until) await Task.Delay(10, TestContext.Current.CancellationToken);
        cancel.Cancel();
        var snapshot = await run;

        time.Timers.Count.ShouldBe(1);
        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Cancelled);
    }

    [Fact]
    public async Task A_loop_turn_does_not_wait()
    {
        var definition = new WorkflowDefinition("wf", "v1", "Loop", [new("again", "again", [], Kind: WorkflowStepKind.Loop, MaxIterations: 2)]);
        var time = new RecordingTime();
        var asked = 0;
        var runtime = Runtime(new InMemoryWorkflowStateStore(), time, _ =>
        {
            asked++;
            return TimeSpan.FromSeconds(1);
        });

        var snapshot = await runtime.RunAsync(Request(definition),
            (_, _) => Task.FromResult(new DurableWorkflowNodeResult(true, LoopContinue: true)), TestContext.Current.CancellationToken);

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Succeeded, snapshot.FailureReason);
        asked.ShouldBe(0);
        time.Timers.ShouldBeEmpty();
    }
}

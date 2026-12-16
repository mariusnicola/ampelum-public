using SignalGrid.Ampelum.Agent.Contracts;

namespace SignalGrid.Ampelum.Agent.Orchestration;

// The wait between a failed try and the next one.
public sealed partial class DurableWorkflowRuntime
{
    /// <summary>
    /// How long to wait before the next try of a node, given the number of the try that failed (1 for the first). Null, zero
    /// or a negative time means at once. It is asked once for each node that a retryable failure sent back to pending, in a
    /// step and in a compensation, and never for the last try, a failure that is not retryable or the turn of a loop.
    /// Several nodes retried in one batch wait once, for the longest delay. The wait is not stored: a process that stops
    /// while waiting retries at once after <see cref="ResumeAsync"/>. A delay too long for <see cref="Task.Delay(TimeSpan)"/>
    /// makes <see cref="RunAsync"/> throw <see cref="ArgumentOutOfRangeException"/>, and so does a function that throws; the node is
    /// then already pending, so <see cref="ResumeAsync"/> goes on.
    /// </summary>
    public Func<int, TimeSpan>? RetryDelay { get; init; }

    // Waits on the runtime's clock for the longest delay of the nodes that were just recorded and are pending again after a
    // retryable failure. Cancellation ends the wait early; the loop that called this then cancels the run.
    async Task WaitBeforeRetryAsync(DurableWorkflowSnapshot snapshot, IEnumerable<(WorkflowStepDefinition Step, DurableWorkflowNodeResult Outcome)> recorded, CancellationToken ct)
    {
        if (RetryDelay is not { } delayOf) return;
        var longest = TimeSpan.Zero;
        foreach (var (step, outcome) in recorded)
        {
            if (outcome.Succeeded || !outcome.Retryable || snapshot.Nodes[step.StepId] is not { Status: DurableWorkflowNodeStatus.Pending } node) continue;
            var delay = delayOf(node.Attempts);
            if (delay > longest) longest = delay;
        }
        if (longest > TimeSpan.Zero)
            await Task.Delay(longest, _clock, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}

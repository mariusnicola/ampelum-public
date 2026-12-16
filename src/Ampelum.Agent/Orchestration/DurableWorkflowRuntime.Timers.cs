using System.Globalization;
using SignalGrid.Ampelum.Agent.Contracts;

namespace SignalGrid.Ampelum.Agent.Orchestration;

// The timer step of the runtime: its checks, its due time, and settling and firing it.
public sealed partial class DurableWorkflowRuntime
{
    /// <summary>The earliest time a waiting <see cref="WorkflowStepKind.Timer"/> step fires, or null when none waits. A host uses it to schedule the next <see cref="ResumeAsync"/>.</summary>
    public static DateTimeOffset? NextTimerDue(DurableWorkflowSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Nodes.Values.Where(node => node.Status == DurableWorkflowNodeStatus.Waiting && node.DueAt is not null).Min(node => node.DueAt);
    }

    // Timer input checks that need only the definition. A bad value is a typed error, never a step that waits forever.
    static void ValidateTimer(WorkflowStepDefinition step)
    {
        var inputs = step.Inputs ?? new Dictionary<string, string>();
        var declared = new[] { "until", "delay", "delayFrom" }.Where(inputs.ContainsKey).ToList();
        if (declared.Count != 1)
            throw new WorkflowTimerException(step.StepId, "declare exactly one of the inputs 'until', 'delay' or 'delayFrom'.");
        var key = declared[0];
        switch (key)
        {
            case "until":
                ParseUntil(step.StepId, inputs[key]);
                break;
            case "delay":
                ParseDelay(step.StepId, inputs[key], "input 'delay'");
                break;
            default:
                if (!step.DependsOn.Contains(inputs[key], StringComparer.Ordinal))
                    throw new WorkflowTimerException(step.StepId, $"'delayFrom' names '{inputs[key]}', which is not one of its dependencies.");
                break;
        }
    }

    static DateTimeOffset ParseUntil(string stepId, string text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.RoundtripKind, out var at)
            ? at
            : throw new WorkflowTimerException(stepId, $"input 'until' is not a date and time: '{text}'.");

    static TimeSpan ParseDelay(string stepId, string? text, string source)
    {
        try
        {
            var delay = System.Xml.XmlConvert.ToTimeSpan(text ?? "");
            if (delay < TimeSpan.Zero) throw new FormatException();
            return delay;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new WorkflowTimerException(stepId, $"{source} is not a non-negative ISO 8601 duration such as 'P5D' or 'PT2H': '{text}'.");
        }
    }

    DateTimeOffset ResolveDue(DurableWorkflowSnapshot snapshot, WorkflowStepDefinition step)
    {
        var inputs = step.Inputs!;
        if (inputs.TryGetValue("until", out var until)) return ParseUntil(step.StepId, until);
        if (inputs.TryGetValue("delay", out var delay)) return _clock.GetUtcNow() + ParseDelay(step.StepId, delay, "input 'delay'");
        var from = inputs["delayFrom"];
        return _clock.GetUtcNow() + ParseDelay(step.StepId, snapshot.Nodes[from].Detail, $"detail of step '{from}'");
    }

    // Settles a ready timer: due already means it succeeds at once; otherwise it parks with its due time stored on the node.
    async Task<DurableWorkflowSnapshot> TimerAsync(DurableWorkflowSnapshot snapshot, WorkflowStepDefinition step, CancellationToken ct)
    {
        while (true)
        {
            var node = snapshot.Nodes[step.StepId];
            if (node.Status != DurableWorkflowNodeStatus.Pending) return snapshot;
            var nodes = snapshot.Nodes.ToDictionary(pair => pair.Key, pair => pair.Value);
            string eventType;
            string detail;
            try
            {
                var due = ResolveDue(snapshot, step);
                if (due <= _clock.GetUtcNow())
                {
                    detail = $"Timer was already due at {due:O}.";
                    eventType = "node.succeeded";
                    nodes[step.StepId] = node with { Status = DurableWorkflowNodeStatus.Succeeded, Detail = detail, DueAt = null, CompletionOrder = NextCompletionOrder(nodes) };
                }
                else
                {
                    detail = $"Step '{step.StepId}' waits until {due:O}.";
                    eventType = "node.waiting";
                    nodes[step.StepId] = node with { Status = DurableWorkflowNodeStatus.Waiting, Detail = detail, DueAt = due, Decision = null };
                }
            }
            catch (WorkflowTimerException ex)
            {
                detail = ex.Message;
                eventType = "node.failed";
                nodes[step.StepId] = node with { Status = DurableWorkflowNodeStatus.Failed, Detail = detail };
            }
            var next = snapshot with { Nodes = nodes, UpdatedAt = DateTimeOffset.UtcNow, Version = snapshot.Version + 1 };
            if (await TryUpdateAndAuditAsync(snapshot, next, eventType, step.StepId, detail, ct).ConfigureAwait(false))
                return next;
            snapshot = await _store.LoadAsync(snapshot.Request.ExecutionId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Workflow checkpoint disappeared while settling a timer.");
        }
    }

    // A waiting timer whose time has come succeeds. A lost swap reloads, and a timer someone else settled is left alone.
    async Task<DurableWorkflowSnapshot> FireTimerAsync(DurableWorkflowSnapshot snapshot, string stepId, CancellationToken ct)
    {
        while (true)
        {
            var node = snapshot.Nodes[stepId];
            if (node.Status != DurableWorkflowNodeStatus.Waiting || node.DueAt is not { } due || due > _clock.GetUtcNow()) return snapshot;
            var nodes = snapshot.Nodes.ToDictionary(pair => pair.Key, pair => pair.Value);
            var detail = $"Timer fired; it was due at {due:O}.";
            nodes[stepId] = node with { Status = DurableWorkflowNodeStatus.Succeeded, Detail = detail, DueAt = null, CompletionOrder = NextCompletionOrder(nodes) };
            var status = snapshot.Status == WorkflowExecutionStatus.AwaitingConfirmation ? WorkflowExecutionStatus.Running : snapshot.Status;
            var next = snapshot with { Nodes = nodes, Status = status, UpdatedAt = DateTimeOffset.UtcNow, Version = snapshot.Version + 1 };
            if (await TryUpdateAndAuditAsync(snapshot, next, "timer.fired", stepId, detail, ct).ConfigureAwait(false))
                return next;
            snapshot = await _store.LoadAsync(snapshot.Request.ExecutionId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Workflow checkpoint disappeared while firing a timer.");
        }
    }
}

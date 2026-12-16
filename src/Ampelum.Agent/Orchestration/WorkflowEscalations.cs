using SignalGrid.Ampelum.Agent.Contracts;

namespace SignalGrid.Ampelum.Agent.Orchestration;

/// <summary>One exception that waits for a person.</summary>
/// <param name="StepId">The id of the <see cref="WorkflowStepKind.Escalate"/> step; also the signal name that settles it unless the step names another.</param>
/// <param name="Reason">The sentence the person reads.</param>
public sealed record WorkflowEscalation(string StepId, string Reason);

/// <summary>Reads the <see cref="WorkflowStepKind.Escalate"/> steps of an execution.</summary>
public static class WorkflowEscalations
{
    /// <summary>The Escalate steps whose node is Waiting, in definition order. Empty for a terminal execution.</summary>
    /// <param name="snapshot">The execution snapshot.</param>
    public static IReadOnlyList<WorkflowEscalation> Pending(DurableWorkflowSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Status is WorkflowExecutionStatus.Succeeded or WorkflowExecutionStatus.Failed or WorkflowExecutionStatus.Cancelled) return [];
        return snapshot.Request.Workflow.Steps
            .Where(step => step.Kind == WorkflowStepKind.Escalate && snapshot.Nodes[step.StepId].Status == DurableWorkflowNodeStatus.Waiting)
            .Select(step => new WorkflowEscalation(step.StepId, ReasonOf(step)!))
            .ToList();
    }

    /// <summary>The reason of an Escalate step, or null when absent or blank.</summary>
    /// <param name="step">The step.</param>
    public static string? ReasonOf(WorkflowStepDefinition step)
    {
        ArgumentNullException.ThrowIfNull(step);
        return step.Inputs is not null && step.Inputs.TryGetValue("reason", out var reason) && !string.IsNullOrWhiteSpace(reason) ? reason : null;
    }
}

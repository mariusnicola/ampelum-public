using SignalGrid.Ampelum.Agent.Contracts;

namespace SignalGrid.Ampelum.Agent.Orchestration;

/// <summary>A branch step and one of its targets.</summary>
/// <param name="StepId">The <see cref="WorkflowStepKind.Branch"/> step.</param>
/// <param name="TargetId">One of its declared branch targets.</param>
public sealed record WorkflowBranchPair(string StepId, string TargetId);

/// <summary>What the counted runs of a workflow did not reach.</summary>
/// <param name="UnreachedSteps">Ids of the steps no counted snapshot reached, in the order of the definition.</param>
/// <param name="UnreachedBranches">The branch pairs no counted snapshot reached, ordered by branch step, then by its branch targets.</param>
public sealed record WorkflowCoverageReport(
    IReadOnlyList<string> UnreachedSteps,
    IReadOnlyList<WorkflowBranchPair> UnreachedBranches);

/// <summary>Joins one workflow definition with the snapshots of several runs and lists what none of them reached.</summary>
public static class WorkflowCoverage
{
    /// <summary>
    /// Lists the steps and the branch pairs that no snapshot reached. A step is reached in a snapshot when its node
    /// status is neither <see cref="DurableWorkflowNodeStatus.Pending"/> nor <see cref="DurableWorkflowNodeStatus.Skipped"/>;
    /// a pair (branch step, target) is reached when both are reached in the same snapshot. The caller chooses which
    /// snapshots count. Node ids that are not in the definition are ignored.
    /// <see cref="WorkflowStepKind.Compensate"/> steps are in neither list: the runtime ends every compensation that
    /// was not needed as Skipped on each successful run, so they would always be unreached.
    /// </summary>
    /// <param name="definition">The workflow definition.</param>
    /// <param name="snapshots">The snapshots of the runs to count.</param>
    /// <returns>The unreached steps and branch pairs.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> or <paramref name="snapshots"/> is null.</exception>
    public static WorkflowCoverageReport Of(WorkflowDefinition definition, IEnumerable<DurableWorkflowSnapshot> snapshots)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(snapshots);

        var reachedPerSnapshot = snapshots
            .Select(snapshot => snapshot.Nodes.Values
                .Where(node => node.Status is not (DurableWorkflowNodeStatus.Pending or DurableWorkflowNodeStatus.Skipped))
                .Select(node => node.StepId)
                .ToHashSet(StringComparer.Ordinal))
            .ToList();

        var steps = definition.Steps.Where(step => step.Kind != WorkflowStepKind.Compensate).ToList();

        var unreachedSteps = steps
            .Where(step => !reachedPerSnapshot.Any(reached => reached.Contains(step.StepId)))
            .Select(step => step.StepId)
            .ToList();

        var unreachedBranches = steps
            .Where(step => step.Kind == WorkflowStepKind.Branch)
            .SelectMany(step => (step.BranchTargets ?? []).Select(target => new WorkflowBranchPair(step.StepId, target)))
            .Where(pair => !reachedPerSnapshot.Any(reached => reached.Contains(pair.StepId) && reached.Contains(pair.TargetId)))
            .ToList();

        return new WorkflowCoverageReport(unreachedSteps, unreachedBranches);
    }
}

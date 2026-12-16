using SignalGrid.Ampelum.Agent.Contracts;

namespace SignalGrid.Ampelum.Agent.Yaml;

/// <summary>
/// Finds the steps that can never run: one that is not a join and needs two targets of one branch, of which only
/// one is ever taken. A step requires a branch target when it is that target, or when any of its dependencies
/// requires it; a join requires only what all its dependencies require. Only the first such step of a path is named.
/// </summary>
internal static class BranchPathWarnings
{
    /// <param name="steps">Steps with unique ids whose dependencies all exist.</param>
    public static IReadOnlyList<string> For(IReadOnlyList<WorkflowStepDefinition> steps)
    {
        var byId = steps.ToDictionary(step => step.StepId, StringComparer.Ordinal);
        var branches = steps.Where(step => step.Kind == WorkflowStepKind.Branch && step.BranchTargets is not null).ToList();
        var required = new Dictionary<string, HashSet<(string Branch, string Target)>>(StringComparer.Ordinal);

        // An entry is added before its dependencies are visited, so a dependency cycle ends there.
        HashSet<(string Branch, string Target)> Required(WorkflowStepDefinition step)
        {
            if (required.TryGetValue(step.StepId, out var known)) return known;
            var mine = new HashSet<(string Branch, string Target)>();
            required[step.StepId] = mine;
            var join = step.Kind == WorkflowStepKind.Join;
            HashSet<(string Branch, string Target)>? shared = null;
            foreach (var dependency in step.DependsOn)
            {
                var theirs = Required(byId[dependency]);
                if (!join) mine.UnionWith(theirs);
                else if (shared is null) shared = [.. theirs];
                else shared.IntersectWith(theirs);
            }
            if (shared is not null) mine.UnionWith(shared);
            foreach (var branch in branches)
                if (branch.BranchTargets!.Contains(step.StepId, StringComparer.Ordinal))
                    mine.Add((branch.StepId, step.StepId));
            return mine;
        }

        bool NeedsTwo(WorkflowStepDefinition step, string branch) => Required(step).Count(pair => pair.Branch == branch) > 1;

        return
        [
            .. from step in steps
               where step.Kind != WorkflowStepKind.Join
               from branch in branches
               where NeedsTwo(step, branch.StepId) && !step.DependsOn.Any(dependency => NeedsTwo(byId[dependency], branch.StepId))
               select $"Step '{step.StepId}' depends on two targets of branch '{branch.StepId}', of which only one is taken, so it is always skipped. Make it a join, or depend on a join.",
        ];
    }
}

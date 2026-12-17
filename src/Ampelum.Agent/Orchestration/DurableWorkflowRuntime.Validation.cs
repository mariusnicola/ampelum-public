using SignalGrid.Ampelum.Agent.Contracts;

namespace SignalGrid.Ampelum.Agent.Orchestration;

// The checks of a definition that need nothing but the definition.
public sealed partial class DurableWorkflowRuntime
{
    /// <summary>
    /// The checks a run makes before it starts. Throws <see cref="WorkflowTimerException"/> for a timer step that is not
    /// valid and <see cref="ArgumentException"/> for any other fault; a step of kind Evaluate needs an enabled evaluation plan and an evaluator.
    /// </summary>
    /// <param name="definition">The workflow to check.</param>
    /// <param name="evaluator">The evaluator the runtime will run with, if any.</param>
    public static void ValidateDefinition(WorkflowDefinition definition, IDurableWorkflowEvaluator? evaluator = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Steps.Count == 0) throw new ArgumentException("Workflow must contain at least one step.", nameof(definition));
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in definition.Steps)
        {
            if (string.IsNullOrWhiteSpace(step.StepId) || !ids.Add(step.StepId)) throw new ArgumentException("Workflow step identifiers must be unique and non-empty.", nameof(definition));
        }
        foreach (var step in definition.Steps)
        {
            if (!Enum.IsDefined(step.Kind))
                throw new ArgumentException($"Step '{step.StepId}' declares an unknown step kind '{step.Kind}'.", nameof(definition));

            // A kind whose run needs something the definition or the runtime does not supply must fail loud here
            // rather than park forever or fail at its first attempt.
            if (step.Kind == WorkflowStepKind.Evaluate)
            {
                if (definition.EvaluationPlan is not { Enabled: true })
                    throw new ArgumentException($"Evaluate step '{step.StepId}' needs a workflow EvaluationPlan that is enabled.", nameof(definition));
                if (evaluator is null)
                    throw new ArgumentException($"Evaluate step '{step.StepId}' needs an evaluator, and this runtime has none.", nameof(definition));
            }

            if (step.Kind == WorkflowStepKind.EmitEvent && (step.Inputs is null || !step.Inputs.TryGetValue("event", out var eventName) || string.IsNullOrWhiteSpace(eventName)))
                throw new ArgumentException($"EmitEvent step '{step.StepId}' must declare a non-blank 'event' input.", nameof(definition));

            if (step.Kind == WorkflowStepKind.Escalate && WorkflowEscalations.ReasonOf(step) is null)
                throw new ArgumentException($"Step '{step.StepId}' of kind escalate needs a non-blank 'reason' input.", nameof(definition));

            if (step.Kind == WorkflowStepKind.Timer) ValidateTimer(step);

            if (WorkflowCallInputs.Problem(step) is { } callProblem) throw new ArgumentException(callProblem, nameof(definition));

            if (step.CompensationStepId is { } compensationId)
            {
                var target = definition.Steps.FirstOrDefault(candidate => candidate.StepId == compensationId);
                if (target is null)
                    throw new ArgumentException($"Step '{step.StepId}' names compensation step '{compensationId}', which does not exist.", nameof(definition));
                if (target.Kind != WorkflowStepKind.Compensate)
                    throw new ArgumentException($"Step '{step.StepId}' names compensation step '{compensationId}', which is of kind '{target.Kind}', not Compensate.", nameof(definition));
            }

            if (step.Kind == WorkflowStepKind.Compensate && !definition.Steps.Any(candidate => candidate.CompensationStepId == step.StepId))
                throw new ArgumentException($"Compensate step '{step.StepId}' is not named by any step's CompensationStepId.", nameof(definition));

            foreach (var dependency in step.DependsOn)
                if (!ids.Contains(dependency)) throw new ArgumentException($"Step '{step.StepId}' depends on unknown step '{dependency}'.", nameof(definition));

            if (step.Kind == WorkflowStepKind.Branch)
            {
                if (step.BranchTargets is null || step.BranchTargets.Count == 0)
                    throw new ArgumentException($"Branch step '{step.StepId}' must declare at least one branch target.", nameof(definition));
                foreach (var target in step.BranchTargets)
                    if (!ids.Contains(target))
                        throw new ArgumentException($"Branch step '{step.StepId}' targets unknown step '{target}'.", nameof(definition));
            }

            if (step.Kind == WorkflowStepKind.Loop && step.MaxIterations is not (> 0))
                throw new ArgumentException($"Loop step '{step.StepId}' must declare a positive MaxIterations bound.", nameof(definition));
        }
    }

    /// <summary>The name a <see cref="WorkflowStepKind.WaitForSignal"/> step waits for and <see cref="SignalAsync"/> accepts: its <c>Inputs["signal"]</c>, or its step id when that is absent or blank.</summary>
    public static string SignalName(WorkflowStepDefinition step) => step.Inputs is not null && step.Inputs.TryGetValue("signal", out var name) && !string.IsNullOrWhiteSpace(name) ? name : step.StepId;
}

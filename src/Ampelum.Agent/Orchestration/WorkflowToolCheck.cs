using System.Text.Json;
using SignalGrid.Ampelum.Agent.Contracts;

namespace SignalGrid.Ampelum.Agent.Orchestration;

/// <summary>What a tool step gets wrong against the tool manifests.</summary>
public enum WorkflowToolErrorKind
{
    /// <summary>No manifest has the step's tool name.</summary>
    UnknownTool,

    /// <summary>The tool requires an input the step does not write.</summary>
    MissingInput,

    /// <summary>The step writes an input the tool does not declare.</summary>
    UnknownInput,
}

/// <summary>A problem found in one tool step of a workflow definition.</summary>
/// <param name="StepId">The step with the problem.</param>
/// <param name="Kind">What is wrong.</param>
/// <param name="Message">Names the step, the tool and the input, and says what to write.</param>
public sealed record WorkflowToolError(string StepId, WorkflowToolErrorKind Kind, string Message);

/// <summary>Checks the tool steps of a workflow definition against tool manifests, before a run.</summary>
public static class WorkflowToolCheck
{
    /// <summary>Reports the tool steps that name an unknown tool, leave out a required input or write an undeclared input.</summary>
    /// <param name="definition">The workflow; only <see cref="WorkflowStepKind.Tool"/> steps are checked.</param>
    /// <param name="tools">The manifests of the tools the host serves; a name listed twice uses the first.</param>
    /// <param name="ignoredInputs">Input names the host adds that are no tool arguments; skipped as unknown and as missing.</param>
    /// <returns>The errors in step order; per step the missing inputs, then the undeclared ones, each in ordinal order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> or <paramref name="tools"/> is null.</exception>
    public static IReadOnlyList<WorkflowToolError> Check(
        WorkflowDefinition definition,
        IEnumerable<ToolManifest> tools,
        IReadOnlyCollection<string>? ignoredInputs = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(tools);

        var manifests = new Dictionary<string, ToolManifest>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            manifests.TryAdd(tool.Name, tool);
        }

        var errors = new List<WorkflowToolError>();
        foreach (var step in definition.Steps.Where(step => step.Kind == WorkflowStepKind.Tool))
        {
            if (!manifests.TryGetValue(step.StepType, out var manifest))
            {
                errors.Add(new WorkflowToolError(step.StepId, WorkflowToolErrorKind.UnknownTool,
                    $"Step '{step.StepId}' calls '{step.StepType}', which is not a tool the host serves; write the name of one that it serves."));
                continue;
            }

            CheckInputs(step, manifest, ignoredInputs, errors);
        }

        return errors;
    }

    private static void CheckInputs(WorkflowStepDefinition step, ToolManifest manifest, IReadOnlyCollection<string>? ignoredInputs, List<WorkflowToolError> errors)
    {
        if (manifest.ArgsSchema is not { ValueKind: JsonValueKind.Object } schema)
        {
            return;
        }

        var ignored = ignoredInputs ?? [];
        var written = step.Inputs?.Keys.ToHashSet(StringComparer.Ordinal) ?? [];
        var required = schema.TryGetProperty("required", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String).Select(n => n.GetString()!)
            : [];

        foreach (var name in required.Distinct(StringComparer.Ordinal).Where(name => !written.Contains(name) && !ignored.Contains(name)).Order(StringComparer.Ordinal))
        {
            errors.Add(new WorkflowToolError(step.StepId, WorkflowToolErrorKind.MissingInput,
                $"Step '{step.StepId}' calls '{step.StepType}' without its required input '{name}'; add '{name}' to the step's inputs."));
        }

        if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in written.Where(name => !ignored.Contains(name) && !properties.TryGetProperty(name, out _)).Order(StringComparer.Ordinal))
            {
                errors.Add(new WorkflowToolError(step.StepId, WorkflowToolErrorKind.UnknownInput,
                    $"Step '{step.StepId}' passes '{name}' to '{step.StepType}', which declares no such input; remove '{name}' or write an input the tool declares."));
            }
        }
    }
}

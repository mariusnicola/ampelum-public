using System.Text.Json;
using System.Text.Json.Nodes;
using SignalGrid.Ampelum.Agent.Contracts;

namespace SignalGrid.Ampelum.Agent.Orchestration;

/// <summary>A problem found in one step of a workflow definition.</summary>
/// <param name="StepId">The step with the problem.</param>
/// <param name="Message">What is wrong and what to write instead.</param>
public sealed record WorkflowConditionError(string StepId, string Message);

/// <summary>A <c>{path}</c> part of a step input has no value.</summary>
public sealed class WorkflowInputException(string inputName, string path, string message) : FormatException(message)
{
    /// <summary>The name of the step input.</summary>
    public string InputName { get; } = inputName;

    /// <summary>The path that has no value.</summary>
    public string Path { get; } = path;
}

/// <summary>
/// An opt-in handler for <see cref="WorkflowStepKind.Branch"/> steps that picks the target from condition text in
/// the step's inputs. The runtime does not use it on its own: a handler calls <see cref="SelectBranchAsync(DurableWorkflowNodeContext, CancellationToken)"/> for
/// the branch steps it wants decided this way. Call <see cref="Validate"/> when the workflow is loaded.
/// </summary>
/// <remarks>
/// <para><b>Inputs.</b> <c>when.&lt;target&gt;</c> holds the condition for one branch target, and <c>otherwise</c> names
/// the target taken when no condition holds. Conditions are tried in the order of <c>branch_targets</c>; the first
/// that holds wins. With no match and no <c>otherwise</c> the step fails.</para>
/// <para><b>Names.</b> <c>trigger</c> is the execution request's input of that name. Every step id of the workflow is
/// the output of that step once it succeeded (a delivered signal's payload, else the detail), and has no value
/// otherwise. Either is read as JSON when it is JSON, else as text. A step id with one dot, such as <c>human.check</c>,
/// is read whole and wins over a field of that name; a step id with more than one dot cannot be read.</para>
/// <para><b>Grammar.</b></para>
/// <code>
/// condition := all ('or' all)*
/// all       := test ('and' test)*
/// test      := 'not' test
///            | 'now' '-' path op duration         duration: 30d, 12h, 15m or 90s
///            | value 'exists'
///            | value (op value)?                  alone: holds only for the JSON value true
/// op        := '==' | '!=' | '&lt;' | '&lt;=' | '&gt;' | '&gt;='
/// value     := term (('+' | '-') term)*
/// term      := factor (('*' | '/') factor)*
/// factor    := '-'? (path | number | 'text' | "text" | 'true' | 'false' | '(' value ')')
/// path      := name ('.' field | '[' index, element id or name ']')*     a list also has .count
/// </code>
/// <para><b>Rules.</b> A missing or null value (a step that did not succeed, an absent field, arithmetic on a
/// non-number, a division by zero) makes its test false, also for <c>!=</c>; <c>not</c> then makes it true. Numbers
/// compare as numbers, ISO 8601 dates as dates (UTC when no offset is written), anything else as ordinal text.
/// Property names are case-sensitive. A single word that is not a name is text only as the right side of
/// <c>==</c> or <c>!=</c>, as in <c>wait_owner == approve</c>. Parentheses group arithmetic only.</para>
/// </remarks>
public sealed class WorkflowConditions
{
    internal const string WhenPrefix = "when.";
    internal const string OtherwiseInput = "otherwise";

    /// <summary>The name of the execution's trigger input in expressions.</summary>
    public const string TriggerName = "trigger";

    readonly IWorkflowStateStore _store;
    readonly TimeProvider _time;
    readonly Func<DurableWorkflowNodeContext, CancellationToken, ValueTask<IReadOnlyDictionary<string, JsonNode?>>>? _records;

    /// <summary>Creates the handler.</summary>
    /// <param name="store">The state store of the runtime that executes the workflow.</param>
    /// <param name="timeProvider">The clock behind <c>now</c>; the system clock when omitted.</param>
    /// <param name="records">Further named values, read once per call; null for none.</param>
    public WorkflowConditions(IWorkflowStateStore store, TimeProvider? timeProvider = null,
        Func<DurableWorkflowNodeContext, CancellationToken, ValueTask<IReadOnlyDictionary<string, JsonNode?>>>? records = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _time = timeProvider ?? TimeProvider.System;
        _records = records;
    }

    /// <summary>The trigger and every step's output of a checkpoint; a step that did not succeed is null.</summary>
    public static IReadOnlyDictionary<string, JsonNode?> ValuesOf(DurableWorkflowSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var request = snapshot.Request;
        var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
        {
            [TriggerName] = request.Inputs is { } inputs && inputs.TryGetValue(TriggerName, out var trigger) ? Read(trigger) : null,
        };
        // Every step is bound, so that a step that did not succeed reads as no value rather than as text.
        foreach (var step in request.Workflow.Steps)
        {
            values[step.StepId] = snapshot.Nodes.TryGetValue(step.StepId, out var node) && node.Status == DurableWorkflowNodeStatus.Succeeded
                ? Read((node.Signal is { } signal ? signal.Payload : node.Detail) ?? string.Empty)
                : null;
        }
        return values;
    }

    /// <summary>
    /// One error for each branch target that has no <c>when.&lt;target&gt;</c> input and is not the <c>otherwise</c> target, as
    /// <see cref="SelectBranchAsync(DurableWorkflowNodeContext, CancellationToken)"/> would never select it. Do not call it for
    /// branches your own handler decides: they carry no conditions.
    /// </summary>
    public static IReadOnlyList<WorkflowConditionError> UnreachableTargets(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var errors = new List<WorkflowConditionError>();
        foreach (var step in definition.Steps.Where(step => step.Kind == WorkflowStepKind.Branch))
        {
            var otherwise = step.Inputs?.GetValueOrDefault(OtherwiseInput);
            foreach (var target in step.BranchTargets ?? [])
            {
                if (target == otherwise || step.Inputs?.ContainsKey(WhenPrefix + target) == true) continue;
                errors.Add(new WorkflowConditionError(step.StepId,
                    $"Branch step '{step.StepId}': target '{target}' can never be taken; write '{WhenPrefix}{target}' with a condition, or name it as '{OtherwiseInput}'."));
            }
        }
        return errors;
    }

    /// <summary>The texts between the braces of each <c>{path}</c> part, as written.</summary>
    public static IReadOnlyList<string> InputParts(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return WorkflowTemplate.Parts(text);
    }

    /// <summary>
    /// The step's inputs with every <c>{path}</c> part resolved against the trigger, the steps' outputs and the records.
    /// A text without braces is that string; one part alone keeps the JSON type of its value; several parts are written
    /// into the text, strings as they are and every other value as JSON. A step without inputs gives an empty result.
    /// </summary>
    /// <exception cref="WorkflowInputException">A part has no value.</exception>
    /// <exception cref="WorkflowExpressionException">A part cannot be read.</exception>
    public async Task<IReadOnlyDictionary<string, JsonElement>> ResolveInputsAsync(DurableWorkflowNodeContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Step.Inputs is not { Count: > 0 } inputs) return new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var (values, names) = await ValuesAsync(context, ct).ConfigureAwait(false);
        return Resolve(inputs, values, names);
    }

    // For a caller without a state store: a path reads the trigger and the step's direct dependencies, no other step.
    internal static IReadOnlyDictionary<string, JsonElement> ResolveFromDependencies(DurableWorkflowNodeContext context, IEnumerable<KeyValuePair<string, string>> inputs) =>
        Resolve(inputs, ValuesOf(new DurableWorkflowSnapshot(context.Request, WorkflowExecutionStatus.Running, context.Dependencies, default)), NamesOf(context.Request.Workflow));

    static Dictionary<string, JsonElement> Resolve(IEnumerable<KeyValuePair<string, string>> inputs, IReadOnlyDictionary<string, JsonNode?> values, IReadOnlySet<string> names) =>
        inputs.ToDictionary(x => x.Key, x => WorkflowTemplate.Resolve(x.Key, x.Value, values, names), StringComparer.Ordinal);

    /// <summary>
    /// Checks the inputs of every branch step without running anything. Returns one error per mistake: a
    /// condition that cannot be read (with its position), a <c>when.&lt;target&gt;</c> or <c>otherwise</c> that names
    /// no branch target, or either input name written in another case. Each names the step, the mistyped text or
    /// input, and what to write; empty when there is none.
    /// </summary>
    /// <param name="definition">The workflow to check.</param>
    /// <param name="recordNames">The names of the further values a condition may start a path with, as given to the <c>records</c> function.</param>
    public static IReadOnlyList<WorkflowConditionError> Validate(WorkflowDefinition definition, IEnumerable<string>? recordNames = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var names = NamesOf(definition);
        foreach (var name in recordNames ?? []) AddRecord(names, name);
        var errors = new List<WorkflowConditionError>();
        foreach (var step in definition.Steps.Where(step => step.Kind == WorkflowStepKind.Branch))
            Parse(step, names, errors);
        return errors;
    }

    /// <summary>
    /// The result for one branch step: the selected target, or a failure when a condition cannot be read or no
    /// target is selected.
    /// </summary>
    public Task<DurableWorkflowNodeResult> SelectBranchAsync(DurableWorkflowNodeContext context, CancellationToken ct = default) =>
        SelectAsync(context, null, ct);

    /// <summary>
    /// As <see cref="SelectBranchAsync(DurableWorkflowNodeContext, CancellationToken)"/>, and adds to <paramref name="trace"/> the
    /// comparisons of the condition that held; when none held, those of all the conditions tried, in target order.
    /// A condition that cannot be read adds nothing.
    /// </summary>
    public Task<DurableWorkflowNodeResult> SelectBranchAsync(DurableWorkflowNodeContext context, ICollection<WorkflowComparison> trace, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(trace);
        return SelectAsync(context, trace, ct);
    }

    async Task<DurableWorkflowNodeResult> SelectAsync(DurableWorkflowNodeContext context, ICollection<WorkflowComparison>? trace, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var step = context.Step;
        var (values, names) = await ValuesAsync(context, ct).ConfigureAwait(false);
        var errors = new List<WorkflowConditionError>();
        var conditions = Parse(step, names, errors);
        if (errors.Count > 0) return DurableWorkflowNodeResult.Failure(string.Join(" ", errors.Select(error => error.Message)));

        var now = _time.GetUtcNow();
        var targets = step.BranchTargets ?? [];
        var tried = new List<WorkflowComparison>();
        string? selected = null;
        foreach (var target in targets)
        {
            if (!conditions.TryGetValue(target, out var condition)) continue;
            var own = new List<WorkflowComparison>();
            var holds = condition.Holds(values, now, trace is null ? null : own);
            tried.AddRange(own);
            if (!holds) continue;
            selected = target;
            tried = own;
            break;
        }
        foreach (var comparison in tried) trace?.Add(comparison);

        selected ??= step.Inputs?.GetValueOrDefault(OtherwiseInput);
        return selected is not null && targets.Contains(selected, StringComparer.Ordinal)
            ? new DurableWorkflowNodeResult(true, Detail: selected, SelectedNextStepId: selected)
            : DurableWorkflowNodeResult.Failure($"Branch step '{step.StepId}' matched no condition and has no valid '{OtherwiseInput}' target.");
    }

    // The values of one call and the names a path may start with: the trigger, every step id, then the records.
    // A record never replaces the trigger or a step, and a record key with a dot is left out, so it cannot shadow a step's field.
    async Task<(Dictionary<string, JsonNode?> Values, HashSet<string> Names)> ValuesAsync(DurableWorkflowNodeContext context, CancellationToken ct)
    {
        var snapshot = await _store.LoadAsync(context.Request.ExecutionId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Execution '{context.Request.ExecutionId}' is not in the state store.");
        var records = _records is null ? null : await _records(context, ct).ConfigureAwait(false);
        var values = new Dictionary<string, JsonNode?>(ValuesOf(snapshot), StringComparer.Ordinal);
        var names = NamesOf(context.Request.Workflow);
        foreach (var (key, value) in records ?? new Dictionary<string, JsonNode?>())
        {
            if (!AddRecord(names, key)) continue;
            values[key] = value;
        }
        return (values, names);
    }

    static bool AddRecord(HashSet<string> names, string key) => !key.Contains('.') && names.Add(key);

    static HashSet<string> NamesOf(WorkflowDefinition definition) =>
        new(definition.Steps.Select(step => step.StepId).Append(TriggerName), StringComparer.Ordinal);

    // The conditions of one step by target. A bad input adds its message to errors and is left out.
    static Dictionary<string, WorkflowCondition> Parse(WorkflowStepDefinition step, IReadOnlySet<string> names, List<WorkflowConditionError> errors)
    {
        var conditions = new Dictionary<string, WorkflowCondition>(StringComparer.Ordinal);
        var targets = step.BranchTargets ?? [];
        void Refuse(string key, string problem) => errors.Add(new WorkflowConditionError(step.StepId, $"Branch step '{step.StepId}' input {key}: {problem}"));
        void RefuseUnknown(string key, string target) =>
            Refuse(key, $"'{target}' is not one of its branch_targets; write one of: {string.Join(", ", targets)}.");

        foreach (var (key, text) in step.Inputs ?? new Dictionary<string, string>())
        {
            if (key.StartsWith(WhenPrefix, StringComparison.Ordinal))
            {
                var target = key[WhenPrefix.Length..];
                if (!targets.Contains(target, StringComparer.Ordinal))
                {
                    RefuseUnknown(key, target);
                    continue;
                }

                try
                {
                    conditions[target] = WorkflowCondition.Parse(text, names);
                }
                catch (WorkflowExpressionException ex)
                {
                    Refuse(key, ex.Message);
                }
            }
            else if (key == OtherwiseInput)
            {
                if (!targets.Contains(text, StringComparer.Ordinal)) RefuseUnknown(key, text);
            }
            else if (key.StartsWith(WhenPrefix, StringComparison.OrdinalIgnoreCase)
                || key.Equals(OtherwiseInput, StringComparison.OrdinalIgnoreCase))
            {
                Refuse(key, $"write '{WhenPrefix}<target>' and '{OtherwiseInput}' in lower case.");
            }
        }
        return conditions;
    }

    static JsonNode? Read(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return JsonValue.Create(text);
        }
    }
}

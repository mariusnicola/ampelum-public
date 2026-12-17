using System.Text.Json;
using SignalGrid.Ampelum.Agent.Contracts;

namespace SignalGrid.Ampelum.Agent.Orchestration;

/// <summary>
/// An opt-in handler for a step that calls a workflow: a <see cref="WorkflowStepKind.SubWorkflow"/> step, or a
/// <see cref="WorkflowStepKind.Loop"/> step with a <c>workflow</c> input, which calls it once per pass.
/// </summary>
/// <remarks>
/// <para>The step's other inputs, their <c>{path}</c> parts resolved, are the fields of the called run's
/// <c>trigger</c>. The step ends as <see cref="DurableWorkflowRuntime.ChildResult"/> says.</para>
/// <para>A loop step ends on the pass whose result is its <c>until</c> input, and fails when its last pass is not.</para>
/// <para>When the called run waits, the caller waits. The host drives the called run; when it ends the waiting step
/// returns to pending and the host calls <see cref="DurableWorkflowRuntime.ResumeAsync"/> for the caller. After a
/// restart the host resumes the caller first and, only when that call has returned, each called run named by
/// <see cref="DurableWorkflowNodeSnapshot.ChildExecutionId"/> that is still unfinished. It never resumes both at once:
/// both would run the same step of the called run.</para>
/// </remarks>
public sealed class WorkflowCallStepHandler
{
    readonly DurableWorkflowRuntime _runtime;
    readonly Func<string, WorkflowDefinition?> _workflows;
    readonly Func<DurableWorkflowNodeContext, CancellationToken, Task<DurableWorkflowNodeResult>> _handler;
    readonly WorkflowConditions _values;

    /// <summary>Creates the handler.</summary>
    /// <param name="runtime">The runtime that executes the caller; it executes the called runs too.</param>
    /// <param name="workflows">The workflow of an id, or null when it is not loaded.</param>
    /// <param name="handler">The step handler of the called runs. Route their call steps back to this handler.</param>
    public WorkflowCallStepHandler(
        DurableWorkflowRuntime runtime,
        Func<string, WorkflowDefinition?> workflows,
        Func<DurableWorkflowNodeContext, CancellationToken, Task<DurableWorkflowNodeResult>> handler)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _workflows = workflows ?? throw new ArgumentNullException(nameof(workflows));
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _values = new WorkflowConditions(runtime.Store);
    }

    /// <summary>Starts or continues the called run of <paramref name="context"/>'s step and reports how the step stands.</summary>
    public async Task<DurableWorkflowNodeResult> HandleAsync(DurableWorkflowNodeContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var step = context.Step;
        var isLoop = step.Kind == WorkflowStepKind.Loop;
        var target = step.Inputs?.GetValueOrDefault(WorkflowCallInputs.Workflow);
        if ((!isLoop && step.Kind != WorkflowStepKind.SubWorkflow) || string.IsNullOrWhiteSpace(target))
            return DurableWorkflowNodeResult.Failure($"Step '{step.StepId}' of kind '{step.Kind}' names no workflow to call.");
        if (_workflows(target) is not { } callee)
            return DurableWorkflowNodeResult.Failure($"workflow '{target}' is not loaded.");

        var fields = step.Inputs!
            .Where(input => input.Key != WorkflowCallInputs.Workflow && !(isLoop && input.Key == WorkflowCallInputs.Until))
            .ToDictionary(input => input.Key, input => input.Value);
        var values = await _values.ResolveInputsAsync(context with { Step = step with { Inputs = fields } }, ct).ConfigureAwait(false);
        var trigger = new Dictionary<string, string> { [WorkflowConditions.TriggerName] = JsonSerializer.Serialize(values) };
        var child = await _runtime.StartChildAsync(context, callee, trigger, _handler, ct).ConfigureAwait(false);

        var result = DurableWorkflowRuntime.ChildResult(child);
        if (!isLoop || !result.Succeeded) return result;
        var until = step.Inputs![WorkflowCallInputs.Until];
        if (DurableWorkflowRuntime.ResultOf(child) == until) return result;
        var passes = context.LoopIteration + 1;
        return passes < step.MaxIterations
            ? result with { LoopContinue = true }
            : DurableWorkflowNodeResult.Failure($"Step '{step.StepId}' ran {passes} of max_iterations {step.MaxIterations} passes of workflow '{target}' without the result '{until}'.");
    }
}

// Called runs: starting one for a caller step, waking the caller when it ends, ending it when the caller fails.
public sealed partial class DurableWorkflowRuntime
{
    const int MaxCallDepth = 16;

    internal IWorkflowStateStore Store => _store;

    /// <summary>
    /// Starts the run a caller step calls, or continues it, and returns where it stands. Its id is the caller
    /// context's idempotency key, so a second start, a retry or a restart finds the same run and each pass of a loop
    /// its own. An existing run is continued as <see cref="ResumeAsync"/> does, so a step a crash left running runs
    /// again with its own key. Calls nest at most 16 runs below the first one.
    /// </summary>
    /// <param name="caller">The context of the calling step.</param>
    /// <param name="callee">The workflow to start; an existing run keeps the one it started with.</param>
    /// <param name="inputs">The inputs of a new run.</param>
    /// <param name="calleeHandler">The step handler of the called run.</param>
    /// <param name="ct">Cancellation token; cancelling it cancels the called run too.</param>
    /// <exception cref="InvalidOperationException">The id belongs to a run this step did not start, or a new run would nest too deep.</exception>
    public async Task<DurableWorkflowSnapshot> StartChildAsync(
        DurableWorkflowNodeContext caller,
        WorkflowDefinition callee,
        IReadOnlyDictionary<string, string>? inputs,
        Func<DurableWorkflowNodeContext, CancellationToken, Task<DurableWorkflowNodeResult>> calleeHandler,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(callee);
        ArgumentNullException.ThrowIfNull(calleeHandler);
        var childId = caller.IdempotencyKey;
        var parent = new WorkflowParentRef(caller.Request.ExecutionId, caller.Step.StepId);
        var existing = await _store.LoadAsync(childId, ct).ConfigureAwait(false);
        if (existing is not null && existing.Request.Parent != parent)
            throw new InvalidOperationException($"Execution '{childId}' exists and is not the called run of step '{parent.StepId}' of execution '{parent.ExecutionId}'.");
        if (existing is null)
            await RefuseTooDeepAsync(caller.Request, childId, ct).ConfigureAwait(false);
        var request = existing?.Request ?? new WorkflowExecutionRequest(
            childId, callee, caller.Request.InitiatorId, _clock.GetUtcNow(), inputs, caller.Request.CorrelationId ?? parent.ExecutionId, parent);
        await RecordChildAsync(parent, request, ct).ConfigureAwait(false);
        return await ResumeAsync(request, calleeHandler, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// What a caller step reports for its called run. A succeeded run is a success whose detail is the JSON
    /// <c>{"status":"completed","execution":id,"result":detail}</c>, with the detail of the run's last succeeded step. A
    /// failed or cancelled run is a failure that is not retried. Any other run makes the step wait.
    /// </summary>
    public static DurableWorkflowNodeResult ChildResult(DurableWorkflowSnapshot child)
    {
        ArgumentNullException.ThrowIfNull(child);
        var id = child.Request.ExecutionId;
        var workflow = child.Request.Workflow.WorkflowId;
        return child.Status switch
        {
            WorkflowExecutionStatus.Succeeded => DurableWorkflowNodeResult.Success(JsonSerializer.Serialize(new { status = "completed", execution = id, result = ResultOf(child) })),
            WorkflowExecutionStatus.Failed or WorkflowExecutionStatus.Cancelled => DurableWorkflowNodeResult.Failure($"workflow '{workflow}' failed: {child.FailureReason}"),
            _ => DurableWorkflowNodeResult.Wait($"Waiting for workflow '{workflow}' (execution '{id}')."),
        };
    }

    internal static string? ResultOf(DurableWorkflowSnapshot child) =>
        child.Nodes.Values.Where(node => node.Status == DurableWorkflowNodeStatus.Succeeded).MaxBy(node => node.CompletionOrder)?.Detail;

    // Each pass of a loop has its own key, so its effects are not taken for those of the pass before. The first keeps the node's.
    static string PassKey(DurableWorkflowNodeSnapshot node) =>
        node.LoopIterations == 0 ? node.IdempotencyKey : $"{node.IdempotencyKey}:{node.LoopIterations}";

    static string Link(WorkflowParentRef parent, WorkflowExecutionRequest child) =>
        $"caller={parent.ExecutionId} called={child.ExecutionId} workflow={child.Workflow.WorkflowId}";

    async Task<DurableWorkflowSnapshot> LoadCallerAsync(WorkflowParentRef parent, CancellationToken ct) =>
        await _store.LoadAsync(parent.ExecutionId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Execution '{parent.ExecutionId}', the caller of step '{parent.StepId}', is unknown.");

    // Bounds a workflow that calls itself, directly or through others.
    async Task RefuseTooDeepAsync(WorkflowExecutionRequest caller, string childId, CancellationToken ct)
    {
        var chain = new List<string> { childId, caller.ExecutionId };
        for (var above = caller.Parent; above is not null; above = (await LoadCallerAsync(above, ct).ConfigureAwait(false)).Request.Parent)
            chain.Add(above.ExecutionId);
        if (chain.Count <= MaxCallDepth + 1) return;
        chain.Reverse();
        throw new InvalidOperationException($"Calls nest at most {MaxCallDepth} runs deep: {string.Join(" -> ", chain)}.");
    }

    // The caller node names its called run before that run starts, so a crash in between orphans nothing.
    async Task RecordChildAsync(WorkflowParentRef parent, WorkflowExecutionRequest child, CancellationToken ct)
    {
        while (true)
        {
            var caller = await LoadCallerAsync(parent, ct).ConfigureAwait(false);
            var node = caller.Nodes[parent.StepId];
            if (node.ChildExecutionId == child.ExecutionId) return;
            var nodes = caller.Nodes.ToDictionary(pair => pair.Key, pair => pair.Value);
            nodes[parent.StepId] = node with { ChildExecutionId = child.ExecutionId };
            var next = caller with { Nodes = nodes, UpdatedAt = DateTimeOffset.UtcNow, Version = caller.Version + 1 };
            if (await TryUpdateAndAuditAsync(caller, next, "child.started", parent.StepId, Link(parent, child), ct).ConfigureAwait(false)) return;
        }
    }

    // Every writer of a terminal status passes here: a run that failed or was cancelled ends its called runs, and a
    // called run tells its caller.
    async Task<DurableWorkflowSnapshot> AfterTransitionAsync(DurableWorkflowSnapshot snapshot, CancellationToken ct)
    {
        if (!IsTerminal(snapshot.Status)) return snapshot;
        if (snapshot.Status != WorkflowExecutionStatus.Succeeded)
        {
            foreach (var childId in snapshot.Nodes.Values.Select(node => node.ChildExecutionId).OfType<string>())
                if (await _store.LoadAsync(childId, ct).ConfigureAwait(false) is { } child && !IsTerminal(child.Status))
                    await CancelAsync(child, EndedWith(snapshot), ct).ConfigureAwait(false);
        }
        if (snapshot.Request.Parent is { } parent)
            await WakeAsync(await LoadCallerAsync(parent, ct).ConfigureAwait(false), parent.StepId, snapshot, ct).ConfigureAwait(false);
        return snapshot;
    }

    static string EndedWith(DurableWorkflowSnapshot caller) =>
        $"Ended with its caller run '{caller.Request.ExecutionId}', which is {caller.Status}.";

    // On resume, before any step: a called run whose caller failed or was cancelled ends, as a crash can have lost that
    // cancel; and a call that ended without waking its step wakes it.
    async Task<DurableWorkflowSnapshot> ResumeCallsAsync(DurableWorkflowSnapshot snapshot, HashSet<string> woken, CancellationToken ct)
    {
        if (!IsTerminal(snapshot.Status) && snapshot.Request.Parent is { } parent)
        {
            var caller = await LoadCallerAsync(parent, ct).ConfigureAwait(false);
            if (caller.Status is WorkflowExecutionStatus.Failed or WorkflowExecutionStatus.Cancelled)
                return await CancelAsync(snapshot, EndedWith(caller), ct).ConfigureAwait(false);
        }

        return await WakeEndedCallsAsync(snapshot, woken, ct).ConfigureAwait(false);
    }

    // Wakes the waiting nodes whose called run has ended, such as one whose wake a crash lost. A run pass wakes for
    // each called run once: a handler may answer Wait after that run has ended, and would otherwise be woken for ever.
    async Task<DurableWorkflowSnapshot> WakeEndedCallsAsync(DurableWorkflowSnapshot snapshot, HashSet<string> woken, CancellationToken ct)
    {
        if (IsTerminal(snapshot.Status)) return snapshot;
        foreach (var node in snapshot.Nodes.Values.Where(node => node.Status == DurableWorkflowNodeStatus.Waiting && node.ChildExecutionId is not null).ToList())
            if (await _store.LoadAsync(node.ChildExecutionId!, ct).ConfigureAwait(false) is { } child && IsTerminal(child.Status) && woken.Add(node.ChildExecutionId!))
                snapshot = await WakeAsync(snapshot, node.StepId, child, ct).ConfigureAwait(false);
        return snapshot;
    }

    // Records that a called run ended and moves a caller node that waits for it back to pending.
    async Task<DurableWorkflowSnapshot> WakeAsync(DurableWorkflowSnapshot caller, string stepId, DurableWorkflowSnapshot child, CancellationToken ct)
    {
        var duration = (long)(_clock.GetUtcNow() - child.Request.RequestedAt).TotalMilliseconds;
        var detail = $"{Link(child.Request.Parent!, child.Request)} status={child.Status} duration_ms={duration}";
        while (true)
        {
            var node = caller.Nodes[stepId];
            if (IsTerminal(caller.Status) || node.Status != DurableWorkflowNodeStatus.Waiting || node.ChildExecutionId != child.Request.ExecutionId)
            {
                await AuditAsync(caller, "child.completed", stepId, detail, ct).ConfigureAwait(false);
                return caller;
            }
            var nodes = caller.Nodes.ToDictionary(pair => pair.Key, pair => pair.Value);
            nodes[stepId] = node with { Status = DurableWorkflowNodeStatus.Pending, Detail = detail, Decision = new DurableWorkflowDecision(true, "child.completed", detail) };
            var status = caller.Status == WorkflowExecutionStatus.AwaitingConfirmation ? WorkflowExecutionStatus.Running : caller.Status;
            var next = caller with { Nodes = nodes, Status = status, UpdatedAt = DateTimeOffset.UtcNow, Version = caller.Version + 1 };
            if (await TryUpdateAndAuditAsync(caller, next, "child.completed", stepId, detail, ct).ConfigureAwait(false)) return next;
            caller = await _store.LoadAsync(caller.Request.ExecutionId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Workflow checkpoint disappeared while waking a caller.");
        }
    }
}

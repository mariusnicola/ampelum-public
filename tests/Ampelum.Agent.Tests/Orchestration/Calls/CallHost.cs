using SignalGrid.Ampelum.Agent.Contracts;
using SignalGrid.Ampelum.Agent.Orchestration;

namespace SignalGrid.Ampelum.Agent.Tests.Orchestration.Calls;

/// <summary>A host that runs workflows which call each other: call steps go to the call handler, the rest to <see cref="Work"/>.</summary>
sealed class CallHost
{
    readonly Dictionary<string, WorkflowDefinition> _workflows = [];

    public CallHost(IWorkflowStateStore? store = null, params WorkflowDefinition[] workflows)
    {
        Store = store ?? new InMemoryWorkflowStateStore();
        foreach (var workflow in workflows) _workflows.Add(workflow.WorkflowId, workflow);
        var values = new WorkflowConditions(Store);
        Runtime = new DurableWorkflowRuntime(Store, Audit, timeProvider: Clock);
        Calls = new WorkflowCallStepHandler(Runtime, id => _workflows.GetValueOrDefault(id), StepAsync);
        Work = async (context, ct) =>
            DurableWorkflowNodeResult.Success(string.Join(",", (await values.ResolveInputsAsync(context, ct)).Values));
    }

    public IWorkflowStateStore Store { get; }
    public InMemoryWorkflowRuntimeAuditSink Audit { get; } = new();
    public TimerStepTests.ManualClock Clock { get; } = new(new DateTimeOffset(2030, 1, 1, 9, 0, 0, TimeSpan.Zero));
    public DurableWorkflowRuntime Runtime { get; }
    public WorkflowCallStepHandler Calls { get; }

    /// <summary>What every step that calls nothing does. By default its detail is its resolved inputs.</summary>
    public Func<DurableWorkflowNodeContext, CancellationToken, Task<DurableWorkflowNodeResult>> Work { get; set; }

    /// <summary>Each call of <see cref="Work"/> as execution id, step id and idempotency key.</summary>
    public List<(string Run, string Step, string Key)> Ran { get; } = [];

    public Task<DurableWorkflowNodeResult> StepAsync(DurableWorkflowNodeContext context, CancellationToken ct)
    {
        if (context.Step.Kind == WorkflowStepKind.SubWorkflow || context.Step.Inputs?.ContainsKey(WorkflowCallInputs.Workflow) == true)
            return Calls.HandleAsync(context, ct);
        Ran.Add((context.Request.ExecutionId, context.Step.StepId, context.IdempotencyKey));
        return Work(context, ct);
    }

    public Task<DurableWorkflowSnapshot> RunAsync(string executionId, string workflowId, CancellationToken ct = default) =>
        Runtime.RunAsync(Request(executionId, workflowId), StepAsync, ct);

    /// <summary>What a host does after a signal or a wake: resume the run with its stored request.</summary>
    public async Task<DurableWorkflowSnapshot> ResumeAsync(string executionId, CancellationToken ct = default) =>
        await Runtime.ResumeAsync((await LoadAsync(executionId)).Request, StepAsync, ct);

    public WorkflowExecutionRequest Request(string executionId, string workflowId) =>
        new(executionId, _workflows[workflowId], "tester", Clock.GetUtcNow());

    public async Task<DurableWorkflowSnapshot> LoadAsync(string executionId) =>
        await Store.LoadAsync(executionId) ?? throw new InvalidOperationException($"No run '{executionId}'.");

    public static WorkflowDefinition Workflow(string id, params WorkflowStepDefinition[] steps) => new(id, "v1", id, steps);

    public static WorkflowStepDefinition Step(string id, string[]? after = null, params (string Key, string Value)[] inputs) =>
        new(id, id, after ?? [], inputs.ToDictionary(input => input.Key, input => input.Value));

    public static WorkflowStepDefinition Call(string id, string workflow, params (string Key, string Value)[] inputs) =>
        Step(id, null, [("workflow", workflow), .. inputs]) with { Kind = WorkflowStepKind.SubWorkflow };

    public static WorkflowStepDefinition Signal(string id, string signal) =>
        Step(id, null, ("signal", signal)) with { Kind = WorkflowStepKind.WaitForSignal };
}

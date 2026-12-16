using System.Text.Json;
using SignalGrid.Ampelum.Agent.Contracts;
using SignalGrid.Ampelum.Agent.Orchestration;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.Orchestration;

public sealed class WorkflowToolStepHandlerTests
{
    private static readonly AgentIdentity Caller = new(
        AgentType: "test-bot",
        InstanceId: Guid.NewGuid().ToString(),
        Scope: [],
        IssuedAt: DateTimeOffset.UtcNow,
        ExpiresAt: DateTimeOffset.UtcNow.AddHours(1));

    [Fact]
    public async Task HandleAsync_NoPolicyConstraints_DispatchesToToolDispatcher()
    {
        var dispatcher = new RecordingToolDispatcher(ToolResultSuccess("ok"));
        var handler = new WorkflowToolStepHandler(dispatcher, Caller);
        var context = MakeContext(new WorkflowStepDefinition("step-1", "read_file", [], Kind: WorkflowStepKind.Tool));

        var result = await handler.HandleAsync(context, TestContext.Current.CancellationToken);

        result.Succeeded.ShouldBeTrue();
        dispatcher.InvokedToolName.ShouldBe("read_file");
    }

    [Fact]
    public async Task HandleAsync_StepDeclaresForbiddenAutonomy_NeverReachesDispatcher()
    {
        var dispatcher = new RecordingToolDispatcher(ToolResultSuccess("ok"));
        var handler = new WorkflowToolStepHandler(dispatcher, Caller);
        var context = MakeContext(new WorkflowStepDefinition("step-1", "run_shell", [], Kind: WorkflowStepKind.Tool, MaxAutonomy: AutonomyMode.Forbidden));

        var result = await handler.HandleAsync(context, TestContext.Current.CancellationToken);

        result.Succeeded.ShouldBeFalse();
        dispatcher.InvokedToolName.ShouldBeNull();
    }

    [Fact]
    public async Task HandleAsync_ToolNotOnStepAllowList_NeverReachesDispatcher()
    {
        var dispatcher = new RecordingToolDispatcher(ToolResultSuccess("ok"));
        var handler = new WorkflowToolStepHandler(dispatcher, Caller);
        var context = MakeContext(new WorkflowStepDefinition("step-1", "run_shell", [], Kind: WorkflowStepKind.Tool, ToolAllowList: ["read_file"]));

        var result = await handler.HandleAsync(context, TestContext.Current.CancellationToken);

        result.Succeeded.ShouldBeFalse();
        dispatcher.InvokedToolName.ShouldBeNull();
    }

    [Fact]
    public async Task HandleAsync_EffectRequiresApproval_FailsClosedRatherThanAutoApproving()
    {
        var dispatcher = new RecordingToolDispatcher(ToolResultSuccess("ok"));
        var policy = new WorkflowPolicyBinding(MaxEffectClass: EffectClass.Irreversible, RequireApprovalFor: [EffectClass.Mutating]);
        var handler = new WorkflowToolStepHandler(dispatcher, Caller);
        var step = new WorkflowStepDefinition("step-1", "delete_record", [], Kind: WorkflowStepKind.Tool, Effect: EffectClass.Mutating);
        var context = MakeContext(step, policy);

        var result = await handler.HandleAsync(context, TestContext.Current.CancellationToken);

        result.Succeeded.ShouldBeFalse();
        result.Waiting.ShouldBeTrue();
        dispatcher.InvokedToolName.ShouldBeNull();
    }

    [Fact]
    public async Task HandleAsync_NonToolKindStep_FailsRatherThanDispatchingNonsense()
    {
        var dispatcher = new RecordingToolDispatcher(ToolResultSuccess("ok"));
        var handler = new WorkflowToolStepHandler(dispatcher, Caller);
        var context = MakeContext(new WorkflowStepDefinition("step-1", "whatever", [], Kind: WorkflowStepKind.Sequential));

        var result = await handler.HandleAsync(context, TestContext.Current.CancellationToken);

        result.Succeeded.ShouldBeFalse();
        dispatcher.InvokedToolName.ShouldBeNull();
    }

    [Fact]
    public async Task HandleAsync_ToolDispatcherFails_PropagatesFailure()
    {
        var dispatcher = new RecordingToolDispatcher(new ToolResult("read_file", false, null, "boom", DateTimeOffset.UtcNow, TimeSpan.Zero));
        var handler = new WorkflowToolStepHandler(dispatcher, Caller);
        var context = MakeContext(new WorkflowStepDefinition("step-1", "read_file", [], Kind: WorkflowStepKind.Tool));

        var result = await handler.HandleAsync(context, TestContext.Current.CancellationToken);

        result.Succeeded.ShouldBeFalse();
        result.Detail.ShouldBe("boom");
    }

    private static ToolResult ToolResultFailure(bool retryable) =>
        new("read_file", false, null, "busy", DateTimeOffset.UtcNow, TimeSpan.Zero) { Retryable = retryable };

    private static IReadOnlyDictionary<string, JsonElement> Args(int amount) =>
        new Dictionary<string, JsonElement> { ["amount"] = JsonSerializer.SerializeToElement(amount) };

    private static WorkflowStepDefinition ToolStep() => new("step-1", "read_file", [], Kind: WorkflowStepKind.Tool);

    [Fact]
    public async Task HandleAsync_RetryableToolFailure_IsRetryable()
    {
        var handler = new WorkflowToolStepHandler(new RecordingToolDispatcher(ToolResultFailure(retryable: true)), Caller);

        var result = await handler.HandleAsync(MakeContext(ToolStep()), TestContext.Current.CancellationToken);

        result.Succeeded.ShouldBeFalse();
        result.Retryable.ShouldBeTrue();
    }

    [Fact]
    public async Task HandleAsync_PlainToolFailure_IsNotRetryable()
    {
        var handler = new WorkflowToolStepHandler(new RecordingToolDispatcher(ToolResultFailure(retryable: false)), Caller);

        var result = await handler.HandleAsync(MakeContext(ToolStep()), TestContext.Current.CancellationToken);

        result.Succeeded.ShouldBeFalse();
        result.Retryable.ShouldBeFalse();
    }

    [Fact]
    public async Task HandleAsync_AsyncArguments_ReachTheDispatcher()
    {
        var dispatcher = new RecordingToolDispatcher(ToolResultSuccess("ok"));
        var handler = new WorkflowToolStepHandler(dispatcher, Caller) { ResolveArgsAsync = (_, _) => Task.FromResult(Args(7)) };

        await handler.HandleAsync(MakeContext(ToolStep()), TestContext.Current.CancellationToken);

        dispatcher.Arguments!["amount"].GetInt32().ShouldBe(7);
    }

    [Fact]
    public async Task HandleAsync_AsyncArgumentsThrow_NeverReachesDispatcher()
    {
        var dispatcher = new RecordingToolDispatcher(ToolResultSuccess("ok"));
        var handler = new WorkflowToolStepHandler(dispatcher, Caller)
        {
            ResolveArgsAsync = (_, _) => throw new InvalidOperationException("no arguments"),
        };

        await Should.ThrowAsync<InvalidOperationException>(() => handler.HandleAsync(MakeContext(ToolStep()), TestContext.Current.CancellationToken));

        dispatcher.InvokedToolName.ShouldBeNull();
    }

    [Fact]
    public async Task HandleAsync_AsyncArguments_WinOverSync()
    {
        var dispatcher = new RecordingToolDispatcher(ToolResultSuccess("ok"));
        var handler = new WorkflowToolStepHandler(dispatcher, Caller, resolveArgs: _ => Args(1)) { ResolveArgsAsync = (_, _) => Task.FromResult(Args(2)) };

        await handler.HandleAsync(MakeContext(ToolStep()), TestContext.Current.CancellationToken);

        dispatcher.Arguments!["amount"].GetInt32().ShouldBe(2);
    }

    [Fact]
    public async Task A_retried_tool_call_keeps_its_invocation_id()
    {
        var dispatcher = new RecordingToolDispatcher(ToolResultFailure(retryable: true), ToolResultSuccess("ok"));
        var handler = new WorkflowToolStepHandler(dispatcher, Caller);
        var store = new InMemoryWorkflowStateStore();
        var workflow = new WorkflowDefinition("wf", "v1", "Retry", [ToolStep()]);

        var snapshot = await new DurableWorkflowRuntime(store, new InMemoryWorkflowRuntimeAuditSink()).RunAsync(
            new WorkflowExecutionRequest("exec-1", workflow, "tester", DateTimeOffset.UtcNow), handler.HandleAsync, TestContext.Current.CancellationToken);

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Succeeded, snapshot.FailureReason);
        dispatcher.InvocationIds.Count.ShouldBe(2);
        dispatcher.InvocationIds.Distinct().Count().ShouldBe(1);
    }

    private static ToolResult ToolResultSuccess(string output) => new("", true, output, null, DateTimeOffset.UtcNow, TimeSpan.Zero);

    private static DurableWorkflowNodeContext MakeContext(WorkflowStepDefinition step, WorkflowPolicyBinding? policy = null)
    {
        var workflow = new WorkflowDefinition("wf", "v1", "Test", [step], Policy: policy);
        var request = new WorkflowExecutionRequest("exec-1", workflow, "tester", DateTimeOffset.UtcNow);
        return new DurableWorkflowNodeContext(request, step, $"exec-1:{step.StepId}", 1);
    }

    // Answers with each result in turn, and with the last one after that.
    private sealed class RecordingToolDispatcher(params ToolResult[] results) : IToolDispatcher
    {
        public string? InvokedToolName { get; private set; }

        public IReadOnlyDictionary<string, JsonElement>? Arguments { get; private set; }

        public List<string?> InvocationIds { get; } = [];

        public Task<ToolResult> InvokeAsync(string toolName, IReadOnlyDictionary<string, JsonElement> args, AgentIdentity caller, CancellationToken ct = default) =>
            InvokeAsync(toolName, args, caller, context: null, ct);

        public Task<ToolResult> InvokeAsync(string toolName, IReadOnlyDictionary<string, JsonElement> args, AgentIdentity caller, ToolInvocationContext? context, CancellationToken ct = default)
        {
            InvokedToolName = toolName;
            Arguments = args;
            InvocationIds.Add(context?.InvocationId);
            return Task.FromResult(results[Math.Min(InvocationIds.Count, results.Length) - 1]);
        }
    }
}

using SignalGrid.Ampelum.Agent.Contracts;
using SignalGrid.Ampelum.Agent.Orchestration;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.Orchestration;

/// <summary>Plan 0036: the public signal name helper, <see cref="DurableWorkflowRuntime.SignalName"/>.</summary>
public sealed class SignalNameTests
{
    static readonly Func<DurableWorkflowNodeContext, CancellationToken, Task<DurableWorkflowNodeResult>> Succeeds =
        (_, _) => Task.FromResult(DurableWorkflowNodeResult.Success());

    static IReadOnlyDictionary<string, string> Inputs(params (string Key, string Value)[] pairs) => pairs.ToDictionary(p => p.Key, p => p.Value);

    [Fact]
    public void A_signal_input_gives_that_name()
    {
        var step = new WorkflowStepDefinition("named", "named", [], Inputs(("signal", "go")), Kind: WorkflowStepKind.WaitForSignal);

        DurableWorkflowRuntime.SignalName(step).ShouldBe("go");
    }

    [Fact]
    public void A_step_without_a_signal_input_gives_its_StepId()
    {
        var step = new WorkflowStepDefinition("bare", "bare", [], Inputs(("other", "x")), Kind: WorkflowStepKind.WaitForSignal);

        DurableWorkflowRuntime.SignalName(step).ShouldBe("bare");
    }

    [Fact]
    public void A_whitespace_only_signal_gives_the_StepId()
    {
        var step = new WorkflowStepDefinition("blank", "blank", [], Inputs(("signal", "  ")), Kind: WorkflowStepKind.WaitForSignal);

        DurableWorkflowRuntime.SignalName(step).ShouldBe("blank");
    }

    [Fact]
    public void A_null_Inputs_map_gives_the_StepId()
    {
        var step = new WorkflowStepDefinition("bare", "bare", [], Inputs: null, Kind: WorkflowStepKind.WaitForSignal);

        DurableWorkflowRuntime.SignalName(step).ShouldBe("bare");
    }

    [Fact]
    public async Task The_helper_equals_the_runtimes_signal_target_for_one_waiting_step()
    {
        var ct = TestContext.Current.CancellationToken;
        var runtime = new DurableWorkflowRuntime(new InMemoryWorkflowStateStore(), new InMemoryWorkflowRuntimeAuditSink());
        var step = new WorkflowStepDefinition("named", "named", [], Inputs(("signal", "go")), Kind: WorkflowStepKind.WaitForSignal);
        var request = new WorkflowExecutionRequest("corner", new WorkflowDefinition("wf", "v1", "Corner", [step]), "tester", DateTimeOffset.UtcNow);

        var parked = await runtime.RunAsync(request, Succeeds, ct);
        var name = DurableWorkflowRuntime.SignalName(step);

        parked.Nodes["named"].Detail.ShouldBe($"Step 'named' awaits signal '{name}'.");
        var done = await runtime.SignalAsync("corner", name, null, "scanner", ct);
        done.Nodes["named"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded);
    }
}

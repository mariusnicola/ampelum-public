using SignalGrid.Ampelum.Agent.Contracts;
using SignalGrid.Ampelum.Agent.Orchestration;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.Orchestration;

public sealed class BranchJoinTests
{
    static WorkflowStepDefinition Branch(string id, string first, string second, params string[] dependsOn) =>
        new(id, id, dependsOn, Kind: WorkflowStepKind.Branch, BranchTargets: [first, second]);

    static WorkflowStepDefinition Join(string id, params string[] dependsOn) => new(id, id, dependsOn, Kind: WorkflowStepKind.Join);

    [Fact]
    public void A_step_on_two_exclusive_paths_gets_one_warning()
    {
        var result = SignalGrid.Ampelum.Agent.Yaml.WorkflowYamlCompiler.Compile("""
            id: wf
            version: 1.0.0
            steps:
              - { id: gate, kind: branch, branch_targets: [approve, reject] }
              - { id: approve, depends_on: [gate] }
              - { id: reject, depends_on: [gate] }
              - { id: notify, depends_on: [approve, reject] }
            """);

        result.Success.ShouldBeTrue(string.Join("; ", result.Errors));
        result.Warnings.ShouldHaveSingleItem().ShouldContain("'notify'");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task A_join_fed_by_skips_from_two_branches_is_skipped_and_the_run_succeeds(int parallel)
    {
        var definition = new WorkflowDefinition("wf", "v1", "Two branches",
        [
            Branch("b1", "x1", "y1"), new("x1", "x1", ["b1"]), new("y1", "y1", ["b1"]),
            Branch("b2", "x2", "y2"), new("x2", "x2", ["b2"]), new("y2", "y2", ["b2"]),
            Join("j1", "x1", "y1"), Join("j2", "x2", "y2"), Join("shared", "x1", "x2"), new("after", "after", ["shared"]),
        ]);
        var runtime = new DurableWorkflowRuntime(new InMemoryWorkflowStateStore(), new InMemoryWorkflowRuntimeAuditSink(), maxConcurrency: parallel);

        var snapshot = await runtime.RunAsync(
            new WorkflowExecutionRequest("two", definition, "tester", DateTimeOffset.UnixEpoch),
            (context, _) => Task.FromResult(context.Step.BranchTargets is { Count: > 0 } targets
                ? new DurableWorkflowNodeResult(true, SelectedNextStepId: targets[1])
                : DurableWorkflowNodeResult.Success()),
            TestContext.Current.CancellationToken);

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Succeeded, snapshot.FailureReason);
        snapshot.Nodes["shared"].Status.ShouldBe(DurableWorkflowNodeStatus.Skipped);
        snapshot.Nodes["after"].Status.ShouldBe(DurableWorkflowNodeStatus.Skipped);
        snapshot.Nodes["j1"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded);
        snapshot.Nodes["j2"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded);
    }
}

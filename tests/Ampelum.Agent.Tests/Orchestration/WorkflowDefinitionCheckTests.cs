using SignalGrid.Ampelum.Agent.Contracts;
using SignalGrid.Ampelum.Agent.Orchestration;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.Orchestration;

public sealed class WorkflowDefinitionCheckTests
{
    static WorkflowDefinition Routing(Dictionary<string, string>? inputs, params string[] targets) =>
        new("wf", "v1", "Routing",
        [
            new("route", "route", [], Inputs: inputs, Kind: WorkflowStepKind.Branch, BranchTargets: targets),
            .. targets.Select(target => new WorkflowStepDefinition(target, target, ["route"])),
        ]);

    static WorkflowDefinition Waiting(Dictionary<string, string> inputs, params string[] after) =>
        new("wf", "v1", "Timer",
        [
            .. after.Select(id => new WorkflowStepDefinition(id, id, [])),
            new("wait", "wait", after, Inputs: inputs, Kind: WorkflowStepKind.Timer),
        ]);

    [Fact]
    public void A_good_definition_passes_both_checks()
    {
        var definition = new WorkflowDefinition("wf", "v1", "Good",
        [
            new("route", "route", [], Inputs: new Dictionary<string, string> { ["when.a"] = "trigger.x == 1", ["otherwise"] = "b" },
                Kind: WorkflowStepKind.Branch, BranchTargets: ["a", "b"]),
            new("a", "a", ["route"]),
            new("b", "b", ["route"]),
            new("wait", "wait", ["a"], Inputs: new Dictionary<string, string> { ["delay"] = "PT1H" }, Kind: WorkflowStepKind.Timer),
        ]);

        Should.NotThrow(() => DurableWorkflowRuntime.ValidateDefinition(definition));
        WorkflowConditions.UnreachableTargets(definition).ShouldBeEmpty();
    }

    [Fact]
    public void A_bad_timer_throws_naming_the_step()
    {
        var bad = new[]
        {
            Waiting(new()),
            Waiting(new() { ["delay"] = "PT1H", ["until"] = "2030-01-01T00:00:00Z" }),
            Waiting(new() { ["delay"] = "soon" }),
            Waiting(new() { ["delayFrom"] = "other" }),
        };

        foreach (var definition in bad)
            Should.Throw<WorkflowTimerException>(() => DurableWorkflowRuntime.ValidateDefinition(definition)).StepId.ShouldBe("wait");
    }

    [Fact]
    public void A_target_without_condition_or_otherwise_is_unreachable()
    {
        var error = WorkflowConditions.UnreachableTargets(Routing(new() { ["when.a"] = "trigger.x == 1" }, "a", "b")).ShouldHaveSingleItem();

        error.StepId.ShouldBe("route");
        error.Message.ShouldContain("'b'");
    }

    [Fact]
    public void Other_faults_throw_as_at_run_start()
    {
        var unknown = new WorkflowDefinition("wf", "v1", "Unknown", [new("a", "a", ["missing"])]);
        var evaluating = new WorkflowDefinition("wf", "v1", "Evaluate", [new("score", "score", [], Kind: WorkflowStepKind.Evaluate)]);

        Should.Throw<ArgumentException>(() => DurableWorkflowRuntime.ValidateDefinition(unknown)).Message.ShouldContain("missing");
        Should.Throw<ArgumentException>(() => DurableWorkflowRuntime.ValidateDefinition(evaluating)).Message.ShouldContain("score");
    }

    [Fact]
    public void The_otherwise_target_needs_no_condition() =>
        WorkflowConditions.UnreachableTargets(Routing(new() { ["when.a"] = "trigger.x == 1", ["otherwise"] = "b" }, "a", "b")).ShouldBeEmpty();

    [Fact]
    public void A_branch_with_no_inputs_is_reported_here_and_not_by_Validate()
    {
        var definition = Routing(null, "a", "b");

        WorkflowConditions.UnreachableTargets(definition).Count.ShouldBe(2);
        WorkflowConditions.Validate(definition).ShouldBeEmpty();
    }
}

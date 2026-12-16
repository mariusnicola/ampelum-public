using SignalGrid.Ampelum.Agent.Contracts;
using SignalGrid.Ampelum.Agent.Orchestration;
using Shouldly;
using Xunit;

using Status = SignalGrid.Ampelum.Agent.Orchestration.DurableWorkflowNodeStatus;

namespace SignalGrid.Ampelum.Agent.Tests.Orchestration;

public sealed class WorkflowCoverageTests
{
    // start -> pick (branch: a or b)
    private static readonly WorkflowDefinition OneBranch = Definition(
        Step("start"),
        Step("pick", WorkflowStepKind.Branch, ["start"], ["a", "b"]),
        Step("a", dependsOn: ["pick"]),
        Step("b", dependsOn: ["pick"]));

    [Fact]
    public void Of_TwoSnapshotsTakeOneTargetEach_NothingIsUnreached()
    {
        var snapshots = new[]
        {
            Snapshot(OneBranch, WorkflowExecutionStatus.Succeeded,
                ("start", Status.Succeeded), ("pick", Status.Succeeded), ("a", Status.Succeeded), ("b", Status.Skipped)),
            Snapshot(OneBranch, WorkflowExecutionStatus.Succeeded,
                ("start", Status.Succeeded), ("pick", Status.Succeeded), ("a", Status.Skipped), ("b", Status.Succeeded)),
        };

        var report = WorkflowCoverage.Of(OneBranch, snapshots);

        report.UnreachedSteps.ShouldBeEmpty();
        report.UnreachedBranches.ShouldBeEmpty();
    }

    [Fact]
    public void Of_OneSnapshotTakesOnlyOneTarget_ListsTheOtherTargetAndItsPairById()
    {
        var snapshots = new[]
        {
            Snapshot(OneBranch, WorkflowExecutionStatus.Succeeded,
                ("start", Status.Succeeded), ("pick", Status.Succeeded), ("a", Status.Succeeded), ("b", Status.Skipped)),
        };

        var report = WorkflowCoverage.Of(OneBranch, snapshots);

        report.UnreachedSteps.ShouldBe(new[] { "b" });
        report.UnreachedBranches.ShouldBe(new[] { new WorkflowBranchPair("pick", "b") });
    }

    [Fact]
    public void Of_NoSnapshots_EveryStepAndEveryBranchPairIsUnreachedInDefinitionOrder()
    {
        var report = WorkflowCoverage.Of(OneBranch, []);

        report.UnreachedSteps.ShouldBe(new[] { "start", "pick", "a", "b" });
        report.UnreachedBranches.ShouldBe(new[] { new WorkflowBranchPair("pick", "a"), new WorkflowBranchPair("pick", "b") });
    }

    [Fact]
    public void Of_WorkflowWithoutBranchStep_HasNoPairs()
    {
        var definition = Definition(Step("first"), Step("second", dependsOn: ["first"]));

        var report = WorkflowCoverage.Of(definition, []);

        report.UnreachedSteps.ShouldBe(new[] { "first", "second" });
        report.UnreachedBranches.ShouldBeEmpty();
    }

    [Fact]
    public void Of_SnapshotOfFailedRun_LeavesItsPendingNodesUnreached()
    {
        var definition = Definition(Step("one"), Step("two", dependsOn: ["one"]), Step("three", dependsOn: ["two"]));
        var snapshots = new[]
        {
            Snapshot(definition, WorkflowExecutionStatus.Failed,
                ("one", Status.Succeeded), ("two", Status.Failed), ("three", Status.Pending)),
        };

        var report = WorkflowCoverage.Of(definition, snapshots);

        report.UnreachedSteps.ShouldBe(new[] { "three" });
        report.UnreachedBranches.ShouldBeEmpty();
    }

    [Fact]
    public void Of_TargetSharedByTwoBranchSteps_IsCoveredPerPair()
    {
        var definition = Definition(
            Step("start"),
            Step("p1", WorkflowStepKind.Branch, ["start"], ["x", "shared"]),
            Step("p2", WorkflowStepKind.Branch, ["x"], ["y", "shared"]),
            Step("x", dependsOn: ["p1"]),
            Step("y", dependsOn: ["p2"]),
            Step("shared", dependsOn: ["p1", "p2"]));
        var snapshots = new[]
        {
            Snapshot(definition, WorkflowExecutionStatus.Succeeded,
                ("start", Status.Succeeded), ("p1", Status.Succeeded), ("p2", Status.Skipped),
                ("x", Status.Skipped), ("y", Status.Skipped), ("shared", Status.Succeeded)),
        };

        var report = WorkflowCoverage.Of(definition, snapshots);

        report.UnreachedSteps.ShouldBe(new[] { "p2", "x", "y" });
        report.UnreachedBranches.ShouldBe(new[]
        {
            new WorkflowBranchPair("p1", "x"),
            new WorkflowBranchPair("p2", "y"),
            new WorkflowBranchPair("p2", "shared"),
        });
    }

    [Fact]
    public void Of_JoinWhoseParentsWereSkipped_IsUnreached()
    {
        var definition = Definition(
            Step("pick", WorkflowStepKind.Branch, [], ["a", "b"]),
            Step("a", dependsOn: ["pick"]),
            Step("b", dependsOn: ["pick"]),
            Step("join", WorkflowStepKind.Join, ["a", "b"]));
        var snapshots = new[]
        {
            Snapshot(definition, WorkflowExecutionStatus.Succeeded,
                ("pick", Status.Succeeded), ("a", Status.Skipped), ("b", Status.Skipped), ("join", Status.Skipped)),
        };

        var report = WorkflowCoverage.Of(definition, snapshots);

        report.UnreachedSteps.ShouldBe(new[] { "a", "b", "join" });
        report.UnreachedBranches.ShouldBe(new[] { new WorkflowBranchPair("pick", "a"), new WorkflowBranchPair("pick", "b") });
    }

    [Fact]
    public void Of_NodeIdNotInDefinition_IsIgnored()
    {
        var definition = Definition(Step("only"));
        var snapshots = new[]
        {
            Snapshot(definition, WorkflowExecutionStatus.Succeeded, ("only", Status.Succeeded), ("ghost", Status.Succeeded)),
        };

        var report = WorkflowCoverage.Of(definition, snapshots);

        report.UnreachedSteps.ShouldBeEmpty();
        report.UnreachedBranches.ShouldBeEmpty();
    }

    [Fact]
    public void Of_CompensateStepSkippedOnEverySuccessfulRun_IsInNeitherList()
    {
        var snapshots = new[]
        {
            Snapshot(WithCompensation, WorkflowExecutionStatus.Succeeded, ("charge", Status.Succeeded), ("refund", Status.Skipped)),
            Snapshot(WithCompensation, WorkflowExecutionStatus.Succeeded, ("charge", Status.Succeeded), ("refund", Status.Skipped)),
        };

        var report = WorkflowCoverage.Of(WithCompensation, snapshots);

        report.UnreachedSteps.ShouldBeEmpty();
        report.UnreachedBranches.ShouldBeEmpty();
    }

    [Fact]
    public void Of_CompensationRan_CompensateStepIsStillInNeitherList()
    {
        var snapshots = new[]
        {
            Snapshot(WithCompensation, WorkflowExecutionStatus.Failed, ("charge", Status.Succeeded), ("refund", Status.Succeeded)),
        };

        var report = WorkflowCoverage.Of(WithCompensation, snapshots);

        report.UnreachedSteps.ShouldBeEmpty();
        report.UnreachedBranches.ShouldBeEmpty();
    }

    [Fact]
    public void Of_NoSnapshotsAndACompensateStep_ListsOnlyTheOrdinaryStep()
    {
        var report = WorkflowCoverage.Of(WithCompensation, []);

        report.UnreachedSteps.ShouldBe(new[] { "charge" });
        report.UnreachedBranches.ShouldBeEmpty();
    }

    [Fact]
    public void Of_PairNeedsBothStepsReachedInTheSameSnapshot()
    {
        // gate picks pick or b; pick picks a or b; b depends on gate only, so it can run while pick is skipped.
        // Run 1: the gate chose pick, so its unselected target b ends Skipped (DurableWorkflowRuntime.cs:1002 cascades only from a skipped dependency).
        // Run 2: the gate chose b, so pick ends Skipped, a follows it (cascade, :1002), and b is ready because gate Succeeded (:1101).
        var definition = Definition(
            Step("gate", WorkflowStepKind.Branch, [], ["pick", "b"]),
            Step("pick", WorkflowStepKind.Branch, ["gate"], ["a", "b"]),
            Step("a", dependsOn: ["pick"]),
            Step("b", dependsOn: ["gate"]));
        var snapshots = new[]
        {
            Snapshot(definition, WorkflowExecutionStatus.Succeeded,
                ("gate", Status.Succeeded), ("pick", Status.Succeeded), ("a", Status.Succeeded), ("b", Status.Skipped)),
            Snapshot(definition, WorkflowExecutionStatus.Succeeded,
                ("gate", Status.Succeeded), ("pick", Status.Skipped), ("a", Status.Skipped), ("b", Status.Succeeded)),
        };

        var report = WorkflowCoverage.Of(definition, snapshots);

        report.UnreachedSteps.ShouldBeEmpty();
        report.UnreachedBranches.ShouldBe(new[] { new WorkflowBranchPair("pick", "b") });
    }

    [Fact]
    public void Of_NullDefinition_ThrowsArgumentNullException() =>
        Should.Throw<ArgumentNullException>(() => WorkflowCoverage.Of(null!, []));

    [Fact]
    public void Of_NullSnapshots_ThrowsArgumentNullException() =>
        Should.Throw<ArgumentNullException>(() => WorkflowCoverage.Of(OneBranch, null!));

    // charge, undone by refund (a Compensate step)
    private static readonly WorkflowDefinition WithCompensation = Definition(
        Step("charge", compensationStepId: "refund"),
        Step("refund", WorkflowStepKind.Compensate, ["charge"]));

    private static WorkflowStepDefinition Step(
        string id,
        WorkflowStepKind kind = WorkflowStepKind.Sequential,
        string[]? dependsOn = null,
        string[]? branchTargets = null,
        string? compensationStepId = null) =>
        new(id, "test", dependsOn ?? [], Kind: kind, BranchTargets: branchTargets, CompensationStepId: compensationStepId);

    private static WorkflowDefinition Definition(params WorkflowStepDefinition[] steps) =>
        new("wf", "1", "wf", steps);

    private static DurableWorkflowSnapshot Snapshot(
        WorkflowDefinition definition,
        WorkflowExecutionStatus status,
        params (string StepId, Status Status)[] nodes) =>
        new(
            new WorkflowExecutionRequest("run", definition, "tester", DateTimeOffset.UnixEpoch),
            status,
            nodes.ToDictionary(n => n.StepId, n => new DurableWorkflowNodeSnapshot(n.StepId, n.Status, 0, n.StepId)),
            DateTimeOffset.UnixEpoch);
}

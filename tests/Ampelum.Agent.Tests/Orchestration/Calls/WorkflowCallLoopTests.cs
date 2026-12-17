using SignalGrid.Ampelum.Agent.Contracts;
using SignalGrid.Ampelum.Agent.Orchestration;
using Shouldly;
using Xunit;
using static SignalGrid.Ampelum.Agent.Tests.Orchestration.Calls.CallHost;

namespace SignalGrid.Ampelum.Agent.Tests.Orchestration.Calls;

/// <summary>A loop step that calls a workflow once per pass until the called result is its <c>until</c>.</summary>
public sealed class WorkflowCallLoopTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static WorkflowStepDefinition Loop(string workflow, int maxIterations) =>
        Call("ask", workflow, ("until", "done")) with { Kind = WorkflowStepKind.Loop, MaxIterations = maxIterations };

    [Fact]
    public async Task Each_pass_has_its_own_run()
    {
        // Every pass waits for a signal, so the loop is woken and resumed once per pass.
        var gated = Workflow("gated", Signal("hear", "go"), Step("answer", ["hear"]));
        var host = new CallHost(null, Workflow("main", Loop("gated", 5)), gated);
        var answers = new Queue<string>(["no", "not yet", "done"]);
        host.Work = (_, _) => Task.FromResult(DurableWorkflowNodeResult.Success(answers.Dequeue()));
        var run = await host.RunAsync("r1", "main", Token);
        var calledIds = new List<string>();

        while (run.Status == WorkflowExecutionStatus.AwaitingConfirmation && calledIds.Count < 5)
        {
            calledIds.Add(run.Nodes["ask"].ChildExecutionId.ShouldNotBeNull());
            await host.Runtime.SignalAsync(calledIds[^1], "go", null, "tester", Token);
            await host.ResumeAsync(calledIds[^1], Token);
            run = await host.ResumeAsync("r1", Token);
        }

        run.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        run.Nodes["ask"].Detail.ShouldNotBeNull().ShouldContain("\"result\":\"done\"");
        run.Nodes["ask"].LoopIterations.ShouldBe(3);
        calledIds.ShouldBe(["r1:ask", "r1:ask:1", "r1:ask:2"]);
        var said = new List<string?>();
        foreach (var id in calledIds) said.Add((await host.LoadAsync(id)).Nodes["answer"].Detail);
        said.ShouldBe(["no", "not yet", "done"]);
    }

    [Fact]
    public async Task Loop_cap_fails_loud()
    {
        var host = new CallHost(null, Workflow("main", Loop("never", 2)), Workflow("never", Step("answer", null, ("v", "no"))));

        var result = await host.RunAsync("r1", "main", Token);

        result.Status.ShouldBe(WorkflowExecutionStatus.Failed);
        result.FailureReason.ShouldNotBeNull().ShouldContain("ran 2 of max_iterations 2");
        result.FailureReason.ShouldContain("'done'");
        host.Ran.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Each_pass_has_its_own_number_and_key_and_a_retry_keeps_both()
    {
        var count = Step("count") with { Kind = WorkflowStepKind.Loop, MaxIterations = 3 };
        var host = new CallHost(null, Workflow("main", count));
        var seen = new List<(int Pass, string Key)>();
        host.Work = (context, _) =>
        {
            seen.Add((context.LoopIteration, context.IdempotencyKey));
            return Task.FromResult(seen.Count == 2
                ? DurableWorkflowNodeResult.Failure("once", retryable: true)
                : new DurableWorkflowNodeResult(true, LoopContinue: true));
        };

        var result = await host.RunAsync("r1", "main", Token);

        result.Status.ShouldBe(WorkflowExecutionStatus.Succeeded);
        seen.ShouldBe([(0, "r1:count"), (1, "r1:count:1"), (1, "r1:count:1"), (2, "r1:count:2")]);
        result.Nodes["count"].IdempotencyKey.ShouldBe("r1:count");
    }
}

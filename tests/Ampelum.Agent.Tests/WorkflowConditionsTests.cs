using System.Text.Json.Nodes;
using SignalGrid.Ampelum.Agent.Contracts;
using SignalGrid.Ampelum.Agent.Orchestration;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.Orchestration;

public sealed class WorkflowConditionsTests
{
    const string Trigger = """{"type":"invoice","total":150,"big":1e5,"flag":true,"due":"2026-01-01","items":[{"id":"a-1","qty":2}],"empty":null}""";

    sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
    }

    static WorkflowDefinition Definition(string condition) => new("wf", "v1", "Conditions",
    [
        new("read", "read", []),
        new("gate", "gate", ["read"], Kind: WorkflowStepKind.Branch, BranchTargets: ["early", "late"]),
        new("early", "early", ["gate"]),
        new("late", "late", ["gate"]),
        new("pick", "pick", ["early", "late"], Kind: WorkflowStepKind.Join),
        // route depends only on pick, so what it reads of "read" and "early" is not a direct dependency
        new("route", "route", ["pick"], Inputs: new Dictionary<string, string> { ["when.yes"] = condition, ["otherwise"] = "no" },
            Kind: WorkflowStepKind.Branch, BranchTargets: ["yes", "no"]),
        new("yes", "yes", ["route"]),
        new("no", "no", ["route"]),
    ]);

    static async Task<DurableWorkflowSnapshot> RunAsync(string condition, string readDetail = """{"amount":5,"verdict":"damaged"}""")
    {
        var store = new InMemoryWorkflowStateStore();
        var conditions = new WorkflowConditions(store, new FixedTime());
        var request = new WorkflowExecutionRequest("run", Definition(condition), "tester", DateTimeOffset.UnixEpoch,
            new Dictionary<string, string> { ["trigger"] = Trigger });
        return await new DurableWorkflowRuntime(store, new InMemoryWorkflowRuntimeAuditSink()).RunAsync(
            request,
            (context, ct) => context.Step.StepId switch
            {
                "gate" => Task.FromResult(new DurableWorkflowNodeResult(true, SelectedNextStepId: "late")),
                "route" => conditions.SelectBranchAsync(context, ct),
                "read" => Task.FromResult(DurableWorkflowNodeResult.Success(readDetail)),
                _ => Task.FromResult(DurableWorkflowNodeResult.Success("done")),
            },
            TestContext.Current.CancellationToken);
    }

    static async Task<bool> HoldsAsync(string condition, string readDetail = """{"amount":5,"verdict":"damaged"}""")
    {
        var snapshot = await RunAsync(condition, readDetail);
        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Succeeded, snapshot.FailureReason);
        return snapshot.Nodes["yes"].Status == DurableWorkflowNodeStatus.Succeeded;
    }

    [Theory]
    [InlineData("read.amount == 5", true)]
    [InlineData("read.verdict == damaged", true)]
    [InlineData("read.verdict == 'other'", false)]
    [InlineData("trigger.total > read.amount * 10 and trigger.flag", true)]
    [InlineData("trigger.total <= 100 or trigger.type == \"invoice\"", true)]
    [InlineData("trigger.big > 1", true)]
    [InlineData("trigger.big == 1e5", true)]
    [InlineData("trigger.items.count == 1 and trigger.items[0].qty == 2", true)]
    [InlineData("trigger.items[a-1].qty >= 2", true)]
    [InlineData("-(read.amount - 10) / 5 == 1", true)]
    [InlineData("trigger.due < '2026-01-02T00:00:00Z'", true)]
    [InlineData("now - trigger.due > 30d", true)]
    [InlineData("now - trigger.due <= 30d", false)]
    [InlineData("late exists", true)]
    // skipped step, missing field, JSON null: a missing value makes every test false
    [InlineData("early exists", false)]
    [InlineData("early == done", false)]
    [InlineData("early != done", false)]
    [InlineData("trigger.nothing == 5", false)]
    [InlineData("trigger.nothing != 5", false)]
    [InlineData("trigger.empty exists", false)]
    [InlineData("trigger.total / 0 > 1", false)]
    [InlineData("now - trigger.type > 1d", false)]
    [InlineData("not early exists", true)]
    [InlineData("not read.amount exists", false)]
    [InlineData("not not trigger.flag", true)]
    [InlineData("not early exists and trigger.total > 1000", false)]
    [InlineData("not trigger.total > 1000 and late exists", true)]
    public async Task The_condition_picks_the_target(string condition, bool expected) =>
        (await HoldsAsync(condition)).ShouldBe(expected);

    [Fact]
    public async Task A_detail_that_is_not_json_is_read_as_text() =>
        (await HoldsAsync("read == approved", "approved")).ShouldBeTrue();

    [Fact]
    public async Task A_delivered_signal_payload_is_read_before_the_detail()
    {
        var store = new InMemoryWorkflowStateStore();
        var conditions = new WorkflowConditions(store);
        var definition = new WorkflowDefinition("wf", "v1", "Signal",
        [
            new("wait_owner", "wait_owner", [], Kind: WorkflowStepKind.WaitForSignal),
            new("route", "route", ["wait_owner"], Inputs: new Dictionary<string, string> { ["when.yes"] = "wait_owner == approve", ["otherwise"] = "no" },
                Kind: WorkflowStepKind.Branch, BranchTargets: ["yes", "no"]),
            new("yes", "yes", ["route"]),
            new("no", "no", ["route"]),
        ]);
        var ct = TestContext.Current.CancellationToken;
        var runtime = new DurableWorkflowRuntime(store, new InMemoryWorkflowRuntimeAuditSink());
        var request = new WorkflowExecutionRequest("signal", definition, "tester", DateTimeOffset.UnixEpoch);
        Task<DurableWorkflowNodeResult> Handler(DurableWorkflowNodeContext context, CancellationToken token) =>
            context.Step.StepId == "route" ? conditions.SelectBranchAsync(context, token) : Task.FromResult(DurableWorkflowNodeResult.Success());
        (await runtime.RunAsync(request, Handler, ct)).Status.ShouldBe(WorkflowExecutionStatus.AwaitingConfirmation);

        await runtime.SignalAsync(request.ExecutionId, "wait_owner", "approve", "owner", ct);
        var snapshot = await runtime.ResumeAsync(request, Handler, ct);

        snapshot.Nodes["yes"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded, snapshot.FailureReason);
    }

    [Theory]
    [InlineData("read.amount = 5", 12, "write '=='")]
    [InlineData("!trigger.flag", 0, "write 'not <condition>'")]
    [InlineData("trigger.flag && late exists", 13, "write 'and'")]
    [InlineData("trigger.flag || late exists", 13, "write 'or'")]
    [InlineData("trigger.flag AND late exists", 13, "write 'and'")]
    [InlineData("read.amount <> 5", 12, "write '!='")]
    [InlineData("late exists == false", 12, "write 'not <path> exists'")]
    [InlineData("late not exists", 5, "write 'not <path> exists'")]
    [InlineData("read.verdict == null", 16, "write 'not <path> exists'")]
    [InlineData("trigger.items[trigger.total] exists", 21, "write an index")]
    [InlineData("{trigger.total} > 1", 0, "write the path without braces")]
    [InlineData("(trigger.total > 1) or trigger.flag", 15, "write the tests without parentheses")]
    [InlineData("count(trigger.items) > 1", 0, "write '<list>.count'")]
    [InlineData("trigger.type contains 'inv'", 13, "write a comparison")]
    [InlineData("trigger.due < now", 14, "write 'now - <path>")]
    [InlineData("trigger.due > 30d", 14, "write 'now - <path>")]
    [InlineData("now - trigger.due > 5", 20, "write a duration such as 30d")]
    [InlineData("lead_rejcted exists", 0, "write 'trigger' or a step id")]
    [InlineData("reed.amount == 5", 0, "write 'trigger' or a step id")]
    [InlineData("reed == 5", 0, "write 'trigger' or a step id")]
    [InlineData("reed", 0, "write 'trigger' or a step id")]
    [InlineData("read.amount > many", 14, "write it in quotes")]
    [InlineData("read.amount ==", 14, "write a value")]
    [InlineData("", 0, "write a condition")]
    [InlineData("trigger.type == 'open", 16, "write the closing quote")]
    [InlineData("trigger.total % 2 == 0", 14, "write only")]
    public void Bad_text_is_refused_before_a_run_with_step_position_and_what_to_write(string condition, int position, string instead)
    {
        var errors = WorkflowConditions.Validate(Definition(condition));

        var error = errors.ShouldHaveSingleItem().Message;
        error.ShouldContain("'route'");
        error.ShouldContain("when.yes");
        error.ShouldContain($"at position {position}:");
        error.ShouldContain(instead);
    }

    [Fact]
    public void Validate_names_step_position_and_quote_hint_for_a_dashed_number()
    {
        var error = WorkflowConditions.Validate(Definition("trigger.type == 2026-001")).ShouldHaveSingleItem().Message;

        error.ShouldContain("'route'");
        error.ShouldContain("when.yes");
        error.ShouldContain("at position 16:");
        error.ShouldContain("write '2026-001' in quotes, or put spaces around the minus");
    }

    [Fact]
    public async Task A_branch_with_no_hand_written_join_compiles_without_warning_and_runs()
    {
        var compiled = SignalGrid.Ampelum.Agent.Yaml.WorkflowYamlCompiler.Compile("""
            id: wf
            version: 1.0.0
            steps:
              - id: route
                kind: branch
                branch_targets: [big, small]
                inputs:
                  when.big: "trigger.total > 100"
                  otherwise: small
              - { id: big, depends_on: [route] }
              - { id: small, depends_on: [route] }
            """);
        compiled.Success.ShouldBeTrue(string.Join("; ", compiled.Errors));
        compiled.Warnings.ShouldBeEmpty();
        var store = new InMemoryWorkflowStateStore();
        var conditions = new WorkflowConditions(store);
        var request = new WorkflowExecutionRequest("nojoin", compiled.Artifact!.Definition, "tester", DateTimeOffset.UnixEpoch,
            new Dictionary<string, string> { ["trigger"] = Trigger });

        var snapshot = await new DurableWorkflowRuntime(store, new InMemoryWorkflowRuntimeAuditSink()).RunAsync(
            request,
            (context, ct) => context.Step.StepId == "route" ? conditions.SelectBranchAsync(context, ct) : Task.FromResult(DurableWorkflowNodeResult.Success()),
            TestContext.Current.CancellationToken);

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Succeeded, snapshot.FailureReason);
        snapshot.Nodes["big"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded);
        snapshot.Nodes["small"].Status.ShouldBe(DurableWorkflowNodeStatus.Skipped);
    }

    [Fact]
    public void Good_text_passes_validation() =>
        WorkflowConditions.Validate(Definition("not early exists and read.verdict != not_damaged or now - trigger.due > 2h"))
            .ShouldBeEmpty();

    [Fact]
    public async Task A_bad_condition_fails_the_branch_step_instead_of_choosing_a_target()
    {
        var snapshot = await RunAsync("lead_rejcted exists");

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Failed);
        snapshot.Nodes["route"].Detail!.ShouldContain("lead_rejcted");
    }

    [Fact]
    public async Task Targets_are_tried_in_branch_target_order_and_no_match_without_otherwise_fails()
    {
        var store = new InMemoryWorkflowStateStore();
        var conditions = new WorkflowConditions(store);
        var runtime = new DurableWorkflowRuntime(store, new InMemoryWorkflowRuntimeAuditSink());
        var ct = TestContext.Current.CancellationToken;
        async Task<DurableWorkflowSnapshot> Run(string id, string first, string second)
        {
            var definition = new WorkflowDefinition("wf", "v1", "Order",
            [
                new("route", "route", [], Inputs: new Dictionary<string, string> { ["when.a"] = first, ["when.b"] = second },
                    Kind: WorkflowStepKind.Branch, BranchTargets: ["b", "a"]),
                new("a", "a", ["route"]),
                new("b", "b", ["route"]),
            ]);
            return await runtime.RunAsync(new WorkflowExecutionRequest(id, definition, "tester", DateTimeOffset.UnixEpoch),
                (context, token) => context.Step.StepId == "route" ? conditions.SelectBranchAsync(context, token) : Task.FromResult(DurableWorkflowNodeResult.Success()), ct);
        }

        (await Run("both", "1 == 1", "2 == 2")).Nodes["b"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded);
        (await Run("none", "1 == 2", "1 == 2")).Status.ShouldBe(WorkflowExecutionStatus.Failed);
    }

    [Theory]
    [InlineData("when.rejct", "otherwise", "pay", "rejct")]
    [InlineData("When.reject", "otherwise", "pay", "When.reject")]
    [InlineData("when.pay", "otherwise", "rejct", "rejct")]
    [InlineData("when.reject", "Otherwise", "pay", "Otherwise")]
    public async Task A_mistyped_target_or_input_name_is_refused_by_Validate_and_at_run_time(string whenKey, string otherwiseKey, string otherwise, string named)
    {
        var definition = new WorkflowDefinition("wf", "v1", "Typo",
        [
            new("read", "read", []),
            new("route", "route", ["read"], Inputs: new Dictionary<string, string> { [whenKey] = "read.amount > 100", [otherwiseKey] = otherwise },
                Kind: WorkflowStepKind.Branch, BranchTargets: ["pay", "reject"]),
            new("pay", "pay", ["route"]),
            new("reject", "reject", ["route"]),
        ]);

        var error = WorkflowConditions.Validate(definition).ShouldHaveSingleItem().Message;
        error.ShouldContain("'route'");
        error.ShouldContain(named);

        var store = new InMemoryWorkflowStateStore();
        var conditions = new WorkflowConditions(store);
        var snapshot = await new DurableWorkflowRuntime(store, new InMemoryWorkflowRuntimeAuditSink()).RunAsync(
            new WorkflowExecutionRequest("typo", definition, "tester", DateTimeOffset.UnixEpoch),
            (context, ct) => context.Step.StepId == "route" ? conditions.SelectBranchAsync(context, ct) : Task.FromResult(DurableWorkflowNodeResult.Success("""{"amount":500}""")),
            TestContext.Current.CancellationToken);

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Failed);
        snapshot.Nodes["route"].Status.ShouldBe(DurableWorkflowNodeStatus.Failed);
        snapshot.Nodes["pay"].Status.ShouldNotBe(DurableWorkflowNodeStatus.Succeeded);
        snapshot.Nodes["route"].Detail!.ShouldContain(named);
    }

    [Theory]
    [InlineData("trigger.flag == True", "write 'true'")]
    [InlineData("trigger.flag != FALSE", "write 'false'")]
    public void A_boolean_in_the_wrong_case_is_refused_not_read_as_text(string condition, string instead) =>
        WorkflowConditions.Validate(Definition(condition)).ShouldHaveSingleItem().Message.ShouldContain(instead);

    [Theory]
    [InlineData("human.check == done")]
    [InlineData("human.check exists")]
    [InlineData("human.pay.amount > 5")]
    [InlineData("human.a-b == dash")]
    [InlineData("human.a_b == under")]
    public async Task A_dotted_step_id_is_read_whole(string condition)
    {
        var store = new InMemoryWorkflowStateStore();
        var conditions = new WorkflowConditions(store);
        string[] ids = ["human.check", "human.pay", "human.a-b", "human.a_b"];
        var definition = new WorkflowDefinition("wf", "v1", "Dotted",
        [
            .. ids.Select(id => new WorkflowStepDefinition(id, id, [])),
            new("route", "route", ids, Inputs: new Dictionary<string, string> { ["when.yes"] = condition, ["otherwise"] = "no" },
                Kind: WorkflowStepKind.Branch, BranchTargets: ["yes", "no"]),
            new("yes", "yes", ["route"]),
            new("no", "no", ["route"]),
        ]);

        var snapshot = await new DurableWorkflowRuntime(store, new InMemoryWorkflowRuntimeAuditSink()).RunAsync(
            new WorkflowExecutionRequest("dotted", definition, "tester", DateTimeOffset.UnixEpoch),
            (context, ct) => context.Step.StepId switch
            {
                "route" => conditions.SelectBranchAsync(context, ct),
                "human.check" => Task.FromResult(DurableWorkflowNodeResult.Success("done")),
                "human.pay" => Task.FromResult(DurableWorkflowNodeResult.Success("""{"amount":6}""")),
                "human.a-b" => Task.FromResult(DurableWorkflowNodeResult.Success("dash")),
                "human.a_b" => Task.FromResult(DurableWorkflowNodeResult.Success("under")),
                _ => Task.FromResult(DurableWorkflowNodeResult.Success()),
            },
            TestContext.Current.CancellationToken);

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Succeeded, snapshot.FailureReason);
        snapshot.Nodes["yes"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded);
    }

    static Dictionary<string, JsonNode?> ValuesOf(params (string Name, string Json)[] pairs) =>
        pairs.ToDictionary(pair => pair.Name, pair => JsonNode.Parse(pair.Json), StringComparer.Ordinal);

    [Fact]
    public void A_dotted_step_id_wins_over_a_field_of_a_shorter_step()
    {
        var values = ValuesOf(("a", """{"b":"field","c":"x"}"""), ("a.b", "\"step\""));
        var names = new HashSet<string> { "a", "a.b" };

        WorkflowCondition.Parse("a.b == step", names).Holds(values, DateTimeOffset.UnixEpoch).ShouldBeTrue();
        WorkflowCondition.Parse("a.c == x", names).Holds(values, DateTimeOffset.UnixEpoch).ShouldBeTrue();
    }

    [Fact]
    public void A_dotted_step_with_no_answer_does_not_fall_back()
    {
        var values = ValuesOf(("human", """{"check":"yes"}"""), ("human.check", "null"));
        var names = new HashSet<string> { "human", "human.check" };

        WorkflowCondition.Parse("human.check exists", names).Holds(values, DateTimeOffset.UnixEpoch).ShouldBeFalse();
        WorkflowCondition.Parse("human.check != done", names).Holds(values, DateTimeOffset.UnixEpoch).ShouldBeFalse();
    }

    [Theory]
    [InlineData("human.chek exists")]
    [InlineData("human exists")]
    [InlineData("human[0] exists")]
    public void A_dotted_name_that_is_no_step_is_refused(string text)
    {
        var error = Should.Throw<WorkflowExpressionException>(
            () => WorkflowCondition.Parse(text, new HashSet<string> { "trigger", "human.check" }));

        error.Position.ShouldBe(0);
        error.Message.ShouldContain("write 'trigger' or a step id");
    }

    [Fact]
    public void An_id_with_two_dots_is_refused() =>
        Should.Throw<WorkflowExpressionException>(() => WorkflowCondition.Parse("a.b.c exists", new HashSet<string> { "a.b.c" }))
            .Message.ShouldContain("more than one dot");
}

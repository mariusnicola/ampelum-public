using System.Text.Json;
using System.Text.Json.Nodes;
using SignalGrid.Ampelum.Agent.Contracts;
using SignalGrid.Ampelum.Agent.Orchestration;
using Shouldly;
using Xunit;
using RecordsFunction = System.Func<
    SignalGrid.Ampelum.Agent.Orchestration.DurableWorkflowNodeContext,
    System.Threading.CancellationToken,
    System.Threading.Tasks.ValueTask<System.Collections.Generic.IReadOnlyDictionary<string, System.Text.Json.Nodes.JsonNode?>>>;

namespace SignalGrid.Ampelum.Agent.Tests.Orchestration;

public sealed class WorkflowInputsTests
{
    sealed class Seen
    {
        public DurableWorkflowSnapshot Snapshot { get; set; } = null!;

        public IReadOnlyDictionary<string, JsonElement>? Resolved { get; set; }

        public Exception? Thrown { get; set; }

        public int Calls { get; set; }
    }

    static RecordsFunction Records(params (string Name, string Json)[] pairs)
    {
        IReadOnlyDictionary<string, JsonNode?> rows = pairs.ToDictionary(pair => pair.Name, pair => JsonNode.Parse(pair.Json), StringComparer.Ordinal);
        return (_, _) => ValueTask.FromResult(rows);
    }

    static WorkflowExecutionRequest Request(WorkflowDefinition definition, string? trigger = null) =>
        new("run", definition, "tester", DateTimeOffset.UnixEpoch,
            trigger is null ? null : new Dictionary<string, string> { ["trigger"] = trigger });

    static DurableWorkflowRuntime Runtime(InMemoryWorkflowStateStore store) => new(store, new InMemoryWorkflowRuntimeAuditSink());

    // Runs the steps; the step named resolving asks for its inputs, every other step succeeds with its entry of outputs.
    static async Task<Seen> ResolveAsync(
        WorkflowDefinition definition, string resolving, Dictionary<string, string>? outputs = null, string? trigger = null,
        RecordsFunction? records = null, CancellationToken ct = default)
    {
        var store = new InMemoryWorkflowStateStore();
        var conditions = new WorkflowConditions(store, null, records);
        var seen = new Seen();
        seen.Snapshot = await Runtime(store).RunAsync(Request(definition, trigger), async (context, token) =>
        {
            if (context.Step.StepId != resolving) return DurableWorkflowNodeResult.Success(outputs?.GetValueOrDefault(context.Step.StepId));
            seen.Calls++;
            try
            {
                seen.Resolved = await conditions.ResolveInputsAsync(context, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                seen.Thrown = ex;
                throw;
            }
            return DurableWorkflowNodeResult.Success();
        }, ct == default ? TestContext.Current.CancellationToken : ct);
        return seen;
    }

    static WorkflowDefinition Reading(Dictionary<string, string> inputs, params string[] before)
    {
        var steps = before.Select(id => new WorkflowStepDefinition(id, id, [])).ToList();
        steps.Add(new WorkflowStepDefinition("mail", "mail", before, Inputs: inputs));
        return new WorkflowDefinition("wf", "v1", "Inputs", steps);
    }

    static WorkflowDefinition Routing(Dictionary<string, string> inputs, params string[] targets) =>
        new("wf", "v1", "Routing",
        [
            new("read", "read", []),
            new("route", "route", ["read"], Inputs: inputs, Kind: WorkflowStepKind.Branch, BranchTargets: targets),
            .. targets.Select(target => new WorkflowStepDefinition(target, target, ["route"])),
        ]);

    static async Task<(DurableWorkflowSnapshot Snapshot, DurableWorkflowNodeResult? Result, List<WorkflowComparison> Trace)> RouteAsync(
        WorkflowDefinition definition, string readOutput, RecordsFunction? records = null, string? trigger = null)
    {
        var store = new InMemoryWorkflowStateStore();
        var conditions = new WorkflowConditions(store, null, records);
        var trace = new List<WorkflowComparison>();
        DurableWorkflowNodeResult? result = null;
        var snapshot = await Runtime(store).RunAsync(Request(definition, trigger), async (context, ct) =>
        {
            if (context.Step.StepId == "read") return DurableWorkflowNodeResult.Success(readOutput);
            if (context.Step.StepId != "route") return DurableWorkflowNodeResult.Success();
            result = await conditions.SelectBranchAsync(context, trace, ct);
            return result;
        }, TestContext.Current.CancellationToken);
        return (snapshot, result, trace);
    }

    [Fact]
    public async Task One_part_alone_keeps_its_type_and_parts_in_text_are_written_out()
    {
        var seen = await ResolveAsync(
            Reading(new() { ["amount"] = "{order.total}", ["to"] = "{order.id}@x.com", ["note"] = "plain", ["line"] = "total {order.total} for {order.id}" }, "order"),
            "mail", new() { ["order"] = """{"id":"A1","total":42}""" });

        seen.Resolved!["amount"].ValueKind.ShouldBe(JsonValueKind.Number);
        seen.Resolved["amount"].GetDecimal().ShouldBe(42m);
        seen.Resolved["to"].GetString().ShouldBe("A1@x.com");
        seen.Resolved["note"].GetString().ShouldBe("plain");
        seen.Resolved["line"].GetString().ShouldBe("total 42 for A1");
    }

    [Fact]
    public async Task Inputs_read_steps_that_are_not_direct_dependencies()
    {
        var definition = new WorkflowDefinition("wf", "v1", "Far",
        [
            new("first", "first", []),
            new("second", "second", ["first"]),
            new("third", "third", ["second"], Inputs: new Dictionary<string, string> { ["a"] = "{first.v}", ["b"] = "{trigger.name}" }),
        ]);

        var seen = await ResolveAsync(definition, "third", new() { ["first"] = """{"v":1}""" }, """{"name":"zed"}""");

        seen.Resolved!["a"].GetDecimal().ShouldBe(1m);
        seen.Resolved["b"].GetString().ShouldBe("zed");
    }

    [Fact]
    public async Task Records_and_trigger_keys_find_a_row()
    {
        var records = Records(("refunds", """[{"id":"o1","amount":60}]"""), ("orderId", "\"o1\""));

        var seen = await ResolveAsync(Reading(new() { ["amount"] = "{refunds[orderId].amount}" }), "mail", records: records);
        var routed = await RouteAsync(
            Routing(new() { ["when.yes"] = "refunds[orderId].amount == 60", ["otherwise"] = "no" }, "yes", "no"), "{}", records);

        seen.Resolved!["amount"].GetDecimal().ShouldBe(60m);
        routed.Snapshot.Nodes["yes"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded, routed.Snapshot.FailureReason);
    }

    [Fact]
    public async Task A_record_key_names_a_field_of_the_row_whose_id_differs()
    {
        var records = Records(("refunds", """[{"id":"r1","orderId":"o9","amount":60}]"""), ("orderId", "\"o9\""));

        var seen = await ResolveAsync(Reading(new() { ["amount"] = "{refunds[orderId].amount}" }), "mail", records: records);

        seen.Resolved!["amount"].GetDecimal().ShouldBe(60m);
    }

    [Fact]
    public async Task ValuesOf_gives_trigger_and_outputs()
    {
        var store = new InMemoryWorkflowStateStore();
        var definition = new WorkflowDefinition("wf", "v1", "Values",
        [
            new("ok", "ok", []),
            new("route", "route", ["ok"], Kind: WorkflowStepKind.Branch, BranchTargets: ["yes", "no"]),
            new("yes", "yes", ["route"]),
            new("no", "no", ["route"]),
            new("wait_owner", "wait_owner", [], Kind: WorkflowStepKind.WaitForSignal),
        ]);
        var runtime = Runtime(store);
        var request = Request(definition, """{"id":7}""");
        Task<DurableWorkflowNodeResult> Handler(DurableWorkflowNodeContext context, CancellationToken ct) => Task.FromResult(context.Step.StepId switch
        {
            "ok" => DurableWorkflowNodeResult.Success("""{"n":1}"""),
            "route" => new DurableWorkflowNodeResult(true, SelectedNextStepId: "yes"),
            _ => DurableWorkflowNodeResult.Success(),
        });
        var ct = TestContext.Current.CancellationToken;
        await runtime.RunAsync(request, Handler, ct);
        await runtime.SignalAsync(request.ExecutionId, "wait_owner", "approve", "owner", ct);
        var snapshot = await runtime.ResumeAsync(request, Handler, ct);

        var values = WorkflowConditions.ValuesOf(snapshot);

        values["trigger"]!["id"]!.GetValue<int>().ShouldBe(7);
        values["ok"]!["n"]!.GetValue<int>().ShouldBe(1);
        values.ContainsKey("no").ShouldBeTrue();
        values["no"].ShouldBeNull();
        values["wait_owner"]!.GetValue<string>().ShouldBe("approve");
    }

    [Fact]
    public async Task A_branch_trace_has_the_condition_that_held()
    {
        var inputs = new Dictionary<string, string> { ["when.a"] = "read.x == 1", ["when.b"] = "read.x == 2", ["when.c"] = "read.x > 0" };

        var routed = await RouteAsync(Routing(inputs, "a", "b", "c"), """{"x":2}""");

        routed.Result!.SelectedNextStepId.ShouldBe("b");
        routed.Trace.ShouldHaveSingleItem().Text.ShouldBe("read.x == 2");
    }

    [Fact]
    public void InputParts_returns_the_inner_texts()
    {
        WorkflowConditions.InputParts("{a} to { b.c }").ShouldBe(["a", " b.c "]);
        WorkflowConditions.InputParts("plain").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_part_with_no_value_names_the_input_and_path()
    {
        var seen = await ResolveAsync(Reading(new() { ["amount"] = "{order.missing}" }, "order"), "mail", new() { ["order"] = """{"id":"A1"}""" });

        var error = seen.Thrown.ShouldBeOfType<WorkflowInputException>();
        error.InputName.ShouldBe("amount");
        error.Path.ShouldBe("order.missing");
        error.Message.ShouldContain("Input 'amount'");
        seen.Snapshot.Nodes["mail"].Status.ShouldBe(DurableWorkflowNodeStatus.Failed);
    }

    [Theory]
    [InlineData("{nothing.here}")]
    [InlineData("{}")]
    [InlineData("{abc}")]
    public async Task An_unreadable_part_is_an_expression_error(string text)
    {
        var seen = await ResolveAsync(Reading(new() { ["amount"] = text }, "order"), "mail", new() { ["order"] = """{"id":"A1"}""" });

        seen.Thrown.ShouldBeOfType<WorkflowExpressionException>();
    }

    [Fact]
    public async Task A_throwing_records_function_fails_the_step()
    {
        var seen = await ResolveAsync(Reading(new() { ["amount"] = "{order.id}" }, "order"), "mail",
            new() { ["order"] = """{"id":"A1"}""" }, records: (_, _) => throw new InvalidOperationException("no rows"));

        seen.Snapshot.Nodes["mail"].Status.ShouldBe(DurableWorkflowNodeStatus.Failed);
        seen.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_bad_condition_traces_nothing()
    {
        var routed = await RouteAsync(Routing(new() { ["when.a"] = "x =", ["otherwise"] = "b" }, "a", "b"), "{}");

        routed.Result!.Succeeded.ShouldBeFalse();
        routed.Trace.ShouldBeEmpty();
    }

    [Fact]
    public async Task When_nothing_holds_the_trace_has_all_that_was_tried()
    {
        var inputs = new Dictionary<string, string> { ["when.b"] = "read.x == 3", ["when.a"] = "read.x == 1", ["otherwise"] = "b" };

        var routed = await RouteAsync(Routing(inputs, "b", "a"), """{"x":2}""");

        routed.Result!.SelectedNextStepId.ShouldBe("b");
        routed.Trace.Select(comparison => comparison.Text).ShouldBe(["read.x == 3", "read.x == 1"]);
    }

    [Fact]
    public async Task A_step_without_inputs_resolves_to_nothing()
    {
        var definition = new WorkflowDefinition("wf", "v1", "None", [new("mail", "mail", [])]);

        var seen = await ResolveAsync(definition, "mail");

        seen.Resolved.ShouldNotBeNull().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_step_id_wins_over_a_record_of_the_same_name()
    {
        var seen = await ResolveAsync(Reading(new() { ["amount"] = "{a}" }, "a"), "mail",
            new() { ["a"] = "\"step\"" }, records: Records(("a", "\"record\"")));

        seen.Resolved!["amount"].GetString().ShouldBe("step");
    }

    [Fact]
    public async Task A_cancelled_records_function_cancels_the_run()
    {
        using var cancel = new CancellationTokenSource();

        var seen = await ResolveAsync(Reading(new() { ["amount"] = "{order.id}" }, "order"), "mail",
            new() { ["order"] = """{"id":"A1"}""" },
            records: (_, token) =>
            {
                cancel.Cancel();
                token.ThrowIfCancellationRequested();
                return ValueTask.FromResult<IReadOnlyDictionary<string, JsonNode?>>(new Dictionary<string, JsonNode?>());
            }, ct: cancel.Token);

        seen.Snapshot.Status.ShouldBe(WorkflowExecutionStatus.Cancelled);
    }

    [Fact]
    public void Validate_accepts_a_record_root_only_when_named()
    {
        var definition = Routing(new() { ["when.yes"] = "rows.count > 0", ["otherwise"] = "no" }, "yes", "no");

        WorkflowConditions.Validate(definition, ["rows"]).ShouldBeEmpty();
        var error = WorkflowConditions.Validate(definition).ShouldHaveSingleItem();
        error.StepId.ShouldBe("route");
        error.Message.ShouldContain("when.yes");
    }

    [Fact]
    public async Task A_part_reads_a_dotted_step()
    {
        var seen = await ResolveAsync(Reading(new() { ["says"] = "{human.check}" }, "human.check"), "mail", new() { ["human.check"] = "done" });

        seen.Resolved!["says"].GetString().ShouldBe("done");
    }

    [Fact]
    public async Task A_record_key_with_a_dot_is_ignored()
    {
        var routed = await RouteAsync(
            Routing(new() { ["when.yes"] = "read.amount == 5", ["otherwise"] = "no" }, "yes", "no"), """{"amount":5}""",
            Records(("read.amount", "999")));

        routed.Snapshot.Nodes["yes"].Status.ShouldBe(DurableWorkflowNodeStatus.Succeeded, routed.Snapshot.FailureReason);
    }
}

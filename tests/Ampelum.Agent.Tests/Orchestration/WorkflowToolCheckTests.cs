using System.Text.Json;
using SignalGrid.Ampelum.Agent.Contracts;
using SignalGrid.Ampelum.Agent.OpenApi;
using SignalGrid.Ampelum.Agent.Orchestration;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.Orchestration;

/// <summary>The static check of a workflow's tool steps against the tool manifests: unknown tool, missing input, undeclared input.</summary>
public sealed class WorkflowToolCheckTests
{
    private const string OrderSchema = """{"type":"object","properties":{"id":{"type":"string"},"expand":{"type":"string"}},"required":["id"]}""";

    private static ToolManifest Tool(string name, string? schema = null) => new()
    {
        Name = name,
        Description = "test tool",
        DangerTier = DangerTier.Safe,
        Reversibility = Reversibility.Reversible,
        ArgsSchema = schema is null ? null : JsonSerializer.Deserialize<JsonElement>(schema),
    };

    private static WorkflowStepDefinition Step(string id, string tool, params string[] inputs) =>
        new(id, tool, [], Inputs: inputs.ToDictionary(name => name, _ => "x"), Kind: WorkflowStepKind.Tool);

    private static WorkflowDefinition Flow(params WorkflowStepDefinition[] steps) => new("wf", "v1", "Check", steps);

    [Fact]
    public void A_known_tool_with_its_required_inputs_passes()
    {
        var definition = Flow(Step("read", "getOrder", "id", "expand"), Step("again", "getOrder", "id"));

        WorkflowToolCheck.Check(definition, [Tool("getOrder", OrderSchema)]).ShouldBeEmpty();
    }

    [Fact]
    public void Manifests_of_an_OpenAPI_source_pass_a_matching_workflow()
    {
        const string document = """
            openapi: 3.0.3
            info: { title: t, version: '1' }
            paths:
              /orders/{id}:
                get:
                  operationId: getOrder
                  parameters:
                    - { name: id, in: path, required: true, schema: { type: string } }
                  responses: { '200': { description: ok } }
                post:
                  operationId: updateOrder
                  parameters:
                    - { name: id, in: path, required: true, schema: { type: string } }
                    - { name: limit, in: query, schema: { type: integer } }
                  requestBody:
                    content:
                      application/json:
                        schema:
                          type: object
                          required: [item]
                          properties:
                            item: { type: string }
                            note: { type: string }
                  responses: { '200': { description: ok } }
            """;
        var manifests = new OpenApiToolSource(OpenApiToolSource.Read("shop.yaml", document)).Manifests;

        var matching = Flow(Step("read", "getOrder", "id"), Step("write", "updateOrder", "id", "item", "note", "limit"), Step("minimal", "updateOrder", "id", "item"));
        var faulty = Flow(Step("write", "updateOrder", "id", "bogus"));

        WorkflowToolCheck.Check(matching, manifests).ShouldBeEmpty();
        WorkflowToolCheck.Check(faulty, manifests).Select(e => (e.StepId, e.Kind))
            .ShouldBe([("write", WorkflowToolErrorKind.MissingInput), ("write", WorkflowToolErrorKind.UnknownInput)]);
    }

    [Fact]
    public void An_unknown_tool_is_one_error_and_no_input_errors()
    {
        var definition = Flow(Step("lookup", "ghostTool", "anything", "more"));

        var error = WorkflowToolCheck.Check(definition, [Tool("getOrder", OrderSchema)]).ShouldHaveSingleItem();

        error.StepId.ShouldBe("lookup");
        error.Kind.ShouldBe(WorkflowToolErrorKind.UnknownTool);
        error.Message.ShouldContain("lookup");
        error.Message.ShouldContain("ghostTool");
    }

    [Fact]
    public void A_missing_required_input_is_reported()
    {
        const string schema = """{"type":"object","properties":{"id":{"type":"string"},"limit":{"type":"integer"}},"required":["id","limit"]}""";

        var errors = WorkflowToolCheck.Check(Flow(Step("read", "listOrders", "id")), [Tool("listOrders", schema)]);

        var error = errors.ShouldHaveSingleItem();
        error.StepId.ShouldBe("read");
        error.Kind.ShouldBe(WorkflowToolErrorKind.MissingInput);
        error.Message.ShouldContain("read");
        error.Message.ShouldContain("listOrders");
        error.Message.ShouldContain("limit");
    }

    [Fact]
    public void A_missing_required_body_field_is_reported()
    {
        const string schema = """{"type":"object","properties":{"item":{"type":"string"},"note":{"type":"string"}},"required":["item"]}""";

        var error = WorkflowToolCheck.Check(Flow(Step("create", "createOrder", "note")), [Tool("createOrder", schema)]).ShouldHaveSingleItem();

        error.StepId.ShouldBe("create");
        error.Kind.ShouldBe(WorkflowToolErrorKind.MissingInput);
        error.Message.ShouldContain("item");
    }

    [Fact]
    public void An_undeclared_input_is_reported()
    {
        var error = WorkflowToolCheck.Check(Flow(Step("read", "getOrder", "id", "colour")), [Tool("getOrder", OrderSchema)]).ShouldHaveSingleItem();

        error.StepId.ShouldBe("read");
        error.Kind.ShouldBe(WorkflowToolErrorKind.UnknownInput);
        error.Message.ShouldContain("read");
        error.Message.ShouldContain("getOrder");
        error.Message.ShouldContain("colour");
    }

    [Fact]
    public void Faults_come_in_step_order_then_missing_then_unknown_each_in_ordinal_order()
    {
        const string schema = """{"type":"object","properties":{"alpha":{},"beta":{},"gamma":{}},"required":["gamma","alpha"]}""";
        var definition = Flow(
            Step("first", "wide", "beta", "yankee", "Zulu"),
            Step("second", "ghostTool"),
            Step("third", "wide", "alpha", "gamma", "extra"));

        var errors = WorkflowToolCheck.Check(definition, [Tool("wide", schema)]);

        errors.Select(e => (e.StepId, e.Kind)).ShouldBe(
        [
            ("first", WorkflowToolErrorKind.MissingInput),
            ("first", WorkflowToolErrorKind.MissingInput),
            ("first", WorkflowToolErrorKind.UnknownInput),
            ("first", WorkflowToolErrorKind.UnknownInput),
            ("second", WorkflowToolErrorKind.UnknownTool),
            ("third", WorkflowToolErrorKind.UnknownInput),
        ]);
        errors[0].Message.ShouldContain("alpha");
        errors[1].Message.ShouldContain("gamma");
        errors[2].Message.ShouldContain("Zulu");
        errors[3].Message.ShouldContain("yankee");
        errors[5].Message.ShouldContain("extra");
    }

    [Fact]
    public void An_ignored_input_is_skipped_for_unknown_and_for_missing()
    {
        var undeclared = Tool("send", """{"type":"object","properties":{"id":{}},"required":["id"]}""");
        var required = Tool("notify", """{"type":"object","properties":{"id":{},"signal":{}},"required":["id","signal"]}""");
        var definition = Flow(Step("one", "send", "id", "signal"), Step("two", "notify", "id"));
        var tools = new[] { undeclared, required };

        WorkflowToolCheck.Check(definition, tools).Select(e => (e.StepId, e.Kind)).ShouldBe(
        [
            ("one", WorkflowToolErrorKind.UnknownInput),
            ("two", WorkflowToolErrorKind.MissingInput),
        ]);
        WorkflowToolCheck.Check(definition, tools, ["signal"]).ShouldBeEmpty();
        WorkflowToolCheck.Check(definition, tools, new HashSet<string> { "other" }).Count.ShouldBe(2);
    }

    [Fact]
    public void A_tool_without_a_schema_is_checked_by_name_only()
    {
        var manifests = new[]
        {
            Tool("none"),
            Tool("undefinedSchema") with { ArgsSchema = default(JsonElement) },
            Tool("nullSchema", "null"),
            Tool("noProperties", """{"type":"object"}"""),
        };
        var definition = Flow(
            Step("a", "none", "anything"),
            Step("b", "undefinedSchema", "anything"),
            Step("c", "nullSchema", "anything", "more"),
            Step("d", "noProperties", "anything"),
            Step("e", "ghostTool", "anything"));

        var error = WorkflowToolCheck.Check(definition, manifests).ShouldHaveSingleItem();

        error.StepId.ShouldBe("e");
        error.Kind.ShouldBe(WorkflowToolErrorKind.UnknownTool);
    }

    [Fact]
    public void Steps_that_are_not_tool_steps_are_not_checked()
    {
        var inputs = new Dictionary<string, string> { ["when.a"] = "trigger.x == 1", ["signal"] = "go", ["until"] = "2030-01-01T00:00:00Z" };
        var definition = Flow(
            new WorkflowStepDefinition("route", "route", [], Inputs: inputs, Kind: WorkflowStepKind.Branch, BranchTargets: ["a"]),
            new WorkflowStepDefinition("pause", "pause", [], Inputs: inputs, Kind: WorkflowStepKind.Wait),
            new WorkflowStepDefinition("hear", "hear", [], Inputs: inputs, Kind: WorkflowStepKind.WaitForSignal),
            new WorkflowStepDefinition("later", "later", [], Inputs: inputs, Kind: WorkflowStepKind.Timer),
            Step("call", "ghostTool"));

        var error = WorkflowToolCheck.Check(definition, []).ShouldHaveSingleItem();

        error.StepId.ShouldBe("call");
        error.Kind.ShouldBe(WorkflowToolErrorKind.UnknownTool);
    }

    [Fact]
    public void A_step_without_inputs_reports_each_required_one()
    {
        const string schema = """{"type":"object","properties":{"bravo":{},"alpha":{},"charlie":{}},"required":["bravo","alpha"]}""";
        var noInputs = new WorkflowStepDefinition("call", "needs", [], Inputs: null, Kind: WorkflowStepKind.Tool);
        var noneRequired = new WorkflowStepDefinition("free", "optional", [], Inputs: null, Kind: WorkflowStepKind.Tool);
        var tools = new[] { Tool("needs", schema), Tool("optional", """{"type":"object","properties":{"a":{}}}""") };

        var errors = WorkflowToolCheck.Check(Flow(noInputs, noneRequired), tools);

        errors.Select(e => (e.StepId, e.Kind)).ShouldBe([("call", WorkflowToolErrorKind.MissingInput), ("call", WorkflowToolErrorKind.MissingInput)]);
        errors[0].Message.ShouldContain("alpha");
        errors[1].Message.ShouldContain("bravo");
    }

    [Fact]
    public void Input_names_are_case_sensitive()
    {
        var errors = WorkflowToolCheck.Check(Flow(Step("read", "getOrder", "Id")), [Tool("getOrder", """{"type":"object","properties":{"id":{}},"required":["id"]}""")]);

        errors.Select(e => e.Kind).ShouldBe([WorkflowToolErrorKind.MissingInput, WorkflowToolErrorKind.UnknownInput]);
        errors[0].Message.ShouldContain("id");
        errors[1].Message.ShouldContain("Id");
    }

    [Fact]
    public void A_tool_listed_twice_uses_the_first_manifest()
    {
        var first = Tool("dup", """{"type":"object","properties":{"first":{}},"required":["first"]}""");
        var second = Tool("dup", """{"type":"object","properties":{"second":{}},"required":["second"]}""");
        var definition = Flow(Step("one", "dup", "first"), Step("two", "dup", "second"));

        var errors = WorkflowToolCheck.Check(definition, [first, second]);

        errors.Select(e => (e.StepId, e.Kind)).ShouldBe(
        [
            ("two", WorkflowToolErrorKind.MissingInput),
            ("two", WorkflowToolErrorKind.UnknownInput),
        ]);
    }

    [Fact]
    public void An_empty_workflow_or_an_empty_tool_list()
    {
        var branch = new WorkflowStepDefinition("route", "route", [], Kind: WorkflowStepKind.Branch, BranchTargets: ["a"]);

        WorkflowToolCheck.Check(Flow(), []).ShouldBeEmpty();
        WorkflowToolCheck.Check(Flow(), [Tool("getOrder", OrderSchema)]).ShouldBeEmpty();
        var errors = WorkflowToolCheck.Check(Flow(Step("one", "getOrder", "id"), branch, Step("two", "createOrder")), []);

        errors.Select(e => (e.StepId, e.Kind)).ShouldBe([("one", WorkflowToolErrorKind.UnknownTool), ("two", WorkflowToolErrorKind.UnknownTool)]);
    }

    [Fact]
    public void A_malformed_schema_is_read_leniently_and_never_throws()
    {
        var manifests = new[]
        {
            Tool("undeclaredRequired", """{"type":"object","properties":{"a":{}},"required":["a","ghost"]}"""),
            Tool("requiredIsText", """{"type":"object","properties":{"a":{}},"required":"a"}"""),
            Tool("requiredHasJunk", """{"type":"object","properties":{"pivot":{}},"required":[5,null,"pivot"]}"""),
            Tool("propertiesIsList", """{"type":"object","properties":[1,2]}"""),
            Tool("propertiesIsText", """{"type":"object","properties":"a"}"""),
            Tool("rootIsList", "[1,2]"),
            Tool("rootIsText", "\"a\""),
            Tool("rootIsNumber", "5"),
        };
        var definition = Flow(
            Step("s1", "undeclaredRequired", "a"),
            Step("s2", "requiredIsText"),
            Step("s3", "requiredHasJunk"),
            Step("s4", "propertiesIsList", "x"),
            Step("s5", "propertiesIsText", "x"),
            Step("s6", "rootIsList", "x"),
            Step("s7", "rootIsText", "x"),
            Step("s8", "rootIsNumber", "x"));

        var errors = Should.NotThrow(() => WorkflowToolCheck.Check(definition, manifests));

        errors.Where(e => e.StepId is "s1" or "s2" or "s3").Select(e => (e.StepId, e.Kind)).ShouldBe(
        [
            ("s1", WorkflowToolErrorKind.MissingInput),
            ("s3", WorkflowToolErrorKind.MissingInput),
        ]);
        errors.First(e => e.StepId == "s1").Message.ShouldContain("ghost");
        errors.First(e => e.StepId == "s3").Message.ShouldContain("pivot");
    }

    [Fact]
    public void Null_arguments_throw()
    {
        var definition = Flow(Step("read", "getOrder", "id"));

        Should.Throw<ArgumentNullException>(() => WorkflowToolCheck.Check(null!, [])).ParamName.ShouldBe("definition");
        Should.Throw<ArgumentNullException>(() => WorkflowToolCheck.Check(definition, null!)).ParamName.ShouldBe("tools");
    }
}

using System.Text.Json.Nodes;
using SignalGrid.Ampelum.Agent.OpenApi;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.OpenApi;

/// <summary>The in-memory OpenAPI simulator: rows per resource, one answer per call, the status mapping to a tool result.</summary>
public sealed partial class OpenApiSimulatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);

    private static readonly JsonObject OrderSchema = Json(
        """
        {"type":"object","properties":{
          "id":{"type":"string"},
          "item":{"type":"string"},
          "qty":{"type":"integer"},
          "status":{"type":"string","enum":["new","paid"]},
          "placedOn":{"type":"string","format":"date"}}}
        """);

    private static readonly JsonObject BoxList = Json(
        """{"type":"object","properties":{"items":{"type":"array","items":{"type":"object"}}}}""");

    private static readonly JsonObject TagList = Json("""{"type":"array","items":{"type":"object"}}""");

    // Five resources: orders, boxes, tags, parts, notes.
    private static readonly IReadOnlyList<OpenApiToolOperation> Shop =
    [
        Op("createOrder", "POST", "/orders", OrderSchema),
        Op("listOrders", "GET", "/orders"),
        Op("getOrder", "GET", "/orders/{id}", OrderSchema),
        Op("updateOrder", "PATCH", "/orders/{id}"),
        Op("replaceOrder", "PUT", "/orders/{id}"),
        Op("deleteOrder", "DELETE", "/orders/{id}"),
        Op("patchOrders", "PATCH", "/orders"),
        Op("putOrders", "PUT", "/orders"),
        Op("deleteOrders", "DELETE", "/orders"),
        Op("headOrders", "HEAD", "/orders"),
        Op("listBoxes", "GET", "/boxes", BoxList),
        Op("listTags", "GET", "/orders/{orderId}/tags", TagList),
        Op("getPart", "GET", "/parts/{sku}"),
        Op("createNote", "POST", "/notes"),
    ];

    private static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    // The path parameters are the {names} of the path.
    private static OpenApiToolOperation Op(string id, string method, string path, JsonObject? response = null) =>
        new(
            "shop",
            id,
            method,
            path,
            [.. path.Split('/').Where(s => s.StartsWith('{')).Select(s => new OpenApiToolParameter(s.Trim('{', '}'), "path", true, "string"))],
            null,
            response,
            null);

    private static OpenApiSimulator Sim(string? given = null, OpenApiSimulatorOptions? options = null) =>
        new(Shop, given is null ? null : Json(given), options);

    private static Task<SimulatedResponse> Call(OpenApiSimulator sim, string operationId, string args = "{}", string? key = null) =>
        sim.CallAsync(operationId, Json(args), key, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Post_answers_201_with_the_schema_properties()
    {
        var sim = Sim();

        var answer = await Call(sim, "createOrder", """{"item":"pen"}""");

        answer.Status.ShouldBe(201);
        answer.IsSuccess.ShouldBeTrue();
        answer.Fault.ShouldBeNull();
        var body = answer.Body.ShouldBeOfType<JsonObject>();
        var seed = OpenApiSeed.Record(OrderSchema, OpenApiSimulator.ResponseSeed, 1);
        body.Select(p => p.Key).ShouldBe(seed.Select(p => p.Key), ignoreOrder: true);
        body["id"]!.GetValue<string>().ShouldBe("orders-1");
        body["item"]!.GetValue<string>().ShouldBe("pen");
        foreach (var name in new[] { "qty", "status", "placedOn" })
        {
            body[name]!.ToJsonString().ShouldBe(seed[name]!.ToJsonString());
        }

        sim.Resources["orders"].Single()!["id"]!.GetValue<string>().ShouldBe("orders-1");
        var result = answer.ToToolResult("createOrder", Now);
        result.Success.ShouldBeTrue();
        result.Retryable.ShouldBeFalse();
        result.ToolName.ShouldBe("createOrder");
        result.ExecutedAt.ShouldBe(Now);
        result.Output.ShouldBe(body.ToJsonString());
    }

    [Fact]
    public async Task Get_reads_one_row_and_lists_all()
    {
        var sim = Sim("""{"orders":[{"id":"o1","item":"pen"},{"id":"o2","item":"ink"}]}""");

        var one = await Call(sim, "getOrder", """{"id":"o2"}""");
        var all = await Call(sim, "listOrders");

        one.Status.ShouldBe(200);
        one.Body.ShouldBeOfType<JsonObject>()["item"]!.GetValue<string>().ShouldBe("ink");
        all.Status.ShouldBe(200);
        all.Body.ShouldBeOfType<JsonArray>().Select(row => (string?)row!["id"]).ShouldBe(["o1", "o2"]);
    }

    [Fact]
    public async Task Patch_merges_and_put_replaces_keeping_the_id()
    {
        var sim = Sim("""{"orders":[{"id":"o1","item":"pen","qty":3}]}""");

        var patched = await Call(sim, "updateOrder", """{"id":"o1","qty":5}""");

        patched.Status.ShouldBe(200);
        patched.Body.ShouldBeOfType<JsonObject>().ToJsonString().ShouldBe("""{"id":"o1","item":"pen","qty":5}""");
        sim.Resources["orders"].Single()!.ToJsonString().ShouldBe("""{"id":"o1","item":"pen","qty":5}""");

        var replaced = await Call(sim, "replaceOrder", """{"id":"o1","item":"ink"}""");

        replaced.Status.ShouldBe(200);
        replaced.Body.ShouldBeOfType<JsonObject>().ToJsonString().ShouldBe("""{"id":"o1","item":"ink"}""");
        sim.Resources["orders"].Single()!.ToJsonString().ShouldBe("""{"id":"o1","item":"ink"}""");
    }

    [Fact]
    public async Task Delete_removes_and_answers_the_row()
    {
        var sim = Sim("""{"orders":[{"id":"o1","item":"pen"},{"id":"o2","item":"ink"}]}""");

        var answer = await Call(sim, "deleteOrder", """{"id":"o1"}""");

        answer.Status.ShouldBe(200);
        answer.Body.ShouldBeOfType<JsonObject>()["item"]!.GetValue<string>().ShouldBe("pen");
        sim.Resources["orders"].Select(row => (string?)row!["id"]).ShouldBe(["o2"]);
    }

    [Fact]
    public void Malformed_answer_is_a_retryable_failure()
    {
        // A 200 whose body is text, not a JSON object or array, is a failed result that is worth a retry.
        var answer = new SimulatedResponse(200, JsonValue.Create("{not json"), null) { Fault = "malformed" };

        var result = answer.ToToolResult("createOrder", Now);

        result.Success.ShouldBeFalse();
        result.Retryable.ShouldBeTrue();
        result.Output.ShouldBeNull();
        result.Error.ShouldNotBeNullOrWhiteSpace();
        result.ToolName.ShouldBe("createOrder");
    }

    [Fact]
    public void Status_429_500_504_are_retryable()
    {
        foreach (var status in new[] { 429, 500, 504 })
        {
            var result = new SimulatedResponse(status, null, "try later").ToToolResult("getOrder", Now);

            result.Success.ShouldBeFalse();
            result.Retryable.ShouldBeTrue();
            result.Error!.ShouldContain($"{status}");
        }
    }

    [Fact]
    public void Other_4xx_is_final()
    {
        foreach (var status in new[] { 400, 404, 409 })
        {
            var result = new SimulatedResponse(status, null, "no").ToToolResult("getOrder", Now);

            result.Success.ShouldBeFalse();
            result.Retryable.ShouldBeFalse();
            result.Error!.ShouldContain($"{status}");
        }
    }

    [Fact]
    public async Task Unknown_operation_is_404()
    {
        var sim = Sim();

        var answer = await Call(sim, "nope");

        answer.Status.ShouldBe(404);
        answer.Body.ShouldBeNull();
        answer.Error!.ShouldContain("nope");
        answer.Fault.ShouldBeNull();
    }

    [Fact]
    public async Task Missing_row_is_404()
    {
        var sim = Sim("""{"orders":[{"id":"o1","item":"pen"}]}""");

        foreach (var operation in new[] { "getOrder", "updateOrder", "deleteOrder" })
        {
            var answer = await Call(sim, operation, """{"id":"zz"}""");

            answer.Status.ShouldBe(404);
            answer.Body.ShouldBeNull();
        }

        sim.Resources["orders"].Single()!.ToJsonString().ShouldBe("""{"id":"o1","item":"pen"}""");
    }

    [Fact]
    public async Task Write_without_path_parameter_is_404()
    {
        var sim = Sim("""{"orders":[{"id":"o1","item":"pen"}]}""");

        foreach (var operation in new[] { "patchOrders", "putOrders", "deleteOrders" })
        {
            var answer = await Call(sim, operation, """{"id":"o1","item":"ink"}""");

            answer.Status.ShouldBe(404);
        }

        sim.Resources["orders"].Single()!.ToJsonString().ShouldBe("""{"id":"o1","item":"pen"}""");
    }

    [Fact]
    public async Task Unsupported_method_is_405()
    {
        var sim = Sim();

        var answer = await Call(sim, "headOrders");

        answer.Status.ShouldBe(405);
        answer.Body.ShouldBeNull();
        answer.Error!.ShouldContain("HEAD");
    }

    [Fact]
    public async Task Before_write_refusal_changes_nothing()
    {
        var seen = new List<string>();
        var options = new OpenApiSimulatorOptions
        {
            BeforeWrite = (operation, _, rows) =>
            {
                seen.Add($"{operation.Id}:{rows.Count}");
                return new SimulatedResponse(409, null, "refused");
            },
        };
        var sim = Sim("""{"orders":[{"id":"o1","item":"pen"}]}""", options);

        var created = await Call(sim, "createOrder", """{"item":"ink"}""");
        var changed = await Call(sim, "updateOrder", """{"id":"o1","item":"ink"}""");
        var replaced = await Call(sim, "replaceOrder", """{"id":"o1","item":"ink"}""");
        var removed = await Call(sim, "deleteOrder", """{"id":"o1"}""");
        var missing = await Call(sim, "updateOrder", """{"id":"zz"}""");
        var read = await Call(sim, "getOrder", """{"id":"o1"}""");

        new[] { created, changed, replaced, removed, missing }.Select(answer => answer.Status).ShouldBe([409, 409, 409, 409, 409]);
        created.Error.ShouldBe("refused");
        seen.ShouldBe(["createOrder:1", "updateOrder:1", "replaceOrder:1", "deleteOrder:1", "updateOrder:1"]);
        read.Status.ShouldBe(200);
        sim.Resources["orders"].Single()!.ToJsonString().ShouldBe("""{"id":"o1","item":"pen"}""");
    }

    [Fact]
    public void Bad_fault_kind_throws()
    {
        var options = new OpenApiSimulatorOptions { Faults = [new SimulatedFault("createOrder", "explode", 1)] };

        var thrown = Should.Throw<ArgumentException>(() => new OpenApiSimulator(Shop, null, options));

        thrown.Message.ShouldContain("explode");
    }

    [Fact]
    public void Given_that_is_not_an_array_throws()
    {
        var given = Json("""{"orders":{"id":"o1"}}""");

        var thrown = Should.Throw<ArgumentException>(() => new OpenApiSimulator(Shop, given));

        thrown.Message.ShouldContain("orders");
    }

    [Fact]
    public async Task Null_arguments_throw()
    {
        var sim = Sim();

        Should.Throw<ArgumentNullException>(() => new OpenApiSimulator(null!));
        await Should.ThrowAsync<ArgumentNullException>(
            () => sim.CallAsync(null!, new JsonObject(), null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task List_filters_only_by_row_fields()
    {
        var sim = Sim(
            """{"orders":[{"id":"o1","item":"pen","status":"new"},{"id":"o2","item":"ink","status":"paid"},{"id":"o3","item":"pen","status":"paid"}]}""");

        var byItem = await Call(sim, "listOrders", """{"item":"pen"}""");
        var byBoth = await Call(sim, "listOrders", """{"item":"pen","status":"paid"}""");
        var paging = await Call(sim, "listOrders", """{"limit":5,"sort":"item"}""");
        var mixed = await Call(sim, "listOrders", """{"item":"pen","limit":5}""");

        Ids(byItem).ShouldBe(["o1", "o3"]);
        Ids(byBoth).ShouldBe(["o3"]);
        Ids(paging).ShouldBe(["o1", "o2", "o3"]);
        Ids(mixed).ShouldBe(["o1", "o3"]);
    }

    [Fact]
    public async Task List_keeps_the_wrapper_shape()
    {
        var sim = Sim("""{"boxes":[{"id":"b1"},{"id":"b2"}]}""");

        var all = await Call(sim, "listBoxes");
        var one = await Call(sim, "listBoxes", """{"id":"b2"}""");

        all.Body.ShouldBeOfType<JsonObject>()["items"].ShouldBeOfType<JsonArray>().Count.ShouldBe(2);
        one.Body.ShouldBeOfType<JsonObject>()["items"].ShouldBeOfType<JsonArray>().Single()!["id"]!.GetValue<string>().ShouldBe("b2");
    }

    [Fact]
    public async Task Get_with_array_answer_lists()
    {
        // listTags has a path parameter, but its 2xx schema is an array: the call lists, it does not read one row.
        var sim = Sim("""{"tags":[{"id":"t1","orderId":"o1"},{"id":"t2","orderId":"o2"}]}""");

        var answer = await Call(sim, "listTags", """{"orderId":"o2"}""");

        answer.Status.ShouldBe(200);
        Ids(answer).ShouldBe(["t2"]);
    }

    [Fact]
    public void Every_resource_exists_empty_at_start()
    {
        var sim = Sim();

        sim.State.Select(p => p.Key).Order().ShouldBe(["boxes", "notes", "orders", "parts", "tags"]);
        foreach (var resource in new[] { "boxes", "notes", "orders", "parts", "tags" })
        {
            sim.State[resource].ShouldBeOfType<JsonArray>().Count.ShouldBe(0);
            sim.Resources[resource].Count.ShouldBe(0);
        }
    }

    [Fact]
    public void Resource_of_the_path()
    {
        OpenApiSimulator.ResourceOf(Op("a", "GET", "/groups/{team}/members")).ShouldBe("members");
        OpenApiSimulator.ResourceOf(Op("b", "GET", "/orders/{id}")).ShouldBe("orders");
        OpenApiSimulator.ResourceOf(Op("c", "GET", "/orders/{id}/tags")).ShouldBe("tags");
        OpenApiSimulator.ResourceOf(Op("d", "GET", "/")).ShouldBe("root");
        OpenApiSimulator.ResourceOf(Op("e", "GET", "/{id}")).ShouldBe("root");
    }

    [Fact]
    public async Task Row_is_the_body_without_a_response_schema()
    {
        var sim = Sim();

        var answer = await Call(sim, "createNote", """{"text":"hi"}""");

        answer.Status.ShouldBe(201);
        answer.Body.ShouldBeOfType<JsonObject>().ToJsonString().ShouldBe("""{"text":"hi","id":"notes-1"}""");
        sim.Resources["notes"].Single()!.ToJsonString().ShouldBe("""{"text":"hi","id":"notes-1"}""");
    }

    [Fact]
    public async Task Put_ignores_an_id_argument()
    {
        // The id argument finds the row ("7" equals 7) but is not written: the row keeps its own id, a number.
        var sim = Sim("""{"orders":[{"id":7,"item":"pen"}]}""");

        var answer = await Call(sim, "replaceOrder", """{"id":"7","item":"ink"}""");

        answer.Status.ShouldBe(200);
        answer.Body.ShouldBeOfType<JsonObject>().ToJsonString().ShouldBe("""{"id":7,"item":"ink"}""");
        sim.Resources["orders"].Single()!.ToJsonString().ShouldBe("""{"id":7,"item":"ink"}""");
    }

    [Fact]
    public async Task Get_finds_a_row_by_a_path_parameter_not_named_id()
    {
        var sim = Sim("""{"parts":[{"id":"p1","sku":"A-1"},{"id":"p2","sku":"B-2"}]}""");

        var answer = await Call(sim, "getPart", """{"sku":"B-2"}""");

        answer.Status.ShouldBe(200);
        answer.Body.ShouldBeOfType<JsonObject>()["id"]!.GetValue<string>().ShouldBe("p2");
    }

    private static IEnumerable<string?> Ids(SimulatedResponse answer) =>
        answer.Body.ShouldBeOfType<JsonArray>().Select(row => (string?)row!["id"]);
}

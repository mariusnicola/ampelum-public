using System.Text.Json.Nodes;
using SignalGrid.Ampelum.Agent.OpenApi;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.OpenApi;

/// <summary>Reading OpenAPI 3 documents into operations: references expanded, errors naming the file, limits.</summary>
public sealed class OpenApiReadTests : IDisposable
{
    private const string Head = "openapi: 3.0.3\ninfo: { title: t, version: '1' }\n";
    private const string Ping = "paths:\n  /pings:\n    get:\n      operationId: pings.list\n      responses: { '200': { description: ok } }\n";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "openapi-read-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Nested(int depth) => new string('[', depth) + new string(']', depth);

    private static string FanOut(int levels) => Head + "paths: {}\ncomponents:\n  schemas:\n"
        + string.Concat(Enumerable.Range(0, levels).Select(i =>
            $"    S{i}: {{ type: object, properties: {{ a: {{ $ref: '#/components/schemas/S{i + 1}' }}, b: {{ $ref: '#/components/schemas/S{i + 1}' }} }} }}\n"))
        + $"    S{levels}: {{ type: string }}\n";

    private static string Copied(int characters, int times) => Head + Ping
        + $"x-big: '{new string('x', characters)}'\n"
        + "x-use:\n" + string.Concat(Enumerable.Repeat("  - { $ref: '#/x-big' }\n", times));

    private string Write(string file, string text)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, file);
        File.WriteAllText(path, text);
        return path;
    }

    private const string Shop = Head + """
        paths:
          /orders/{id}:
            get:
              operationId: getOrder
              description: Fetch one order.
              parameters:
                - { name: id, in: path, required: true, schema: { type: string } }
                - { name: verbose, in: query, schema: { type: boolean } }
              responses:
                '404': { description: none }
                '200':
                  description: ok
                  content:
                    application/json:
                      schema: { $ref: '#/components/schemas/Order' }
          /orders:
            post:
              operationId: createOrder
              requestBody:
                content:
                  application/json:
                    schema:
                      allOf:
                        - { $ref: '#/components/schemas/Order' }
                        - { type: object, properties: { note: { type: string } } }
              responses: { '201': { description: created } }
        components:
          schemas:
            Id: { type: string }
            Order:
              type: object
              properties:
                id: { $ref: '#/components/schemas/Id' }
                amount: { type: number }
        """;

    [Fact]
    public void Reads_operations_with_inlined_schemas()
    {
        var ops = OpenApiToolSource.Read("shop.yaml", Shop);

        ops.Select(o => o.Id).ShouldBe(["createOrder", "getOrder"]);
        ops.ShouldAllBe(o => o.System == "shop");

        var create = ops[0];
        create.Method.ShouldBe("POST");
        create.Path.ShouldBe("/orders");
        create.Parameters.ShouldBeEmpty();
        create.ResponseSchema.ShouldBeNull();
        create.Description.ShouldBeNull();
        var body = create.RequestSchema!;
        body["type"]!.GetValue<string>().ShouldBe("object");
        ((JsonObject)body["properties"]!).Select(p => p.Key).Order().ShouldBe(["amount", "id", "note"]);
        body["properties"]!["id"]!["type"]!.GetValue<string>().ShouldBe("string");
        body.ToJsonString().ShouldNotContain("allOf");
        body.ToJsonString().ShouldNotContain("$ref");

        var get = ops[1];
        get.Method.ShouldBe("GET");
        get.Path.ShouldBe("/orders/{id}");
        get.Description.ShouldBe("Fetch one order.");
        get.RequestSchema.ShouldBeNull();
        get.Parameters.ShouldBe([
            new OpenApiToolParameter("id", "path", true, "string"),
            new OpenApiToolParameter("verbose", "query", false, "boolean")]);
        get.ResponseSchema!["properties"]!["amount"]!["type"]!.GetValue<string>().ShouldBe("number");
    }

    [Fact]
    public void A_31_document_with_a_root_path_and_a_type_list_is_read()
    {
        var ops = OpenApiToolSource.Read("v31.yaml", """
            openapi: 3.1.0
            info: { title: t, version: '1' }
            paths:
              /:
                get:
                  operationId: root.get
                  parameters:
                    - { name: q, in: query, schema: { type: [string, 'null'] } }
                    - { name: n, in: query, schema: { type: ['null', integer] } }
                  responses: { '200': { description: ok } }
            """);

        ops.Single().Path.ShouldBe("/");
        ops.Single().Parameters.Select(p => p.Type).ShouldBe(["string", "integer"]);
    }

    [Theory]
    [InlineData("- a\n- b\n", "not a mapping")]
    [InlineData("", "no YAML document")]
    [InlineData("swagger: '2.0'\ninfo: { title: t, version: '1' }\npaths: {}\n", "only OpenAPI 3 is read")]
    [InlineData("openapi: 3.0.3\npaths: {}\n", "not a valid OpenAPI document")]
    [InlineData(Head + "paths:\n  /a: 1\n", "path /a is not a mapping")]
    [InlineData(Head + "paths:\n  /p:\n    get:\n      responses: { '200': { description: ok } }\n", "has no operationId")]
    [InlineData(Head + "paths:\n  /p:\n    get:\n      operationId: x\n      parameters: [ { in: query } ]\n      responses: { '200': { description: ok } }\n", "parameter has no name")]
    [InlineData(Head + "paths:\n  /p:\n    get:\n      operationId: x\n      parameters: [ { name: a } ]\n      responses: { '200': { description: ok } }\n", "parameter has no in")]
    [InlineData(Head + Ping + "x-a: &a [x]\nx-b: *a\n", "anchors")]
    [InlineData(Head + Ping + "x-a: &a [ *a ]\n", "anchors")]
    [InlineData(Head + "paths: {}\nx-a: { $ref: '#/nope' }\n", "does not resolve")]
    [InlineData(Head + "paths: {}\nA: { $ref: '#/B' }\nB: { $ref: '#/A' }\n", "itself")]
    public void Bad_documents_name_the_file_and_reason(string text, string reason)
    {
        var ex = Should.Throw<InvalidDataException>(() => OpenApiToolSource.Read("bad.yaml", text));

        ex.Message.ShouldStartWith("bad.yaml: ");
        ex.Message.ShouldContain(reason);
    }

    [Fact]
    public void Bad_syntax_names_the_file_and_keeps_the_yaml_error()
    {
        var ex = Should.Throw<InvalidDataException>(() => OpenApiToolSource.Read("bad.yaml", "openapi: ["));

        ex.Message.ShouldStartWith("bad.yaml: ");
        ex.InnerException.ShouldBeAssignableTo<YamlDotNet.Core.YamlException>();
    }

    [Fact]
    public void Nesting_over_64_and_a_chain_of_bare_references_are_refused()
    {
        var chain = Head + "paths: {}\ncomponents:\n  schemas:\n"
            + string.Concat(Enumerable.Range(0, 100).Select(i => $"    S{i}: {{ $ref: '#/components/schemas/S{i + 1}' }}\n"))
            + "    S100: { type: string }\n";

        Should.Throw<InvalidDataException>(() => OpenApiToolSource.Read("a.yaml", Head + Ping + "x-a: " + Nested(100000) + "\n"))
            .Message.ShouldContain("64");
        Should.Throw<InvalidDataException>(() => OpenApiToolSource.Read("a.yaml", chain))
            .Message.ShouldContain("chain of more than 64");
    }

    [Theory]
    [InlineData(63, true)]
    [InlineData(64, false)]
    public void A_document_may_nest_64_levels(int lists, bool taken)
    {
        // The mapping around the lists is the first level.
        var text = Head + Ping + "x-a: " + Nested(lists) + "\n";

        if (taken)
        {
            OpenApiToolSource.Read("a.yaml", text).Count.ShouldBe(1);
        }
        else
        {
            Should.Throw<InvalidDataException>(() => OpenApiToolSource.Read("a.yaml", text)).Message.ShouldContain("64");
        }
    }

    [Fact]
    public void Recursive_schema_expands_once()
    {
        var ops = OpenApiToolSource.Read("tree.yaml", Head + """
            paths:
              /nodes:
                post:
                  operationId: addNode
                  requestBody:
                    content:
                      application/json:
                        schema: { $ref: '#/components/schemas/Node' }
                  responses: { '201': { description: created } }
            components:
              schemas:
                Node:
                  type: object
                  properties:
                    name: { type: string }
                    child: { $ref: '#/components/schemas/Node' }
                    children: { type: array, items: { $ref: '#/components/schemas/Node' } }
            """);

        var schema = ops.Single().RequestSchema!;
        var child = schema["properties"]!["child"]!;
        child["type"]!.GetValue<string>().ShouldBe("object");
        ((JsonObject)child).ContainsKey("properties").ShouldBeFalse();
        schema["properties"]!["children"]!["items"]!["type"]!.GetValue<string>().ShouldBe("object");
        ((JsonObject)schema["properties"]!["children"]!["items"]!).ContainsKey("properties").ShouldBeFalse();
    }

    [Fact]
    public void Path_and_operation_parameters_merge()
    {
        var ops = OpenApiToolSource.Read("p.yaml", Head + """
            paths:
              /things/{id}:
                parameters:
                  - { name: id, in: path, required: true, schema: { type: string } }
                  - { name: trace, in: header, schema: { type: string } }
                get:
                  operationId: getThing
                  parameters:
                    - { name: id, in: path, required: true, schema: { type: integer } }
                  responses: { '200': { description: ok } }
            """);

        ops.Single().Parameters.ShouldBe([
            new OpenApiToolParameter("id", "path", true, "integer"),
            new OpenApiToolParameter("trace", "header", false, "string")], ignoreOrder: true);
    }

    [Fact]
    public void Methods_of_one_path_come_in_the_documented_order()
    {
        // Written in another order than the one that is read.
        var methods = new[] { "trace", "patch", "head", "options", "delete", "post", "put", "get" };
        var text = Head + "paths:\n  /p:\n" + string.Concat(methods.Select(m =>
            $"    {m}:\n      operationId: {m}Op\n      responses: {{ '200': {{ description: ok }} }}\n"));

        OpenApiToolSource.Read("a.yaml", text).Select(o => o.Method)
            .ShouldBe(["GET", "PUT", "POST", "DELETE", "OPTIONS", "HEAD", "PATCH", "TRACE"]);
    }

    [Fact]
    public void The_response_schema_is_the_first_2xx_that_has_one()
    {
        var ops = OpenApiToolSource.Read("a.yaml", Head + """
            paths:
              /p:
                get:
                  operationId: getP
                  responses:
                    '404':
                      description: none
                      content: { application/json: { schema: { type: object, properties: { error: { type: string } } } } }
                    '200': { description: ok without a body }
                    '201':
                      description: created
                      content: { application/json: { schema: { type: object, properties: { id: { type: string } } } } }
            """);

        ((JsonObject)ops.Single().ResponseSchema!["properties"]!).Select(p => p.Key).ShouldBe(["id"]);
    }

    [Theory]
    [InlineData(15, true)]
    [InlineData(25, false)]
    public void References_expand_to_64_levels_of_nesting(int schemas, bool taken)
    {
        // Each schema holds the next one in a property: small text, three levels per schema, no cycle.
        var text = Head + "paths: {}\ncomponents:\n  schemas:\n"
            + string.Concat(Enumerable.Range(0, schemas).Select(i =>
                $"    S{i}: {{ type: object, properties: {{ a: {{ $ref: '#/components/schemas/S{i + 1}' }} }} }}\n"))
            + $"    S{schemas}: {{ type: string }}\n";

        if (taken)
        {
            OpenApiToolSource.Read("a.yaml", text).ShouldBeEmpty();
        }
        else
        {
            Should.Throw<InvalidDataException>(() => OpenApiToolSource.Read("a.yaml", text)).Message.ShouldContain("nest deeper than 64");
        }
    }

    [Theory]
    [InlineData("a<b>|c:d?.yaml")]
    [InlineData("a\0b.yaml")]
    [InlineData("C:\\no\\such\\folder\\x*.yaml")]
    public void A_name_is_only_a_label(string name)
    {
        OpenApiToolSource.Read(name, Head + Ping).Count.ShouldBe(1);
        Should.Throw<InvalidDataException>(() => OpenApiToolSource.Read(name, "- a")).Message.ShouldStartWith(name + ": ");
    }

    [Fact]
    public void Merged_allOf_parts_keep_every_required_name()
    {
        var ops = OpenApiToolSource.Read("req.yaml", Head + """
            paths:
              /things:
                post:
                  operationId: addThing
                  requestBody:
                    content:
                      application/json:
                        schema:
                          required: [amount]
                          allOf:
                            - { type: object, required: [id], properties: { id: { type: string } } }
                            - { type: object, required: [note, id], properties: { note: { type: string } } }
                          properties:
                            amount: { type: number }
                            item:
                              allOf:
                                - { type: object, required: [a], properties: { a: { type: string } } }
                                - { type: object, required: [b], properties: { b: { type: string } } }
                  responses: { '201': { description: created } }
            """);

        var schema = ops.Single().RequestSchema!;
        schema["required"]!.AsArray().Select(n => n!.GetValue<string>()).ShouldBe(["amount", "id", "note"]);
        schema["properties"]!["item"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()).ShouldBe(["a", "b"]);
    }

    [Fact]
    public void Ref_fan_out_stops_at_the_limits()
    {
        Should.Throw<InvalidDataException>(() => OpenApiToolSource.Read("a.yaml", FanOut(19))).Message.ShouldContain("20000");
        Should.Throw<InvalidDataException>(() => OpenApiToolSource.Read("a.yaml", Copied(100000, 11))).Message.ShouldContain("1000000 characters");
    }

    [Theory]
    [InlineData(19999, true)]
    [InlineData(20000, false)]
    public void References_may_add_20000_nodes(int items, bool taken)
    {
        // The referenced list is one node and each of its items one more.
        var text = Head + Ping + "x-list: [" + string.Join(',', Enumerable.Repeat("1", items)) + "]\nx-use: { $ref: '#/x-list' }\n";

        if (taken)
        {
            OpenApiToolSource.Read("a.yaml", text).Count.ShouldBe(1);
        }
        else
        {
            Should.Throw<InvalidDataException>(() => OpenApiToolSource.Read("a.yaml", text)).Message.ShouldContain("20000");
        }
    }

    [Theory]
    [InlineData(1000000, 1, true)]
    [InlineData(1000001, 1, false)]
    [InlineData(100000, 11, false)]
    public void References_may_copy_a_million_characters(int characters, int times, bool taken)
    {
        if (taken)
        {
            OpenApiToolSource.Read("a.yaml", Copied(characters, times)).Count.ShouldBe(1);
        }
        else
        {
            Should.Throw<InvalidDataException>(() => OpenApiToolSource.Read("a.yaml", Copied(characters, times)))
                .Message.ShouldContain("1000000 characters");
        }
    }

    [Fact]
    public void An_external_reference_is_left_as_written()
    {
        var ops = OpenApiToolSource.Read("a.yaml", Head + """
            paths:
              /x:
                post:
                  operationId: x
                  requestBody:
                    content:
                      application/json:
                        schema: { $ref: 'other.yaml#/Thing' }
                  responses: { '201': { description: created } }
            """);

        ops.Single().RequestSchema!["$ref"]!.GetValue<string>().ShouldBe("other.yaml#/Thing");
    }

    [Fact]
    public void A_document_with_no_paths_has_no_operations() =>
        OpenApiToolSource.Read("a.yaml", Head).ShouldBeEmpty();

    [Fact]
    public async Task LoadAsync_reads_the_yaml_files_in_file_name_order()
    {
        Write("b.yaml", Head + "paths:\n  /b:\n    get:\n      operationId: fromB\n      responses: { '200': { description: ok } }\n");
        Write("a.yaml", Head + "paths:\n  /a:\n    get:\n      operationId: fromA\n      responses: { '200': { description: ok } }\n");
        Write("notes.txt", "not a document");

        var ops = await OpenApiToolSource.LoadAsync(_folder, Ct);

        ops.Select(o => (o.System, o.Id)).ShouldBe([("a", "fromA"), ("b", "fromB")]);
    }

    [Fact]
    public async Task LoadAsync_of_a_missing_folder_throws()
    {
        await Should.ThrowAsync<DirectoryNotFoundException>(() => OpenApiToolSource.LoadAsync(_folder, Ct));
    }

    [Fact]
    public async Task LoadAsync_names_a_broken_file_and_fails_the_whole_load()
    {
        Write("good.yaml", Head + Ping);
        var bad = Write("bad.yaml", "openapi: [");

        var ex = await Should.ThrowAsync<InvalidDataException>(() => OpenApiToolSource.LoadAsync(_folder, Ct));

        ex.Message.ShouldStartWith(bad + ": ");
    }

    [Fact]
    public async Task LoadAsync_stops_when_cancelled()
    {
        Write("a.yaml", Head + Ping);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => OpenApiToolSource.LoadAsync(_folder, cancelled.Token));
    }

    [Theory]
    [InlineData("""{ "type": "string" }""", "string")]
    [InlineData("""{ "type": ["null", "integer"] }""", "integer")]
    [InlineData("""{ "type": ["string", "null"] }""", "string")]
    [InlineData("""{ "type": ["null"] }""", null)]
    [InlineData("""{ "properties": {} }""", null)]
    public void TypeOf_reads_one_type_or_the_first_of_a_list_that_is_not_null(string schema, string? expected) =>
        OpenApiToolSchema.TypeOf(JsonNode.Parse(schema)!.AsObject()).ShouldBe(expected);

    [Fact]
    public void TypeOf_of_no_schema_is_null() => OpenApiToolSchema.TypeOf(null).ShouldBeNull();
}

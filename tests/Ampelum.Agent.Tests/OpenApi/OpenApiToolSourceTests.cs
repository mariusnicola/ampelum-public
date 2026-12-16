using System.Text.Json;
using System.Text.RegularExpressions;
using SignalGrid.Ampelum.Agent.OpenApi;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.OpenApi;

/// <summary>The OpenAPI operations as governed tools under their plain operation ids: manifests, handlers, confirmation.</summary>
public sealed partial class OpenApiToolSourceTests
{
    private static readonly AgentIdentity Caller = new("openapi-test", "openapi-session", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));
    private static readonly ToolInvocationContext Run = new("trace-1", "workflow-1");

    private const string Head = "openapi: 3.0.3\ninfo: { title: t, version: '1' }\n";

    private const string Shop = Head + """
        paths:
          /orders/{id}:
            get:
              operationId: getOrder
              description: Fetch one order.
              parameters:
                - { name: id, in: path, required: true, schema: { type: string } }
                - { name: id, in: query, schema: { type: integer } }
              responses: { '200': { description: ok } }
          /orders:
            post:
              operationId: createOrder
              requestBody:
                content:
                  application/json:
                    schema:
                      type: object
                      required: [item]
                      properties:
                        item: { type: string }
              responses: { '201': { description: created } }
        """;

    private sealed record Call(OpenApiToolOperation Operation, IReadOnlyDictionary<string, JsonElement> Args);

    private sealed class Rig
    {
        public required ToolLoader Loader { get; init; }
        public required ToolDispatcher Dispatcher { get; init; }
        public required InMemoryToolConfirmationStore Confirmations { get; init; }
        public List<Call> Calls { get; } = [];
    }

    private static Rig Build(string text, Func<OpenApiToolOperation, ToolManifest, ToolManifest>? configure = null)
    {
        var source = new OpenApiToolSource(OpenApiToolSource.Read("shop.yaml", text), configure);
        var loader = new ToolLoader([source]);
        var confirmations = new InMemoryToolConfirmationStore();
        var rig = new Rig
        {
            Loader = loader,
            Confirmations = confirmations,
            Dispatcher = new ToolDispatcher(loader, new InMemoryTokenStore(), new PolicyEngine(), Caller, confirmationStore: confirmations),
        };
        source.RegisterHandlers(rig.Dispatcher, (operation, args, _) =>
        {
            rig.Calls.Add(new Call(operation, args));
            return Task.FromResult(new ToolResult(operation.Id, true, "{}", null, DateTimeOffset.UtcNow, TimeSpan.Zero));
        });
        return rig;
    }

    private static Task<ToolResult> Invoke(Rig rig, string tool, ToolInvocationContext? context = null) =>
        rig.Dispatcher.InvokeAsync(tool, new Dictionary<string, JsonElement>(), Caller, context ?? Run, TestContext.Current.CancellationToken);

    private static JsonElement Properties(ToolManifest manifest) => manifest.ArgsSchema!.Value.GetProperty("properties");

    [Fact]
    public async Task Loader_surveys_and_unpacks_a_tool()
    {
        var rig = Build(Shop);

        var survey = await rig.Loader.SurveyAsync(TestContext.Current.CancellationToken);
        var get = await rig.Loader.UnpackAsync("getOrder", TestContext.Current.CancellationToken);
        var post = await rig.Loader.UnpackAsync("createOrder", TestContext.Current.CancellationToken);

        survey.Select(s => s.Name).ShouldBe(["createOrder", "getOrder"]);
        get.Description.ShouldBe("Fetch one order.");
        (get.DangerTier, get.Reversibility, get.RequiresConfirmation).ShouldBe((DangerTier.Safe, Reversibility.Reversible, false));
        Properties(get).TryGetProperty("id", out _).ShouldBeTrue();
        post.Description.ShouldBe("POST /orders");
        (post.DangerTier, post.Reversibility, post.RequiresConfirmation).ShouldBe((DangerTier.Mutating, Reversibility.Irreversible, true));
        Properties(post).TryGetProperty("item", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task A_get_reaches_invoke()
    {
        var rig = Build(Shop);

        var result = await Invoke(rig, "getOrder");

        result.Success.ShouldBeTrue();
        rig.Calls.Select(c => c.Operation.Id).ShouldBe(["getOrder"]);
    }

    [Fact]
    public async Task A_post_is_not_run_without_confirmation()
    {
        var rig = Build(Shop);

        var result = await Invoke(rig, "createOrder");

        result.Success.ShouldBeFalse();
        ConfirmationIdPattern().IsMatch(result.Error ?? "").ShouldBeTrue();
        rig.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_confirmed_post_runs()
    {
        var rig = Build(Shop);
        var id = await Confirm(rig, "createOrder");

        var result = await Invoke(rig, "createOrder", Run with { ConfirmationId = id });

        result.Success.ShouldBeTrue();
        rig.Calls.Select(c => c.Operation.Id).ShouldBe(["createOrder"]);
    }

    [Fact]
    public async Task A_destructive_write_without_exemption_throws()
    {
        var rig = Build(Shop, (_, tool) => tool with { DangerTier = DangerTier.Destructive });
        var id = await Confirm(rig, "createOrder");

        await Should.ThrowAsync<MissingObservationTokenException>(() => Invoke(rig, "createOrder", Run with { ConfirmationId = id }));

        rig.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Configure_can_lower_a_post()
    {
        var rig = Build(Shop, (_, tool) => tool with { RequiresConfirmation = false, DangerTier = DangerTier.Additive });

        var result = await Invoke(rig, "createOrder");

        result.Success.ShouldBeTrue();
        rig.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public void A_duplicate_operation_id_is_refused()
    {
        var first = OpenApiToolSource.Read("alpha.yaml", Shop);
        var second = OpenApiToolSource.Read("beta.yaml", Shop);

        var thrown = Should.Throw<ArgumentException>(() => new OpenApiToolSource([.. first, .. second]));

        thrown.Message.ShouldContain("createOrder");
        thrown.Message.ShouldContain("alpha");
        thrown.Message.ShouldContain("beta");
    }

    [Fact]
    public async Task A_prefixed_name_is_unknown()
    {
        var rig = Build(Shop);

        var result = await Invoke(rig, "openapi/getOrder");

        result.Success.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("Unknown tool");
        rig.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Same_name_in_path_and_query_is_one_argument()
    {
        var rig = Build(Shop);

        var get = await rig.Loader.UnpackAsync("getOrder", TestContext.Current.CancellationToken);

        var properties = Properties(get).EnumerateObject().ToList();
        properties.Count.ShouldBe(1);
        properties[0].Value.GetProperty("type").GetString().ShouldBe("string");
        get.ArgsSchema!.Value.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ShouldBe(["id"]);
    }

    [Fact]
    public async Task A_parameter_and_body_property_with_one_name()
    {
        var rig = Build(Head + """
            paths:
              /orders/{id}:
                post:
                  operationId: updateOrder
                  parameters:
                    - { name: id, in: path, required: true, schema: { type: string } }
                  requestBody:
                    content:
                      application/json:
                        schema:
                          type: object
                          required: [id, note]
                          properties:
                            id: { type: integer }
                            note: { type: string }
                  responses: { '200': { description: ok } }
            """);

        var post = await rig.Loader.UnpackAsync("updateOrder", TestContext.Current.CancellationToken);

        Properties(post).GetProperty("id").GetProperty("type").GetString().ShouldBe("string");
        Properties(post).EnumerateObject().Select(p => p.Name).Order().ShouldBe(["id", "note"]);
        post.ArgsSchema!.Value.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Order().ShouldBe(["id", "note"]);
    }

    [Fact]
    public async Task Manifests_are_the_manifests_the_source_serves()
    {
        var source = new OpenApiToolSource(
            OpenApiToolSource.Read("shop.yaml", Shop),
            (operation, tool) => tool with { Description = $"configured {operation.Id}" });

        var manifests = source.Manifests;

        manifests.Select(m => m.Name).ShouldBe(["createOrder", "getOrder"]);
        manifests.Select(m => m.Description).ShouldBe(["configured createOrder", "configured getOrder"]);
        foreach (var manifest in manifests)
        {
            var served = await source.TryUnpackAsync(manifest.Name, TestContext.Current.CancellationToken);
            served.ShouldNotBeNull().Description.ShouldBe(manifest.Description);
            served.ArgsSchema!.Value.GetRawText().ShouldBe(manifest.ArgsSchema!.Value.GetRawText());
        }

        new OpenApiToolSource([]).Manifests.ShouldBeEmpty();
    }

    private static async Task<string> Confirm(Rig rig, string tool)
    {
        var asked = await Invoke(rig, tool);
        var id = ConfirmationIdPattern().Match(asked.Error ?? "").Groups["id"].Value;
        await rig.Confirmations.DecideAsync(id, true, "tester", ct: TestContext.Current.CancellationToken);
        return id;
    }

    [GeneratedRegex(@"ConfirmationId: (?<id>\w+)\.")]
    private static partial Regex ConfirmationIdPattern();
}

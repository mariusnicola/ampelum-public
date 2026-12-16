using System.Text.Json;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests;

/// <summary>The convention enforcer inside ToolDispatcher: it blocks a destructive write that breaks a rule,
/// and stays out of the way for a null enforcer, a tool below Destructive, or clean content.</summary>
public sealed class ToolDispatcherPreWriteHookTests
{
    private static readonly AgentIdentity Caller = new("test", "session-id", Array.Empty<string>(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));
    private static readonly IConventionEnforcer Enforcer = new DefaultConventionEnforcer(new ConventionManifest { Version = 1, Preset = "ampelum" });

    // An error of the preset rule no-bare-llm-prompts (ConventionEnforcerTests:150).
    private const string ViolatingContent = "var prediction = new Predict<Weather>(model);";

    [Fact]
    public async Task A_destructive_write_with_a_convention_error_is_blocked_audited_and_never_reaches_the_handler()
    {
        var (dispatcher, audit) = Create(Manifest("edit", DangerTier.Destructive), Enforcer);
        var called = 0;
        dispatcher.RegisterHandler("edit", (_, _) => { called++; return Task.FromResult(Result(true)); });

        var result = await dispatcher.InvokeAsync("edit", Args(("path", "test.cs"), ("content", ViolatingContent)), Caller, new ToolInvocationContext("trace-c", "workflow-c"));

        result.Success.ShouldBeFalse();
        result.Error!.ShouldContain("Convention violations: no-bare-llm-prompts");
        (await audit.QueryAsync()).Select(x => x.EventType).ShouldBe(["policy.decision", "convention.blocked"]);
        called.ShouldBe(0);
    }

    [Fact]
    public async Task A_null_enforcer_lets_the_same_write_reach_the_handler()
    {
        var (dispatcher, _) = Create(Manifest("edit", DangerTier.Destructive) with { ObservationExemption = ObservationExemption.NewResourceCreation }, enforcer: null);
        var called = 0;
        dispatcher.RegisterHandler("edit", (_, _) => { called++; return Task.FromResult(Result(true)); });

        var result = await dispatcher.InvokeAsync("edit", Args(("path", "test.cs"), ("content", ViolatingContent)), Caller, new ToolInvocationContext("trace-n", "workflow-n"));

        result.Success.ShouldBeTrue();
        called.ShouldBe(1);
    }

    [Fact]
    public async Task A_tool_below_destructive_is_not_convention_checked()
    {
        var (dispatcher, audit) = Create(Manifest("edit", DangerTier.Safe), Enforcer);
        var called = 0;
        dispatcher.RegisterHandler("edit", (_, _) => { called++; return Task.FromResult(Result(true)); });

        var result = await dispatcher.InvokeAsync("edit", Args(("path", "test.cs"), ("content", ViolatingContent)), Caller, new ToolInvocationContext("trace-s", "workflow-s"));

        result.Success.ShouldBeTrue();
        called.ShouldBe(1);
        (await audit.QueryAsync()).Select(x => x.EventType).ShouldNotContain("convention.blocked");
    }

    [Fact]
    public async Task Clean_content_reaches_the_handler_when_the_enforcer_is_set()
    {
        var (dispatcher, audit) = Create(Manifest("edit", DangerTier.Destructive) with { ObservationExemption = ObservationExemption.NewResourceCreation }, Enforcer);
        var called = 0;
        dispatcher.RegisterHandler("edit", (_, _) => { called++; return Task.FromResult(Result(true)); });

        var result = await dispatcher.InvokeAsync("edit", Args(("path", "test.cs"), ("content", "var x = 1;")), Caller, new ToolInvocationContext("trace-ok", "workflow-ok"));

        result.Success.ShouldBeTrue();
        called.ShouldBe(1);
        (await audit.QueryAsync()).Select(x => x.EventType).ShouldNotContain("convention.blocked");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task A_blank_tool_name_is_refused(string toolName)
    {
        var (dispatcher, _) = Create(Manifest("edit", DangerTier.Safe), Enforcer);

        await Should.ThrowAsync<ArgumentException>(() =>
            dispatcher.InvokeAsync(toolName, Args(("path", "test.cs")), Caller, new ToolInvocationContext("trace-b", "workflow-b")));
        Should.Throw<ArgumentException>(() => dispatcher.RegisterHandler(toolName, (_, _) => Task.FromResult(Result(true))));
    }

    private static (ToolDispatcher Dispatcher, InMemoryToolAuditLog Audit) Create(ToolManifest manifest, IConventionEnforcer? enforcer)
    {
        var loader = new InMemoryToolLoader();
        loader.Register(manifest);
        var audit = new InMemoryToolAuditLog();
        return (new ToolDispatcher(loader, new InMemoryTokenStore(), new PolicyEngine(), Caller, conventionEnforcer: enforcer, auditLog: audit), audit);
    }

    private static ToolManifest Manifest(string name, DangerTier tier) => new() { Name = name, Description = name, DangerTier = tier, Reversibility = Reversibility.Reversible };
    private static ToolResult Result(bool success) => new(success, success ? "done" : null, success ? null : "failure", PolicyDecision.Allowed);
    private static IReadOnlyDictionary<string, JsonElement> Args(params (string Name, string Value)[] values) => values.ToDictionary(x => x.Name, x => JsonSerializer.SerializeToElement(x.Value));
}

/// <summary>Minimal in-memory tool loader for testing.</summary>
internal sealed class InMemoryToolLoader : IToolLoader
{
    private readonly Dictionary<string, ToolManifest> _manifests = new();

    public void Register(ToolManifest manifest) => _manifests[manifest.Name] = manifest;

    public Task<IReadOnlyList<ToolSurvey>> SurveyAsync(CancellationToken ct = default)
    {
        var surveys = _manifests.Values.Select(m => new ToolSurvey
        {
            Name = m.Name,
            Description = m.Description,
            DangerTier = m.DangerTier,
            RequiresConfirmation = m.RequiresConfirmation,
        }).ToList();
        return Task.FromResult<IReadOnlyList<ToolSurvey>>(surveys);
    }

    public Task<ToolManifest> UnpackAsync(string toolName, CancellationToken ct = default)
    {
        return Task.FromResult<ToolManifest>(_manifests.TryGetValue(toolName, out var m) ? m : throw new KeyNotFoundException($"Tool '{toolName}' not found."));
    }

    public Task<ToolManifest?> TryUnpackAsync(string toolName, CancellationToken ct = default)
    {
        return Task.FromResult<ToolManifest?>(_manifests.TryGetValue(toolName, out var m) ? m : null);
    }

    public ValueTask EvictAsync(string toolName)
    {
        return default;
    }

    public Task<IReadOnlyList<ToolSurvey>> SearchSurveyAsync(string query, CancellationToken ct = default)
    {
        return SurveyAsync(ct);
    }
}

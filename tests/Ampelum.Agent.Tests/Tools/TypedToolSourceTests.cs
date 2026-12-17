using System.Text.Json;
using SignalGrid.Ampelum.Agent.Contracts;
using SignalGrid.Ampelum.Agent.Orchestration;
using SignalGrid.Ampelum.Agent.Yaml;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.Tools;

public sealed class TypedToolSourceTests
{
    private static readonly AgentIdentity Caller = new("test-bot", "typed-tools", [], DateTimeOffset.UnixEpoch, DateTimeOffset.MaxValue);

    private sealed record SumInput(int Left, decimal Right, bool Negate, string Label, int? Extra)
    {
        // Computed, so no input: not in the schema and refused when a step passes it.
        public int Doubled => Left * 2;
    }

    private sealed record SumOutput(decimal Total, string Label);

    [Fact]
    public async Task Tool_step_returns_the_typed_result()
    {
        using var host = new Host((input, _) => Task.FromResult(new SumOutput(-(input.Left + input.Right), input.Label)));
        var compiled = WorkflowYamlCompiler.Compile("""
            id: wf
            version: 1.0.0
            steps:
              - id: sum
                kind: tool
                tool: math/sum
                inputs: { left: 2, right: "3.5", negate: true, label: total, "when.read": "x", otherwise: read }
              - { id: read, depends_on: [sum] }
            """);
        compiled.Success.ShouldBeTrue(string.Join("; ", compiled.Errors));
        SumOutput? read = null;

        var snapshot = await host.RunAsync(compiled.Artifact!.Definition, context =>
        {
            read = JsonSerializer.Deserialize<SumOutput>(context.Dependencies["sum"].Detail!, JsonSerializerOptions.Web);
            return DurableWorkflowNodeResult.Success();
        });

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Succeeded, snapshot.FailureReason);
        read.ShouldBe(new SumOutput(-5.5m, "total"));

        var manifest = await host.Loader.UnpackAsync("math/sum", TestContext.Current.CancellationToken);
        manifest.Description.ShouldBe("Adds two numbers.");
        manifest.DangerTier.ShouldBe(DangerTier.Safe);
        var schema = manifest.ArgsSchema!.Value;
        schema.GetProperty("properties").GetProperty("left").GetProperty("type").GetString().ShouldBe("integer");
        schema.GetProperty("properties").GetProperty("negate").GetProperty("type").GetString().ShouldBe("boolean");
        schema.GetProperty("properties").TryGetProperty("doubled", out _).ShouldBeFalse();
        schema.GetProperty("required").EnumerateArray().Select(x => x.GetString()).ShouldBe(["left", "right", "negate", "label"], ignoreOrder: true);
        (await host.Loader.SurveyAsync(TestContext.Current.CancellationToken)).ShouldHaveSingleItem().Name.ShouldBe("math/sum");
    }

    [Fact]
    public async Task References_in_step_inputs_are_resolved()
    {
        using var host = new Host((input, _) => Task.FromResult(new SumOutput(input.Left + input.Right, input.Label)));
        var workflow = new WorkflowDefinition("wf", "v1", "References",
        [
            new("sum", "math/sum", [], Inputs("{trigger.count}", "1.5", "{trigger.name}"), Kind: WorkflowStepKind.Tool),
            new("again", "math/sum", ["sum"], Inputs("1", "{sum.total}", "for {sum.label}"), Kind: WorkflowStepKind.Tool),
        ]);

        var snapshot = await host.RunAsync(workflow, trigger: """{"name":"Ann","count":2}""");

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Succeeded, snapshot.FailureReason);
        JsonSerializer.Deserialize<SumOutput>(snapshot.Nodes["again"].Detail!, JsonSerializerOptions.Web).ShouldBe(new SumOutput(4.5m, "for Ann"));
    }

    // "other" succeeds but is no dependency of the tool step, so the default cannot read it.
    [Theory]
    [InlineData("{trigger.nope}", "trigger.nope")]
    [InlineData("{other}", "other")]
    public async Task A_reference_without_a_value_fails_the_step(string label, string named)
    {
        var calls = 0;
        using var host = new Host((input, _) =>
        {
            calls++;
            return Task.FromResult(new SumOutput(0, input.Label));
        });
        var workflow = new WorkflowDefinition("wf", "v1", "Missing", [new("other", "other", []), OneStep(Inputs("1", "2", label)).Steps[0]]);

        var snapshot = await host.RunAsync(workflow, _ => DurableWorkflowNodeResult.Success("done"), """{"name":"Ann"}""");

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Failed);
        var node = snapshot.Nodes["sum"];
        node.Detail.ShouldNotBeNull().ShouldContain("'label'");
        node.Detail.ShouldContain($"uses {named}, which has no value");
        node.Attempts.ShouldBe(1);
        calls.ShouldBe(0);
    }

    [Theory]
    [InlineData("left", null)]
    [InlineData("left", "two")]
    [InlineData("left", "")]
    [InlineData("negate", "yes")]
    [InlineData("surplus", "1")]
    [InlineData("Label", "wrong case")]
    [InlineData("doubled", "4")]
    public async Task Bad_argument_fails_the_step(string field, string? value)
    {
        var calls = 0;
        using var host = new Host((input, _) =>
        {
            calls++;
            return Task.FromResult(new SumOutput(0, input.Label));
        });
        var inputs = Inputs();
        if (value is null) inputs.Remove(field);
        else inputs[field] = value;

        var snapshot = await host.RunAsync(OneStep(inputs));

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Failed);
        var node = snapshot.Nodes["sum"];
        node.Detail.ShouldNotBeNull().ShouldContain("math/sum");
        node.Detail.ShouldContain(field, Case.Sensitive);
        node.Attempts.ShouldBe(1);
        calls.ShouldBe(0);
    }

    [Theory]
    [InlineData(false, "label")]
    [InlineData(true, "no output")]
    public async Task Bad_output_fails_the_step(bool noOutput, string named)
    {
        using var host = new Host((_, _) => Task.FromResult(noOutput ? null! : new SumOutput(1, null!)));

        var snapshot = await host.RunAsync(OneStep(Inputs()));

        snapshot.Status.ShouldBe(WorkflowExecutionStatus.Failed);
        var node = snapshot.Nodes["sum"];
        node.Detail.ShouldNotBeNull().ShouldContain("math/sum");
        node.Detail.ShouldContain(named);
        node.Attempts.ShouldBe(1);
    }

    [Fact]
    public void A_name_registered_twice_is_refused()
    {
        using var host = new Host((input, _) => Task.FromResult(new SumOutput(0, input.Label)));

        Should.Throw<InvalidOperationException>(() => host.Register((input, _) => Task.FromResult(new SumOutput(1, input.Label))))
            .Message.ShouldContain("math/sum");
    }

    [Fact]
    public void A_type_without_named_fields_is_refused()
    {
        using var host = new Host((input, _) => Task.FromResult(new SumOutput(0, input.Label)));

        Should.Throw<ArgumentException>(host.RegisterDictionaryInput).Message.ShouldContain("math/any");
    }

    private static Dictionary<string, string> Inputs(string left = "1", string right = "2", string label = "l") =>
        new() { ["left"] = left, ["right"] = right, ["negate"] = "false", ["label"] = label };

    private static WorkflowDefinition OneStep(Dictionary<string, string> inputs) =>
        new("wf", "v1", "One tool", [new("sum", "math/sum", [], inputs, Kind: WorkflowStepKind.Tool)]);

    private sealed class Host : IDisposable
    {
        private readonly TypedToolSource _source = new();
        private readonly ToolDispatcher _dispatcher;

        public Host(Func<SumInput, CancellationToken, Task<SumOutput>> run)
        {
            Loader = new ToolLoader([_source]);
            _dispatcher = new ToolDispatcher(Loader, new InMemoryTokenStore(), new PolicyEngine(), Caller);
            Register(run);
        }

        public ToolLoader Loader { get; }

        public void Register(Func<SumInput, CancellationToken, Task<SumOutput>> run) =>
            _source.Register(_dispatcher, "math/sum", "Adds two numbers.", DangerTier.Safe, Reversibility.Reversible, run);

        public void RegisterDictionaryInput() =>
            _source.Register<Dictionary<string, string>, SumOutput>(_dispatcher, "math/any", "Takes anything.", DangerTier.Safe, Reversibility.Reversible,
                (_, _) => Task.FromResult(new SumOutput(0, "any")));

        // Tool steps go to the library's handler with no argument resolver; any other step goes to <paramref name="other"/>.
        public Task<DurableWorkflowSnapshot> RunAsync(WorkflowDefinition workflow, Func<DurableWorkflowNodeContext, DurableWorkflowNodeResult>? other = null, string? trigger = null)
        {
            var tool = new WorkflowToolStepHandler(_dispatcher, Caller);
            var inputs = trigger is null ? null : new Dictionary<string, string> { [WorkflowConditions.TriggerName] = trigger };
            return new DurableWorkflowRuntime(new InMemoryWorkflowStateStore(), new InMemoryWorkflowRuntimeAuditSink()).RunAsync(
                new WorkflowExecutionRequest("exec", workflow, "tester", DateTimeOffset.UnixEpoch, inputs),
                (context, ct) => context.Step.Kind == WorkflowStepKind.Tool ? tool.HandleAsync(context, ct) : Task.FromResult(other!(context)),
                TestContext.Current.CancellationToken);
        }

        public void Dispose() => Loader.Dispose();
    }
}

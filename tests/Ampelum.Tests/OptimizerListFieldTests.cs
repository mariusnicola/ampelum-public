using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SignalGrid.Ampelum;
using SignalGrid.Ampelum.Optimizers;
using SignalGrid.Ampelum.Persistence;
using Shouldly;
using Xunit;

/// <summary>List fields in the optimizers' prompts and in saved demos.</summary>
public sealed class OptimizerListFieldTests : IDisposable
{
    internal enum Color { Red, Green }

    internal sealed record Line(string Sku);

    [Signature("Sort the names.")]
    internal sealed record Sorting : ISignature
    {
        [Input] public required string[] Names { get; init; }
        [Output] public List<string> Sorted { get; init; } = [];
    }

    [Signature("")]
    internal sealed record Painting : ISignature
    {
        [Input] public required List<Color> Wanted { get; init; }
        [Output] public Color Main { get; init; }
        [Output] public string[] Notes { get; init; } = [];
    }

    sealed class Zero : IMetric
    {
        public double Score(object actual, object expected, SignatureMetadata signature) => 0;
    }

    sealed class Proposer : IChatClient
    {
        public List<string> Prompts { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Prompts.Add(string.Join("\n", messages.Select(m => m.Text)));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Sort them.")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    readonly string _path = Path.Combine(Path.GetTempPath(), $"demos-{Guid.NewGuid():N}.json");

    public void Dispose() => File.Delete(_path);

    static readonly Example[] Train =
    [
        new(new Dictionary<string, object?> { ["Names"] = new[] { "b", "a" } },
            new Dictionary<string, object?> { ["Sorted"] = new List<string> { "a", "b" } }),
    ];

    static Task<Example> Run(Predict<Sorting> program, Example example, AmpelumContext context, CancellationToken ct) =>
        Task.FromResult(new Example(example.Inputs, new Dictionary<string, object?> { ["Sorted"] = new[] { "b", "a" } }));

    static AmpelumContext Context(IChatClient chat) => new(chat, new ChatAdapter(), NullTraceSink.Instance, NullLoggerFactory.Instance);

    static void ShouldShowTheLists(string prompts)
    {
        prompts.ShouldNotContain("System.");
        prompts.ShouldContain("Names=[\"b\",\"a\"]");
    }

    [Fact]
    public async Task Gepa_reflection_shows_list_values()
    {
        var proposer = new Proposer();
        var context = Context(proposer);

        await new GEPAOptimizer<Predict<Sorting>>(Run, proposer, new GepaOptions { MaxIterations = 1, UseMerge = false })
            .CompileAsync(new Predict<Sorting>(context), Train, new Zero(), context, ct: TestContext.Current.CancellationToken);

        var prompts = string.Join("\n", proposer.Prompts);
        ShouldShowTheLists(prompts);
        prompts.ShouldContain("Outputs: Sorted=[\"b\",\"a\"]");
        prompts.ShouldContain("Expected Sorted=[\"a\",\"b\"], got Sorted=[\"b\",\"a\"]");
    }

    [Fact]
    public async Task Mipro_proposer_prompts_show_list_values()
    {
        var proposer = new Proposer();
        var context = Context(proposer);

        await new MiproV2<Predict<Sorting>>(Run, proposer, candidatesPerSubmodule: 1, numTrials: 1, numDemoSets: 1, maxBootstrappedDemos: 0)
            .CompileAsync(new Predict<Sorting>(context), Train, new Zero(), context, ct: TestContext.Current.CancellationToken);

        ShouldShowTheLists(string.Join("\n", proposer.Prompts));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Saved_list_examples_reload_as_lists_and_give_the_same_prompt(bool json)
    {
        var ct = TestContext.Current.CancellationToken;
        var meta = SignatureMetadataCache.For<Painting>();
        var demo = new Example(
            new Dictionary<string, object?> { ["Wanted"] = new List<Color> { Color.Green, Color.Red } },
            new Dictionary<string, object?> { ["Main"] = Color.Green, ["Notes"] = new[] { "x \"y\"", "café" } });
        var program = new OptimizedProgram<object>(
            new object(), new Dictionary<string, IReadOnlyList<Example>> { ["m"] = [demo] }, new Dictionary<string, string>());
        var persistence = new JsonProgramPersistence();
        await persistence.SaveAsync(program, _path, ct);

        var loaded = (await persistence.LoadAsync<object>(_path, ct)).DemosBySubmodule["m"][0];

        loaded.Inputs["Wanted"].ShouldBeAssignableTo<System.Collections.IList>()!.Count.ShouldBe(2);
        loaded.Outputs["Notes"].ShouldBeAssignableTo<System.Collections.IList>()!.Count.ShouldBe(2);
        IAdapter adapter = json ? new JsonAdapter() : new ChatAdapter();
        var inputs = demo.Inputs;
        string Prompt(Example example) => string.Join("|", adapter.Format(meta, inputs, [example]).Select(m => m.Text));
        Prompt(loaded).ShouldBe(Prompt(demo));
    }

    [Fact]
    public async Task Empty_lists_and_lists_of_records_survive_a_save()
    {
        var ct = TestContext.Current.CancellationToken;
        var demo = new Example(
            new Dictionary<string, object?> { ["empty"] = Array.Empty<string>() },
            new Dictionary<string, object?> { ["lines"] = new List<Line> { new("s-1") } });
        var persistence = new JsonProgramPersistence();
        await persistence.SaveAsync(new OptimizedProgram<object>(
            new object(), new Dictionary<string, IReadOnlyList<Example>> { ["m"] = [demo] }, new Dictionary<string, string>()), _path, ct);

        var loaded = (await persistence.LoadAsync<object>(_path, ct)).DemosBySubmodule["m"][0];

        loaded.Inputs["empty"].ShouldBeAssignableTo<System.Collections.IList>()!.Count.ShouldBe(0);
        System.Text.Json.JsonSerializer.Serialize(loaded.Outputs["lines"]).ShouldBe("[{\"sku\":\"s-1\"}]");
    }

    internal sealed record Address(string City)
    {
        public int Zip { get; init; }
    }

    [Signature("")]
    internal sealed record Homing : ISignature
    {
        [Input] public required string Q { get; init; }
        [Output] public Address? Home { get; init; }
    }

    [Fact]
    public async Task A_saved_record_demo_reloads_as_an_object()
    {
        var ct = TestContext.Current.CancellationToken;
        var meta = SignatureMetadataCache.For<Homing>();
        var demo = new Example(
            new Dictionary<string, object?> { ["Q"] = "q" },
            new Dictionary<string, object?> { ["Home"] = new Address("Oslo") { Zip = 7 } });
        var persistence = new JsonProgramPersistence();
        await persistence.SaveAsync(new OptimizedProgram<object>(
            new object(), new Dictionary<string, IReadOnlyList<Example>> { ["m"] = [demo] }, new Dictionary<string, string>()), _path, ct);

        var loaded = (await persistence.LoadAsync<object>(_path, ct)).DemosBySubmodule["m"][0];

        var before = new JsonAdapter().Format(meta, demo.Inputs, [demo])[2].Text;
        new JsonAdapter().Format(meta, demo.Inputs, [loaded])[2].Text.ShouldBe(before);
    }

    [Signature("")]
    internal sealed record Recolor : ISignature
    {
        [Input] public required Color From { get; init; }
        [Output] public Color? Main { get; init; }
        [Output] public List<Color> Others { get; init; } = [];
        [Output] public int Count { get; init; }
    }

    // A program file as the code before enum names saved it: an enum demo value is a number.
    [Theory]
    [InlineData("json")]
    [InlineData("chat")]
    [InlineData("xml")]
    public async Task A_numeric_enum_in_an_older_program_is_shown_by_name(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(_path,
            """
            {"version":1,"tprogram_type":"X",
             "demo_assignments":{"m":[{"inputs":{"From":0},"outputs":{"Main":1,"Others":[1,0],"Count":1}}]},
             "instruction_overrides":{}}
            """, ct);
        var loaded = (await new JsonProgramPersistence().LoadAsync<object>(_path, ct)).DemosBySubmodule["m"][0];
        var named = new Example(
            new Dictionary<string, object?> { ["From"] = Color.Red },
            new Dictionary<string, object?> { ["Main"] = Color.Green, ["Others"] = new List<Color> { Color.Green, Color.Red }, ["Count"] = 1 });
        IAdapter adapter = kind switch
        {
            "json" => new JsonAdapter(),
            "chat" => new ChatAdapter(),
            _ => new SignalGrid.Ampelum.Adapters.XMLAdapter(),
        };
        var meta = SignatureMetadataCache.For<Recolor>();
        string Prompt(Example example) => string.Join("|", adapter.Format(meta, named.Inputs, [example]).Select(m => m.Text));

        Prompt(loaded).ShouldBe(Prompt(named));
        Prompt(loaded).ShouldContain("Green");
    }

    [Flags]
    internal enum Access { Read = 1, Write = 2 }

    [Signature("")]
    internal sealed record Granting : ISignature
    {
        [Input] public required string Who { get; init; }
        [Output] public Access Rights { get; init; }
    }

    [Theory]
    [InlineData("json")]
    [InlineData("chat")]
    [InlineData("xml")]
    public void A_numeric_flags_combination_in_an_older_program_is_shown_by_name(string kind)
    {
        var inputs = new Dictionary<string, object?> { ["Who"] = "ann" };
        var old = new Example(inputs, new Dictionary<string, object?> { ["Rights"] = 3L });
        var named = new Example(inputs, new Dictionary<string, object?> { ["Rights"] = Access.Read | Access.Write });
        IAdapter adapter = kind switch
        {
            "json" => new JsonAdapter(),
            "chat" => new ChatAdapter(),
            _ => new SignalGrid.Ampelum.Adapters.XMLAdapter(),
        };
        string Shown(Example example) => adapter.Format(SignatureMetadataCache.For<Granting>(), inputs, [example])[2].Text;

        Shown(old).ShouldBe(Shown(named));
        Shown(old).ShouldContain("Read, Write");
    }

    [Fact]
    public async Task ReAct_shows_the_lists_of_a_reloaded_demo_and_of_its_inputs_as_json()
    {
        var ct = TestContext.Current.CancellationToken;
        var persistence = new JsonProgramPersistence();
        await persistence.SaveAsync(new OptimizedProgram<object>(
            new object(), new Dictionary<string, IReadOnlyList<Example>> { ["m"] = Train }, new Dictionary<string, string>()), _path, ct);
        var loaded = (await persistence.LoadAsync<object>(_path, ct)).DemosBySubmodule["m"][0];
        var chat = new SignalGrid.Ampelum.Testing.FakeChatClient().EnqueueText("final_answer: [\"z\"]");

        var prediction = await new ReAct<Sorting>(Context(chat), Array.Empty<AIFunction>())
            .ForwardAsync(new Sorting { Names = ["z"] }, [loaded], ct);

        var messages = prediction.Trace.PromptMessages;
        messages[1].Text.ShouldBe("Names: [\"b\",\"a\"]");
        messages[2].Text.ShouldBe("final_answer: [\"a\",\"b\"]");
        messages[3].Text.ShouldBe("Names: [\"z\"]");
    }

    [Signature("")]
    internal sealed record Picking : ISignature
    {
        [Input] public required string Q { get; init; }
        [Output] public List<Color> Picks { get; init; } = [];
    }

    [Fact]
    public async Task ReAct_reads_back_its_own_enum_list_demo()
    {
        var ct = TestContext.Current.CancellationToken;
        var demo = new Example(
            new Dictionary<string, object?> { ["Q"] = "q" },
            new Dictionary<string, object?> { ["Picks"] = new List<Color> { Color.Green } });
        var chat = new SignalGrid.Ampelum.Testing.FakeChatClient().EnqueueText("final_answer: [\"Green\"]");

        var prediction = await new ReAct<Picking>(Context(chat), Array.Empty<AIFunction>())
            .ForwardAsync(new Picking { Q = "q" }, [demo], ct);

        prediction.Trace.PromptMessages[2].Text.ShouldBe("final_answer: [\"Green\"]");
        prediction.Value.Picks.ShouldBe([Color.Green]);
    }

    [Fact]
    public void Simba_rule_prompt_shows_list_values()
    {
        var example = new Example(new Dictionary<string, object?> { ["Names"] = new[] { "b", "a" } }, new Dictionary<string, object?>());
        var run = new SimbaOptimizer<Predict<Sorting>>.RunRecord(
            new Dictionary<string, object?> { ["Sorted"] = new List<string> { "a", "b" } }, 1.0, null);

        var prompt = SimbaOptimizer<Predict<Sorting>>.BuildRulePrompt("m", "Sort.", example, run, run);

        prompt.ShouldNotContain("System.");
        prompt.ShouldContain("Names=[\"b\",\"a\"]");
        prompt.ShouldContain("Sorted=[\"a\",\"b\"]");
    }

    [Fact]
    public void Knn_query_text_shows_list_values()
    {
        var example = new Example(new Dictionary<string, object?> { ["Names"] = new[] { "b", "a" } }, new Dictionary<string, object?>());

        KnnFewShot<Predict<Sorting>>.BuildQueryText(example).ShouldBe("[\"b\",\"a\"]");
    }

    // A member removed since the program was saved: there is no name to write, and Format must not throw.
    [Theory]
    [InlineData("json")]
    [InlineData("chat")]
    [InlineData("xml")]
    public void An_enum_number_without_a_name_is_shown_as_the_number(string kind)
    {
        var demo = new Example(
            new Dictionary<string, object?> { ["From"] = 0L },
            new Dictionary<string, object?> { ["Main"] = 99L, ["Others"] = new List<object?> { 98L }, ["Count"] = 1L });
        IAdapter adapter = kind switch
        {
            "json" => new JsonAdapter(),
            "chat" => new ChatAdapter(),
            _ => new SignalGrid.Ampelum.Adapters.XMLAdapter(),
        };

        var messages = adapter.Format(
            SignatureMetadataCache.For<Recolor>(), new Dictionary<string, object?> { ["From"] = Color.Red }, [demo]);

        var shown = messages[2].Text;
        shown.ShouldContain("99");
        shown.ShouldContain("98");
    }
}

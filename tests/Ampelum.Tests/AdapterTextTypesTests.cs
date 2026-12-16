using SignalGrid.Ampelum;
using SignalGrid.Ampelum.Adapters;
using SignalGrid.Ampelum.Exceptions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

/// <summary>Chat, XML and two-step adapters: lists as JSON text, enum names, typed parse failures, records refused.</summary>
public sealed class AdapterTextTypesTests
{
    internal enum Color { Red, Green }

    [Signature("")]
    internal sealed record Plain : ISignature
    {
        [Input] public required string Question { get; init; }
        [Output] public string Answer { get; init; } = "";
    }

    [Signature("")]
    internal sealed record Lists : ISignature
    {
        [Input] public required string[] Names { get; init; }
        [Input] public required List<Color> Wanted { get; init; }
        [Output] public IReadOnlyList<string> Tags { get; init; } = [];
        [Output] public List<Color> Colors { get; init; } = [];
        [Output] public Color Main { get; init; }
        [Output] public Color? Other { get; init; }
    }

    [Signature("")]
    internal sealed record Money : ISignature
    {
        [Input] public required string Text { get; init; }
        [Output] public decimal Total { get; init; }
    }

    static readonly SignatureMetadata Meta = SignatureMetadataCache.For<Lists>();

    static readonly Dictionary<string, object?> Inputs = new()
    {
        ["Names"] = new[] { "café", "b \"c\"" },
        ["Wanted"] = new List<Color> { Color.Green },
    };

    static ChatResponse Reply(string text) => new(new ChatMessage(ChatRole.Assistant, text));

    static string Markers(string tags = "[\"a\",\"b\"]", string colors = "[\"Green\"]", string main = "green", string other = "Red") =>
        $"[[ ## Tags ## ]]\n{tags}\n[[ ## Colors ## ]]\n{colors}\n[[ ## Main ## ]]\n{main}\n[[ ## Other ## ]]\n{other}";

    static string Xml(string tags = "[\"a\",\"b\"]", string colors = "[\"Green\"]", string main = "green", string other = "Red") =>
        $"<Outputs><Tags>{tags}</Tags><Colors>{colors}</Colors><Main>{main}</Main><Other>{other}</Other></Outputs>";

    static void ShouldHoldTheValues(IReadOnlyDictionary<string, object?> outputs)
    {
        ((IReadOnlyList<string>)outputs["Tags"]!).ShouldBe(["a", "b"]);
        ((List<Color>)outputs["Colors"]!).ShouldBe([Color.Green]);
        outputs["Main"].ShouldBe(Color.Green);
        outputs["Other"].ShouldBe(Color.Red);
    }

    [Fact]
    public void Chat_writes_list_inputs_as_json_text()
    {
        var user = new ChatAdapter().Format(Meta, Inputs, [])[^1].Text;

        user.ShouldContain("[\"café\",\"b \\\"c\\\"\"]");
        user.ShouldContain("[\"Green\"]");
    }

    [Fact]
    public void Xml_writes_list_inputs_as_json_text()
    {
        var user = new XMLAdapter().Format(Meta, Inputs, [])[^1].Text;

        System.Xml.Linq.XDocument.Parse(user).Root!.Element("Names")!.Value.ShouldBe("[\"café\",\"b \\\"c\\\"\"]");
        user.ShouldContain("Green");
    }

    [Fact]
    public void Chat_reads_lists_and_enum_names() => ShouldHoldTheValues(new ChatAdapter().Parse(Meta, Reply(Markers())));

    [Fact]
    public void Xml_reads_lists_and_enum_names() => ShouldHoldTheValues(new XMLAdapter().Parse(Meta, Reply(Xml())));

    [Fact]
    public void Chat_and_xml_read_an_empty_list()
    {
        ((List<Color>)new ChatAdapter().Parse(Meta, Reply(Markers(colors: "[]")))["Colors"]!).ShouldBeEmpty();
        ((List<Color>)new XMLAdapter().Parse(Meta, Reply(Xml(colors: "[]")))["Colors"]!).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("[\"a\"", "[]", "Red")]
    [InlineData("[]", "[99]", "Red")]
    [InlineData("[]", "[\"Blue\"]", "Red")]
    [InlineData("[]", "[]", "99")]
    [InlineData("[]", "[]", "Blue")]
    public void Chat_and_xml_wrap_a_bad_value_in_AdapterParseException(string tags, string colors, string main)
    {
        Should.Throw<AdapterParseException>(() => new ChatAdapter().Parse(Meta, Reply(Markers(tags, colors, main))));
        Should.Throw<AdapterParseException>(() => new XMLAdapter().Parse(Meta, Reply(Xml(tags, colors, main))));
    }

    [Fact]
    public void Chat_streaming_finalize_wraps_a_bad_value_too()
    {
        var adapter = new ChatAdapter();
        var state = adapter.OnChunk(Meta, new StreamingParseState("", "", "", new Dictionary<string, object?>(), false), new ChatResponseUpdate(ChatRole.Assistant, Markers(main: "99")));

        Should.Throw<AdapterParseException>(() => adapter.Finalize(Meta, state));
    }

    [Fact]
    public void Chat_formats_a_response_it_can_read_back()
    {
        var adapter = new ChatAdapter();
        var outputs = new Dictionary<string, object?>
        {
            ["Tags"] = new[] { "a", "b" }, ["Colors"] = new List<Color> { Color.Green }, ["Main"] = Color.Green, ["Other"] = Color.Red,
        };

        ShouldHoldTheValues(adapter.Parse(Meta, adapter.FormatResponse(Meta, outputs)));
    }

    [Fact]
    public async Task ChainOfThought_after_a_plain_call_sends_reasoning_in_the_schema()
    {
        var chat = new Recording("""{"reasoning":"r","answer":"a"}""");
        var context = new AmpelumContext(chat, new JsonAdapter(), NullTraceSink.Instance, NullLoggerFactory.Instance);
        var ct = TestContext.Current.CancellationToken;
        await new Predict<Plain>(context).ForwardAsync(new Plain { Question = "q" }, ct: ct);

        await new ChainOfThought<Plain>(context).ForwardAsync(new Plain { Question = "q" }, ct: ct);

        chat.Systems[0].ShouldNotContain("reasoning");
        chat.Systems[1].ShouldContain("\"reasoning\"");
        ((ChatResponseFormatJson)chat.Formats[1]!).Schema!.Value.GetProperty("properties").TryGetProperty("reasoning", out _).ShouldBeTrue();
    }

    [System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonNumberEnumConverter<Level>))]
    internal enum Level { Low, High }

    [Signature("")]
    internal sealed record Numbered : ISignature
    {
        [Input] public required Level At { get; init; }
        [Output] public Level To { get; init; }
    }

    [Fact]
    public void An_enum_with_its_own_number_converter_keeps_it_in_chat_text()
    {
        var meta = SignatureMetadataCache.For<Numbered>();

        new ChatAdapter().Format(meta, new Dictionary<string, object?> { ["At"] = Level.High }, [])[^1].Text.ShouldEndWith("1");
        new ChatAdapter().Parse(meta, Reply("[[ ## To ## ]]\n1"))["To"].ShouldBe(Level.High);
    }

    [Fact]
    public void Chat_reads_a_decimal() =>
        new ChatAdapter().Parse(SignatureMetadataCache.For<Money>(), Reply("[[ ## Total ## ]]\n12.50"))["Total"].ShouldBe(12.50m);

    [Fact]
    public void TwoStep_returns_a_decimal_not_its_text()
    {
        var extraction = new SignalGrid.Ampelum.Testing.FakeChatClient().EnqueueText("{\"Total\":12.50}");

        new TwoStepAdapter(extraction).Parse(SignatureMetadataCache.For<Money>(), Reply("twelve fifty"))["Total"].ShouldBe(12.50m);
    }

    [Signature("")]
    internal sealed record MaybeMoney : ISignature
    {
        [Input] public required string Text { get; init; }
        [Output] public decimal? Maybe { get; init; }
    }

    [Fact]
    public void Xml_reads_a_nullable_decimal() =>
        new XMLAdapter().Parse(SignatureMetadataCache.For<MaybeMoney>(), Reply("<Outputs><Maybe>2.5</Maybe></Outputs>"))["Maybe"].ShouldBe(2.5m);

    [Theory]
    [InlineData("{\"Maybe\":2.5}", "2.5")]
    [InlineData("{\"Maybe\":null}", null)]
    public void TwoStep_returns_a_nullable_decimal_not_its_text(string json, string? expected)
    {
        var extraction = new SignalGrid.Ampelum.Testing.FakeChatClient().EnqueueText(json);

        var value = new TwoStepAdapter(extraction).Parse(SignatureMetadataCache.For<MaybeMoney>(), Reply("text"))["Maybe"];

        value.ShouldBe(expected is null ? null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
    }

    internal sealed record Place(string City);

    [Signature("")]
    internal sealed record Placed : ISignature
    {
        [Input] public required string Text { get; init; }
        [Output] public Place? Where { get; init; }
    }

    [Fact]
    public void TwoStep_refuses_a_record_field_under_its_own_name() =>
        Should.Throw<AdapterFormatException>(() => new TwoStepAdapter(new SignalGrid.Ampelum.Testing.FakeChatClient())
                .Format(SignatureMetadataCache.For<Placed>(), new Dictionary<string, object?> { ["Text"] = "t" }, []))
            .Message.ShouldStartWith("TwoStepAdapter");

    [Signature("")]
    internal sealed record MaybeCount : ISignature
    {
        [Input] public required string Text { get; init; }
        [Output] public int? Count { get; init; }
    }

    [Fact]
    public void Xml_reads_a_nullable_int() =>
        new XMLAdapter().Parse(SignatureMetadataCache.For<MaybeCount>(), Reply("<Outputs><Count>3</Count></Outputs>"))["Count"].ShouldBe(3);

    static IReadOnlyDictionary<string, object?> TwoStepParse(string extracted) =>
        new TwoStepAdapter(new SignalGrid.Ampelum.Testing.FakeChatClient().EnqueueText(extracted)).Parse(Meta, Reply("text"));

    [Fact]
    public void TwoStep_reads_lists_and_enum_names() =>
        ShouldHoldTheValues(TwoStepParse("""{"Tags":["a","b"],"Colors":["Green"],"Main":"green","Other":"Red"}"""));

    [Fact]
    public void TwoStep_wraps_a_bad_enum_in_AdapterParseException() =>
        Should.Throw<AdapterParseException>(() => TwoStepParse("""{"Tags":["a","b"],"Colors":["Green"],"Main":"Blue","Other":"Red"}"""));

    [Fact]
    public void TwoStep_wraps_a_non_object_reply_in_AdapterParseException() =>
        Should.Throw<AdapterParseException>(() => TwoStepParse("[1]"));

    [Signature("")]
    internal sealed record Counted : ISignature
    {
        [Input] public required string Text { get; init; }
        [Output] public int Count { get; init; }
    }

    [Theory]
    [InlineData(typeof(MaybeCount), "{\"Count\":\"3\"}")]
    [InlineData(typeof(MaybeCount), "{\"Count\":\"unknown\"}")]
    [InlineData(typeof(MaybeCount), "{\"Count\":3.5}")]
    [InlineData(typeof(Counted), "{\"Count\":\"abc\"}")]
    [InlineData(typeof(MaybeMoney), "{\"Maybe\":\"12.50\"}")]
    [InlineData(typeof(Money), "{\"Total\":\"12.50\"}")]
    public void TwoStep_wraps_a_value_of_the_wrong_kind_in_AdapterParseException(Type signature, string extracted)
    {
        var adapter = new TwoStepAdapter(new SignalGrid.Ampelum.Testing.FakeChatClient().EnqueueText(extracted));
        var meta = signature == typeof(MaybeCount) ? SignatureMetadataCache.For<MaybeCount>()
            : signature == typeof(Counted) ? SignatureMetadataCache.For<Counted>()
            : signature == typeof(MaybeMoney) ? SignatureMetadataCache.For<MaybeMoney>()
            : SignatureMetadataCache.For<Money>();

        Should.Throw<AdapterParseException>(() => adapter.Parse(meta, Reply("text")));
    }

    [Theory]
    [InlineData("<Outputs><Count></Count></Outputs>")]
    [InlineData("<Outputs><Count/></Outputs>")]
    public void Xml_reads_an_empty_element_as_a_null_number(string reply) =>
        new XMLAdapter().Parse(SignatureMetadataCache.For<MaybeCount>(), Reply(reply))["Count"].ShouldBeNull();

    [Fact]
    public void Xml_reads_back_the_null_values_it_writes()
    {
        var demo = new Example(
            new Dictionary<string, object?> { ["Text"] = "t" },
            new Dictionary<string, object?> { ["Maybe"] = null });
        var adapter = new XMLAdapter();
        var meta = SignatureMetadataCache.For<MaybeMoney>();

        var written = adapter.Format(meta, demo.Inputs, [demo])[2].Text;

        adapter.Parse(meta, Reply(written))["Maybe"].ShouldBeNull();
    }

    sealed class Recording(string reply) : IChatClient
    {
        public List<string> Systems { get; } = [];
        public List<ChatResponseFormat?> Formats { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Systems.Add(messages.First().Text);
            Formats.Add(options?.ResponseFormat);
            return Task.FromResult(Reply(reply));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}

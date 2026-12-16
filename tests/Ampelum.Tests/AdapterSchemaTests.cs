using System.Text.Json;
using System.Text.Json.Serialization;
using SignalGrid.Ampelum;
using SignalGrid.Ampelum.Exceptions;
using Microsoft.Extensions.AI;
using Shouldly;
using Xunit;

/// <summary>JsonAdapter: schema, enum replies, records and decimal, the schema cache and the encoder.</summary>
public sealed class AdapterSchemaTests
{
    internal enum Reason { Damaged, Late }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    internal enum Marked { One, Two }

    [JsonConverter(typeof(JsonStringEnumConverter<MarkedGeneric>))]
    internal enum MarkedGeneric { One, Two }

    [JsonConverter(typeof(LowerConverter))]
    internal enum Custom { Bee, Cee }

    internal sealed class LowerConverter : JsonConverter<Custom>
    {
        public override Custom Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetString() == "bee" ? Custom.Bee : reader.GetString() == "cee" ? Custom.Cee : throw new JsonException("not a Custom");

        public override void Write(Utf8JsonWriter writer, Custom value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString().ToLowerInvariant());
    }

    internal sealed record Line(string Sku, decimal Price, Reason Why);

    [Signature("Classify.")]
    internal sealed record Typed : ISignature
    {
        [Input] public required string Text { get; init; }
        [Output] public Reason Why { get; init; }
        [Output] public string[] Tags { get; init; } = [];
        [Output] public List<Reason> All { get; init; } = [];
        [Output] public Line? First { get; init; }
        [Output] public decimal Total { get; init; }
    }

    [Signature("")]
    internal sealed record Attributed : ISignature
    {
        [Input] public required string Text { get; init; }
        [Output] public Marked A { get; init; }
        [Output] public MarkedGeneric? B { get; init; }
        [Output] public Custom C { get; init; }
    }

    [Signature("")]
    internal sealed record Plain : ISignature
    {
        [Input] public required string Question { get; init; }
        [Output] public string Answer { get; init; } = "";
    }

    internal sealed record Node(string Name, Node? Next);
    internal sealed record Left(Right? Other);
    internal sealed record Right(List<Left> Back);
    internal sealed record Bag(Dictionary<string, string> Items);
    internal sealed record Pair(Line One, Line Two);

    [Signature("")]
    internal sealed record Cyclic : ISignature
    {
        [Input] public required string Text { get; init; }
        [Output] public Node? Head { get; init; }
    }

    [Signature("")]
    internal sealed record CyclicThroughList : ISignature
    {
        [Input] public required string Text { get; init; }
        [Output] public Left? Head { get; init; }
    }

    [Signature("")]
    internal sealed record WithBag : ISignature
    {
        [Input] public required string Text { get; init; }
        [Output] public Bag? Content { get; init; }
    }

    [Signature("")]
    internal sealed record Twice : ISignature
    {
        [Input] public required string Text { get; init; }
        [Output] public Pair? Both { get; init; }
    }

    static ChatResponse Reply(string json) => new(new ChatMessage(ChatRole.Assistant, json));

    static JsonElement Schema<TSig>() where TSig : ISignature =>
        ((ChatResponseFormatJson)new JsonAdapter().BuildResponseFormat(SignatureMetadataCache.For<TSig>())).Schema!.Value;

    static string Full(string why = "\"Late\"", string all = "[\"Damaged\"]", string first = "\"Late\"", string total = "12.50") =>
        $$"""{"why":{{why}},"tags":["a"],"all":{{all}},"first":{"sku":"x","price":1.5,"why":{{first}}},"total":{{total}}}""";

    [Fact]
    public void Schema_carries_enum_values_item_types_and_nested_objects()
    {
        var properties = Schema<Typed>().GetProperty("properties");

        properties.GetProperty("why").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).ShouldBe(["Damaged", "Late"]);
        properties.GetProperty("why").GetProperty("description").GetString().ShouldBe("Why");
        properties.GetProperty("tags").GetProperty("items").GetProperty("type").GetString().ShouldBe("string");
        properties.GetProperty("all").GetProperty("items").GetProperty("enum").GetArrayLength().ShouldBe(2);
        var first = properties.GetProperty("first");
        first.GetProperty("additionalProperties").GetBoolean().ShouldBeFalse();
        first.GetProperty("properties").GetProperty("price").GetProperty("type").GetString().ShouldBe("number");
        properties.GetProperty("total").GetProperty("type").GetString().ShouldBe("number");
        Schema<Typed>().GetProperty("additionalProperties").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public void Enum_record_and_decimal_replies_parse()
    {
        var outputs = new JsonAdapter().Parse(SignatureMetadataCache.For<Typed>(), Reply(Full()));

        outputs["Why"].ShouldBe(Reason.Late);
        ((List<Reason>)outputs["All"]!).ShouldBe([Reason.Damaged]);
        outputs["First"].ShouldBe(new Line("x", 1.5m, Reason.Late));
        outputs["Total"].ShouldBe(12.50m);
    }

    [Fact]
    public void Record_and_decimal_fields_round_trip_with_enum_names()
    {
        var adapter = new JsonAdapter();
        var meta = SignatureMetadataCache.For<Typed>();
        var written = new Dictionary<string, object?>
        {
            ["Why"] = Reason.Late, ["Tags"] = Array.Empty<string>(), ["All"] = new List<Reason>(),
            ["First"] = new Line("y", 0.10m, Reason.Damaged), ["Total"] = 79228162514264337593543950335m,
        };

        var response = adapter.FormatResponse(meta, written);
        var read = adapter.Parse(meta, response);

        response.Text.ShouldContain("\"Late\"");
        read["First"].ShouldBe(written["First"]);
        read["Total"].ShouldBe(written["Total"]);
        ((string[])read["Tags"]!).ShouldBeEmpty();
        ((List<Reason>)read["All"]!).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("99", "[]", "\"Late\"", "1")]
    [InlineData("\"99\"", "[]", "\"Late\"", "1")]
    [InlineData("1", "[]", "\"Late\"", "1")]
    [InlineData("\"Broken\"", "[]", "\"Late\"", "1")]
    [InlineData("\"Late\"", "[99]", "\"Late\"", "1")]
    [InlineData("\"Late\"", "[]", "99", "1")]
    [InlineData("\"Late\"", "[]", "\"Late\"", "\"many\"")]
    [InlineData("\"Late\"", "{}", "\"Late\"", "1")]
    public void A_reply_that_does_not_fit_the_type_is_an_AdapterParseException(string why, string all, string first, string total)
    {
        var meta = SignatureMetadataCache.For<Typed>();

        var error = Should.Throw<AdapterParseException>(() => new JsonAdapter().Parse(meta, Reply(Full(why, all, first, total))));

        error.AdapterName.ShouldBe(nameof(JsonAdapter));
    }

    [Theory]
    [InlineData("99", "\"One\"", "\"bee\"")]
    [InlineData("\"One\"", "99", "\"bee\"")]
    [InlineData("\"One\"", "\"One\"", "\"Bee\"")]
    public void An_attributed_enum_rejects_numbers_and_a_custom_converter_is_kept(string a, string b, string c) =>
        Should.Throw<AdapterParseException>(() => new JsonAdapter().Parse(
            SignatureMetadataCache.For<Attributed>(), Reply($$"""{"a":{{a}},"b":{{b}},"c":{{c}}}""")));

    [Fact]
    public void Attributed_and_custom_enums_parse_their_own_text_and_list_their_values()
    {
        var outputs = new JsonAdapter().Parse(SignatureMetadataCache.For<Attributed>(), Reply("""{"a":"Two","b":"Two","c":"cee"}"""));

        outputs["A"].ShouldBe(Marked.Two);
        outputs["B"].ShouldBe(MarkedGeneric.Two);
        outputs["C"].ShouldBe(Custom.Cee);
        Schema<Attributed>().GetProperty("properties").GetProperty("a").GetProperty("enum").GetArrayLength().ShouldBe(2);
    }

    [Theory]
    [InlineData(typeof(Cyclic))]
    [InlineData(typeof(CyclicThroughList))]
    [InlineData(typeof(WithBag))]
    public void Cyclic_records_and_records_holding_a_dictionary_are_rejected(Type signature) =>
        Should.Throw<SignatureDefinitionException>(() => SignatureMetadataCache.For(signature)).Message.ShouldContain("unsupported type");

    [Fact]
    public void A_record_used_twice_without_a_cycle_is_accepted() =>
        SignatureMetadataCache.For<Twice>().Outputs.Count.ShouldBe(1);

    [Fact]
    public void Invalid_json_is_still_an_AdapterParseException() =>
        Should.Throw<AdapterParseException>(() => new JsonAdapter().Parse(SignatureMetadataCache.For<Typed>(), Reply("{\"why\":")));

    internal abstract record Shape;

    [Signature("")]
    internal sealed record Shaped : ISignature
    {
        [Input] public required string Text { get; init; }
        [Output] public Shape? Shape { get; init; }
    }

    [Fact]
    public void A_reply_for_an_abstract_record_is_an_AdapterParseException() =>
        Should.Throw<AdapterParseException>(() => new JsonAdapter().Parse(SignatureMetadataCache.For<Shaped>(), Reply("""{"shape":{}}""")));

    [Signature("")]
    internal sealed record WithThread : ISignature
    {
        [Input] public required string Text { get; init; }
        [Output] public Thread? Worker { get; init; }
    }

    [Signature("")]
    internal sealed record WithDictionary : ISignature
    {
        [Input] public required string Text { get; init; }
        [Output] public Dictionary<string, int>? Counts { get; init; }
    }

    [Theory]
    [InlineData(typeof(WithThread))]
    [InlineData(typeof(WithDictionary))]
    public void Thread_and_dictionary_fields_stay_rejected(Type signature) =>
        Should.Throw<SignatureDefinitionException>(() => SignatureMetadataCache.For(signature));

    [Signature("")]
    internal sealed record RecordInput : ISignature
    {
        [Input] public required Line Item { get; init; }
        [Output] public string Answer { get; init; } = "";
    }

    [Signature("")]
    internal sealed record RecordListOutput : ISignature
    {
        [Input] public required string Text { get; init; }
        [Output] public List<Line> Lines { get; init; } = [];
    }

    [Theory]
    [InlineData(typeof(RecordInput), "Item")]
    [InlineData(typeof(RecordListOutput), "Lines")]
    public void Chat_and_xml_refuse_a_record_field_by_name(Type signature, string field)
    {
        var meta = SignatureMetadataCache.For(signature);
        var inputs = meta.Inputs.ToDictionary(f => f.Name, f => (object?)"x");

        foreach (var adapter in new IAdapter[] { new ChatAdapter(), new SignalGrid.Ampelum.Adapters.XMLAdapter() })
        {
            var error = Should.Throw<AdapterFormatException>(() => adapter.Format(meta, inputs, []));
            error.Message.ShouldContain(field);
            error.Message.ShouldContain("JsonAdapter");
        }
    }

    [Fact]
    public void The_schema_follows_each_output_type_description_and_optional_flag()
    {
        var adapter = new JsonAdapter();
        static SignatureMetadata Dynamic(Type type, string description, bool optional) => new(
            typeof(Dictionary<string, object?>), "",
            [new Field("q", typeof(string), "q", FieldKind.Input, false)],
            [new Field("answer", type, description, FieldKind.Output, optional)]);
        string System(SignatureMetadata meta) => adapter.Format(meta, new Dictionary<string, object?> { ["q"] = "x" }, [])[0].Text;

        System(Dynamic(typeof(string), "first", false)).ShouldContain("\"string\"");
        System(Dynamic(typeof(bool), "first", false)).ShouldContain("\"boolean\"");
        System(Dynamic(typeof(bool), "second", false)).ShouldContain("second");
        System(Dynamic(typeof(bool), "second", true)).ShouldContain("\"required\":[]");
    }

    [Fact]
    public void Messages_keep_non_ascii_and_quotes_readable()
    {
        const string text = "café \"quoted\" <b> & 'single' \\ done";
        var meta = SignatureMetadataCache.For<Plain>();

        var user = new JsonAdapter().Format(meta, new Dictionary<string, object?> { ["Question"] = text }, [])[^1].Text;

        user.ShouldContain("café \\\"quoted\\\" <b> & 'single'");
        JsonDocument.Parse(user).RootElement.GetProperty("Question").GetString().ShouldBe(text);
    }
}

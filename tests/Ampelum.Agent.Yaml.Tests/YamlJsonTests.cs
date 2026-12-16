using SignalGrid.Ampelum.Agent.Yaml;
using Shouldly;
using Xunit;
using YamlDotNet.Core;

namespace SignalGrid.Ampelum.Agent.Yaml.Tests;

public sealed class YamlJsonTests
{
    public static TheoryData<string> Refused => new()
    {
        "a: &x 1\nb: *x",
        "a: &x 1",
        new string('[', 100000),
        new string('[', YamlJson.MaxDepth + 1) + new string(']', YamlJson.MaxDepth + 1),
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void Guard_refuses_aliases_and_depth(string text)
    {
        Should.Throw<InvalidDataException>(() => YamlJson.Guard(text));
        Should.Throw<InvalidDataException>(() => YamlJson.Read(text));
    }

    [Fact]
    public void Guard_accepts_nesting_up_to_the_limit() =>
        Should.NotThrow(() => YamlJson.Guard(new string('[', YamlJson.MaxDepth) + new string(']', YamlJson.MaxDepth)));

    [Fact]
    public void Quoted_scalars_stay_strings()
    {
        var node = YamlJson.Read("a: \"1\"\nb: 1")!.AsObject();

        node["a"]!.GetValueKind().ShouldBe(System.Text.Json.JsonValueKind.String);
        node["a"]!.GetValue<string>().ShouldBe("1");
        node["b"]!.GetValueKind().ShouldBe(System.Text.Json.JsonValueKind.Number);
        node["b"]!.GetValue<long>().ShouldBe(1);
    }

    [Fact]
    public void Plain_scalars_become_bool_null_and_number()
    {
        var node = YamlJson.Read("t: true\nf: false\nn: null\nm: ~\ni: -7\nd: 1.5\ns: text")!.AsObject();

        node["t"]!.GetValue<bool>().ShouldBeTrue();
        node["f"]!.GetValue<bool>().ShouldBeFalse();
        node["n"].ShouldBeNull();
        node["m"].ShouldBeNull();
        node["i"]!.GetValue<long>().ShouldBe(-7);
        node["d"]!.GetValue<double>().ShouldBe(1.5);
        node["s"]!.GetValue<string>().ShouldBe("text");
    }

    [Fact]
    public void An_empty_plain_value_is_an_empty_string() =>
        YamlJson.Read("a:")!["a"]!.GetValue<string>().ShouldBe("");

    [Fact]
    public void Only_the_first_document_is_read() =>
        YamlJson.Read("a: 1\n---\na: 2")!["a"]!.GetValue<long>().ShouldBe(1);

    [Fact]
    public void Text_with_no_document_throws_InvalidDataException() =>
        Should.Throw<InvalidDataException>(() => YamlJson.Read(""));

    [Fact]
    public void Bad_syntax_throws_YamlException() =>
        Should.Throw<YamlException>(() => YamlJson.Read("a: [1, 2"));
}

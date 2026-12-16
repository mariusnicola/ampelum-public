using System.Text.Json.Nodes;
using SignalGrid.Ampelum.Agent.OpenApi;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.OpenApi;

/// <summary>Seed rows from an object schema: the same schema, seed and index give the same row.</summary>
public sealed class OpenApiSeedTests
{
    private static readonly string[] Statuses = ["exception", "onHold", "accepted", "rejected", "paid"];

    private static JsonObject Invoice() => JsonNode.Parse(
        """
        {"type":"object","properties":{
          "id":{"type":"string"},
          "status":{"type":"string","enum":["exception","onHold","accepted","rejected","paid"]},
          "amount":{"type":"number"},
          "approved":{"type":"boolean"}}}
        """)!.AsObject();

    [Fact]
    public void Seed_is_deterministic()
    {
        var first = OpenApiSeed.Record(Invoice(), 7, 3).ToJsonString();
        var second = OpenApiSeed.Record(Invoice(), 7, 3).ToJsonString();
        var other = OpenApiSeed.Record(Invoice(), 7, 4).ToJsonString();

        second.ShouldBe(first);
        first.ShouldContain("\"id\":\"id-3\"");
        other.ShouldNotBe(first);
    }

    [Fact]
    public void Seed_row_has_every_declared_field_with_an_allowed_enum()
    {
        var schema = Invoice();

        var row = OpenApiSeed.Record(schema, 7, 3);

        var fields = schema["properties"]!.AsObject().Select(p => p.Key).ToList();
        fields.Where(field => !row.ContainsKey(field)).ShouldBeEmpty();
        Statuses.ShouldContain(row["status"]!.GetValue<string>());
    }

    [Fact]
    public void Seed_nested_array_and_date_formats()
    {
        var schema = JsonNode.Parse(
            """
            {"type":"object","properties":{
              "customer":{"type":"object","properties":{"name":{"type":"string"}}},
              "lines":{"type":"array","items":{"type":"object","properties":{"sku":{"type":"string"}}}},
              "placedOn":{"type":"string","format":"date"},
              "placedAt":{"type":"string","format":"date-time"}}}
            """)!.AsObject();

        var row = OpenApiSeed.Record(schema, 1, 2);

        row["customer"]!["name"]!.GetValue<string>().ShouldBe("name-2");
        var lines = row["lines"].ShouldBeOfType<JsonArray>();
        lines.Count.ShouldBe(1);
        lines[0]!["sku"]!.GetValue<string>().ShouldBe("sku-2");
        row["placedOn"]!.GetValue<string>().ShouldBe("2026-12-03");
        row["placedAt"]!.GetValue<string>().ShouldBe("2026-12-03T09:00:00Z");
    }
}

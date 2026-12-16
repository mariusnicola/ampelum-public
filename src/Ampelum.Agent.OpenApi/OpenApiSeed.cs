using System.Globalization;
using System.Text.Json.Nodes;

namespace SignalGrid.Ampelum.Agent.OpenApi;

/// <summary>Deterministic seed rows from an object schema. The same schema, seed and index give the same row.</summary>
public static class OpenApiSeed
{
    private static readonly DateOnly FirstDate = new(2026, 12, 1);

    /// <summary>One row for an object schema. Nested objects recurse; an array gets one item.</summary>
    /// <param name="schema">The object schema.</param>
    /// <param name="seed">Picks among the values of an enum together with <paramref name="index"/>.</param>
    /// <param name="index">The row number; it also sets numbers and dates.</param>
    /// <returns>A row with every property of the schema.</returns>
    public static JsonObject Record(JsonObject schema, int seed, int index)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return Row(schema, seed, index);
    }

    private static JsonObject Row(JsonObject schema, int seed, int index)
    {
        var row = new JsonObject();
        if (schema["properties"] is JsonObject properties)
        {
            foreach (var (name, child) in properties)
            {
                row[name] = Value(name, child as JsonObject ?? new JsonObject(), seed, index);
            }
        }

        return row;
    }

    private static JsonNode? Value(string field, JsonObject schema, int seed, int index)
    {
        if (schema["enum"] is JsonArray choices && choices.Count > 0)
        {
            return choices[Modulo(seed + index, choices.Count)]?.DeepClone();
        }

        if (schema["properties"] is not null)
        {
            return Row(schema, seed, index);
        }

        return OpenApiToolSchema.TypeOf(schema) switch
        {
            "object" => Row(schema, seed, index),
            "array" => new JsonArray(Value(field, schema["items"] as JsonObject ?? new JsonObject(), seed, index)),
            "number" => JsonValue.Create(100 * (index + 1)),
            "integer" => JsonValue.Create(index + 1),
            "boolean" => JsonValue.Create(index % 2 == 0),
            "string" => JsonValue.Create(Text(field, (string?)schema["format"], index)),
            _ => null,
        };
    }

    private static string Text(string field, string? format, int index) => format switch
    {
        "date" => FirstDate.AddDays(index).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        "date-time" => $"{FirstDate.AddDays(index).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}T09:00:00Z",
        _ => $"{field}-{index}",
    };

    private static int Modulo(int value, int count) => ((value % count) + count) % count;
}

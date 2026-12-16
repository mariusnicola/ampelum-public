using System.Text.Json.Nodes;

namespace SignalGrid.Ampelum.Agent.OpenApi;

/// <summary>Reads the shape of an operation's schema.</summary>
public static class OpenApiToolSchema
{
    /// <summary>The schema's type; from a 3.1 list of types the first that is not "null".</summary>
    /// <param name="schema">The schema, or null.</param>
    /// <returns>The type name, or null when the schema names none.</returns>
    public static string? TypeOf(JsonObject? schema) => schema?["type"] switch
    {
        JsonArray list => list.Select(TextOf).FirstOrDefault(type => type is not (null or "null")),
        var one => TextOf(one),
    };

    /// <summary>
    /// A copy in which <c>allOf</c> is folded into the schema that holds it, in the schema itself and at any depth inside
    /// <c>properties</c> and <c>items</c>. The <c>properties</c> and the <c>required</c> names of all parts are kept; for any other
    /// key the first value wins. An <c>allOf</c> under another key (<c>oneOf</c>, <c>additionalProperties</c>, ...) stays as written.
    /// </summary>
    internal static JsonObject Merge(JsonObject schema)
    {
        var merged = new JsonObject();
        foreach (var (key, value) in schema.Where(p => p.Key != "allOf"))
        {
            merged[key] = value switch
            {
                JsonObject map when key == "properties" => new JsonObject(map.Select(p => KeyValuePair.Create(p.Key, Child(p.Value))).ToList()),
                JsonObject items when key == "items" => Merge(items),
                _ => value?.DeepClone(),
            };
        }

        foreach (var part in (schema["allOf"] as JsonArray ?? []).OfType<JsonObject>())
        {
            foreach (var (key, value) in Merge(part))
            {
                if (key == "properties" && value is JsonObject more && merged[key] is JsonObject known)
                {
                    foreach (var (name, property) in more)
                    {
                        known[name] = property?.DeepClone();
                    }
                }
                else if (key == "required" && value is JsonArray names && merged[key] is JsonArray listed)
                {
                    foreach (var name in names.Where(n => !listed.Any(l => JsonNode.DeepEquals(l, n))))
                    {
                        listed.Add(name?.DeepClone());
                    }
                }
                else
                {
                    merged[key] ??= value?.DeepClone();
                }
            }
        }

        return merged;
    }

    private static JsonNode? Child(JsonNode? node) => node is JsonObject schema ? Merge(schema) : node?.DeepClone();

    /// <summary>The node's text; null when it is not a string.</summary>
    internal static string? TextOf(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

using System.Text.Json.Nodes;
using SignalGrid.Ampelum.Agent.Yaml;

namespace SignalGrid.Ampelum.Agent.OpenApi;

/// <summary>
/// Replaces local <c>#/...</c> references with the JSON they point to. A reference back to one that is being expanded
/// stops there, so a recursive schema is expanded once. What the references add is limited in nodes, characters and depth.
/// </summary>
internal static class RefInliner
{
    // The rule: $ref expansion stops with a reason once references have added more than this many nodes.
    private const int MaxNodes = 20000;

    // A few nodes can hold megabytes, so the text of the keys and values that references copy is limited too.
    // The number is not measured: it is the limit the sample documents ("1000000 characters"), and
    // OpenApiReadTests pins it at 1000000 (taken) and 1000001 (refused).
    private const int MaxCharacters = 1000000;

    // Nesting through references follows YamlJson.MaxDepth, the 64 the document text itself may nest to, so one number
    // covers both; it is a chosen limit, not measured. The root counts as level 0 here and as level 1 in YamlJson.

    /// <summary>Returns a copy of the document with every local <c>$ref</c> expanded.</summary>
    public static JsonObject Expand(JsonObject root) => (JsonObject)new Expansion(root).Expand(root, 0)!;

    private sealed class Expansion(JsonObject root)
    {
        private readonly HashSet<string> _active = new(StringComparer.Ordinal);
        private int _added;
        private int _characters;

        public JsonNode? Expand(JsonNode? node, int depth)
        {
            if (_active.Count > 0)
            {
                Count(node);
            }

            if (depth > YamlJson.MaxDepth)
            {
                throw new InvalidDataException($"its $ref references nest deeper than {YamlJson.MaxDepth} levels");
            }

            return node switch
            {
                null => null,
                JsonObject obj when PointerOf(obj) is { } pointer => Follow(pointer, depth),
                JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Expand(p.Value, depth + 1))).ToList()),
                JsonArray array => new JsonArray(array.Select(item => Expand(item, depth + 1)).ToArray()),
                _ => node.DeepClone(),
            };
        }

        private void Count(JsonNode? node)
        {
            if (++_added > MaxNodes)
            {
                throw new InvalidDataException($"its $ref references expand to more than {MaxNodes} nodes");
            }

            _characters += node switch
            {
                JsonObject obj => obj.Sum(p => p.Key.Length),
                JsonValue value => value.TryGetValue<string>(out var text) ? text.Length : value.ToJsonString().Length,
                _ => 0,
            };
            if (_characters > MaxCharacters)
            {
                throw new InvalidDataException($"its $ref references expand to more than {MaxCharacters} characters");
            }
        }

        private static string? PointerOf(JsonObject obj) =>
            obj["$ref"] is JsonValue r && r.TryGetValue<string>(out var pointer) && pointer.StartsWith("#/", StringComparison.Ordinal)
                ? pointer
                : null;

        private JsonNode? Follow(string pointer, int depth)
        {
            if (_active.Contains(pointer))
            {
                return new JsonObject { ["type"] = "object" };
            }

            // References that only point at further references are followed here, without recursion.
            var followed = new HashSet<string>(StringComparer.Ordinal) { pointer };
            var target = Resolve(pointer);
            while (target is JsonObject obj && PointerOf(obj) is { } next)
            {
                if (!followed.Add(next))
                {
                    throw new InvalidDataException($"$ref {next} refers to itself");
                }

                if (followed.Count > YamlJson.MaxDepth)
                {
                    throw new InvalidDataException($"$ref {pointer} is a chain of more than {YamlJson.MaxDepth} references");
                }

                target = Resolve(next);
            }

            _active.Add(pointer);
            try
            {
                return Expand(target, depth + 1);
            }
            finally
            {
                _active.Remove(pointer);
            }
        }

        private JsonNode? Resolve(string pointer)
        {
            JsonNode? current = root;
            foreach (var raw in pointer[2..].Split('/'))
            {
                var segment = raw.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                current = current switch
                {
                    JsonObject obj when obj.TryGetPropertyValue(segment, out var next) => next,
                    JsonArray array when int.TryParse(segment, out var index) && index >= 0 && index < array.Count => array[index],
                    _ => throw new InvalidDataException($"$ref {pointer} does not resolve"),
                };
            }

            return current;
        }
    }
}

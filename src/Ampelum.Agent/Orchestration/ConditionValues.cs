using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SignalGrid.Ampelum.Agent.Orchestration;

/// <summary>
/// What one evaluation reads: one value per name (null when there is none), the moment behind <c>now</c>, the
/// comparisons to report when someone asks, and the first path that had no value.
/// </summary>
internal sealed class ConditionFrame(IReadOnlyDictionary<string, JsonNode?> values, DateTimeOffset now, ICollection<WorkflowComparison>? trace = null)
{
    public IReadOnlyDictionary<string, JsonNode?> Values { get; } = values;

    public DateTimeOffset Now { get; } = now;

    public ICollection<WorkflowComparison>? Trace { get; set; } = trace;

    public string? MissingPath { get; set; }
}

/// <summary>One step of a path: a field name, a list index, or the id of a list element; End is where it ends in the text.</summary>
internal readonly record struct ConditionSegment(string? Field, int? Index, string? Id, int End);

/// <summary>Paths, comparisons and arithmetic over JSON values. A null value means there is none.</summary>
internal static partial class ConditionValues
{
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}(T\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:\d{2})?)?$")]
    private static partial Regex IsoDate();

    /// <summary>Follows the segments from index <paramref name="from"/>; FailedAt is the first segment that found nothing.</summary>
    public static (JsonNode? Node, int? FailedAt) Walk(
        IReadOnlyDictionary<string, JsonNode?> values, JsonNode? node, IReadOnlyList<ConditionSegment> segments, int from = 0)
    {
        for (var at = from; at < segments.Count; at++)
        {
            if (!TryStep(values, node, segments[at], out node)) return (null, at);
        }
        return (node, null);
    }

    static bool TryStep(IReadOnlyDictionary<string, JsonNode?> values, JsonNode? node, ConditionSegment segment, out JsonNode? next)
    {
        next = null;
        switch (node, segment)
        {
            case (JsonArray list, { Field: "count" }):
                next = JsonValue.Create(list.Count);
                return true;
            case (JsonObject map, { Field: { } field }):
                return map.TryGetPropertyValue(field, out next);
            case (JsonArray list, { Index: { } index }):
                if (index >= list.Count) return false;
                next = list[index];
                return true;
            case (JsonArray list, { Id: { } key }):
                next = FindElement(list, key, values);
                return next is not null;
            default:
                return false;
        }
    }

    /// <summary>
    /// A key that is an entry of <paramref name="values"/> picks the first element whose field of that name equals the
    /// entry, else the first whose id equals it; a null entry matches nothing. Any other key matches the id.
    /// </summary>
    public static JsonNode? FindElement(JsonArray list, string key, IReadOnlyDictionary<string, JsonNode?> values)
    {
        if (!values.TryGetValue(key, out var value))
        {
            var wanted = JsonValue.Create(key);
            return First(list, map => map.TryGetPropertyValue("id", out var id) && Compare(id, wanted) == 0);
        }

        return value is null
            ? null
            : First(list, map => map.TryGetPropertyValue(key, out var field) && Compare(field, value) == 0)
                ?? First(list, map => map.TryGetPropertyValue("id", out var id) && Compare(id, value) == 0);
    }

    static JsonNode? First(JsonArray list, Func<JsonObject, bool> test) => list.FirstOrDefault(item => item is JsonObject map && test(map));

    /// <summary>Numbers as numbers, ISO dates as dates, anything else as ordinal text. Null when a side has no value.</summary>
    public static int? Compare(JsonNode? left, JsonNode? right)
    {
        if (left is null || right is null) return null;
        if (IsKind(left, JsonValueKind.Number) && IsKind(right, JsonValueKind.Number))
            return AsNumber(left) is { } x && AsNumber(right) is { } y ? decimal.Compare(x, y) : null;
        if (AsDate(left) is { } first && AsDate(right) is { } second) return first.CompareTo(second);
        return Math.Sign(string.CompareOrdinal(AsText(left), AsText(right)));
    }

    public static bool Holds(string op, int? comparison) => comparison is { } c && op switch
    {
        "==" => c == 0,
        "!=" => c != 0,
        "<" => c < 0,
        "<=" => c <= 0,
        ">" => c > 0,
        _ => c >= 0,
    };

    public static bool IsKind(JsonNode? node, JsonValueKind kind) => node is JsonValue && node.GetValueKind() == kind;

    public static DateTimeOffset? AsDate(JsonNode? node) =>
        IsKind(node, JsonValueKind.String) && IsoDate().IsMatch(AsText(node!))
        && DateTimeOffset.TryParse(AsText(node!), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : null;

    public static JsonNode? Calculate(string op, JsonNode? left, JsonNode? right)
    {
        if (AsNumber(left) is not { } x || AsNumber(right) is not { } y) return null;
        return op switch
        {
            "+" => JsonValue.Create(x + y),
            "-" => JsonValue.Create(x - y),
            "*" => JsonValue.Create(x * y),
            _ => y == 0 ? null : JsonValue.Create(x / y),
        };
    }

    public static decimal? AsNumber(JsonNode? node) =>
        IsKind(node, JsonValueKind.Number) && decimal.TryParse(node!.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    static string AsText(JsonNode node) => IsKind(node, JsonValueKind.String) ? node.GetValue<string>() : node.ToJsonString();
}

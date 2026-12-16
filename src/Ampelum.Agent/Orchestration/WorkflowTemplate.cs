using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SignalGrid.Ampelum.Agent.Orchestration;

/// <summary>
/// Step input text with <c>{path}</c> parts. A text without braces is that string; one part alone keeps the JSON type of
/// its value; several parts are written into the text, strings as they are and every other value as JSON.
/// </summary>
internal static partial class WorkflowTemplate
{
    [GeneratedRegex(@"\{([^{}]*)\}")]
    private static partial Regex Part();

    public static IReadOnlyList<string> Parts(string text) => [.. Part().Matches(text).Select(match => match.Groups[1].Value)];

    public static JsonElement Resolve(string inputName, string text, IReadOnlyDictionary<string, JsonNode?> values, IReadOnlySet<string> names)
    {
        var matches = Part().Matches(text);
        if (matches.Count == 0) return JsonSerializer.SerializeToElement(text);
        if (matches.Count == 1 && matches[0].Value == text) return JsonSerializer.SerializeToElement(ValueOf(inputName, text, matches[0], values, names));
        return JsonSerializer.SerializeToElement(Part().Replace(text, match => Written(ValueOf(inputName, text, match, values, names))));
    }

    static JsonNode ValueOf(string inputName, string text, Match part, IReadOnlyDictionary<string, JsonNode?> values, IReadOnlySet<string> names)
    {
        var inner = part.Groups[1].Value;
        var value = WorkflowValue.Parse(inner, names).Evaluate(values, out var missing);
        if (value is not null) return value;
        var path = missing ?? inner.Trim();
        throw new WorkflowInputException(inputName, path, $"Input '{inputName}': \"{text}\" uses {path}, which has no value.");
    }

    static string Written(JsonNode value) => value is JsonValue text && text.TryGetValue<string>(out var raw) ? raw : value.ToJsonString();
}

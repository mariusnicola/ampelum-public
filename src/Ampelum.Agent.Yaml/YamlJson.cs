using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace SignalGrid.Ampelum.Agent.Yaml;

/// <summary>Reads untrusted YAML (or JSON) text into a JSON tree, refusing aliases and deep nesting.</summary>
public static class YamlJson
{
    private static readonly Regex IntegerText = new(@"^[-+]?[0-9]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex DecimalText = new(
        @"^[-+]?([0-9]+\.[0-9]*|\.[0-9]+|[0-9]+)([eE][-+]?[0-9]+)?\z", RegexOptions.CultureInvariant);

    /// <summary>The deepest nesting of mappings and lists that is read. The 201 YAML and JSON files in the SopToWorkflow demo's scenarios and scenarios-holdout folders nest at most 9 levels (measured 2026-12-09), so 64 leaves headroom; 64 is a chosen limit, not derived from a measure. Deeper text is refused so the recursive readers cannot overflow the stack.</summary>
    public const int MaxDepth = 64;

    /// <summary>Throws for anchors, aliases or nesting over <see cref="MaxDepth"/>.</summary>
    /// <param name="text">The YAML text; it is read as parser events, so deep nesting takes no recursion.</param>
    /// <exception cref="InvalidDataException">The text holds an anchor, an alias, or nests deeper than <see cref="MaxDepth"/>.</exception>
    /// <exception cref="YamlException">The text is not valid YAML.</exception>
    public static void Guard(string text)
    {
        var parser = new Parser(new StringReader(text));
        var depth = 0;
        while (parser.MoveNext())
        {
            if (parser.Current is AnchorAlias || parser.Current is NodeEvent { Anchor.IsEmpty: false })
            {
                throw new InvalidDataException("YAML anchors and aliases are not allowed");
            }

            // Only mappings and lists count: the parser's own nesting also counts the stream and the document.
            depth += parser.Current switch
            {
                MappingStart or SequenceStart => 1,
                MappingEnd or SequenceEnd => -1,
                _ => 0,
            };
            if (depth > MaxDepth)
            {
                throw new InvalidDataException($"it nests deeper than {MaxDepth} levels");
            }
        }
    }

    /// <summary>The first document as JSON; plain scalars become bool, null or number. Quoted scalars stay strings.</summary>
    /// <param name="text">The YAML text; <see cref="Guard"/> runs on it first.</param>
    /// <returns>The document as a JSON tree; <see langword="null"/> when the document is a null scalar.</returns>
    /// <exception cref="InvalidDataException">The guard refuses the text, the text has no document, or a mapping key is not a scalar.</exception>
    /// <exception cref="YamlException">The text is not valid YAML.</exception>
    public static JsonNode? Read(string text)
    {
        Guard(text);
        var stream = new YamlStream();
        stream.Load(new StringReader(text));
        if (stream.Documents.Count == 0)
        {
            throw new InvalidDataException("the file has no YAML document");
        }

        return ToJson(stream.Documents[0].RootNode);
    }

    private static JsonNode? ToJson(YamlNode node) => node switch
    {
        YamlMappingNode mapping => Mapping(mapping),
        YamlSequenceNode sequence => new JsonArray(sequence.Children.Select(ToJson).ToArray()),
        YamlScalarNode scalar => Scalar(scalar),
        _ => throw new InvalidDataException($"unsupported YAML node {node.GetType().Name}"),
    };

    private static JsonObject Mapping(YamlMappingNode mapping)
    {
        var obj = new JsonObject();
        foreach (var entry in mapping.Children)
        {
            if (entry.Key is not YamlScalarNode key)
            {
                throw new InvalidDataException("a mapping key is not a scalar");
            }

            obj.Add(key.Value ?? string.Empty, ToJson(entry.Value));
        }

        return obj;
    }

    private static JsonNode? Scalar(YamlScalarNode scalar)
    {
        var text = scalar.Value ?? string.Empty;
        if (scalar.Style != ScalarStyle.Plain)
        {
            return JsonValue.Create(text);
        }

        switch (text)
        {
            case "null":
            case "~":
                return null;
            case "true":
                return JsonValue.Create(true);
            case "false":
                return JsonValue.Create(false);
        }

        if (IntegerText.IsMatch(text)
            && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole))
        {
            return JsonValue.Create(whole);
        }

        if (DecimalText.IsMatch(text)
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction))
        {
            return JsonValue.Create(fraction);
        }

        return JsonValue.Create(text);
    }
}

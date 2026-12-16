using System.Text.Json.Nodes;
using Microsoft.OpenApi.Reader;
using SignalGrid.Ampelum.Agent.Yaml;

namespace SignalGrid.Ampelum.Agent.OpenApi;

/// <summary>Turns the text of one OpenAPI 3 document into operations. Throws what <see cref="OpenApiToolSource.Read"/> wraps.</summary>
internal static class OpenApiDocumentReader
{
    private static readonly string[] MethodOrder = ["get", "put", "post", "delete", "options", "head", "patch", "trace"];

    // The validator needs a base address; the name is only a label and may not be a valid path, and nothing is fetched.
    private static readonly Uri Location = new("file:///document.yaml");

    public static IReadOnlyList<OpenApiToolOperation> Read(string name, string text)
    {
        var root = YamlJson.Read(text) as JsonObject
            ?? throw new InvalidDataException("the top level is not a mapping");
        if (root.ContainsKey("swagger"))
        {
            throw new InvalidDataException("only OpenAPI 3 is read");
        }

        // First, because it refuses a document whose references would be too much for the reader below.
        var operations = ToOperations(Path.GetFileNameWithoutExtension(name), RefInliner.Expand(root));
        Validate(root);
        return operations;
    }

    private static void Validate(JsonObject root)
    {
        var result = new OpenApiJsonReader().Read(root, Location, new OpenApiReaderSettings());
        var first = result.Diagnostic?.Errors.FirstOrDefault();
        if (first is not null)
        {
            throw new InvalidDataException($"not a valid OpenAPI document: {first.Message}");
        }

        if (result.Document is null)
        {
            throw new InvalidDataException("not an OpenAPI document");
        }
    }

    private static List<OpenApiToolOperation> ToOperations(string system, JsonObject document)
    {
        var operations = new List<OpenApiToolOperation>();
        if (document["paths"] is not JsonObject paths)
        {
            return operations;
        }

        foreach (var (path, item) in paths.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (item is not JsonObject pathItem)
            {
                throw new InvalidDataException($"path {path} is not a mapping");
            }

            foreach (var method in MethodOrder)
            {
                if (pathItem[method] is JsonObject op)
                {
                    operations.Add(ToOperation(system, method, path, pathItem, op));
                }
            }
        }

        return operations;
    }

    private static OpenApiToolOperation ToOperation(string system, string method, string path, JsonObject pathItem, JsonObject op)
    {
        var id = OpenApiToolSchema.TextOf(op["operationId"])
            ?? throw new InvalidDataException($"{method.ToUpperInvariant()} {path} has no operationId");
        return new OpenApiToolOperation(
            system,
            id,
            method.ToUpperInvariant(),
            path,
            MergeParameters(pathItem["parameters"], op["parameters"]),
            MediaSchema(op["requestBody"] as JsonObject),
            ResponseSchema(op),
            OpenApiToolSchema.TextOf(op["description"]));
    }

    /// <summary>Path-level parameters, then operation-level ones; an operation-level one replaces a path-level one with the same name and place.</summary>
    private static List<OpenApiToolParameter> MergeParameters(params JsonNode?[] sources)
    {
        var byKey = new Dictionary<(string Name, string In), OpenApiToolParameter>();
        foreach (var source in sources)
        {
            if (source is not JsonArray list)
            {
                continue;
            }

            foreach (var item in list.OfType<JsonObject>())
            {
                var parameter = ToParameter(item);
                byKey[(parameter.Name, parameter.In)] = parameter;
            }
        }

        return [.. byKey.Values];
    }

    private static OpenApiToolParameter ToParameter(JsonObject item) => new(
        OpenApiToolSchema.TextOf(item["name"]) ?? throw new InvalidDataException("a parameter has no name"),
        OpenApiToolSchema.TextOf(item["in"]) ?? throw new InvalidDataException("a parameter has no in (its place: path, query, header or cookie)"),
        Flag(item["required"]),
        OpenApiToolSchema.TypeOf(item["schema"] as JsonObject));

    private static JsonObject? MediaSchema(JsonObject? owner)
    {
        if (owner?["content"] is not JsonObject content)
        {
            return null;
        }

        var media = content["application/json"] as JsonObject
            ?? content.Select(entry => entry.Value as JsonObject).FirstOrDefault(m => m is not null);
        return media?["schema"] is JsonObject schema ? OpenApiToolSchema.Merge(schema) : null;
    }

    private static JsonObject? ResponseSchema(JsonObject op)
    {
        if (op["responses"] is not JsonObject responses)
        {
            return null;
        }

        foreach (var (code, response) in responses)
        {
            if (code.StartsWith('2') && MediaSchema(response as JsonObject) is { } schema)
            {
                return schema;
            }
        }

        return null;
    }

    private static bool Flag(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
}

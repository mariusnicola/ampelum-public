using System.Text.Json;
using System.Text.Json.Nodes;

namespace SignalGrid.Ampelum.Agent.OpenApi;

/// <summary>The governed tool manifest an operation starts with, before the caller's <c>configure</c> changes it.</summary>
internal static class OpenApiToolManifests
{
    private static readonly string[] Places = ["path", "query", "header", "cookie"];

    private static readonly HashSet<string> ReadMethods = ["GET", "HEAD", "OPTIONS"];

    /// <summary>
    /// Named by the operation id. A read method is <see cref="DangerTier.Safe"/> and reversible; any other method is
    /// <see cref="DangerTier.Mutating"/>, irreversible and asks for confirmation, so a write fails closed.
    /// </summary>
    internal static ToolManifest For(OpenApiToolOperation operation)
    {
        var read = ReadMethods.Contains(operation.Method);
        return new ToolManifest
        {
            Name = operation.Id,
            Description = operation.Description ?? $"{operation.Method} {operation.Path}",
            DangerTier = read ? DangerTier.Safe : DangerTier.Mutating,
            Reversibility = read ? Reversibility.Reversible : Reversibility.Irreversible,
            RequiresConfirmation = !read,
            ArgsSchema = JsonSerializer.SerializeToElement(ArgsSchema(operation)),
        };
    }

    /// <summary>
    /// One object: the parameters by name, then the top-level properties of the request body. A name used in several places
    /// is one property, taken from the first of path, query, header, cookie, and required if any of them is. A parameter
    /// wins over a body property of the same name. A body that is not an object is the property <c>body</c>.
    /// </summary>
    private static JsonObject ArgsSchema(OpenApiToolOperation operation)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var parameter in operation.Parameters.OrderBy(p => Array.IndexOf(Places, p.In)))
        {
            properties.TryAdd(parameter.Name, parameter.Type is null ? new JsonObject() : new JsonObject { ["type"] = parameter.Type });
            if (parameter.Required)
            {
                Require(required, parameter.Name);
            }
        }

        if (operation.RequestSchema is { } body)
        {
            if (body["properties"] is JsonObject fields)
            {
                var bodyRequired = body["required"] as JsonArray ?? [];
                foreach (var (name, schema) in fields.Where(f => !properties.ContainsKey(f.Key)))
                {
                    properties.Add(name, schema?.DeepClone());
                    if (bodyRequired.Any(n => OpenApiToolSchema.TextOf(n) == name))
                    {
                        Require(required, name);
                    }
                }
            }
            else if (OpenApiToolSchema.TypeOf(body) != "object")
            {
                properties.TryAdd("body", body.DeepClone());
            }
        }

        var schemaOfArgs = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required.Count > 0)
        {
            schemaOfArgs["required"] = required;
        }

        return schemaOfArgs;
    }

    private static void Require(JsonArray required, string name)
    {
        if (!required.Any(n => OpenApiToolSchema.TextOf(n) == name))
        {
            required.Add(name);
        }
    }
}

using System.Text.Json.Nodes;

namespace SignalGrid.Ampelum.Agent.OpenApi;

/// <summary>One operation of an OpenAPI 3 document, with its references expanded.</summary>
/// <param name="System">The document's file name without extension.</param>
/// <param name="Id">The operation's <c>operationId</c>.</param>
/// <param name="Method">The HTTP method in upper case.</param>
/// <param name="Path">The path template.</param>
/// <param name="Parameters">Path-level and operation-level parameters; an operation-level one replaces a path-level one with the same name and place.</param>
/// <param name="RequestSchema">The request body schema, with <c>allOf</c> merged; null when there is none.</param>
/// <param name="ResponseSchema">The schema of the first 2xx response that has one; null when there is none.</param>
/// <param name="Description">The operation's description; null when it has none.</param>
public sealed record OpenApiToolOperation(
    string System,
    string Id,
    string Method,
    string Path,
    IReadOnlyList<OpenApiToolParameter> Parameters,
    JsonObject? RequestSchema,
    JsonObject? ResponseSchema,
    string? Description);

/// <summary>One parameter of an operation.</summary>
/// <param name="Name">The parameter name.</param>
/// <param name="In">Where it goes: path, query, header or cookie.</param>
/// <param name="Required">Whether the document marks it required.</param>
/// <param name="Type">The schema type; null when the parameter names none.</param>
public sealed record OpenApiToolParameter(string Name, string In, bool Required, string? Type);

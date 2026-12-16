using System.Text.Json;
using SignalGrid.Ampelum.Agent.Yaml;
using YamlDotNet.Core;

namespace SignalGrid.Ampelum.Agent.OpenApi;

/// <summary>
/// Reads OpenAPI 3 documents into <see cref="OpenApiToolOperation"/> values and offers them as governed tools under their
/// plain operation ids. The loader shows and the dispatcher takes <c>operationId</c> as written, with no prefix.
/// </summary>
public sealed class OpenApiToolSource : IToolSource
{
    private readonly Dictionary<string, (OpenApiToolOperation Operation, ToolManifest Manifest)> _tools = new(StringComparer.Ordinal);

    /// <summary>Creates a source of tools, one per operation, in the order given.</summary>
    /// <param name="operations">The operations, from <see cref="Read"/> or <see cref="LoadAsync"/>.</param>
    /// <param name="configure">Changes the manifest an operation starts with, for example its danger tier or confirmation flag;
    /// the tool name stays the operation id. A raise to <see cref="DangerTier.Destructive"/> needs an observation exemption set
    /// here, because this source issues no observation token. Null keeps every default.</param>
    /// <exception cref="ArgumentException">Two operations share an <c>operationId</c>; the message names both systems.</exception>
    public OpenApiToolSource(
        IReadOnlyList<OpenApiToolOperation> operations,
        Func<OpenApiToolOperation, ToolManifest, ToolManifest>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(operations);
        foreach (var operation in operations)
        {
            var manifest = OpenApiToolManifests.For(operation);
            manifest = (configure?.Invoke(operation, manifest) ?? manifest) with { Name = operation.Id };
            if (!_tools.TryAdd(operation.Id, (operation, manifest)))
            {
                throw new ArgumentException(
                    $"Operation id '{operation.Id}' is in both '{_tools[operation.Id].Operation.System}' and '{operation.System}'.",
                    nameof(operations));
            }
        }
    }

    /// <summary>The manifests this source serves, in operation order, after <c>configure</c> was applied.</summary>
    public IReadOnlyList<ToolManifest> Manifests => [.. _tools.Values.Select(t => t.Manifest)];

    /// <summary>Empty: the tools are named by their operation id alone.</summary>
    public string SourcePrefix => "";

    /// <inheritdoc />
    public Task<IReadOnlyList<ToolSurvey>> SurveyAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ToolSurvey>>(
        [
            .. _tools.Values.Select(t => new ToolSurvey
            {
                Name = t.Manifest.Name,
                Description = t.Manifest.Description,
                DangerTier = t.Manifest.DangerTier,
                RequiresConfirmation = t.Manifest.RequiresConfirmation,
            }),
        ]);

    /// <inheritdoc />
    public Task<ToolManifest?> TryUnpackAsync(string toolName, CancellationToken ct = default) =>
        Task.FromResult(_tools.TryGetValue(toolName, out var tool) ? tool.Manifest : null);

    /// <summary>Registers one handler per operation under its operation id. The dispatcher runs policy, confirmation and audit
    /// first and reaches the handler only for an allowed call; this source makes no HTTP call itself.</summary>
    /// <param name="dispatcher">The dispatcher that will call the operations.</param>
    /// <param name="invoke">Makes the call for one operation with the arguments the dispatcher passes on; an exception it throws
    /// becomes a failed result.</param>
    public void RegisterHandlers(
        ToolDispatcher dispatcher,
        Func<OpenApiToolOperation, IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<ToolResult>> invoke)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(invoke);
        foreach (var (id, tool) in _tools)
        {
            dispatcher.RegisterHandler(id, (args, ct) => invoke(tool.Operation, args, ct));
        }
    }

    /// <summary>The operations of one document's text; <paramref name="name"/> without extension names the system.</summary>
    /// <param name="name">The document's file name; it prefixes every error message.</param>
    /// <param name="text">The YAML or JSON text. Anchors, aliases and nesting over <see cref="YamlJson.MaxDepth"/> are refused. So is a <c>$ref</c> expansion over 20000 nodes, over 1000000 characters, or nested over <see cref="YamlJson.MaxDepth"/> levels.</param>
    /// <returns>The operations, ordered by path (ordinal), then by method: get, put, post, delete, options, head, patch, trace.</returns>
    /// <exception cref="InvalidDataException">The text is not a valid OpenAPI 3 document; the message starts with <paramref name="name"/>.</exception>
    public static IReadOnlyList<OpenApiToolOperation> Read(string name, string text)
    {
        try
        {
            return OpenApiDocumentReader.Read(name, text);
        }
        catch (Exception ex) when (ex is YamlException or InvalidDataException or ArgumentException)
        {
            throw new InvalidDataException($"{name}: {ex.Message}", ex);
        }
    }

    /// <summary>Reads every *.yaml file of a folder, ordered by file name.</summary>
    /// <param name="folder">The folder.</param>
    /// <param name="ct">Cancels the file reads.</param>
    /// <returns>The operations of all files; one bad file fails the load.</returns>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="InvalidDataException">A file cannot be read or is not a valid OpenAPI 3 document; the message starts with its path.</exception>
    public static async Task<IReadOnlyList<OpenApiToolOperation>> LoadAsync(string folder, CancellationToken ct = default)
    {
        if (!Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException($"{folder}: folder does not exist");
        }

        var operations = new List<OpenApiToolOperation>();
        foreach (var file in Directory.GetFiles(folder, "*.yaml").OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            string text;
            try
            {
                text = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidDataException($"{file}: {ex.Message}", ex);
            }

            operations.AddRange(Read(file, text));
        }

        return operations;
    }
}

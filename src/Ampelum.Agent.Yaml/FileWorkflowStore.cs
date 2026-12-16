using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SignalGrid.Ampelum.Agent.Yaml;

/// <summary>One saved workflow. <see cref="Data"/> holds the caller's own fields.</summary>
/// <param name="Id">The name of the files; ASCII letters, digits and dashes.</param>
/// <param name="Title">A short name for lists.</param>
/// <param name="Description">A longer text; empty when there is none.</param>
/// <param name="Created">When it was saved.</param>
/// <param name="Revision">1 for the saved text; each new YAML adds 1. A file written without it reads as 1.</param>
[JsonConverter(typeof(StoredWorkflowConverter))]
public sealed record StoredWorkflow(string Id, string Title, string Description, DateTimeOffset Created, int Revision = 1)
{
    /// <summary>True for the current one. The store sets it on read from <c>index.json</c>; it is not an input.</summary>
    public bool Current { get; init; }

    /// <summary>
    /// The caller's fields. In JSON they stand beside the fields above (camel case names), so a serialized workflow reads
    /// flat. The names of the fields above are reserved. A JSON null value is kept.
    /// </summary>
    public JsonObject Data { get; set; } = [];
}

// System.Text.Json writes a JsonObject marked as extension data as an object without a property name inside the entry
// (measured on .NET 10.0.8: {"id":"a",{"k":1}}, which is not valid JSON), so the flat shape is written and read here.
internal sealed class StoredWorkflowConverter : JsonConverter<StoredWorkflow>
{
    private static readonly string[] Known = ["id", "title", "description", "created", "revision", "current"];

    public override StoredWorkflow Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var node = JsonNode.Parse(ref reader) as JsonObject ?? throw new JsonException("A saved workflow is a JSON object.");
        var created = Field<string>(node, "created") ?? throw new JsonException("'created' is missing.");
        if (!DateTimeOffset.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when))
            throw new JsonException("'created' is not a date and time.");
        var data = (JsonObject)node.DeepClone();
        foreach (var key in Known)
            data.Remove(key);
        return new StoredWorkflow(
            Field<string>(node, "id") ?? throw new JsonException("'id' is missing."),
            Field<string>(node, "title") ?? throw new JsonException("'title' is missing."),
            Field<string>(node, "description") ?? "",
            when,
            node["revision"] is null ? 1 : Field<int>(node, "revision"))
        { Current = Field<bool>(node, "current"), Data = data };
    }

    public override void Write(Utf8JsonWriter writer, StoredWorkflow value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("id", value.Id);
        writer.WriteString("title", value.Title);
        writer.WriteString("description", value.Description);
        writer.WriteString("created", value.Created.ToString("O", CultureInfo.InvariantCulture));
        writer.WriteNumber("revision", value.Revision);
        writer.WriteBoolean("current", value.Current);
        foreach (var (key, field) in value.Data)
        {
            writer.WritePropertyName(key);
            if (field is null)
                writer.WriteNullValue();
            else
                field.WriteTo(writer);
        }
        writer.WriteEndObject();
    }

    private static T? Field<T>(JsonObject node, string key)
    {
        try
        {
            return node[key] is JsonValue value ? value.GetValue<T>() : default;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            throw new JsonException($"'{key}' has the wrong type.", ex);
        }
    }
}

/// <summary>
/// Saved workflows in one folder: <c>id.yaml</c> and <c>id.json</c> for each, <c>index.json</c> naming the current one,
/// and <c>.history</c> with the earlier YAML. One lock covers every store in the process; two processes are not covered.
/// There is no size or count limit, and <c>.history</c> grows with each new YAML. The store does not compile or check YAML.
/// </summary>
/// <param name="folder">The folder; created on the first write.</param>
public sealed class FileWorkflowStore(string folder)
{
    private const string IndexFile = "index.json";
    private const string JsonExtension = ".json";
    private const string YamlExtension = ".yaml";
    private static readonly string[] Reserved = ["id", "title", "description", "created", "revision", "current"];
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>All saved workflows, newest first. An <c>id.yaml</c> without <c>id.json</c>, or the reverse, is not listed.</summary>
    /// <exception cref="InvalidDataException">An entry or <c>index.json</c> is not valid; the message names the file.</exception>
    public Task<IReadOnlyList<StoredWorkflow>> ListAsync(CancellationToken ct = default) => LockedAsync<IReadOnlyList<StoredWorkflow>>(async () =>
    {
        if (!Directory.Exists(folder))
            return [];
        var current = await CurrentIdAsync(ct).ConfigureAwait(false);
        var list = new List<StoredWorkflow>();
        foreach (var file in Directory.GetFiles(folder, "*" + JsonExtension))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (Path.GetExtension(file) == JsonExtension && Path.GetFileName(file) != IndexFile && IsId(id) && File.Exists(PathOf(id, YamlExtension)))
                list.Add(await ReadAsync(id, current, ct).ConfigureAwait(false));
        }
        return list.OrderByDescending(w => w.Created).ThenByDescending(w => w.Id, StringComparer.Ordinal).ToList();
    }, ct);

    /// <summary>One workflow with its YAML, or null when there is no such workflow or the id is not an id.</summary>
    /// <exception cref="InvalidDataException">The entry or <c>index.json</c> is not valid; the message names the file.</exception>
    public Task<(StoredWorkflow Workflow, string Yaml)?> GetAsync(string id, CancellationToken ct = default) =>
        LockedAsync<(StoredWorkflow Workflow, string Yaml)?>(async () => await FindAsync(id, await CurrentIdAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false), ct);

    /// <summary>The current workflow with its YAML, or null when none is current.</summary>
    /// <exception cref="InvalidDataException">The entry or <c>index.json</c> is not valid; the message names the file.</exception>
    public Task<(StoredWorkflow Workflow, string Yaml)?> CurrentAsync(CancellationToken ct = default) => LockedAsync<(StoredWorkflow Workflow, string Yaml)?>(async () =>
    {
        var current = await CurrentIdAsync(ct).ConfigureAwait(false);
        return current is null ? null : await FindAsync(current, current, ct).ConfigureAwait(false);
    }, ct);

    /// <summary>Saves a new workflow at revision 1 with an empty description. It does not become current.</summary>
    /// <param name="yaml">The workflow text.</param>
    /// <param name="title">A short name.</param>
    /// <param name="data">The caller's fields; copied.</param>
    /// <param name="ct">Checked before the lock and in each file read and write.</param>
    /// <exception cref="ArgumentNullException"><paramref name="yaml"/> or <paramref name="title"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="data"/> holds a reserved name.</exception>
    public Task<StoredWorkflow> SaveAsync(string yaml, string title, JsonObject? data = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        ArgumentNullException.ThrowIfNull(title);
        var copy = (JsonObject?)data?.DeepClone() ?? [];
        CheckData(copy);
        return LockedAsync(async () =>
        {
            var now = DateTimeOffset.UtcNow;
            // The id has the shape the sample store has written so far: wf-, date, time, and 6 hex digits (24 bits) so two
            // saves in one second differ.
            var id = $"wf-{now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..6]}";
            var saved = new StoredWorkflow(id, title, "", now) { Data = copy };
            // The YAML first: an id.yaml without id.json is not listed, so a stop in between leaves nothing visible.
            await VersionedFile.ReplaceAsync(PathOf(id, YamlExtension), yaml, ct).ConfigureAwait(false);
            await VersionedFile.ReplaceAsync(PathOf(id, JsonExtension), Serialize(saved), ct).ConfigureAwait(false);
            return saved;
        }, ct);
    }

    /// <summary>Changes title and description. False when there is no such workflow.</summary>
    public Task<bool> RenameAsync(string id, string title, string description, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(description);
        return UpdateAsync(id, w => w with { Title = title, Description = description }, null, ct);
    }

    /// <summary>
    /// Changes the entry and, when given, the YAML, which makes a new revision. It never changes which workflow is current.
    /// With new YAML the writes go in this order: the old YAML is copied to <c>.history/id-revision.yaml</c>, the entry is
    /// written, the YAML is written last. A stop in between leaves the new entry with the old YAML, never the reverse.
    /// </summary>
    /// <param name="id">The workflow.</param>
    /// <param name="change">Gets the stored entry and returns the new one, or null for no change to the entry. It runs under the lock.</param>
    /// <param name="yaml">The new text, or null to keep the old one.</param>
    /// <param name="ct">Checked before the lock and in each file read and write.</param>
    /// <returns>False when there is no such workflow.</returns>
    /// <exception cref="ArgumentException"><paramref name="change"/> returns another id or an entry whose <see cref="StoredWorkflow.Data"/> holds a reserved name; nothing is written.</exception>
    public Task<bool> UpdateAsync(string id, Func<StoredWorkflow, StoredWorkflow>? change, string? yaml = null, CancellationToken ct = default) => LockedAsync(async () =>
    {
        if (await FindAsync(id, null, ct).ConfigureAwait(false) is not { } found)
            return false;
        var changed = change?.Invoke(found.Workflow) ?? found.Workflow;
        if (changed.Id != id)
            throw new ArgumentException($"The change returned the id '{changed.Id}', not '{id}'.", nameof(change));
        CheckData(changed.Data);
        var revision = found.Workflow.Revision + (yaml is null ? 0 : 1);
        if (yaml is not null)
            VersionedFile.KeepOld(PathOf(id, YamlExtension), revision.ToString(CultureInfo.InvariantCulture), ct);
        await VersionedFile.ReplaceAsync(PathOf(id, JsonExtension), Serialize(changed with { Revision = revision }), ct).ConfigureAwait(false);
        if (yaml is not null)
            await VersionedFile.ReplaceAsync(PathOf(id, YamlExtension), yaml, ct).ConfigureAwait(false);
        return true;
    }, ct);

    /// <summary>Makes the workflow current. False when there is no such workflow. Other fields of <c>index.json</c> are kept.</summary>
    public Task<bool> UseAsync(string id, CancellationToken ct = default) => LockedAsync(async () =>
    {
        if (await FindAsync(id, null, ct).ConfigureAwait(false) is null)
            return false;
        await SetCurrentAsync(id, ct).ConfigureAwait(false);
        return true;
    }, ct);

    /// <summary>
    /// Removes the workflow and its old revisions (the files <c>.history/id-digits.yaml</c>); no other becomes current.
    /// False when there is no such workflow.
    /// </summary>
    public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => LockedAsync(async () =>
    {
        if (await FindAsync(id, null, ct).ConfigureAwait(false) is null)
            return false;
        // The YAML first, so a stop in between leaves an entry that is not listed.
        File.Delete(PathOf(id, YamlExtension));
        File.Delete(PathOf(id, JsonExtension));
        var history = Path.Combine(folder, VersionedFile.HistoryFolder);
        if (Directory.Exists(history))
        {
            // The id plus a dash also starts the history of a longer id (a and a-b), so only digits may follow it.
            foreach (var file in Directory.GetFiles(history, id + "-*" + YamlExtension))
            {
                var revision = Path.GetFileNameWithoutExtension(file)[(id.Length + 1)..];
                if (revision.Length > 0 && revision.All(char.IsAsciiDigit))
                    File.Delete(file);
            }
        }
        if (await CurrentIdAsync(ct).ConfigureAwait(false) == id)
            await SetCurrentAsync(null, ct).ConfigureAwait(false);
        return true;
    }, ct);

    /// <summary>Removes the whole folder.</summary>
    public Task DeleteAllAsync(CancellationToken ct = default) => LockedAsync(() =>
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        return Task.FromResult(true);
    }, ct);

    private static async Task<T> LockedAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    // An id comes from a request, so only the shape this class makes is looked up.
    private static bool IsId(string id) => id.Length > 0 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static void CheckData(JsonObject data)
    {
        foreach (var key in data.Select(p => p.Key))
        {
            if (Reserved.Contains(key))
                throw new ArgumentException($"The data key '{key}' is a field of the entry.", nameof(data));
        }
    }

    // The file always says the entry is not current: the index says which one is.
    private static string Serialize(StoredWorkflow workflow) => JsonSerializer.Serialize(workflow with { Current = false }, Json);

    private string PathOf(string id, string extension) => Path.Combine(folder, id + extension);

    private async Task<(StoredWorkflow Workflow, string Yaml)?> FindAsync(string id, string? current, CancellationToken ct)
    {
        if (!IsId(id) || !File.Exists(PathOf(id, YamlExtension)) || !File.Exists(PathOf(id, JsonExtension)))
            return null;
        var workflow = await ReadAsync(id, current, ct).ConfigureAwait(false);
        return (workflow, await File.ReadAllTextAsync(PathOf(id, YamlExtension), ct).ConfigureAwait(false));
    }

    private async Task<StoredWorkflow> ReadAsync(string id, string? current, CancellationToken ct)
    {
        var file = PathOf(id, JsonExtension);
        var text = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
        StoredWorkflow? workflow;
        try
        {
            workflow = JsonSerializer.Deserialize<StoredWorkflow>(text, Json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{file} is not a saved workflow: {ex.Message}", ex);
        }
        if (workflow is null || workflow.Id != id)
            throw new InvalidDataException($"{file} is not a saved workflow: it does not carry the id '{id}'.");
        return workflow with { Current = id == current };
    }

    private async Task<JsonObject> ReadIndexAsync(CancellationToken ct)
    {
        var file = Path.Combine(folder, IndexFile);
        if (!File.Exists(file))
            return [];
        try
        {
            return JsonNode.Parse(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false)) as JsonObject
                ?? throw new InvalidDataException($"{file} is not a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{file} is not valid JSON: {ex.Message}", ex);
        }
    }

    private async Task<string?> CurrentIdAsync(CancellationToken ct) =>
        (await ReadIndexAsync(ct).ConfigureAwait(false))["current"] is JsonValue value && value.TryGetValue<string>(out var id) ? id : null;

    private async Task SetCurrentAsync(string? id, CancellationToken ct)
    {
        var index = await ReadIndexAsync(ct).ConfigureAwait(false);
        index["current"] = id;
        await VersionedFile.ReplaceAsync(Path.Combine(folder, IndexFile), index.ToJsonString(Json), ct).ConfigureAwait(false);
    }
}

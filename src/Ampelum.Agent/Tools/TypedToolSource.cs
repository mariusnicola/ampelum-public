using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace SignalGrid.Ampelum.Agent;

/// <summary>
/// Tools written in C# with a typed input record and a typed output record. The manifest's argument schema comes from
/// the input record and every call goes through the <see cref="ToolDispatcher"/>. A field is required unless its type
/// is nullable. An argument that is missing, unknown or of the wrong type fails the call before the tool runs, and so
/// does an output that does not fit its record; the failed result names the field and is not retryable. Numbers and
/// booleans may arrive as text. Field names are the property names in camel case and are case sensitive.
/// </summary>
public sealed class TypedToolSource : IToolSource
{
    private static readonly JsonSerializerOptions Declared = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { RequireNonNullable } },
    };

    private static readonly JsonSerializerOptions FromText = new(Declared)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new BooleanFromText() },
    };

    // The exporter alone would list every constructor parameter as required, the nullable ones too.
    private static readonly JsonSchemaExporterOptions SchemaOptions = new()
    {
        TreatNullObliviousAsNonNullable = true,
        TransformSchemaNode = (context, node) =>
        {
            if (context.TypeInfo.Kind == JsonTypeInfoKind.Object && node is JsonObject schema && schema["properties"] is JsonObject properties)
            {
                foreach (var computed in context.TypeInfo.Properties.Where(x => !IsInput(x))) properties.Remove(computed.Name);
                schema["required"] = new JsonArray(context.TypeInfo.Properties.Where(x => x.IsRequired).Select(x => (JsonNode?)x.Name).ToArray());
            }

            return node;
        },
    };

    private readonly ConcurrentDictionary<string, ToolManifest> _manifests = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public string SourcePrefix => "";

    /// <summary>Adds a tool to this source and its handler to <paramref name="dispatcher"/>. Register before the loader is first surveyed.</summary>
    /// <exception cref="ArgumentException">A record is not an object with named fields.</exception>
    /// <exception cref="InvalidOperationException">The name is already taken in this source or in the dispatcher.</exception>
    public void Register<TInput, TOutput>(
        ToolDispatcher dispatcher,
        string name,
        string description,
        DangerTier dangerTier,
        Reversibility reversibility,
        Func<TInput, CancellationToken, Task<TOutput>> run)
        where TInput : class
        where TOutput : class
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentNullException.ThrowIfNull(run);
        RequireObject(typeof(TInput), name);
        RequireObject(typeof(TOutput), name);

        var schema = Declared.GetJsonSchemaAsNode(typeof(TInput), SchemaOptions);
        var manifest = new ToolManifest
        {
            Name = name,
            Description = description,
            DangerTier = dangerTier,
            Reversibility = reversibility,
            ArgsSchema = JsonSerializer.SerializeToElement(schema),
        };
        if (dispatcher.HasHandler(name) || !_manifests.TryAdd(name, manifest))
            throw new InvalidOperationException($"Tool '{name}' is already registered.");

        dispatcher.RegisterHandler(name, (args, ct) => InvokeAsync(name, run, args, ct));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ToolSurvey>> SurveyAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ToolSurvey>>(_manifests.Values
            .OrderBy(x => x.Name, StringComparer.Ordinal)
            .Select(x => new ToolSurvey { Name = x.Name, Description = x.Description, DangerTier = x.DangerTier })
            .ToArray());

    /// <inheritdoc />
    public Task<ToolManifest?> TryUnpackAsync(string toolName, CancellationToken ct = default) =>
        Task.FromResult(_manifests.GetValueOrDefault(toolName));

    private static async Task<ToolResult> InvokeAsync<TInput, TOutput>(
        string name,
        Func<TInput, CancellationToken, Task<TOutput>> run,
        IReadOnlyDictionary<string, JsonElement> args,
        CancellationToken ct)
        where TInput : class
        where TOutput : class
    {
        var startedAt = DateTimeOffset.UtcNow;
        var clock = Stopwatch.StartNew();
        ToolResult Failed(string error) => new(name, false, null, error, startedAt, clock.Elapsed);

        // The serializer would drop a value for a property it cannot set.
        if (Declared.GetTypeInfo(typeof(TInput)).Properties.FirstOrDefault(x => !IsInput(x) && args.ContainsKey(x.Name)) is { } fixedField)
            return Failed($"Tool '{name}' got a bad argument: '{fixedField.Name}' is computed, not an input.");

        TInput input;
        try
        {
            input = JsonSerializer.SerializeToElement(args).Deserialize<TInput>(FromText)!;
        }
        catch (JsonException ex)
        {
            return Failed($"Tool '{name}' got a bad argument: {ex.Message}");
        }

        var output = await run(input, ct).ConfigureAwait(false);
        if (output is null) return Failed($"Tool '{name}' returned no output.");
        try
        {
            return new ToolResult(name, true, JsonSerializer.Serialize(output, Declared), null, startedAt, clock.Elapsed);
        }
        catch (JsonException ex)
        {
            return Failed($"Tool '{name}' returned output that does not fit {typeof(TOutput).Name}: {ex.Message}");
        }
    }

    private static void RequireObject(Type type, string name)
    {
        if (Declared.GetTypeInfo(type).Kind != JsonTypeInfoKind.Object)
            throw new ArgumentException($"Tool '{name}': {type.Name} is not a record with named fields.");
    }

    private static bool IsInput(JsonPropertyInfo property) => property.Set is not null || property.AssociatedParameter is not null;

    // A C# `required` member stays required; any other input is required when its type is not nullable.
    private static void RequireNonNullable(JsonTypeInfo type)
    {
        if (type.Kind != JsonTypeInfoKind.Object) return;
        foreach (var property in type.Properties)
            property.IsRequired |= IsInput(property) && !property.IsSetNullable;
    }

    private sealed class BooleanFromText : JsonConverter<bool>
    {
        public override bool Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
        {
            JsonTokenType.True => true,
            JsonTokenType.False => false,
            JsonTokenType.String when bool.TryParse(reader.GetString(), out var value) => value,
            _ => throw new JsonException(),
        };

        public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options) => writer.WriteBooleanValue(value);
    }
}

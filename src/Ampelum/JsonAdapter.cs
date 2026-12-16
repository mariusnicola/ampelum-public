using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using SignalGrid.Ampelum.Exceptions;
using SignalGrid.Ampelum.Internal;
using Microsoft.Extensions.AI;

namespace SignalGrid.Ampelum;

/// <summary>
/// JSON-schema-based adapter for LM providers that support structured (constrained) output.
/// Formats prompts with an embedded JSON schema and parses responses as JSON objects.
/// Implements <see cref="IStructuredOutputAdapter"/> so <c>Predict</c> automatically sets
/// <c>ChatOptions.ResponseFormat</c> when using this adapter.
/// </summary>
/// <remarks>
/// <para>The schema lists enum values, list item types and the properties of record fields, and allows no further
/// properties. A property of a nested type is listed as required only when it is declared <c>required</c> or is a
/// constructor parameter.</para>
/// <para>Enums are written and read as names, and a number in a reply is rejected. An enum type with its own
/// converter keeps it, unless that is the built-in string enum converter. A <c>[JsonConverter]</c> on a record
/// property wins over both.</para>
/// <para>Messages leave quotes, angle brackets and non-ASCII text readable, so they are not safe to paste into HTML.
/// A reply value that does not fit its field type raises <see cref="AdapterParseException"/>.</para>
/// </remarks>
public sealed class JsonAdapter : IAdapter, IStructuredOutputAdapter, ITestableAdapter
{
    readonly bool _strict;
    static readonly ConcurrentDictionary<SchemaKey, (string Text, ChatResponseFormat Format)> _schemaCache = new();
    static readonly AIJsonSchemaCreateOptions _schemaOptions = new()
    {
        TransformOptions = new AIJsonSchemaTransformOptions { DisallowAdditionalProperties = true },
    };

    /// <summary>
    /// Initialises a new <see cref="JsonAdapter"/>.
    /// </summary>
    /// <param name="strict">
    /// When <see langword="true"/> (default), the response must be a bare JSON object.
    /// When <see langword="false"/>, JSON is extracted from surrounding prose using a best-effort span search.
    /// </param>
    public JsonAdapter(bool strict = true) => _strict = strict;

    /// <inheritdoc/>
    public IReadOnlyList<ChatMessage> Format(
        SignatureMetadata signature,
        IReadOnlyDictionary<string, object?> inputs,
        IReadOnlyList<Example> demos)
    {
        // Spec invariant Â§5.8.3: validate inputs and every demo before any serialisation.
        AdapterValidation.ValidateInputs(signature, inputs);

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(signature.Instructions))
            sb.AppendLine(signature.Instructions).AppendLine();
        sb.AppendLine("Respond with a single JSON object matching this schema:");
        sb.AppendLine(SchemaFor(signature).Text);

        var messages = new List<ChatMessage>(2 + demos.Count * 2) { new(ChatRole.System, sb.ToString()) };
        foreach (var demo in demos)
        {
            AdapterValidation.ValidateInputs(signature, demo.Inputs);
            AdapterValidation.ValidateOutputs(signature, demo.Outputs);
            messages.Add(new ChatMessage(ChatRole.User, JsonSerializer.Serialize(Named(signature.Inputs, demo.Inputs), AdapterJson.Options)));
            messages.Add(new ChatMessage(ChatRole.Assistant, JsonSerializer.Serialize(Named(signature.Outputs, demo.Outputs), AdapterJson.Options)));
        }
        messages.Add(new ChatMessage(ChatRole.User, JsonSerializer.Serialize(inputs, AdapterJson.Options)));
        return messages;
    }

    // A demo's values field by field, in their own order; keys that are no field are kept.
    static Dictionary<string, object?> Named(IReadOnlyList<Field> fields, IReadOnlyDictionary<string, object?> values) =>
        values.ToDictionary(
            pair => pair.Key,
            pair => fields.FirstOrDefault(field => field.Name == pair.Key) is { } match
                ? FieldText.Named(match.ClrType, pair.Value)
                : pair.Value);

    // A reply with no text. When the provider cut it at the output limit (finish reason length), a thinking model has spent
    // the whole limit before it wrote an answer: the hint says so, with the tokens used when the provider reported them.
    static string EmptyText(ChatResponse response)
    {
        const string plain = "response text was null or empty";
        if (response.FinishReason != ChatFinishReason.Length)
            return plain;

        var used = response.Usage?.OutputTokenCount is { } tokens ? $" ({tokens} output tokens)" : "";
        return $"{plain}: the model used its whole output limit{used} before it wrote an answer (finish reason: length); " +
               "lower its reasoning effort or raise the output token limit";
    }

    /// <inheritdoc/>
    public IReadOnlyDictionary<string, object?> Parse(SignatureMetadata signature, ChatResponse response)
    {
        if (response.Messages.Count == 0)
            throw new AdapterParseException(signature.SignatureType.Name, nameof(JsonAdapter), "", "response had no messages");

        var text = response.Text;
        if (string.IsNullOrEmpty(text))
            throw new AdapterParseException(
                signature.SignatureType.Name, nameof(JsonAdapter), "",
                EmptyText(response));

        ReadOnlySpan<char> jsonChars;
        if (_strict)
        {
            jsonChars = text.AsSpan();
        }
        else
        {
            var span = text.AsSpan();
            var s = span.IndexOf('{');
            var e = span.LastIndexOf('}');
            if (s < 0 || e < 0 || e <= s)
                throw new AdapterParseException(
                    signature.SignatureType.Name, nameof(JsonAdapter), text,
                    "no JSON object found in lenient mode");
            jsonChars = span.Slice(s, e - s + 1);
        }

        var maxBytes = checked(jsonChars.Length * 4);
        byte[]? rented = null;
        Span<byte> utf8 = maxBytes <= 1024
            ? stackalloc byte[1024]
            : (rented = System.Buffers.ArrayPool<byte>.Shared.Rent(maxBytes));

        try
        {
            var written = Encoding.UTF8.GetBytes(jsonChars, utf8);
            var jsonBytes = utf8[..written];

            var slots = new (int start, int length)[signature.Outputs.Count];
            for (var i = 0; i < slots.Length; i++) slots[i] = (-1, 0);

            try
            {
                ScanRoot(jsonBytes, signature, slots);
            }
            catch (JsonException ex)
            {
                throw new AdapterParseException(
                    signature.SignatureType.Name, nameof(JsonAdapter), text,
                    $"invalid JSON ({ex.Message}); consider lenient mode via new JsonAdapter(strict: false)");
            }

            var outputs = new Dictionary<string, object?>(signature.Outputs.Count);
            for (var i = 0; i < signature.Outputs.Count; i++)
            {
                var f = signature.Outputs[i];
                if (slots[i].start < 0)
                    throw new AdapterParseException(
                        signature.SignatureType.Name, nameof(JsonAdapter), text,
                        $"missing output field '{f.Name}' in JSON response");

                var slice = jsonBytes.Slice(slots[i].start, slots[i].length);
                try
                {
                    outputs[f.Name] = JsonSerializer.Deserialize(slice, f.ClrType, AdapterJson.Options);
                }
                // NotSupportedException: a type the serializer cannot build, such as an abstract record.
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    throw new AdapterParseException(
                        signature.SignatureType.Name, nameof(JsonAdapter), text,
                        $"output field '{f.Name}' does not fit its type: {ex.Message}");
                }
            }
            return outputs;
        }
        finally
        {
            if (rented is not null) System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Walks the top-level object via <see cref="Utf8JsonReader"/>, recording the byte range of
    /// each property whose name (camelCased or PascalCased) matches one of <paramref name="signature"/>'s
    /// outputs. Throws <see cref="JsonException"/> on malformed input.
    /// </summary>
    static void ScanRoot(ReadOnlySpan<byte> jsonBytes, SignatureMetadata signature, (int start, int length)[] slots)
    {
        var reader = new Utf8JsonReader(jsonBytes,
            new JsonReaderOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("root is not a JSON object");

        // Utf8JsonReader.Read() throws JsonException on malformed input; for well-formed
        // input the token sequence after StartObject is (PropertyName, value)* EndObject.
        // The loop exits via the EndObject return; no explicit unterminated-object guard
        // is needed because reader.Read() will surface truncation as a JsonException.
        while (true)
        {
            reader.Read();
            if (reader.TokenType == JsonTokenType.EndObject) return;

            // Utf8JsonReader is constructed from a ReadOnlySpan<byte> here, so HasValueSequence
            // is always false and ValueSpan is the contiguous property-name bytes.
            var nameBytes = reader.ValueSpan.ToArray();
            var matchedIndex = -1;
            for (var i = 0; i < signature.Outputs.Count; i++)
            {
                var fieldName = signature.Outputs[i].Name;
                if (NameMatches(nameBytes, fieldName))
                {
                    matchedIndex = i;
                    break;
                }
            }

            reader.Read();

            if (matchedIndex >= 0 && slots[matchedIndex].start < 0)
            {
                var valueStart = checked((int)reader.TokenStartIndex);
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    reader.Skip();
                }
                var valueEnd = checked((int)reader.BytesConsumed);
                slots[matchedIndex] = (valueStart, valueEnd - valueStart);
            }
            else
            {
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    reader.Skip();
            }
        }
    }

    /// <summary>
    /// Matches a UTF-8 JSON property name against a CLR PascalCase field name, accepting either
    /// the exact PascalCase form or the camelCase form (first character lowercased).
    /// </summary>
    static bool NameMatches(byte[] jsonName, string fieldName)
    {
        if (jsonName.Length != fieldName.Length) return false;
        var pascalOk = true;
        for (var i = 0; i < jsonName.Length; i++)
        {
            if (jsonName[i] != (byte)fieldName[i]) { pascalOk = false; break; }
        }
        if (pascalOk) return true;
        if (jsonName[0] != (byte)char.ToLowerInvariant(fieldName[0])) return false;
        for (var i = 1; i < jsonName.Length; i++)
        {
            if (jsonName[i] != (byte)fieldName[i]) return false;
        }
        return true;
    }

    /// <inheritdoc/>
    public ChatResponseFormat BuildResponseFormat(SignatureMetadata signature) => SchemaFor(signature).Format;

    /// <inheritdoc/>
    public ChatResponse FormatResponse(SignatureMetadata signature, IReadOnlyDictionary<string, object?> outputs)
    {
        var body = new Dictionary<string, object?>(outputs.Count);
        foreach (var f in signature.Outputs)
        {
            if (!outputs.TryGetValue(f.Name, out var v))
                throw new AdapterFormatException($"Missing output '{f.Name}'");
            body[ToCamel(f.Name)] = v;
        }
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, JsonSerializer.Serialize(body, AdapterJson.Options)));
    }

    static (string Text, ChatResponseFormat Format) SchemaFor(SignatureMetadata signature) =>
        _schemaCache.GetOrAdd(
            new SchemaKey(signature.SignatureType, [.. signature.Outputs]),
            static (_, s) =>
            {
                var text = BuildSchema(s);
                using var document = JsonDocument.Parse(text);
                return (text, ChatResponseFormat.ForJsonSchema(document.RootElement.Clone(), s.SignatureType.Name));
            },
            signature);

    static string BuildSchema(SignatureMetadata s)
    {
        var props = new Dictionary<string, JsonElement>();
        var required = new List<string>();
        foreach (var f in s.Outputs)
        {
            props[ToCamel(f.Name)] = AIJsonUtilities.CreateJsonSchema(
                f.ClrType, f.Description, serializerOptions: AdapterJson.Options, inferenceOptions: _schemaOptions);
            if (!f.IsOptional)
                required.Add(ToCamel(f.Name));
        }
        return JsonSerializer.Serialize(new
        {
            type = "object",
            properties = props,
            required,
            additionalProperties = false
        }, AdapterJson.Options);
    }

    static string ToCamel(string name) =>
        char.ToLowerInvariant(name[0]) + name[1..];

    // Everything the schema is built from. The signature type alone is not enough: ChainOfThought adds an output
    // under the same type, and every runtime-built signature shares one type.
    readonly struct SchemaKey(Type signature, Field[] outputs) : IEquatable<SchemaKey>
    {
        readonly Type _signature = signature;
        readonly Field[] _outputs = outputs;

        public bool Equals(SchemaKey other) => _signature == other._signature && _outputs.SequenceEqual(other._outputs);

        public override bool Equals(object? obj) => obj is SchemaKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(_signature);
            foreach (var output in _outputs) hash.Add(output);
            return hash.ToHashCode();
        }
    }
}

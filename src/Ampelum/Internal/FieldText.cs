using System.Collections;
using System.Globalization;
using System.Text.Json;
using SignalGrid.Ampelum.Exceptions;

namespace SignalGrid.Ampelum.Internal;

/// <summary>
/// Field values as text, for the places that do not send one JSON document: the chat and XML adapters write
/// lists as JSON text and enums by name, and the optimizers show lists and records as JSON.
/// </summary>
internal static class FieldText
{
    /// <summary>The text of an enum or of a list field's value, or null when the caller's own formatting applies.</summary>
    internal static string? Structured(Type fieldType, object? value)
    {
        value = Named(fieldType, value);
        if (value is Enum)
        {
            var json = JsonSerializer.Serialize(value, value.GetType(), AdapterJson.Options);
            return json.StartsWith('"') ? JsonSerializer.Deserialize<string>(json) : json;
        }

        // The value's own type is used: a reloaded demo holds a List<object?> where the field says string[].
        var type = Nullable.GetUnderlyingType(fieldType) ?? fieldType;
        return ElementType(type) is not null && value is IEnumerable and not string
            ? JsonSerializer.Serialize(value, value.GetType(), AdapterJson.Options)
            : null;
    }

    /// <summary>
    /// A program saved before enums were written by name holds their numbers: gives those the field's enum type,
    /// for an enum field and for a list of enums. A number without a name, and any other value, is returned as it is.
    /// </summary>
    internal static object? Named(Type fieldType, object? value)
    {
        var type = Nullable.GetUnderlyingType(fieldType) ?? fieldType;
        if (type.IsEnum)
        {
            if (value is not long number) return value;
            var member = Enum.ToObject(type, number);
            // ToString gives names for a member or a [Flags] combination, and digits for a number without a name.
            var text = member.ToString()!;
            return text[0] == '-' || char.IsAsciiDigit(text[0]) ? value : member;
        }

        return ElementType(type) is { } element && (Nullable.GetUnderlyingType(element) ?? element).IsEnum
            && value is IEnumerable items and not string
                ? items.Cast<object?>().Select(item => Named(element, item)).ToList()
                : value;
    }

    /// <summary>All fields as <c>name=value</c>, for a prompt that has no signature to go by.</summary>
    internal static string Describe(IReadOnlyDictionary<string, object?> fields) =>
        string.Join(", ", fields.Select(pair => $"{pair.Key}={Show(pair.Value)}"));

    /// <summary>One value for such a prompt: a list or a record as JSON, anything else as its invariant text.</summary>
    internal static string? Show(object? value) =>
        value is IEnumerable and not string and not byte[] || (value is not null && SignatureMetadataCache.IsRecord(value.GetType()))
            ? JsonSerializer.Serialize(value, value.GetType(), AdapterJson.Options)
            : Convert.ToString(value, CultureInfo.InvariantCulture);

    /// <summary>True when <see cref="Read"/> is the way to read this type.</summary>
    internal static bool IsStructured(Type fieldType)
    {
        var type = Nullable.GetUnderlyingType(fieldType) ?? fieldType;
        return type.IsEnum || ElementType(type) is not null;
    }

    /// <summary>Reads a list from JSON text, or an enum from its name.</summary>
    internal static object? Read(string raw, Type fieldType)
    {
        var type = Nullable.GetUnderlyingType(fieldType) ?? fieldType;
        var text = raw.Trim();
        // An enum name is sent as a JSON string. A number for an enum with its own converter stays a number.
        var quote = type.IsEnum && !(long.TryParse(text, CultureInfo.InvariantCulture, out _) && !AdapterJson.EnumNames.CanConvert(type));
        var json = quote ? JsonSerializer.Serialize(text, AdapterJson.Options) : text;
        return JsonSerializer.Deserialize(json, type, AdapterJson.Options);
    }

    /// <summary>Converts one reply value, turning a value that does not fit into the exception a retry can act on.</summary>
    internal static object? Parse(
        SignatureMetadata signature, Field field, string raw, string response, string adapter, Func<string, Type, object?> convert)
    {
        try
        {
            return convert(raw, field.ClrType);
        }
        // InvalidOperationException: a JsonElement read as a kind it is not, such as text for a number.
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or ArgumentException
            or InvalidCastException or InvalidOperationException)
        {
            throw new AdapterParseException(signature.SignatureType.Name, adapter, response,
                $"output field '{field.Name}' does not fit its type: {ex.Message}");
        }
    }

    /// <summary>Throws when a field is a record, or a list of records: these adapters have no text form for one.</summary>
    internal static void RefuseRecords(SignatureMetadata signature, string adapter)
    {
        foreach (var field in signature.Inputs.Concat(signature.Outputs))
        {
            var type = Nullable.GetUnderlyingType(field.ClrType) ?? field.ClrType;
            while (ElementType(type) is { } element) type = Nullable.GetUnderlyingType(element) ?? element;
            if (SignatureMetadataCache.IsRecord(type))
                throw new AdapterFormatException(
                    $"{adapter} does not support the record field '{field.Name}' of signature '{signature.SignatureType.Name}'. Use JsonAdapter.");
        }
    }

    // byte[] is binary content, not a list.
    static Type? ElementType(Type type) => type == typeof(byte[]) ? null : SignatureMetadataCache.ListElementType(type);
}

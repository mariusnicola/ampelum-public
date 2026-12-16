using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SignalGrid.Ampelum.Internal;

/// <summary>
/// The one set of serializer options the adapters use for schemas, prompts and replies: <see cref="JsonDefaults"/>
/// plus enums as names and an encoder that leaves quotes, angle brackets and non-ASCII text readable.
/// The relaxed encoder is why this stays internal: its output is not safe to paste into HTML.
/// </summary>
internal static class AdapterJson
{
    /// <summary>
    /// Enums are written and read as names; a number is rejected, whether or not it is a defined value.
    /// An enum type with its own converter keeps it, unless that is the built-in string converter, which takes numbers.
    /// </summary>
    internal static JsonConverterFactory EnumNames { get; } = new EnumNameConverter();

    internal static JsonSerializerOptions Options { get; } = Build();

    static JsonSerializerOptions Build()
    {
        var o = new JsonSerializerOptions(JsonDefaults.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        o.Converters.Add(EnumNames);
        o.MakeReadOnly();
        return o;
    }

    sealed class EnumNameConverter : JsonConverterFactory
    {
        static readonly JsonStringEnumConverter Names = new(namingPolicy: null, allowIntegerValues: false);

        public override bool CanConvert(Type typeToConvert)
        {
            if (!typeToConvert.IsEnum) return false;
            var own = typeToConvert.GetCustomAttribute<JsonConverterAttribute>();
            if (own is null) return true;
            var converter = own.ConverterType;
            if (converter is { IsGenericType: true }) converter = converter.GetGenericTypeDefinition();
            return converter == typeof(JsonStringEnumConverter) || converter == typeof(JsonStringEnumConverter<>);
        }

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            Names.CreateConverter(typeToConvert, options);
    }
}

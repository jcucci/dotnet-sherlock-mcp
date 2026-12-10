using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sherlock.MCP.Server.Shared;

public static class JsonHelpers
{
    public const string SchemaVersion = "2.0.0";

    public static readonly JsonSerializerOptions DefaultOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new StrictStringEnumConverterFactory(JsonNamingPolicy.CamelCase) }
    };

    private sealed class StrictStringEnumConverterFactory(JsonNamingPolicy namingPolicy) : JsonConverterFactory
    {
        private readonly JsonStringEnumConverter _inner = new(namingPolicy);

        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
        {
            var inner = _inner.CreateConverter(typeToConvert, options)
                ?? throw new InvalidOperationException($"No enum converter created for {typeToConvert.FullName}.");
            var converterType = typeof(StrictStringEnumConverter<>).MakeGenericType(typeToConvert);
            return (JsonConverter)Activator.CreateInstance(converterType, inner)!;
        }
    }

    private sealed class StrictStringEnumConverter<TEnum>(JsonConverter<TEnum> inner) : JsonConverter<TEnum>
        where TEnum : struct, Enum
    {
        private static readonly bool IsFlags = typeof(TEnum).IsDefined(typeof(FlagsAttribute), inherit: false);
        private static readonly HashSet<ulong> DefinedValues = ComputeDefinedValues();
        private static readonly ulong DefinedMask = ComputeDefinedMask();
        private static readonly bool HasZero = DefinedValues.Contains(0);

        public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            inner.Read(ref reader, typeToConvert, options);

        public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
        {
            var bits = ToBits(value);
            var isNamed = IsFlags
                ? (bits != 0 || HasZero) && (bits & ~DefinedMask) == 0
                : DefinedValues.Contains(bits);

            if (!isNamed)
            {
                writer.WriteStringValue(value.ToString());
                return;
            }

            inner.Write(writer, value, options);
        }

        private static HashSet<ulong> ComputeDefinedValues() =>
            [.. Enum.GetValues<TEnum>().Select(ToBits)];

        private static ulong ComputeDefinedMask()
        {
            ulong mask = 0;
            foreach (var bits in DefinedValues)
                mask |= bits;
            return mask;
        }

        private static ulong ToBits(TEnum value) => Type.GetTypeCode(typeof(TEnum)) switch
        {
            TypeCode.SByte => unchecked((ulong)Convert.ToSByte(value, CultureInfo.InvariantCulture)),
            TypeCode.Int16 => unchecked((ulong)Convert.ToInt16(value, CultureInfo.InvariantCulture)),
            TypeCode.Int32 => unchecked((ulong)Convert.ToInt32(value, CultureInfo.InvariantCulture)),
            TypeCode.Int64 => unchecked((ulong)Convert.ToInt64(value, CultureInfo.InvariantCulture)),
            _ => Convert.ToUInt64(value, CultureInfo.InvariantCulture)
        };
    }

    public static string Envelope(string kind, object data) =>
        JsonSerializer.Serialize(new { kind, version = SchemaVersion, data }, DefaultOptions);

    public static string Envelope(string kind, object data, IReadOnlyList<ToolHint> hints) =>
        hints.Count == 0
            ? Envelope(kind, data)
            : JsonSerializer.Serialize(new { kind, version = SchemaVersion, data, hints }, DefaultOptions);

    public static string Error(string code, string message, object? details = null) =>
        JsonSerializer.Serialize(new { kind = "error", version = SchemaVersion, code, message, details }, DefaultOptions);

    public static string ErrorWithGuidance(
        string code,
        string message,
        string? suggestion = null,
        string[]? alternativeTools = null,
        object? recommendedParams = null,
        object? details = null)
    {
        var error = new Dictionary<string, object?>
        {
            ["kind"] = "error",
            ["version"] = SchemaVersion,
            ["code"] = code,
            ["message"] = message
        };

        if (suggestion != null)
            error["suggestion"] = suggestion;
        if (alternativeTools is { Length: > 0 })
            error["alternativeTools"] = alternativeTools;
        if (recommendedParams != null)
            error["recommendedParams"] = recommendedParams;
        if (details != null)
            error["details"] = details;

        return JsonSerializer.Serialize(error, DefaultOptions);
    }

    public static string Serialize(object obj) =>
        JsonSerializer.Serialize(obj, DefaultOptions);
}

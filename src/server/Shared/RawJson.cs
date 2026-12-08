using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sherlock.MCP.Server.Shared;

[JsonConverter(typeof(RawJsonConverter))]
public readonly struct RawJson
{
    private readonly byte[] _utf8Bytes;

    private RawJson(byte[] utf8Bytes)
    {
        _utf8Bytes = utf8Bytes;
        CharCount = Encoding.UTF8.GetCharCount(utf8Bytes);
    }

    public ReadOnlySpan<byte> Utf8Span => _utf8Bytes;

    public int CharCount { get; }

    public static RawJson Serialize<T>(T value) =>
        new(JsonSerializer.SerializeToUtf8Bytes(value, JsonHelpers.DefaultOptions));

    private sealed class RawJsonConverter : JsonConverter<RawJson>
    {
        public override RawJson Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, RawJson value, JsonSerializerOptions options)
        {
            if (value.Utf8Span.IsEmpty)
            {
                writer.WriteNullValue();
                return;
            }

            writer.WriteRawValue(value.Utf8Span, skipInputValidation: true);
        }
    }
}

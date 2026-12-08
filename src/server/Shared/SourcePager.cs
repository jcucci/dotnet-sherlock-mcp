using System.Buffers;
using System.Text;
using System.Text.Json;
using Sherlock.MCP.Runtime.Caching;

namespace Sherlock.MCP.Server.Shared;

public static class SourcePager
{
    public const int DefaultMaxLines = 400;
    public const int MaxLinesLimit = 5000;
    public const int MaxLineLength = 2000;
    public const int PageCharacterBudget = ResponseSizeHelper.MaxResponseSize - 10_000;

    private static readonly byte[] DataPrefixBytes = ",\"data\":{"u8.ToArray();
    private static readonly byte[] EmptySuffixBytes = "}}"u8.ToArray();
    private static readonly byte[] HintsPrefixBytes = "},\"hints\":"u8.ToArray();

    public static bool TryReadOffset(string? continuationToken, string salt, out int offset)
    {
        offset = 0;
        if (string.IsNullOrWhiteSpace(continuationToken))
            return true;

        return TokenHelper.TryParse(continuationToken, out offset, out var parsedSalt) && parsedSalt == salt && offset >= 0;
    }

    internal static PagedSourceDocument CreateDocument(string kind, object metadata, string source, IReadOnlyList<ToolHint>? hints = null)
    {
        var metadataUtf8 = JsonSerializer.SerializeToUtf8Bytes(metadata, JsonHelpers.DefaultOptions);
        var prefixUtf8 = BuildEnvelopePrefix(kind, metadataUtf8);
        var suffixUtf8 = BuildEnvelopeSuffix(hints);
        var lines = SplitAndClip(source);

        long estimatedBytes = prefixUtf8.Length + suffixUtf8.Length;
        for (var i = 0; i < lines.Length; i++)
            estimatedBytes += InMemoryToolResponseCache.EstimateStringBytes(lines[i].Text) + 24;

        return new PagedSourceDocument(prefixUtf8, suffixUtf8, lines, (int)Math.Min(int.MaxValue, estimatedBytes));
    }

    internal static string Page(PagedSourceDocument document, int offset, int maxLines, string salt, string toolName)
    {
        if (document.ErrorEnvelope != null)
            return document.ErrorEnvelope;

        if (offset > 0 && offset >= document.Lines.Length)
            return InvalidToken();

        var (lineCount, clippedLines) = TakePageRange(document.Lines, offset, maxLines);
        var nextOffset = offset + lineCount;
        var truncated = nextOffset < document.Lines.Length;
        var pageSource = JoinLines(document.Lines, offset, lineCount);
        var nextToken = truncated ? TokenHelper.Make(nextOffset, salt) : null;

        var tailBuffer = new ArrayBufferWriter<byte>(pageSource.Length + 256);
        using (var writer = new Utf8JsonWriter(tailBuffer))
        {
            writer.WriteStartObject();
            WritePagingFields(writer, pageSource, offset + 1, lineCount, document.Lines.Length, truncated, clippedLines, nextToken);
            writer.WriteEndObject();
        }

        var tailInner = tailBuffer.WrittenSpan[1..^1];
        var totalUtf8 = document.PrefixUtf8.Length + tailInner.Length + document.SuffixUtf8.Length;
        var rented = ArrayPool<byte>.Shared.Rent(totalUtf8);
        string envelope;
        try
        {
            var span = rented.AsSpan(0, totalUtf8);
            document.PrefixUtf8.CopyTo(span);
            tailInner.CopyTo(span[document.PrefixUtf8.Length..]);
            document.SuffixUtf8.CopyTo(span[(document.PrefixUtf8.Length + tailInner.Length)..]);
            envelope = Encoding.UTF8.GetString(span);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        return ResponseSizeHelper.ValidateSerializedSize(envelope, toolName) ?? envelope;
    }

    public static string Page(string envelope, int offset, int maxLines, string salt, string toolName)
    {
        using var document = JsonDocument.Parse(envelope);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("source", out var sourceProperty)
            || sourceProperty.ValueKind != JsonValueKind.String)
        {
            return envelope;
        }

        var lines = SplitAndClip(sourceProperty.GetString()!);
        if (offset > 0 && offset >= lines.Length)
            return InvalidToken();

        var (lineCount, clippedLines) = TakePageRange(lines, offset, maxLines);
        var nextOffset = offset + lineCount;
        var truncated = nextOffset < lines.Length;
        var pageSource = JoinLines(lines, offset, lineCount);
        var nextToken = truncated ? TokenHelper.Make(nextOffset, salt) : null;

        var buffer = new ArrayBufferWriter<byte>(Math.Min(envelope.Length, ResponseSizeHelper.MaxResponseSize) + 256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (!property.NameEquals("data"))
                {
                    property.WriteTo(writer);
                    continue;
                }

                writer.WritePropertyName("data");
                writer.WriteStartObject();
                foreach (var dataProperty in data.EnumerateObject())
                {
                    if (IsPagingProperty(dataProperty))
                        continue;

                    dataProperty.WriteTo(writer);
                }

                WritePagingFields(writer, pageSource, offset + 1, lineCount, lines.Length, truncated, clippedLines, nextToken);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        var pagedEnvelope = Encoding.UTF8.GetString(buffer.WrittenSpan);
        return ResponseSizeHelper.ValidateSerializedSize(pagedEnvelope, toolName) ?? pagedEnvelope;
    }

    public static string InvalidToken() =>
        JsonHelpers.Error("InvalidContinuationToken", "The continuation token is invalid or expired.");

    private static bool IsPagingProperty(JsonProperty property) =>
        property.NameEquals("source")
        || property.NameEquals("startLine")
        || property.NameEquals("lineCount")
        || property.NameEquals("totalLines")
        || property.NameEquals("truncated")
        || property.NameEquals("clippedLines")
        || property.NameEquals("continuationToken");

    private static void WritePagingFields(
        Utf8JsonWriter writer,
        string pageSource,
        int startLine,
        int lineCount,
        int totalLines,
        bool truncated,
        int clippedLines,
        string? continuationToken)
    {
        writer.WriteString("source", pageSource);
        writer.WriteNumber("startLine", startLine);
        writer.WriteNumber("lineCount", lineCount);
        writer.WriteNumber("totalLines", totalLines);
        writer.WriteBoolean("truncated", truncated);
        writer.WriteNumber("clippedLines", clippedLines);
        if (continuationToken is null)
            writer.WriteNull("continuationToken");
        else
            writer.WriteString("continuationToken", continuationToken);
    }

    private static byte[] BuildEnvelopePrefix(string kind, byte[] metadataUtf8)
    {
        var headerBuffer = new ArrayBufferWriter<byte>(64 + kind.Length);
        using (var writer = new Utf8JsonWriter(headerBuffer))
        {
            writer.WriteStartObject();
            writer.WriteString("kind", kind);
            writer.WriteString("version", JsonHelpers.SchemaVersion);
            writer.WriteEndObject();
        }

        var headerWithoutClose = headerBuffer.WrittenSpan[..^1];
        var metadataInner = metadataUtf8.Length > 2 ? metadataUtf8.AsSpan(1, metadataUtf8.Length - 2) : ReadOnlySpan<byte>.Empty;

        var prefixBuffer = new ArrayBufferWriter<byte>(headerWithoutClose.Length + DataPrefixBytes.Length + metadataInner.Length + 1);
        prefixBuffer.Write(headerWithoutClose);
        prefixBuffer.Write(DataPrefixBytes);
        if (!metadataInner.IsEmpty)
        {
            prefixBuffer.Write(metadataInner);
            prefixBuffer.Write(","u8);
        }

        return prefixBuffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildEnvelopeSuffix(IReadOnlyList<ToolHint>? hints)
    {
        if (hints is null || hints.Count == 0)
            return EmptySuffixBytes;

        var hintsUtf8 = JsonSerializer.SerializeToUtf8Bytes(hints, JsonHelpers.DefaultOptions);
        var buffer = new ArrayBufferWriter<byte>(HintsPrefixBytes.Length + hintsUtf8.Length + 1);
        buffer.Write(HintsPrefixBytes);
        buffer.Write(hintsUtf8);
        buffer.Write("}"u8);
        return buffer.WrittenSpan.ToArray();
    }

    private static (string Text, bool Clipped)[] SplitAndClip(string source)
    {
        var rawLines = source.Split('\n');
        var lines = new (string Text, bool Clipped)[rawLines.Length];
        for (var i = 0; i < rawLines.Length; i++)
            lines[i] = Clip(rawLines[i]);

        return lines;
    }

    private static (string Text, bool Clipped) Clip(string line) =>
        line.Length <= MaxLineLength
            ? (line, false)
            : ($"{line[..MaxLineLength]} /* {line.Length - MaxLineLength} more characters clipped */", true);

    private static (int Count, int ClippedLines) TakePageRange((string Text, bool Clipped)[] lines, int offset, int maxLines)
    {
        var limit = Math.Min(maxLines, lines.Length - offset);
        var count = 0;
        var clippedLines = 0;
        var used = 0;
        for (var i = 0; i < limit; i++)
        {
            var line = lines[offset + i];
            var cost = ResponseSizeHelper.EstimateJsonStringLength(line.Text);
            if (count > 0 && used + cost > PageCharacterBudget)
                break;

            count++;
            if (line.Clipped)
                clippedLines++;
            used += cost;
        }

        return (count, clippedLines);
    }

    private static string JoinLines((string Text, bool Clipped)[] lines, int offset, int count)
    {
        if (count == 0)
            return string.Empty;
        if (count == 1)
            return lines[offset].Text;

        var totalChars = count - 1;
        for (var i = 0; i < count; i++)
            totalChars += lines[offset + i].Text.Length;

        return string.Create(totalChars, (lines, offset, count), static (destination, state) =>
        {
            var pos = 0;
            for (var i = 0; i < state.count; i++)
            {
                if (i > 0)
                    destination[pos++] = '\n';

                var text = state.lines[state.offset + i].Text;
                text.AsSpan().CopyTo(destination[pos..]);
                pos += text.Length;
            }
        });
    }
}

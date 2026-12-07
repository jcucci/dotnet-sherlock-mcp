using System.Text;

namespace Sherlock.MCP.Runtime.SourceLink;

public sealed record SourceSlice(string Text, int StartLine, int EndLine);

public static class SourceSlicer
{
    public static string Decode(byte[] content)
    {
        using var reader = new StreamReader(new MemoryStream(content), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    public static ParsedSourceDocument Parse(string document) => ParsedSourceDocument.Parse(document);

    public static SourceSlice Slice(string document, MemberSourceLocation location) =>
        ParsedSourceDocument.Parse(document).Slice(location);

    internal static string Dedent(string[] lines)
    {
        var indent = lines
            .Where(line => line.Trim().Length > 0)
            .Select(line => line.Length - line.TrimStart().Length)
            .DefaultIfEmpty(0)
            .Min();
        return string.Join('\n', lines.Select(line => line.Length >= indent ? line[indent..] : line.TrimStart()));
    }
}

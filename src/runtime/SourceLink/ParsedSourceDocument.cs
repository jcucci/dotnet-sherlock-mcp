namespace Sherlock.MCP.Runtime.SourceLink;

public sealed class ParsedSourceDocument
{
    private readonly record struct LineSpan(int Start, int End);

    private readonly string _text;
    private readonly LineSpan[] _lines;
    private readonly List<CSharpMemberScanner.Span> _members;

    private ParsedSourceDocument(string text, LineSpan[] lines, List<CSharpMemberScanner.Span> members)
    {
        _text = text;
        _lines = lines;
        _members = members;
    }

    public static ParsedSourceDocument Parse(string document) =>
        new(document, ComputeLines(document), CSharpMemberScanner.Scan(document));

    public SourceSlice Slice(MemberSourceLocation location)
    {
        if (_lines.Length == 0)
            return new SourceSlice(string.Empty, 1, 1);

        if (MemberSpan(location.AnchorLine, location.AnchorColumn) is { } span)
            return SliceSpan(span);

        var start = Math.Clamp(location.StartLine, 1, _lines.Length);
        var end = Math.Clamp(location.EndLine, start, _lines.Length);
        return new SourceSlice(SourceSlicer.Dedent(ExtractLines(start, end)), start, end);
    }

    private CSharpMemberScanner.Span? MemberSpan(int anchorLine, int anchorColumn)
    {
        if (anchorLine < 1 || anchorLine > _lines.Length) return null;

        var line = _lines[anchorLine - 1];
        var lineLength = line.End - line.Start;
        int position;
        if (anchorColumn > 1 && lineLength > 0)
        {
            position = line.Start + Math.Min(anchorColumn - 1, lineLength - 1);
        }
        else
        {
            var offset = 0;
            while (offset < lineLength && char.IsWhiteSpace(_text[line.Start + offset])) offset++;
            position = line.Start + offset;
        }

        if (FindMemberSpan(position) is { } span)
            return span;

        if (position < line.End && char.IsWhiteSpace(_text[position]))
        {
            var next = position;
            while (next < line.End && char.IsWhiteSpace(_text[next])) next++;
            if (next < line.End && FindMemberSpan(next) is { } nextSpan)
                return nextSpan;
        }

        return null;
    }

    private CSharpMemberScanner.Span? FindMemberSpan(int position)
    {
        var lo = 0;
        var hi = _members.Count - 1;
        var match = -1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (_members[mid].Start <= position)
            {
                match = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return match >= 0 && position < _members[match].End ? _members[match] : null;
    }

    private SourceSlice SliceSpan(CSharpMemberScanner.Span span)
    {
        var startLine = GetLineNumber(span.Start);
        var endLine = GetLineNumber(span.End);

        if (startLine == endLine)
            return new SourceSlice(_text.AsSpan(span.Start, span.End - span.Start).Trim().ToString(), startLine, endLine);

        var lines = ExtractLines(startLine, endLine);
        var firstLine = _lines[startLine - 1];
        if (HasNonWhitespace(_text, firstLine.Start, span.Start))
        {
            var indentLength = lines[0].Length - lines[0].TrimStart().Length;
            lines[0] = lines[0][..indentLength] + _text[span.Start..firstLine.End];
        }

        var lastLine = _lines[endLine - 1];
        if (HasNonWhitespace(_text, span.End, lastLine.End))
            lines[^1] = _text[lastLine.Start..span.End];

        return new SourceSlice(SourceSlicer.Dedent(lines), startLine, endLine);
    }

    private string[] ExtractLines(int startLine, int endLine)
    {
        var lines = new string[endLine - startLine + 1];
        for (var i = 0; i < lines.Length; i++)
        {
            var line = _lines[startLine - 1 + i];
            lines[i] = _text[line.Start..line.End];
        }
        return lines;
    }

    private int GetLineNumber(int position)
    {
        var lo = 0;
        var hi = _lines.Length - 1;
        var match = 0;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (_lines[mid].Start <= position)
            {
                match = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return match + 1;
    }

    private static LineSpan[] ComputeLines(string text)
    {
        if (text.Length == 0) return [];

        var lines = new List<LineSpan>();
        var lineStart = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is not ('\r' or '\n' or '\u0085' or '\u2028' or '\u2029')) continue;

            lines.Add(new LineSpan(lineStart, i));
            if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            lineStart = i + 1;
        }
        lines.Add(new LineSpan(lineStart, text.Length));
        return lines.ToArray();
    }

    private static bool HasNonWhitespace(string text, int start, int end)
    {
        for (var i = start; i < end; i++)
            if (!char.IsWhiteSpace(text[i])) return true;
        return false;
    }
}

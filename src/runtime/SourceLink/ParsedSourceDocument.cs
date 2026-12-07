using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Sherlock.MCP.Runtime.SourceLink;

public sealed class ParsedSourceDocument
{
    private readonly SourceText _text;
    private readonly SyntaxNode _root;

    private ParsedSourceDocument(SourceText text, SyntaxNode root)
    {
        _text = text;
        _root = root;
    }

    public static ParsedSourceDocument Parse(string document)
    {
        var tree = CSharpSyntaxTree.ParseText(document);
        return new ParsedSourceDocument(tree.GetText(), tree.GetRoot());
    }

    public SourceSlice Slice(MemberSourceLocation location)
    {
        if (_text.Lines.Count == 0)
            return new SourceSlice(string.Empty, 1, 1);

        if (MemberSpan(location.AnchorLine, location.AnchorColumn) is { } span)
            return SliceSpan(span);

        var start = Math.Clamp(location.StartLine, 1, _text.Lines.Count);
        var end = Math.Clamp(location.EndLine, start, _text.Lines.Count);
        return new SourceSlice(SourceSlicer.Dedent(ExtractLines(start, end)), start, end);
    }

    private TextSpan? MemberSpan(int anchorLine, int anchorColumn)
    {
        if (anchorLine < 1 || anchorLine > _text.Lines.Count) return null;

        var line = _text.Lines[anchorLine - 1];
        int position;
        if (anchorColumn > 1 && line.Span.Length > 0)
        {
            position = line.Start + Math.Min(anchorColumn - 1, line.Span.Length - 1);
        }
        else
        {
            var lineText = line.ToString();
            position = line.Start + (lineText.Length - lineText.TrimStart().Length);
        }

        var member = _root.FindToken(position).Parent?
            .AncestorsAndSelf()
            .FirstOrDefault(node => node is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or BaseTypeDeclarationSyntax);
        if (member is null or BaseTypeDeclarationSyntax) return null;

        var docComment = member.GetLeadingTrivia().FirstOrDefault(trivia => trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia)
            || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia));
        var startPosition = docComment.RawKind != 0 ? docComment.FullSpan.Start : member.SpanStart;
        return TextSpan.FromBounds(startPosition, member.Span.End);
    }

    private SourceSlice SliceSpan(TextSpan span)
    {
        var startLine = _text.Lines.GetLineFromPosition(span.Start).LineNumber + 1;
        var endLine = _text.Lines.GetLineFromPosition(span.End).LineNumber + 1;

        if (startLine == endLine)
            return new SourceSlice(_text.ToString(span).Trim(), startLine, endLine);

        var lines = ExtractLines(startLine, endLine);
        var firstLine = _text.Lines[startLine - 1];
        if (HasNonWhitespace(_text, firstLine.Start, span.Start))
        {
            var indentLength = lines[0].Length - lines[0].TrimStart().Length;
            lines[0] = lines[0][..indentLength] + _text.ToString(TextSpan.FromBounds(span.Start, firstLine.End));
        }

        var lastLine = _text.Lines[endLine - 1];
        if (HasNonWhitespace(_text, span.End, lastLine.End))
            lines[^1] = _text.ToString(TextSpan.FromBounds(lastLine.Start, span.End));

        return new SourceSlice(SourceSlicer.Dedent(lines), startLine, endLine);
    }

    private string[] ExtractLines(int startLine, int endLine)
    {
        var lines = new string[endLine - startLine + 1];
        for (var i = 0; i < lines.Length; i++)
            lines[i] = _text.Lines[startLine - 1 + i].ToString();
        return lines;
    }

    private static bool HasNonWhitespace(SourceText text, int start, int end)
    {
        for (var i = start; i < end; i++)
            if (!char.IsWhiteSpace(text[i])) return true;
        return false;
    }
}

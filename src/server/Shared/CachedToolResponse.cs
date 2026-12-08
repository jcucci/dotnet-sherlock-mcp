using System.Text.Json;
using ModelContextProtocol.Protocol;
using Sherlock.MCP.Runtime.Caching;

namespace Sherlock.MCP.Server.Shared;

internal sealed class CachedToolResponse
{
    private readonly ContentBlock[] _content;
    private readonly string _text;
    private ParsedStructuredContent? _structured;

    public CachedToolResponse(ToolResponse response)
    {
        _text = response.Text;
        var textBlock = new TextContentBlock { Text = response.Text };
        if (response.Links.Count == 0)
        {
            _content = [textBlock];
        }
        else
        {
            var content = new ContentBlock[1 + response.Links.Count];
            content[0] = textBlock;
            for (var i = 0; i < response.Links.Count; i++)
                content[i + 1] = response.Links[i];
            _content = content;
        }

        EstimatedBytes = EstimateBytes(response);
        StructuredOutput.Register(_content, this);
    }

    public int EstimatedBytes { get; }

    public CallToolResult ToCallToolResult() => new()
    {
        Content = _content,
        StructuredContent = Volatile.Read(ref _structured)?.Element
    };

    public JsonElement? GetOrParseStructuredContent()
    {
        var existing = Volatile.Read(ref _structured);
        if (existing is not null)
            return existing.Element;

        JsonElement? parsed = null;
        if (_text is ['{', ..])
        {
            try
            {
                using var document = JsonDocument.Parse(_text);
                parsed = document.RootElement.Clone();
            }
            catch (JsonException)
            {
            }
        }

        var box = new ParsedStructuredContent(parsed);
        var winner = Interlocked.CompareExchange(ref _structured, box, null) ?? box;
        return winner.Element;
    }

    private static int EstimateBytes(ToolResponse response)
    {
        long total = InMemoryToolResponseCache.EstimateStringBytes(response.Text);
        if (response.Text is ['{', ..])
            total += response.Text.Length;
        for (var i = 0; i < response.Links.Count; i++)
        {
            var link = response.Links[i];
            total += 64
                + InMemoryToolResponseCache.EstimateStringBytes(link.Uri)
                + InMemoryToolResponseCache.EstimateStringBytes(link.Name);
            if (link.MimeType is { } mimeType)
                total += InMemoryToolResponseCache.EstimateStringBytes(mimeType);
            if (link.Description is { } description)
                total += InMemoryToolResponseCache.EstimateStringBytes(description);
            if (link.Title is { } title)
                total += InMemoryToolResponseCache.EstimateStringBytes(title);
        }

        return (int)Math.Min(int.MaxValue, total);
    }

    private sealed class ParsedStructuredContent(JsonElement? element)
    {
        public JsonElement? Element { get; } = element;
    }
}

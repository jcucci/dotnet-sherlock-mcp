namespace Sherlock.MCP.Server.Shared;

internal sealed class PagedSourceDocument
{
    private PagedSourceDocument(string errorEnvelope)
    {
        ErrorEnvelope = errorEnvelope;
        PrefixUtf8 = [];
        SuffixUtf8 = [];
        Lines = [];
    }

    internal PagedSourceDocument(byte[] prefixUtf8, byte[] suffixUtf8, (string Text, bool Clipped)[] lines, int estimatedBytes)
    {
        PrefixUtf8 = prefixUtf8;
        SuffixUtf8 = suffixUtf8;
        Lines = lines;
        EstimatedBytes = estimatedBytes;
    }

    public static PagedSourceDocument Error(string errorEnvelope) => new(errorEnvelope);

    public string? ErrorEnvelope { get; }

    public byte[] PrefixUtf8 { get; }

    public byte[] SuffixUtf8 { get; }

    public (string Text, bool Clipped)[] Lines { get; }

    public int EstimatedBytes { get; }
}

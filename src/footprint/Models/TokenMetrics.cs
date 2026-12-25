namespace Sherlock.MCP.Footprint.Models;

public sealed record TokenMetrics(
    int Utf8Bytes,
    int Chars,
    int Lines,
    int Cl100kTokens,
    int O200kTokens)
{
    public static TokenMetrics Zero { get; } = new(0, 0, 0, 0, 0);

    public static TokenMetrics operator +(TokenMetrics left, TokenMetrics right) => new(
        left.Utf8Bytes + right.Utf8Bytes,
        left.Chars + right.Chars,
        left.Lines + right.Lines,
        left.Cl100kTokens + right.Cl100kTokens,
        left.O200kTokens + right.O200kTokens);

    public static TokenMetrics operator -(TokenMetrics left, TokenMetrics right) => new(
        left.Utf8Bytes - right.Utf8Bytes,
        left.Chars - right.Chars,
        left.Lines - right.Lines,
        left.Cl100kTokens - right.Cl100kTokens,
        left.O200kTokens - right.O200kTokens);
}

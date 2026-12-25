using System.Text;
using Microsoft.ML.Tokenizers;
using Sherlock.MCP.Footprint.Models;

namespace Sherlock.MCP.Footprint;

public sealed class TokenCounter
{
    private readonly Tokenizer _cl100k;
    private readonly Tokenizer _o200k;

    public TokenCounter()
    {
        _cl100k = TiktokenTokenizer.CreateForEncoding("cl100k_base");
        _o200k = TiktokenTokenizer.CreateForEncoding("o200k_base");
    }

    public TokenMetrics Measure(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
            return TokenMetrics.Zero;

        return new TokenMetrics(
            Utf8Bytes: Encoding.UTF8.GetByteCount(text),
            Chars: text.Length,
            Lines: CountLines(text),
            Cl100kTokens: _cl100k.CountTokens(text),
            O200kTokens: _o200k.CountTokens(text));
    }

    public static int CountLines(string text)
    {
        if (text.Length == 0)
            return 0;

        var lines = 1;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
                lines++;
        }

        return lines;
    }
}

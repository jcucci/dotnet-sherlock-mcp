using System.Security.Cryptography;

namespace Sherlock.MCP.Runtime.SourceLink;

public sealed record SourceDocument(string Path, Guid HashAlgorithm, byte[] Hash, byte[]? EmbeddedSource, string? Url)
{
    public const int MaxBytes = 5 * 1024 * 1024;

    private static readonly Guid Sha1 = new("ff1816ec-aa5e-4d10-87f7-6f4963833460");
    private static readonly Guid Sha256 = new("8829d00f-11b8-4213-878b-770e8597ac16");
    private static readonly Guid Sha384 = new("d99cfeb1-8c43-444a-8a6c-b61269d2a0bf");
    private static readonly Guid Sha512 = new("ef2d1afc-6550-46d6-b14b-d70afe9a5566");

    public bool HasChecksum => ExpectedHashLength(HashAlgorithm) is { } expected && Hash.Length == expected;

    public string ChecksumHex => Convert.ToHexString(Hash).ToLowerInvariant();

    public byte[]? Verify(byte[] content)
    {
        if (!HasChecksum) return null;
        if (HashMatches(content)) return content;

        if (WithLineEndings(content, crlf: true) is { } crlf && HashMatches(crlf))
            return crlf;

        if (WithLineEndings(content, crlf: false) is { } lf && HashMatches(lf))
            return lf;

        return null;
    }

    private bool HashMatches(byte[] content)
    {
#pragma warning disable CA5350 // SHA-1 is what older PDBs record; it only checks content identity
        var actual = HashAlgorithm == Sha256 ? SHA256.HashData(content)
            : HashAlgorithm == Sha384 ? SHA384.HashData(content)
            : HashAlgorithm == Sha512 ? SHA512.HashData(content)
            : HashAlgorithm == Sha1 ? SHA1.HashData(content)
            : null;
#pragma warning restore CA5350
        return actual != null && actual.AsSpan().SequenceEqual(Hash);
    }

    private static int? ExpectedHashLength(Guid algorithm) =>
        algorithm == Sha256 ? SHA256.HashSizeInBytes
            : algorithm == Sha384 ? SHA384.HashSizeInBytes
            : algorithm == Sha512 ? SHA512.HashSizeInBytes
            : algorithm == Sha1 ? SHA1.HashSizeInBytes
            : null;

    private static byte[]? WithLineEndings(byte[] content, bool crlf)
    {
        var delta = 0;
        for (var i = 0; i < content.Length; i++)
        {
            if (crlf)
            {
                if (content[i] == '\n' && (i == 0 || content[i - 1] != '\r')) delta++;
            }
            else if (content[i] == '\r' && i + 1 < content.Length && content[i + 1] == '\n')
            {
                delta--;
            }
        }

        if (delta == 0) return null;

        var output = new byte[content.Length + delta];
        var written = 0;
        for (var i = 0; i < content.Length; i++)
        {
            var isCrBeforeLf = content[i] == '\r' && i + 1 < content.Length && content[i + 1] == '\n';
            if (isCrBeforeLf) continue;
            if (content[i] == '\n' && crlf) output[written++] = (byte)'\r';
            output[written++] = content[i];
        }
        return output;
    }
}

public static class BoundedReader
{
    public static byte[]? ReadAll(Stream stream, int maxBytes)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > maxBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}

public sealed record MemberSourceLocation(
    SourceDocument Document, int StartLine, int EndLine, int AnchorLine, int AnchorColumn = 1);

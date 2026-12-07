using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Sherlock.MCP.Runtime.SourceLink;

public sealed record FetchResult(byte[]? Content, string? Failure, bool Transient = false)
{
    public static FetchResult Failed(string failure) => new(null, failure);

    public static FetchResult TransientFailure(string failure) => new(null, failure, Transient: true);
}

public interface ISourceFetcher
{
    string PolicyStamp { get; }

    Task<FetchResult> FetchAsync(SourceDocument document, CancellationToken cancellationToken);
}

public sealed class SourceFetcher : ISourceFetcher
{
    public const int MaxDocumentBytes = SourceDocument.MaxBytes;
    public const int MaxRedirects = 3;
    public const long DefaultMaxCacheBytes = 50L * 1024 * 1024;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultDownloadTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultUnreachableCooldown = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StaleTempFileAge = TimeSpan.FromMinutes(5);

    private readonly RuntimeOptions _options;
    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _downloadTimeout;
    private readonly TimeSpan _unreachableCooldown;
    private readonly long _maxCacheBytes;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _unreachableHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _cachePruneLock = new();

    public SourceFetcher(
        RuntimeOptions options,
        HttpClient http,
        TimeSpan? timeout = null,
        TimeSpan? downloadTimeout = null,
        TimeSpan? unreachableCooldown = null,
        long? maxCacheBytes = null,
        TimeProvider? timeProvider = null)
    {
        _options = options;
        _http = http;
        _timeout = timeout ?? DefaultTimeout;
        _downloadTimeout = downloadTimeout ?? DefaultDownloadTimeout;
        _unreachableCooldown = unreachableCooldown ?? DefaultUnreachableCooldown;
        _maxCacheBytes = maxCacheBytes ?? DefaultMaxCacheBytes;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string PolicyStamp => $"{_options.SourceFetch}|{string.Join(',', _options.SourceFetchHosts)}";

    public static HttpClient CreateHttpClient() =>
        new(CreateHttpHandler()) { Timeout = Timeout.InfiniteTimeSpan };

    public static SocketsHttpHandler CreateHttpHandler(Func<string, CancellationToken, ValueTask<IPAddress[]>>? resolveDns = null)
    {
        var resolver = resolveDns ?? ((host, ct) => new ValueTask<IPAddress[]>(Dns.GetHostAddressesAsync(host, ct)));
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = async (context, cancellationToken) =>
            {
                if (context.DnsEndPoint.Port != 443)
                    throw new SourceFetchBlockedException(
                        $"Refusing to connect to non-HTTPS port {context.DnsEndPoint.Port} on '{context.DnsEndPoint.Host}'.");

                var addresses = await resolver(context.DnsEndPoint.Host, cancellationToken);
                if (addresses.Length == 0)
                    throw new HttpRequestException($"No IP addresses resolved for '{context.DnsEndPoint.Host}'.");

                var disallowed = addresses.FirstOrDefault(address => !IsPublicAddress(address));
                if (disallowed != null)
                    throw new SourceFetchBlockedException(
                        $"Refusing to connect to non-public address '{disallowed}' for '{context.DnsEndPoint.Host}'.");

                Exception? lastError = null;
                foreach (var address in addresses)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (OperationCanceledException)
                    {
                        socket.Dispose();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        socket.Dispose();
                        lastError = ex;
                    }
                }

                throw new HttpRequestException(
                    $"Could not connect to '{context.DnsEndPoint.Host}' ({lastError?.Message ?? "no reachable addresses"}).",
                    lastError);
            }
        };
    }

    public async Task<FetchResult> FetchAsync(SourceDocument document, CancellationToken cancellationToken)
    {
        if (document.Url is null)
            return FetchResult.Failed("The PDB has no Source Link entry for this document.");
        if (!Uri.TryCreate(document.Url, UriKind.Absolute, out var uri))
            return FetchResult.Failed($"Source Link URL '{document.Url}' is not a valid absolute URL.");
        if (UrlRefusal(uri) is { } urlRefusal)
            return FetchResult.Failed(urlRefusal);
        if (PolicyRefusal(uri) is { } refusal)
            return FetchResult.Failed(refusal);
        if (!document.HasChecksum)
            return FetchResult.Failed("The PDB has no supported checksum for this document.");
        if (ReadCached(document) is { } cached)
            return new FetchResult(cached, null);

        var content = await DownloadAsync(uri, cancellationToken);
        if (content.Content is not { } bytes) return content;
        if (document.Verify(bytes) is not { } verified)
            return FetchResult.Failed($"Content at {document.Url} does not match the checksum recorded in the PDB.");

        WriteCached(document, verified);
        return new FetchResult(verified, null);
    }

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out var length))
            return false;

        if (address.AddressFamily == AddressFamily.InterNetwork && length == 4)
        {
            byte a = bytes[0], b = bytes[1], c = bytes[2];
            return !(a == 0
                || a == 10
                || (a == 100 && (b & 0xC0) == 64)
                || a == 127
                || (a == 169 && b == 254)
                || (a == 172 && (b & 0xF0) == 16)
                || (a == 192 && b == 0 && c == 0)
                || (a == 192 && b == 0 && c == 2)
                || (a == 192 && b == 168)
                || (a == 198 && (b & 0xFE) == 18)
                || (a == 198 && b == 51 && c == 100)
                || (a == 203 && b == 0 && c == 113)
                || a >= 224);
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6 && length == 16)
        {
            if ((bytes[0] & 0xE0) != 0x20)
                return false;
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00)
                return false;
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8)
                return false;
            if (bytes[0] == 0x20 && bytes[1] == 0x02)
                return false;
            return true;
        }

        return false;
    }

    private static string? UrlRefusal(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps)
            return $"Source Link URL '{uri}' is not an https URL.";
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return $"Source Link URL '{uri}' must not contain userinfo.";
        if (uri.Port != 443)
            return $"Source Link URL '{uri}' must use the default HTTPS port (443).";

        var host = uri.DnsSafeHost.TrimEnd('.');
        if (string.IsNullOrWhiteSpace(host)
            || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return $"Source Link URL '{uri}' targets a local host, which is not allowed.";

        if (IPAddress.TryParse(host, out var ip) && !IsPublicAddress(ip))
            return $"Source Link URL '{uri}' targets non-public IP address '{ip}', which is not allowed.";

        return null;
    }

    private string? RedirectRefusal(Uri from, Uri to)
    {
        if (UrlRefusal(to) is { } urlRefusal)
            return $"{from} redirected to '{to}': {urlRefusal}";
        if (PolicyRefusal(to) is { } policyRefusal)
            return $"{from} redirected to another host. {policyRefusal}";
        return null;
    }

    private string? PolicyRefusal(Uri uri) => _options.SourceFetch switch
    {
        SourceFetchMode.Off => "Source Link fetching is off (sourceFetch=off).",
        SourceFetchMode.KnownHosts when !IsKnownHost(uri.Host) =>
            $"Host '{uri.Host}' is not in sourceFetchHosts; add it with update_runtime_options addSourceFetchHosts, or set sourceFetch=any.",
        _ => null
    };

    private bool IsKnownHost(string host) => _options.SourceFetchHosts.Any(pattern => HostMatches(host, pattern));

    private static bool HostMatches(string host, string pattern) =>
        pattern.StartsWith("*.", StringComparison.Ordinal)
            ? host.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase)
            : string.Equals(host, pattern, StringComparison.OrdinalIgnoreCase);

    private async Task<FetchResult> DownloadAsync(Uri uri, CancellationToken cancellationToken)
    {
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (TryGetUnreachableFailure(uri.Host) is { } cooledDown) return cooledDown;

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("sherlock-mcp");
            using var response = await SendAsync(request, cancellationToken);
            if (response.Failure is { } failure) return failure;

            var message = response.Message!;
            if (!IsRedirect(message)) return await ReadResponseAsync(uri, message, cancellationToken);
            if (!TryResolveRedirect(uri, message, out var next, out var redirectError))
                return FetchResult.Failed(redirectError!);
            if (RedirectRefusal(uri, next!) is { } refusal) return FetchResult.Failed(refusal);
            uri = next!;
        }
        return FetchResult.Failed($"{uri} redirected more than {MaxRedirects} times.");
    }

    private static bool TryResolveRedirect(Uri current, HttpResponseMessage message, out Uri? next, out string? error)
    {
        next = null;
        error = null;

        Uri? location;
        try
        {
            location = message.Headers.Location;
        }
        catch (UriFormatException)
        {
            error = $"{current} returned a malformed redirect Location header.";
            return false;
        }

        if (location is null)
        {
            error = message.Headers.Contains("Location")
                ? $"{current} returned a malformed redirect Location header."
                : $"{current} returned a redirect without a Location header.";
            return false;
        }

        if (!Uri.TryCreate(current, location, out next))
        {
            error = $"{current} returned a malformed redirect Location '{location}'.";
            return false;
        }

        return true;
    }

    private static bool IsRedirect(HttpResponseMessage message) => (int)message.StatusCode is 301 or 302 or 303 or 307 or 308;

    private static bool IsTransientStatus(HttpStatusCode statusCode) =>
        (int)statusCode >= 500 || statusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout;

    private async Task<FetchResult> ReadResponseAsync(Uri uri, HttpResponseMessage message, CancellationToken cancellationToken)
    {
        if (!message.IsSuccessStatusCode)
        {
            var status = $"{uri} returned HTTP {(int)message.StatusCode} ({message.StatusCode}).";
            return IsTransientStatus(message.StatusCode) ? FetchResult.TransientFailure(status) : FetchResult.Failed(status);
        }
        if (message.Content.Headers.ContentLength > MaxDocumentBytes)
            return FetchResult.Failed($"{uri} is larger than {MaxDocumentBytes / (1024 * 1024)} MB.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_downloadTimeout);
        try
        {
            return await ReadCappedAsync(uri, message.Content, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return FetchResult.TransientFailure($"Downloading {uri} timed out.");
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            return FetchResult.TransientFailure($"Downloading {uri} failed ({ex.Message}).");
        }
    }

    private async Task<SendResult> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            return new SendResult(await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token), null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new SendResult(null, Unreachable(request.RequestUri!, "timed out"));
        }
        catch (SourceFetchBlockedException ex)
        {
            return new SendResult(null, FetchResult.Failed(ex.Message));
        }
        catch (HttpRequestException ex) when (FindBlockedException(ex) is { } blocked)
        {
            return new SendResult(null, FetchResult.Failed(blocked.Message));
        }
        catch (HttpRequestException ex) when (ex.StatusCode is { } statusCode)
        {
            var status = $"{request.RequestUri} returned HTTP {(int)statusCode} ({statusCode}): {ex.Message}";
            return new SendResult(null, IsTransientStatus(statusCode)
                ? FetchResult.TransientFailure(status)
                : FetchResult.Failed(status));
        }
        catch (HttpRequestException ex)
        {
            return new SendResult(null, Unreachable(request.RequestUri!, ex.Message));
        }
        catch (IOException ex)
        {
            return new SendResult(null, Unreachable(request.RequestUri!, ex.Message));
        }
        catch (UriFormatException ex)
        {
            return new SendResult(null, FetchResult.Failed($"Source Link URL '{request.RequestUri}' is malformed ({ex.Message})."));
        }
    }

    private static SourceFetchBlockedException? FindBlockedException(Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
            if (current is SourceFetchBlockedException blocked) return blocked;
        return null;
    }

    private sealed class SourceFetchBlockedException(string message) : HttpRequestException(message);

    private sealed record SendResult(HttpResponseMessage? Message, FetchResult? Failure) : IDisposable
    {
        public void Dispose() => Message?.Dispose();
    }

    private static async Task<FetchResult> ReadCappedAsync(Uri uri, HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxDocumentBytes)
                return FetchResult.Failed($"{uri} is larger than {MaxDocumentBytes / (1024 * 1024)} MB.");
            buffer.Write(chunk, 0, read);
        }
        return new FetchResult(buffer.ToArray(), null);
    }

    private FetchResult? TryGetUnreachableFailure(string host)
    {
        if (!_unreachableHosts.TryGetValue(host, out var until)) return null;
        if (_timeProvider.GetUtcNow() < until)
            return FetchResult.TransientFailure($"Host '{host}' was recently unreachable; retrying after cooldown.");

        _unreachableHosts.TryRemove(new KeyValuePair<string, DateTimeOffset>(host, until));
        return null;
    }

    private FetchResult Unreachable(Uri uri, string reason)
    {
        _unreachableHosts[uri.Host] = _timeProvider.GetUtcNow() + _unreachableCooldown;
        return FetchResult.TransientFailure($"Host '{uri.Host}' is unreachable ({reason}); backing off temporarily.");
    }

    private string? CachePath(SourceDocument document) =>
        document.HasChecksum ? Path.Combine(_options.StateDirectory, "sources", document.ChecksumHex) : null;

    private byte[]? ReadCached(SourceDocument document)
    {
        if (CachePath(document) is not { } path || !File.Exists(path)) return null;
        try
        {
            var length = new FileInfo(path).Length;
            if (length is 0 or > MaxDocumentBytes) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (BoundedReader.ReadAll(stream, MaxDocumentBytes) is not { } bytes) return null;
            var verified = document.Verify(bytes);
            if (verified != null) TouchCacheEntry(path);
            return verified;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void WriteCached(SourceDocument document, byte[] content)
    {
        if (CachePath(document) is not { } path || content.Length > _maxCacheBytes) return;

        string? temp = null;
        try
        {
            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            temp = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(temp, content);
            File.Move(temp, path, overwrite: true);
            temp = null;
            TouchCacheEntry(path);
            PruneCache(directory, keepPath: path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            if (temp != null) TryDeleteFile(temp);
        }
    }

    private void TouchCacheEntry(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, _timeProvider.GetUtcNow().UtcDateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void PruneCache(string directory, string keepPath)
    {
        lock (_cachePruneLock)
        {
            List<(string Path, long Length, DateTime LastWriteUtc)> entries = [];
            long totalBytes = 0;
            var staleCutoff = _timeProvider.GetUtcNow().UtcDateTime - StaleTempFileAge;

            foreach (var file in Directory.EnumerateFiles(directory))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists) continue;
                    if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        if (info.LastWriteTimeUtc <= staleCutoff) TryDeleteFile(file);
                        continue;
                    }
                    entries.Add((file, info.Length, info.LastWriteTimeUtc));
                    totalBytes += info.Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            if (totalBytes <= _maxCacheBytes) return;

            entries.Sort((a, b) => a.LastWriteUtc.CompareTo(b.LastWriteUtc));
            foreach (var entry in entries)
            {
                if (totalBytes <= _maxCacheBytes) break;
                if (string.Equals(entry.Path, keepPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (TryDeleteFile(entry.Path))
                    totalBytes -= entry.Length;
            }
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

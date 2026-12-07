using System.Net;
using System.Security.Cryptography;
using System.Text;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.SourceLink;

namespace Sherlock.MCP.Tests;

public class SourceFetcherTests
{
    private static readonly byte[] Content = Encoding.UTF8.GetBytes("class C { }");
    private static readonly Guid Sha1Algorithm = new("ff1816ec-aa5e-4d10-87f7-6f4963833460");
    private static readonly Guid Sha256Algorithm = new("8829d00f-11b8-4213-878b-770e8597ac16");
    private static readonly Guid Sha384Algorithm = new("d99cfeb1-8c43-444a-8a6c-b61269d2a0bf");
    private static readonly Guid Sha512Algorithm = new("ef2d1afc-6550-46d6-b14b-d70afe9a5566");

    [Fact]
    public async Task Fetch_ReturnsVerifiedContentAndCachesItOnDisk()
    {
        var options = Options();
        var handler = new FakeHandler(_ => Ok(Content));

        var first = await new SourceFetcher(options, new HttpClient(handler)).FetchAsync(Document(), default);
        var second = await new SourceFetcher(options, new HttpClient(handler)).FetchAsync(Document(), default);

        Assert.Equal(Content, first.Content);
        Assert.Equal(Content, second.Content);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Fetch_RejectsContentThatDoesNotMatchTheChecksum()
    {
        var fetcher = new SourceFetcher(Options(), new HttpClient(new FakeHandler(_ => Ok(Encoding.UTF8.GetBytes("tampered")))));

        var result = await fetcher.FetchAsync(Document(), default);

        Assert.Null(result.Content);
        Assert.Contains("checksum", result.Failure);
    }

    [Theory]
    [InlineData("line one\r\nline two\r\n", "line one\nline two\n")]
    [InlineData("line one\nline two\n", "line one\r\nline two\r\n")]
    public async Task Fetch_AcceptsContentThatDiffersOnlyInLineEndings(string built, string served)
    {
        var builtBytes = Encoding.UTF8.GetBytes(built);
        var document = new SourceDocument("/nonexistent/a.cs", Sha256Algorithm, SHA256.HashData(builtBytes), null, "https://raw.githubusercontent.com/a.cs");
        var fetcher = new SourceFetcher(Options(), new HttpClient(new FakeHandler(_ => Ok(Encoding.UTF8.GetBytes(served)))));

        var result = await fetcher.FetchAsync(document, default);

        Assert.Equal(builtBytes, result.Content);
    }

    [Fact]
    public async Task Fetch_BacksOffUnreachableHostUntilCooldownExpires()
    {
        var clock = new FakeTimeProvider();
        var calls = 0;
        var handler = new FakeHandler(_ => ++calls == 1 ? throw new HttpRequestException("connection refused") : Ok(Content));
        var fetcher = new SourceFetcher(Options(), new HttpClient(handler), unreachableCooldown: TimeSpan.FromSeconds(30), timeProvider: clock);

        var first = await fetcher.FetchAsync(Document(), default);
        var duringCooldown = await fetcher.FetchAsync(Document("https://raw.githubusercontent.com/acme/other.cs"), default);
        clock.Advance(TimeSpan.FromSeconds(31));
        var afterCooldown = await fetcher.FetchAsync(Document("https://raw.githubusercontent.com/acme/other.cs"), default);

        Assert.True(first.Transient);
        Assert.Contains("unreachable", first.Failure);
        Assert.True(duringCooldown.Transient);
        Assert.Contains("cooldown", duringCooldown.Failure);
        Assert.Equal(Content, afterCooldown.Content);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Fetch_ChecksUnreachableCooldownOnRedirectTargetHost()
    {
        var clock = new FakeTimeProvider();
        var options = Options();
        var handler = new FakeHandler(request => request.RequestUri!.Host == "gitlab.com"
            ? throw new HttpRequestException("connection refused")
            : Redirect("https://gitlab.com/acme/a.cs"));
        var fetcher = new SourceFetcher(options, new HttpClient(handler), unreachableCooldown: TimeSpan.FromMinutes(1), timeProvider: clock);

        var prime = await fetcher.FetchAsync(Document("https://gitlab.com/acme/prime.cs"), default);
        var redirected = await fetcher.FetchAsync(Document("https://raw.githubusercontent.com/acme/a.cs"), default);

        Assert.True(prime.Transient);
        Assert.True(redirected.Transient);
        Assert.Contains("gitlab.com", redirected.Failure);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Single(handler.Requests, uri => uri.Host == "gitlab.com");
    }

    [Fact]
    public async Task Fetch_TimeoutMarksTheHostUnreachable()
    {
        var handler = new DelayHandler();
        var fetcher = new SourceFetcher(Options(), new HttpClient(handler), timeout: TimeSpan.FromMilliseconds(50));

        var result = await fetcher.FetchAsync(Document(), default);

        Assert.Contains("timed out", result.Failure);
    }

    [Fact]
    public async Task Fetch_BodyReadFailureFallsBackWithoutMarkingTheHost()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new FailingStream()) });
        var fetcher = new SourceFetcher(Options(), new HttpClient(handler));

        var first = await fetcher.FetchAsync(Document(), default);
        await fetcher.FetchAsync(Document(), default);

        Assert.True(first.Transient);
        Assert.Contains("connection reset", first.Failure);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Fetch_SlowBodyTimesOutWithoutMarkingTheHost()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream()) });
        var fetcher = new SourceFetcher(Options(), new HttpClient(handler), downloadTimeout: TimeSpan.FromMilliseconds(50));

        var first = await fetcher.FetchAsync(Document(), default);
        await fetcher.FetchAsync(Document(), default);

        Assert.Contains("Downloading", first.Failure);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Fetch_BodyReadHttpRequestExceptionFallsBackAsTransient()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HttpFailingStream()) });

        var result = await new SourceFetcher(Options(), new HttpClient(handler)).FetchAsync(Document(), default);

        Assert.True(result.Transient);
        Assert.Contains("response ended early", result.Failure);
    }

    [Fact]
    public async Task Fetch_FollowsARedirectToAnAllowedHost()
    {
        var handler = new FakeHandler(request => request.RequestUri!.AbsolutePath.StartsWith("/moved", StringComparison.Ordinal)
            ? Ok(Content)
            : Redirect("https://raw.githubusercontent.com/moved/a.cs"));

        var result = await new SourceFetcher(Options(), new HttpClient(handler)).FetchAsync(Document(), default);

        Assert.Equal(Content, result.Content);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("https://evil.example.com/a.cs", "not in sourceFetchHosts")]
    [InlineData("http://raw.githubusercontent.com/a.cs", "not an https URL")]
    public async Task Fetch_RefusesARedirectThatLeavesThePolicy(string location, string reason)
    {
        var handler = new FakeHandler(_ => Redirect(location));

        var result = await new SourceFetcher(Options(), new HttpClient(handler)).FetchAsync(Document(), default);

        Assert.Contains(reason, result.Failure);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Fetch_StopsFollowingRedirectLoops()
    {
        var handler = new FakeHandler(_ => Redirect("https://raw.githubusercontent.com/acme/widgets/sha/a.cs"));

        var result = await new SourceFetcher(Options(), new HttpClient(handler)).FetchAsync(Document(), default);

        Assert.Contains("redirected more than", result.Failure);
        Assert.Equal(SourceFetcher.MaxRedirects + 1, handler.Requests.Count);
    }

    [Fact]
    public async Task Fetch_RejectsADocumentWithoutAChecksumBeforeSendingARequest()
    {
        var document = new SourceDocument("/src/a.cs", Guid.Empty, [], null, "https://raw.githubusercontent.com/a.cs");
        var handler = new FakeHandler(_ => Ok(Content));

        var result = await new SourceFetcher(Options(), new HttpClient(handler)).FetchAsync(document, default);

        Assert.Null(result.Content);
        Assert.Contains("checksum", result.Failure);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Fetch_TreatsHttp429AsTransientWithoutBlacklistingHost()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var fetcher = new SourceFetcher(Options(), new HttpClient(handler));

        var first = await fetcher.FetchAsync(Document(), default);
        var second = await fetcher.FetchAsync(Document(), default);

        Assert.Null(first.Content);
        Assert.True(first.Transient);
        Assert.Contains("429", first.Failure);
        Assert.True(second.Transient);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Fetch_HandlesMalformedRedirectLocationWithoutThrowing()
    {
        var handler = new FakeHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.TryAddWithoutValidation("Location", "http://[invalid");
            return response;
        });

        var result = await new SourceFetcher(Options(), new HttpClient(handler)).FetchAsync(Document(), default);

        Assert.Null(result.Content);
        Assert.False(result.Transient);
        Assert.Contains("malformed redirect Location", result.Failure);
    }

    [Fact]
    public async Task Fetch_HandlesStatusBearingHttpRequestExceptionAndIOException()
    {
        var transientHttp = new SourceFetcher(
            Options(),
            new HttpClient(new FakeHandler(_ => throw new HttpRequestException("upstream error", null, HttpStatusCode.BadGateway))));
        var permanentHttp = new SourceFetcher(
            Options(),
            new HttpClient(new FakeHandler(_ => throw new HttpRequestException("denied", null, HttpStatusCode.Forbidden))));
        var tlsFailure = new SourceFetcher(
            Options(),
            new HttpClient(new FakeHandler(_ => throw new IOException("TLS handshake failed"))));
        var uriFailure = new SourceFetcher(
            Options(),
            new HttpClient(new FakeHandler(_ => throw new UriFormatException("invalid uri"))));

        var transientResult = await transientHttp.FetchAsync(Document(), default);
        var permanentResult = await permanentHttp.FetchAsync(Document(), default);
        var ioResult = await tlsFailure.FetchAsync(Document(), default);
        var uriResult = await uriFailure.FetchAsync(Document(), default);

        Assert.True(transientResult.Transient);
        Assert.Contains("502", transientResult.Failure);
        Assert.False(permanentResult.Transient);
        Assert.Contains("403", permanentResult.Failure);
        Assert.True(ioResult.Transient);
        Assert.Contains("TLS handshake failed", ioResult.Failure);
        Assert.False(uriResult.Transient);
        Assert.Contains("malformed", uriResult.Failure);
    }

    [Theory]
    [InlineData("https://localhost/a.cs")]
    [InlineData("https://localhost./a.cs")]
    [InlineData("https://api.localhost/a.cs")]
    [InlineData("https://api.localhost./a.cs")]
    [InlineData("https://127.0.0.1/a.cs")]
    [InlineData("https://[::1]/a.cs")]
    [InlineData("https://10.0.0.1/a.cs")]
    [InlineData("https://172.16.0.1/a.cs")]
    [InlineData("https://192.168.1.1/a.cs")]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://[::ffff:127.0.0.1]/a.cs")]
    [InlineData("https://[::ffff:169.254.169.254]/a.cs")]
    [InlineData("https://0.0.0.0/a.cs")]
    [InlineData("https://git.example.com:8443/a.cs")]
    [InlineData("https://user:pass@git.example.com/a.cs")]
    [InlineData("https://user@git.example.com/a.cs")]
    public async Task Fetch_BlocksSsrfUrlsUnderAnyHostWithoutSendingARequest(string url)
    {
        var options = Options();
        options.SourceFetch = SourceFetchMode.AnyHost;
        var handler = new FakeHandler(_ => Ok(Content));

        var result = await new SourceFetcher(options, new HttpClient(handler)).FetchAsync(Document(url), default);

        Assert.Null(result.Content);
        Assert.False(result.Transient);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://git.example.com:8443/a.cs")]
    [InlineData("https://user:pass@git.example.com/a.cs")]
    public async Task Fetch_BlocksSsrfRedirectTargetsUnderAnyHost(string location)
    {
        var options = Options();
        options.SourceFetch = SourceFetchMode.AnyHost;
        var handler = new FakeHandler(_ => Redirect(location));

        var result = await new SourceFetcher(options, new HttpClient(handler)).FetchAsync(Document(), default);

        Assert.Null(result.Content);
        Assert.False(result.Transient);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.10.1")]
    [InlineData("192.168.1.10")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fc00::1")]
    [InlineData("fd12::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    public async Task Fetch_ConnectCallbackBlocksDnsResolvingToNonPublicAddresses(string resolvedIp)
    {
        var options = Options();
        options.SourceFetch = SourceFetchMode.AnyHost;
        var ip = IPAddress.Parse(resolvedIp);
        using var handler = SourceFetcher.CreateHttpHandler((_, _) => ValueTask.FromResult(new[] { IPAddress.Parse("8.8.8.8"), ip }));
        using var http = new HttpClient(handler);
        var fetcher = new SourceFetcher(options, http);

        var result = await fetcher.FetchAsync(Document("https://rebind.example.com/a.cs"), default);

        Assert.Null(result.Content);
        Assert.False(result.Transient);
        Assert.Contains("non-public", result.Failure);
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("185.199.108.133", true)]
    [InlineData("2606:50c0:8000::154", true)]
    [InlineData("::ffff:185.199.108.133", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.0.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("::", false)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2002::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    public void IsPublicAddress_ClassifiesAddressesAccurately(string ip, bool expected) =>
        Assert.Equal(expected, SourceFetcher.IsPublicAddress(IPAddress.Parse(ip)));

    [Fact]
    public async Task Fetch_DiskCacheEvictsOldestFilesWhenCapIsExceeded()
    {
        var options = Options();
        var clock = new FakeTimeProvider();
        var bytes1 = Encoding.UTF8.GetBytes("class One1 { }"); // 14 bytes
        var bytes2 = Encoding.UTF8.GetBytes("class Two2 { }"); // 14 bytes
        var bytes3 = Encoding.UTF8.GetBytes("class Thr3 { }"); // 14 bytes
        var doc1 = new SourceDocument("/src/1.cs", Sha256Algorithm, SHA256.HashData(bytes1), null, "https://raw.githubusercontent.com/1.cs");
        var doc2 = new SourceDocument("/src/2.cs", Sha256Algorithm, SHA256.HashData(bytes2), null, "https://raw.githubusercontent.com/2.cs");
        var doc3 = new SourceDocument("/src/3.cs", Sha256Algorithm, SHA256.HashData(bytes3), null, "https://raw.githubusercontent.com/3.cs");
        var payloadByPath = new Dictionary<string, byte[]>
        {
            ["/1.cs"] = bytes1,
            ["/2.cs"] = bytes2,
            ["/3.cs"] = bytes3
        };
        var handler = new FakeHandler(req => Ok(payloadByPath[req.RequestUri!.AbsolutePath]));
        var fetcher = new SourceFetcher(options, new HttpClient(handler), maxCacheBytes: 30, timeProvider: clock);

        await fetcher.FetchAsync(doc1, default);
        clock.Advance(TimeSpan.FromMinutes(1));
        await fetcher.FetchAsync(doc2, default);
        clock.Advance(TimeSpan.FromMinutes(1));
        await fetcher.FetchAsync(doc3, default);

        var cacheDir = Path.Combine(options.StateDirectory, "sources");
        Assert.False(File.Exists(Path.Combine(cacheDir, doc1.ChecksumHex)));
        Assert.True(File.Exists(Path.Combine(cacheDir, doc2.ChecksumHex)));
        Assert.True(File.Exists(Path.Combine(cacheDir, doc3.ChecksumHex)));
        Assert.True(Directory.EnumerateFiles(cacheDir).Sum(f => new FileInfo(f).Length) <= 30);
    }

    [Fact]
    public void CreateHttpHandler_DisablesProxyAndAutoRedirect()
    {
        using var handler = SourceFetcher.CreateHttpHandler();

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
    }

    [Fact]
    public async Task Fetch_DiskCacheCleansUpStaleTempFilesButKeepsFreshOnes()
    {
        var options = Options();
        var clock = new FakeTimeProvider();
        var cacheDir = Path.Combine(options.StateDirectory, "sources");
        Directory.CreateDirectory(cacheDir);
        var staleTmp = Path.Combine(cacheDir, "stale.tmp");
        var freshTmp = Path.Combine(cacheDir, "fresh.tmp");
        File.WriteAllText(staleTmp, "orphan");
        File.WriteAllText(freshTmp, "active");
        File.SetLastWriteTimeUtc(staleTmp, clock.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(10));
        File.SetLastWriteTimeUtc(freshTmp, clock.GetUtcNow().UtcDateTime - TimeSpan.FromSeconds(10));

        var fetcher = new SourceFetcher(options, new HttpClient(new FakeHandler(_ => Ok(Content))), timeProvider: clock);
        var result = await fetcher.FetchAsync(Document(), default);

        Assert.Equal(Content, result.Content);
        Assert.False(File.Exists(staleTmp));
        Assert.True(File.Exists(freshTmp));
    }

    [Fact]
    public async Task Fetch_DiskCacheCleansUpTempFilesWhenMoveFails()
    {
        var options = Options();
        var document = Document();
        var cacheDir = Path.Combine(options.StateDirectory, "sources");
        var blockingDir = Path.Combine(cacheDir, document.ChecksumHex);
        Directory.CreateDirectory(blockingDir);

        var result = await new SourceFetcher(options, new HttpClient(new FakeHandler(_ => Ok(Content)))).FetchAsync(document, default);

        Assert.Equal(Content, result.Content);
        Assert.Empty(Directory.EnumerateFiles(cacheDir, "*.tmp"));
    }

    [Fact]
    public async Task Fetch_DiskCacheIgnoresOversizedCachedFile()
    {
        var options = Options();
        var document = Document();
        var cacheDir = Path.Combine(options.StateDirectory, "sources");
        Directory.CreateDirectory(cacheDir);
        File.WriteAllBytes(Path.Combine(cacheDir, document.ChecksumHex), new byte[SourceFetcher.MaxDocumentBytes + 1]);
        var handler = new FakeHandler(_ => Ok(Content));

        var result = await new SourceFetcher(options, new HttpClient(handler)).FetchAsync(document, default);

        Assert.Equal(Content, result.Content);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Fetch_HttpErrorDoesNotMarkTheHostUnreachable()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var fetcher = new SourceFetcher(Options(), new HttpClient(handler));

        var first = await fetcher.FetchAsync(Document(), default);
        await fetcher.FetchAsync(Document(), default);

        Assert.Contains("404", first.Failure);
        Assert.False(first.Transient);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(SourceFetchMode.Off, "https://raw.githubusercontent.com/a.cs", "sourceFetch=off")]
    [InlineData(SourceFetchMode.KnownHosts, "https://git.example.com/a.cs", "not in sourceFetchHosts")]
    [InlineData(SourceFetchMode.AnyHost, "http://raw.githubusercontent.com/a.cs", "not an https URL")]
    public async Task Fetch_RefusesWithoutSendingARequest(SourceFetchMode mode, string url, string reason)
    {
        var options = Options();
        options.SourceFetch = mode;
        var handler = new FakeHandler(_ => Ok(Content));

        var result = await new SourceFetcher(options, new HttpClient(handler)).FetchAsync(Document(url), default);

        Assert.Contains(reason, result.Failure);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://myorg.visualstudio.com/_apis/a.cs", SourceFetchMode.KnownHosts)]
    [InlineData("https://git.example.com/a.cs", SourceFetchMode.AnyHost)]
    public async Task Fetch_AllowsWildcardKnownHostsAndAnyHost(string url, SourceFetchMode mode)
    {
        var options = Options();
        options.SourceFetch = mode;

        var result = await new SourceFetcher(options, new HttpClient(new FakeHandler(_ => Ok(Content)))).FetchAsync(Document(url), default);

        Assert.Equal(Content, result.Content);
    }

    [Fact]
    public async Task Fetch_RejectsOversizedContent()
    {
        var big = new byte[SourceFetcher.MaxDocumentBytes + 1];
        var document = new SourceDocument("/src/a.cs", Sha256Algorithm, SHA256.HashData(big), null, "https://raw.githubusercontent.com/a.cs");

        var result = await new SourceFetcher(Options(), new HttpClient(new FakeHandler(_ => Ok(big)))).FetchAsync(document, default);

        Assert.Contains("larger than", result.Failure);
    }

    [Fact]
    public void SourceDocument_SupportsSha1Sha256Sha384AndSha512AndReturnsOriginalBytesOnExactMatch()
    {
        var content = Encoding.UTF8.GetBytes("line 1\nline 2\n");
        var crlf = Encoding.UTF8.GetBytes("line 1\r\nline 2\r\n");

#pragma warning disable CA5350
        var docs = new[]
        {
            new SourceDocument("/src/a.cs", Sha1Algorithm, SHA1.HashData(content), null, null),
            new SourceDocument("/src/a.cs", Sha256Algorithm, SHA256.HashData(content), null, null),
            new SourceDocument("/src/a.cs", Sha384Algorithm, SHA384.HashData(content), null, null),
            new SourceDocument("/src/a.cs", Sha512Algorithm, SHA512.HashData(content), null, null)
        };
#pragma warning restore CA5350

        foreach (var doc in docs)
        {
            Assert.True(doc.HasChecksum);
            Assert.Same(content, doc.Verify(content));
            Assert.Equal(content, doc.Verify(crlf));
        }

        var truncated = new SourceDocument("/src/a.cs", Sha256Algorithm, new byte[16], null, null);
        Assert.False(truncated.HasChecksum);
        Assert.Null(truncated.Verify(content));
    }

    [Theory]
    [InlineData("/build/src/My Folder/File #1?v=2%20+café.cs", "https://raw.githubusercontent.com/acme/repo/sha/My%20Folder/File%20%231%3Fv%3D2%2520%2Bcaf%C3%A9.cs")]
    [InlineData("C:\\build\\src\\My Dir\\日本語 File.cs", "https://raw.githubusercontent.com/acme/repo/sha/My%20Dir/%E6%97%A5%E6%9C%AC%E8%AA%9E%20File.cs")]
    public void SourceLinkMap_PercentEncodesPathSegments(string path, string expected)
    {
        var map = SourceLinkMap.Parse("""
            {"documents":{
              "/build/src/*":"https://raw.githubusercontent.com/acme/repo/sha/*",
              "C:\\build\\src\\*":"https://raw.githubusercontent.com/acme/repo/sha/*"
            }}
            """)!;

        Assert.Equal(expected, map.GetUrl(path));
    }

    [Fact]
    public void SourceLinkMap_RanksExactMatchesOverWildcardsOfSamePrefixLength()
    {
        var map = SourceLinkMap.Parse("""
            {"documents":{
              "/a/b*":"https://example.com/prefix/*",
              "/a/b":"https://example.com/exact"
            }}
            """)!;

        Assert.Equal("https://example.com/exact", map.GetUrl("/a/b"));
        Assert.Equal("https://example.com/prefix/c.cs", map.GetUrl("/a/bc.cs"));
    }

    [Theory]
    [InlineData("/build/src/Foo/Bar.cs", "https://raw.githubusercontent.com/acme/repo/sha/Foo/Bar.cs")]
    [InlineData("/build/src/gen/X.cs", "https://example.com/generated/X.cs")]
    [InlineData("C:\\build\\src\\Win\\Y.cs", "https://raw.githubusercontent.com/acme/repo/sha/Win/Y.cs")]
    [InlineData("/build/exact.cs", "https://example.com/exact.cs")]
    [InlineData("/elsewhere/Z.cs", null)]
    public void SourceLinkMap_MapsLongestPrefixAndExactEntries(string path, string? expected)
    {
        var map = SourceLinkMap.Parse("""
            {"documents":{
              "/build/src/*":"https://raw.githubusercontent.com/acme/repo/sha/*",
              "/build/src/gen/*":"https://example.com/generated/*",
              "C:\\build\\src\\*":"https://raw.githubusercontent.com/acme/repo/sha/*",
              "/build/exact.cs":"https://example.com/exact.cs"
            }}
            """)!;

        Assert.Equal(expected, map.GetUrl(path));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"other\":1}")]
    public void SourceLinkMap_RejectsMalformedJson(string json) => Assert.Null(SourceLinkMap.Parse(json));

    private static RuntimeOptions Options() => new() { StateDirectory = TestHandles.NewStateDirectory(), SourceFetch = SourceFetchMode.KnownHosts };

    private static SourceDocument Document(string url = "https://raw.githubusercontent.com/acme/widgets/sha/a.cs") =>
        new("/nonexistent/a.cs", Sha256Algorithm, SHA256.HashData(Content), null, url);

    private static HttpResponseMessage Ok(byte[] content) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };

    private static HttpResponseMessage Redirect(string location) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(location) } };

    private sealed class FailingStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("connection reset");
    }

    private sealed class HttpFailingStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("response ended early");
    }

    private sealed class StallingStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class DelayHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}

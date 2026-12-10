using System.Reflection;
using System.Text;
using System.Text.Json;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Caching;
using Sherlock.MCP.Runtime.Contracts.Il;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;
using Sherlock.MCP.Runtime.Contracts.TypeAnalysis;
using Sherlock.MCP.Runtime.FrameworkPatterns;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.Telemetry;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Shared;
using Sherlock.MCP.Server.Tools;
using TypeAnalysisAttributeInfo = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.AttributeInfo;
using TypeAnalysisGenericTypeInfo = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.GenericTypeInfo;
using TypeAnalysisHierarchy = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeHierarchy;
using TypeAnalysisInfo = Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeInfo;

namespace Sherlock.MCP.Tests;

public class ServerEdgeCasesTests
{
    private static readonly string TestAssemblyPath = Assembly.GetExecutingAssembly().Location;
    private static readonly string SampleType = typeof(TestSampleClass).FullName!;

    [Theory]
    [InlineData("-1:abcdef0123456789")]
    [InlineData("-999:abcdef0123456789")]
    [InlineData("+5:abcdef0123456789")]
    [InlineData(" 5:abcdef0123456789")]
    [InlineData("5 :abcdef0123456789")]
    [InlineData("1,000:abcdef0123456789")]
    [InlineData("abc:abcdef0123456789")]
    [InlineData("10")]
    [InlineData("10:a:b")]
    public void TokenHelper_TryParse_RejectsNegativeOrNonCanonicalOffsets(string payload)
    {
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));

        Assert.False(TokenHelper.TryParse(token, out _, out _));
    }

    [Fact]
    public void TokenHelper_Make_RejectsNegativeOffset() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => TokenHelper.Make(-1, "abcdef0123456789"));

    [Fact]
    public void TokenHelper_TryParse_AcceptsZeroAndPositiveOffsets()
    {
        var token = TokenHelper.Make(42, "abcdef0123456789");

        Assert.True(TokenHelper.TryParse(token, out var offset, out var salt));
        Assert.Equal(42, offset);
        Assert.Equal("abcdef0123456789", salt);
    }

    [Fact]
    public void PaginatedTool_CraftedNegativeOffsetToken_ReturnsInvalidContinuationToken()
    {
        var options = new RuntimeOptions();
        var middleware = new ToolMiddleware(new InMemoryToolResponseCache(options), new NoopTelemetry(), options);
        var page1 = SearchTools.SearchMembers(
            new SearchService(), middleware, options, TestHandles.Registry,
            nameContains: "Method", assemblyPath: TestAssemblyPath, maxItems: 1).Text();
        var nextToken = JsonElement.Parse(page1).GetProperty("data").GetProperty("nextToken").GetString()!;
        Assert.True(TokenHelper.TryParse(nextToken, out _, out var salt));

        var negativeToken = Convert.ToBase64String(Encoding.UTF8.GetBytes($"-5:{salt}"));
        var result = SearchTools.SearchMembers(
            new SearchService(), middleware, options, TestHandles.Registry,
            nameContains: "Method", assemblyPath: TestAssemblyPath, maxItems: 1, continuationToken: negativeToken).Text();

        Assert.Equal("InvalidContinuationToken", JsonElement.Parse(result).GetProperty("code").GetString());
    }

    [Fact]
    public void CacheKeyHelper_Build_AvoidsDelimiterCollisionsAndIsCompact()
    {
        var first = CacheKeyHelper.Build("test.kind", "a|b", "c");
        var second = CacheKeyHelper.Build("test.kind", "a", "b|c");

        Assert.NotEqual(first, second);
        Assert.StartsWith("test.kind:", first, StringComparison.Ordinal);
        Assert.Equal("test.kind:".Length + 64, first.Length);
        Assert.Equal(first, first.ToLowerInvariant());
    }

    [Fact]
    public void CacheKeyHelper_Build_DistinguishesNullEmptyAndSentinelStrings()
    {
        string[] keys =
        [
            CacheKeyHelper.Build("decompile.member", (string?)null),
            CacheKeyHelper.Build("decompile.member", ""),
            CacheKeyHelper.Build("decompile.member", "null"),
            CacheKeyHelper.Build("decompile.member", "<all>")
        ];

        Assert.Equal(keys.Length, keys.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void PaginationMetadata_Create_DoesNotOverflowAndHandlesZeroCount()
    {
        var hugeJson = JsonHelpers.Serialize(PaginationMetadata.Create(total: 100_000, count: 1, nextToken: "tok", currentResponseChars: 50_000));
        var huge = JsonElement.Parse(hugeJson);
        Assert.Equal(int.MaxValue, huge.GetProperty("estimatedTotalChars").GetInt32());
        Assert.True(huge.GetProperty("paginationAdvised").GetBoolean());

        var emptyJson = JsonHelpers.Serialize(PaginationMetadata.Create(total: 0, count: 0, nextToken: null, currentResponseChars: 2));
        var empty = JsonElement.Parse(emptyJson);
        Assert.True(empty.GetProperty("recommendedPageSize").GetInt32() > 0);
        Assert.False(empty.GetProperty("paginationAdvised").GetBoolean());
    }

    [Fact]
    public void DefaultMaxItemsChange_InvalidatesPaginatedCacheKeys()
    {
        var options = new RuntimeOptions();
        var cache = new CountingCache();
        var middleware = new ToolMiddleware(cache, new NoopTelemetry(), options);
        var search = new SearchService();
        var members = new MemberAnalysisService();
        var types = new TypeAnalysisService();
        var contexts = new SharedInspectionContextProvider(options);

        options.DefaultMaxItems = 2;
        var searchFirst = SearchTools.SearchMembers(search, middleware, options, TestHandles.Registry, "Method", assemblyPath: TestAssemblyPath).Text();
        var membersFirst = MemberAnalysisTools.GetTypeMembers(members, contexts, middleware, options, TestHandles.Registry, SampleType, assemblyPath: TestAssemblyPath).Text();
        var typesFirst = TypeAnalysisTools.GetTypesFromAssembly(types, middleware, options, TestHandles.Registry, assemblyPath: TestAssemblyPath).Text();

        Assert.Equal(2, JsonElement.Parse(searchFirst).GetProperty("data").GetProperty("count").GetInt32());
        Assert.Equal(2, JsonElement.Parse(membersFirst).GetProperty("data").GetProperty("count").GetInt32());
        Assert.Equal(2, JsonElement.Parse(typesFirst).GetProperty("data").GetProperty("returnedTypeCount").GetInt32());

        options.DefaultMaxItems = 4;
        var searchSecond = SearchTools.SearchMembers(search, middleware, options, TestHandles.Registry, "Method", assemblyPath: TestAssemblyPath).Text();
        var membersSecond = MemberAnalysisTools.GetTypeMembers(members, contexts, middleware, options, TestHandles.Registry, SampleType, assemblyPath: TestAssemblyPath).Text();
        var typesSecond = TypeAnalysisTools.GetTypesFromAssembly(types, middleware, options, TestHandles.Registry, assemblyPath: TestAssemblyPath).Text();

        Assert.Equal(4, JsonElement.Parse(searchSecond).GetProperty("data").GetProperty("count").GetInt32());
        Assert.Equal(4, JsonElement.Parse(membersSecond).GetProperty("data").GetProperty("count").GetInt32());
        Assert.Equal(4, JsonElement.Parse(typesSecond).GetProperty("data").GetProperty("returnedTypeCount").GetInt32());
        Assert.Equal(0, cache.Hits);
        Assert.Equal(6, cache.Sets);
    }

    [Fact]
    public void InvalidContinuationToken_FailsBeforeScanningAndIsNotCached()
    {
        var options = new RuntimeOptions();
        var cache = new CountingCache();
        var middleware = new ToolMiddleware(cache, new NoopTelemetry(), options);
        var throwingPatterns = new ThrowingFrameworkPatternService();
        var throwingReverse = new ThrowingReverseLookupService();
        var throwingIl = new ThrowingIlAnalysisService();
        var throwingTypes = new ThrowingTypeAnalysisService();
        var throwingContexts = new ThrowingInspectionContextProvider();

        AssertInvalidToken(FrameworkPatternTools.FindEndpoints(throwingPatterns, middleware, options, TestHandles.Registry, assemblyPath: TestAssemblyPath, continuationToken: "bad").Text());
        AssertInvalidToken(ReverseLookupTools.FindImplementationsOf(throwingReverse, middleware, options, TestHandles.Registry, "IDisposable", assemblyPath: TestAssemblyPath, continuationToken: "bad").Text());
        AssertInvalidToken(ReverseLookupTools.FindMethodsReturning(throwingReverse, middleware, options, TestHandles.Registry, "String", assemblyPath: TestAssemblyPath, continuationToken: "bad").Text());
        AssertInvalidToken(ReverseLookupTools.FindExtensionMethodsFor(throwingReverse, middleware, options, TestHandles.Registry, "String", assemblyPath: TestAssemblyPath, continuationToken: "bad").Text());
        AssertInvalidToken(ReverseLookupTools.FindReferencesTo(throwingReverse, throwingIl, middleware, options, TestHandles.Registry, "String", assemblyPath: TestAssemblyPath, continuationToken: "bad").Text());
        AssertInvalidToken(TypeAnalysisTools.GetTypesFromAssembly(throwingTypes, middleware, options, TestHandles.Registry, assemblyPath: TestAssemblyPath, continuationToken: "bad").Text());
        AssertInvalidToken(ReflectionTools.AnalyzeAssembly(throwingContexts, middleware, options, TestHandles.Registry, assemblyPath: TestAssemblyPath, continuationToken: "bad"));

        Assert.Equal(0, cache.Sets);
        Assert.Equal(0, cache.Hits);
    }

    [Fact]
    public void GetTypeMembers_ChangingKinds_InvalidatesContinuationToken()
    {
        var options = new RuntimeOptions();
        var contexts = new SharedInspectionContextProvider(options);
        var members = new MemberAnalysisService(contexts);
        var page1 = MemberAnalysisTools.GetTypeMembers(
            members, contexts, TestMiddleware.Fresh, options, TestHandles.Registry,
            SampleType, assemblyPath: TestAssemblyPath, kinds: "method,property", maxItems: 1).Text();
        var token = JsonElement.Parse(page1).GetProperty("data").GetProperty("nextToken").GetString();
        Assert.False(string.IsNullOrEmpty(token));

        var page2WithDifferentKinds = MemberAnalysisTools.GetTypeMembers(
            members, contexts, TestMiddleware.Fresh, options, TestHandles.Registry,
            SampleType, assemblyPath: TestAssemblyPath, kinds: "property", maxItems: 1, continuationToken: token).Text();

        AssertInvalidToken(page2WithDifferentKinds);
    }

    [Fact]
    public void FindReferencesTo_ShiftingHardCapBetweenPages_InvalidatesToken()
    {
        var options = new RuntimeOptions();
        var svc = new ReverseLookupService();
        var il = new IlAnalysisService();

        var page1 = ReverseLookupTools.FindReferencesTo(
            svc, il, TestMiddleware.Fresh, options, TestHandles.Registry,
            typeName: "RecordedEvent", assemblyPath: TestAssemblyPath, maxItems: 1, noCache: true).Text();
        var token = JsonElement.Parse(page1).GetProperty("data").GetProperty("nextToken").GetString();
        Assert.False(string.IsNullOrEmpty(token));

        // Same hardCap (500): valid
        var sameCap = ReverseLookupTools.FindReferencesTo(
            svc, il, TestMiddleware.Fresh, options, TestHandles.Registry,
            typeName: "RecordedEvent", assemblyPath: TestAssemblyPath, maxItems: 25, continuationToken: token, noCache: true).Text();
        Assert.Equal("reverselookup.references", JsonElement.Parse(sameCap).GetProperty("kind").GetString());

        // Shifted hardCap (800): rejected
        var shiftedCap = ReverseLookupTools.FindReferencesTo(
            svc, il, TestMiddleware.Fresh, options, TestHandles.Registry,
            typeName: "RecordedEvent", assemblyPath: TestAssemblyPath, maxItems: 200, continuationToken: token, noCache: true).Text();
        AssertInvalidToken(shiftedCap);

        // Huge maxItems: hardCap is bounded at 10,000 instead of overflowing or disabling the cap
        var hugeMax = ReverseLookupTools.FindReferencesTo(
            svc, il, TestMiddleware.Fresh, options, TestHandles.Registry,
            typeName: "RecordedEvent", assemblyPath: TestAssemblyPath, maxItems: int.MaxValue, noCache: true).Text();
        Assert.Equal(10_000, JsonElement.Parse(hugeMax).GetProperty("data").GetProperty("hardCap").GetInt32());
    }

    [Fact]
    public async Task ToolMiddleware_NeverCachesErrorPayloads()
    {
        var options = new RuntimeOptions();
        var cache = new CountingCache();
        var middleware = new ToolMiddleware(cache, new NoopTelemetry(), options);

        var errText = JsonHelpers.Error("TypeNotFound", "Missing type");
        var errWithGuidance = JsonHelpers.ErrorWithGuidance("ResponseTooLarge", "Too large", "Reduce maxItems");

        middleware.Execute("k.string", () => errText);
        middleware.Execute("k.guidance", () => errWithGuidance);
        middleware.Execute("k.response", () => new ToolResponse(errText, []));
        await middleware.ExecuteAsync("k.async", () => Task.FromResult(errText));
        await middleware.ExecuteWhenCacheableAsync("k.cacheable", () => Task.FromResult((errText, true)));

        Assert.Equal(0, cache.Sets);

        var ok = JsonHelpers.Envelope("ok.kind", new { value = 1 });
        middleware.Execute("k.ok", () => ok);
        middleware.Execute("k.ok", () => ok);
        middleware.Execute("k.ok.resp", () => new ToolResponse(ok, []));
        middleware.Execute("k.ok.resp", () => new ToolResponse(ok, []));

        Assert.Equal(2, cache.Sets);
        Assert.Equal(2, cache.Hits);
    }

    [Fact]
    public void RuntimeOptions_GetMaxItemsForTool_HonorsIncreasesAndDecreases()
    {
        var options = new RuntimeOptions();

        // Default (50): tuned per-tool values
        Assert.Equal(25, options.GetMaxItemsForTool("find_references_to"));
        Assert.Equal(50, options.GetMaxItemsForTool("get_type_members"));
        Assert.Equal(100, options.GetMaxItemsForTool("compare_api_surface"));
        Assert.Equal(50, options.GetMaxItemsForTool("find_endpoints"));

        // Decreased (< 50): capped at DefaultMaxItems
        options.DefaultMaxItems = 20;
        Assert.Equal(20, options.GetMaxItemsForTool("find_references_to"));
        Assert.Equal(20, options.GetMaxItemsForTool("compare_api_surface"));
        Assert.Equal(20, options.GetMaxItemsForTool("find_endpoints"));

        // Increased moderately (60): raises smaller tool defaults without shrinking larger ones
        options.DefaultMaxItems = 60;
        Assert.Equal(60, options.GetMaxItemsForTool("find_references_to"));
        Assert.Equal(60, options.GetMaxItemsForTool("get_type_members"));
        Assert.Equal(100, options.GetMaxItemsForTool("compare_api_surface"));
        Assert.Equal(60, options.GetMaxItemsForTool("find_endpoints"));

        // Increased above all defaults (200): raises every tool
        options.DefaultMaxItems = 200;
        Assert.Equal(200, options.GetMaxItemsForTool("get_type_methods"));
        Assert.Equal(200, options.GetMaxItemsForTool("compare_api_surface"));
        Assert.Equal(200, options.GetMaxItemsForTool("find_endpoints"));

        // Non-positive or oversized ToolSpecificMaxItems entries are still clamped to [1, MaxDefaultMaxItems]
        options.DefaultMaxItems = RuntimeOptions.InitialDefaultMaxItems;
        options.ToolSpecificMaxItems["get_type_methods"] = -5;
        Assert.Equal(1, options.GetMaxItemsForTool("get_type_methods"));
        options.ToolSpecificMaxItems["get_type_methods"] = 99_999;
        Assert.Equal(RuntimeOptions.MaxDefaultMaxItems, options.GetMaxItemsForTool("get_type_methods"));
    }

    [Theory]
    [InlineData(0, null, null, null, null, null)]
    [InlineData(-5, null, null, null, null, null)]
    [InlineData(RuntimeOptions.MaxDefaultMaxItems + 1, null, null, null, null, null)]
    [InlineData(null, 0, null, null, null, null)]
    [InlineData(null, RuntimeOptions.MaxCacheTtlSeconds + 1, null, null, null, null)]
    [InlineData(null, null, 0, null, null, null)]
    [InlineData(null, null, RuntimeOptions.MaxLoadedAssembliesLimit + 1, null, null, null)]
    [InlineData(null, null, null, 0, null, null)]
    [InlineData(null, null, null, RuntimeOptions.MaxCachedResponsesLimit + 1, null, null)]
    [InlineData(null, null, null, null, 0L, null)]
    [InlineData(null, null, null, null, RuntimeOptions.MaxCachedBytesLimit + 1, null)]
    [InlineData(null, null, null, null, null, 0)]
    [InlineData(null, null, null, null, null, RuntimeOptions.MaxAssemblyHandlesLimit + 1)]
    public void UpdateRuntimeOptions_OutOfRangeValues_ReturnsErrorWithoutMutatingState(
        int? defaultMaxItems,
        int? cacheTtlSeconds,
        int? maxLoadedAssemblies,
        int? maxCachedResponses,
        long? maxCachedBytes,
        int? maxAssemblyHandles)
    {
        var options = new RuntimeOptions();
        var before = options.Snapshot();

        var json = ConfigTools.UpdateRuntimeOptions(
            options,
            defaultMaxItems: defaultMaxItems,
            cacheTtlSeconds: cacheTtlSeconds,
            maxLoadedAssemblies: maxLoadedAssemblies,
            maxCachedResponses: maxCachedResponses,
            maxCachedBytes: maxCachedBytes,
            maxAssemblyHandles: maxAssemblyHandles,
            sourceFetch: "off");

        Assert.Equal("InvalidArgument", JsonElement.Parse(json).GetProperty("code").GetString());
        Assert.Equal(before.SourceFetch, options.SourceFetch);
        Assert.Equal(before.DefaultMaxItems, options.DefaultMaxItems);
        Assert.Equal(before.CacheTtlSeconds, options.CacheTtlSeconds);
        Assert.Equal(before.MaxLoadedAssemblies, options.MaxLoadedAssemblies);
        Assert.Equal(before.MaxCachedResponses, options.MaxCachedResponses);
        Assert.Equal(before.MaxCachedBytes, options.MaxCachedBytes);
        Assert.Equal(before.MaxAssemblyHandles, options.MaxAssemblyHandles);
    }

    [Fact]
    public void UpdateRuntimeOptions_NullElementsInHostArrays_DoNotThrow()
    {
        var options = new RuntimeOptions();

        var json = ConfigTools.UpdateRuntimeOptions(
            options,
            addSourceFetchHosts: [null!, " ", "git.example.com"],
            removeSourceFetchHosts: [null!, "gitlab.com"]);

        var data = JsonElement.Parse(json).GetProperty("data");
        var hosts = data.GetProperty("sourceFetchHosts").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Contains("git.example.com", hosts);
        Assert.DoesNotContain("gitlab.com", hosts);
        Assert.False(data.TryGetProperty("searchRoots", out _));
        Assert.False(data.TryGetProperty("includeNonPublicByDefault", out _));
    }

    [Fact]
    public async Task RuntimeOptions_ConcurrentUpdatesAndReads_AreThreadSafe()
    {
        var options = new RuntimeOptions();
        var tasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
            {
                var value = ((worker + i) % 100) + 1;
                ConfigTools.UpdateRuntimeOptions(
                    options,
                    defaultMaxItems: value,
                    addSourceFetchHosts: [$"host-{worker}.example.com"],
                    removeSourceFetchHosts: [$"host-{(worker + 1) % 8}.example.com"]);
                _ = ConfigTools.GetRuntimeOptions(options);
                Assert.InRange(options.GetMaxItemsForTool("get_type_members"), 1, RuntimeOptions.MaxDefaultMaxItems);
            }
        }));

        await Task.WhenAll(tasks);
    }

    [Fact]
    public void UnguardedTools_EnforceResponseSizeLimit()
    {
        var hugeName = new string('A', ResponseSizeHelper.MaxResponseSize + 100);
        var options = new RuntimeOptions();

        var hugeTypes = new StubTypeAnalysisService(
            new TypeAnalysisInfo(hugeName, hugeName, "Huge", TypeKind.Class, AccessibilityLevel.Public,
                false, false, false, false, false, TestAssemblyPath, null, [], [], [], []));
        var typeList = TypeAnalysisTools.GetTypesFromAssembly(hugeTypes, TestMiddleware.Fresh, options, TestHandles.Registry, assemblyPath: TestAssemblyPath).Text();
        Assert.Equal("ResponseTooLarge", JsonElement.Parse(typeList).GetProperty("code").GetString());

        var hugeTypeInfo = TypeAnalysisTools.GetTypeInfo(hugeTypes, new SharedInspectionContextProvider(options), TestMiddleware.Fresh, TestHandles.Registry, hugeName, assemblyPath: TestAssemblyPath).Text();
        Assert.Equal("ResponseTooLarge", JsonElement.Parse(hugeTypeInfo).GetProperty("code").GetString());

        var hugeImpls = new StubReverseLookupService(
            new ImplementationHit(TestAssemblyPath, hugeName, "class", [], []));
        var implResult = ReverseLookupTools.FindImplementationsOf(hugeImpls, TestMiddleware.Fresh, options, TestHandles.Registry, "IDisposable", assemblyPath: TestAssemblyPath).Text();
        Assert.Equal("ResponseTooLarge", JsonElement.Parse(implResult).GetProperty("code").GetString());

        var hugeGraph = new StubIlAnalysisService(
            new CallGraph(hugeName, "Run", 1, false, 1,
                [new CallGraphNode("n0", hugeName, false)], [], false));
        var mermaidResult = IlAnalysisTools.GetMethodCalls(hugeGraph, TestMiddleware.Fresh, TestHandles.Registry, hugeName, "Run", assemblyPath: TestAssemblyPath, format: "mermaid").Text();
        Assert.Equal("ResponseTooLarge", JsonElement.Parse(mermaidResult).GetProperty("code").GetString());
    }

    private static int TotalAnalyzeTypeMembers(string json)
    {
        var data = JsonElement.Parse(json).GetProperty("data");
        return data.GetProperty("constructors").GetArrayLength()
            + data.GetProperty("methods").GetArrayLength()
            + data.GetProperty("properties").GetArrayLength()
            + data.GetProperty("fields").GetArrayLength();
    }

    private static void AssertInvalidToken(string json) =>
        Assert.Equal("InvalidContinuationToken", JsonElement.Parse(json).GetProperty("code").GetString());

    private sealed class CountingCache : IToolResponseCache
    {
        private readonly InMemoryToolResponseCache _inner = new();

        public int Hits { get; private set; }

        public int Sets { get; private set; }

        public bool TryGet(string key, out string? payload)
        {
            var found = _inner.TryGet(key, out payload);
            if (found) Hits++;
            return found;
        }

        public void Set(string key, string payload, TimeSpan ttl)
        {
            Sets++;
            _inner.Set(key, payload, ttl);
        }

        public bool TryGet<T>(string key, out T? value) where T : class
        {
            var found = _inner.TryGet(key, out value);
            if (found) Hits++;
            return found;
        }

        public void Set<T>(string key, T value, int estimatedBytes, TimeSpan ttl) where T : class
        {
            Sets++;
            _inner.Set(key, value, estimatedBytes, ttl);
        }
    }

    private sealed class ThrowingFrameworkPatternService : IFrameworkPatternService
    {
        public EndpointHit[] FindEndpoints(string[] assemblyPaths, EndpointFilter filter, ReverseLookupOptions options, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Scan must not run on invalid continuation token");

        public ServiceRegistrationHit[] FindServiceRegistrations(string[] assemblyPaths, ServiceRegistrationFilter filter, ReverseLookupOptions options, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Scan must not run on invalid continuation token");

        public EfEntityHit[] FindEfEntities(string[] assemblyPaths, EfEntityFilter filter, ReverseLookupOptions options, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Scan must not run on invalid continuation token");

        public HandlerHit[] FindHandlers(string[] assemblyPaths, HandlerFilter filter, ReverseLookupOptions options, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Scan must not run on invalid continuation token");
    }

    private sealed class ThrowingReverseLookupService : IReverseLookupService
    {
        public ImplementationHit[] FindImplementations(string[] assemblyPaths, string typeName, ReverseLookupOptions options, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Scan must not run on invalid continuation token");

        public MethodReturnHit[] FindMethodsReturning(string[] assemblyPaths, string typeName, ReverseLookupOptions options, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Scan must not run on invalid continuation token");

        public ExtensionMethodHit[] FindExtensionMethodsFor(string[] assemblyPaths, string typeName, ReverseLookupOptions options, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Scan must not run on invalid continuation token");

        public ReferencesResult FindReferences(string[] assemblyPaths, string typeName, ReverseLookupOptions options, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Scan must not run on invalid continuation token");
    }

    private sealed class ThrowingIlAnalysisService : IIlAnalysisService
    {
        public MethodCallsResult? GetMethodCalls(string assemblyPath, string typeName, string methodName, IlAnalysisOptions options, IReadOnlyList<string>? additionalSearchDirectories = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Scan must not run on invalid continuation token");

        public CallGraph? GetCallGraph(string assemblyPath, string typeName, string methodName, IlAnalysisOptions options, int depth, int maxNodes, IReadOnlyList<string>? additionalSearchDirectories = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Scan must not run on invalid continuation token");

        public InboundCallersResult FindInboundCallers(string[] assemblyPaths, string typeName, ReverseLookupOptions options, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Scan must not run on invalid continuation token");
    }

    private sealed class ThrowingTypeAnalysisService : ITypeAnalysisService
    {
        public TypeAnalysisInfo GetTypeInfo(Type type) => throw new InvalidOperationException("Scan must not run");
        public TypeAnalysisInfo? GetTypeInfo(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null) => throw new InvalidOperationException("Scan must not run");
        public TypeAnalysisHierarchy GetTypeHierarchy(Type type) => throw new InvalidOperationException("Scan must not run");
        public TypeAnalysisHierarchy? GetTypeHierarchy(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null) => throw new InvalidOperationException("Scan must not run");
        public TypeAnalysisGenericTypeInfo GetGenericTypeInfo(Type type) => throw new InvalidOperationException("Scan must not run");
        public TypeAnalysisGenericTypeInfo? GetGenericTypeInfo(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null) => throw new InvalidOperationException("Scan must not run");
        public TypeAnalysisAttributeInfo[] GetTypeAttributes(Type type) => throw new InvalidOperationException("Scan must not run");
        public (string TypeFullName, TypeAnalysisAttributeInfo[] Attributes)? GetTypeAttributes(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null) => throw new InvalidOperationException("Scan must not run");
        public TypeAnalysisInfo[] GetNestedTypes(Type parentType) => throw new InvalidOperationException("Scan must not run");
        public (string TypeFullName, TypeAnalysisInfo[] NestedTypes)? GetNestedTypes(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null) => throw new InvalidOperationException("Scan must not run");
        public TypeAnalysisInfo[] GetTypesFromAssembly(string assemblyPath, IReadOnlyList<string>? additionalSearchDirectories = null) =>
            throw new InvalidOperationException("Scan must not run on invalid continuation token");
        public Sherlock.MCP.Runtime.Contracts.Common.PagedResult<TypeSummary> GetTypeSummariesPage(string assemblyPath, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null) =>
            throw new InvalidOperationException("Scan must not run on invalid continuation token");
        public Sherlock.MCP.Runtime.Contracts.Common.PagedResult<TypeAnalysisInfo> GetTypesPage(string assemblyPath, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null) =>
            throw new InvalidOperationException("Scan must not run on invalid continuation token");
    }

    private sealed class ThrowingInspectionContextProvider : IInspectionContextProvider
    {
        public InspectionContextLease Acquire(string assemblyPath, IReadOnlyList<string>? additionalSearchDirectories = null) =>
            throw new InvalidOperationException("Assembly must not be loaded on invalid continuation token");
    }

    private sealed class StubTypeAnalysisService(TypeAnalysisInfo info) : ITypeAnalysisService
    {
        public TypeAnalysisInfo GetTypeInfo(Type type) => info;
        public TypeAnalysisInfo? GetTypeInfo(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null) => info;
        public TypeAnalysisHierarchy GetTypeHierarchy(Type type) => throw new NotImplementedException();
        public TypeAnalysisHierarchy? GetTypeHierarchy(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null) => null;
        public TypeAnalysisGenericTypeInfo GetGenericTypeInfo(Type type) => throw new NotImplementedException();
        public TypeAnalysisGenericTypeInfo? GetGenericTypeInfo(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null) => null;
        public TypeAnalysisAttributeInfo[] GetTypeAttributes(Type type) => [];
        public (string TypeFullName, TypeAnalysisAttributeInfo[] Attributes)? GetTypeAttributes(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null) => null;
        public TypeAnalysisInfo[] GetNestedTypes(Type parentType) => [];
        public (string TypeFullName, TypeAnalysisInfo[] NestedTypes)? GetNestedTypes(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null) => null;
        public TypeAnalysisInfo[] GetTypesFromAssembly(string assemblyPath, IReadOnlyList<string>? additionalSearchDirectories = null) => [info];
        public Sherlock.MCP.Runtime.Contracts.Common.PagedResult<TypeSummary> GetTypeSummariesPage(string assemblyPath, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null) =>
            new(1, [new TypeSummary(info.FullName, info.Namespace, info.Kind, info.MetadataName, info.UnionCases != null ? true : null, info.ClosedDerivedTypes != null ? true : null)]);
        public Sherlock.MCP.Runtime.Contracts.Common.PagedResult<TypeAnalysisInfo> GetTypesPage(string assemblyPath, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null) =>
            new(1, [info]);
    }

    private sealed class StubReverseLookupService(ImplementationHit hit) : IReverseLookupService
    {
        public ImplementationHit[] FindImplementations(string[] assemblyPaths, string typeName, ReverseLookupOptions options, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) => [hit];
        public MethodReturnHit[] FindMethodsReturning(string[] assemblyPaths, string typeName, ReverseLookupOptions options, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) => [];
        public ExtensionMethodHit[] FindExtensionMethodsFor(string[] assemblyPaths, string typeName, ReverseLookupOptions options, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) => [];
        public ReferencesResult FindReferences(string[] assemblyPaths, string typeName, ReverseLookupOptions options, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) => new([], false);
    }

    private sealed class StubIlAnalysisService(CallGraph graph) : IIlAnalysisService
    {
        public MethodCallsResult? GetMethodCalls(string assemblyPath, string typeName, string methodName, IlAnalysisOptions options, IReadOnlyList<string>? additionalSearchDirectories = null, CancellationToken cancellationToken = default) => null;
        public CallGraph? GetCallGraph(string assemblyPath, string typeName, string methodName, IlAnalysisOptions options, int depth, int maxNodes, IReadOnlyList<string>? additionalSearchDirectories = null, CancellationToken cancellationToken = default) => graph;
        public InboundCallersResult FindInboundCallers(string[] assemblyPaths, string typeName, ReverseLookupOptions options, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) => new([], false);
    }
}

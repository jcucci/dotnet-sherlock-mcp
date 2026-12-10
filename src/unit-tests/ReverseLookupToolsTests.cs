using System.Reflection;
using System.Text.Json;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Caching;
using Sherlock.MCP.Runtime.Contracts.Il;
using Sherlock.MCP.Runtime.Contracts.ReverseLookup;
using Sherlock.MCP.Runtime.Telemetry;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Tools;
using Sherlock.MCP.Tests.ReverseLookupFixtures;

namespace Sherlock.MCP.Tests;

public class ReverseLookupToolsTests
{
    private readonly IReverseLookupService _svc = new ReverseLookupService();
    private readonly IIlAnalysisService _il = new IlAnalysisService();
    private readonly RuntimeOptions _runtimeOptions = new();
    private readonly ToolMiddleware _middleware;
    private readonly string _testAssemblyPath = Assembly.GetExecutingAssembly().Location;

    public ReverseLookupToolsTests()
    {
        var cache = new InMemoryToolResponseCache();
        var telemetry = new NoopTelemetry();
        _middleware = new ToolMiddleware(cache, telemetry, _runtimeOptions);
    }

    [Fact]
    public void FindImplementationsOf_Envelope_AndSummaryShape()
    {
        var result = ReverseLookupTools.FindImplementationsOf(
            _svc,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "ISampleEventReader",
            noCache: true).Text();

        Assert.DoesNotContain("\"error\"", result);
        var doc = JsonDocument.Parse(result);
        Assert.Equal("reverselookup.implementations", doc.RootElement.GetProperty("kind").GetString());

        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("summary", data.GetProperty("projection").GetString());
        Assert.True(data.GetProperty("total").GetInt32() > 0);

        var results = data.GetProperty("results");
        Assert.True(results.GetArrayLength() > 0);
        var first = results[0];
        Assert.True(first.TryGetProperty("typeFullName", out _));
        Assert.True(first.TryGetProperty("kind", out _));
        Assert.False(first.TryGetProperty("matchedInterfaces", out _),
            "Summary should not include matchedInterfaces");
    }

    [Fact]
    public void FindImplementationsOf_FullProjection_IncludesHeavyFields()
    {
        var result = ReverseLookupTools.FindImplementationsOf(
            _svc,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "ISampleEventReader",
            projection: "full",
            noCache: true).Text();

        Assert.DoesNotContain("\"error\"", result);
        var data = JsonElement.Parse(result).GetProperty("data");
        Assert.Equal("full", data.GetProperty("projection").GetString());
        var first = data.GetProperty("results")[0];
        Assert.True(first.TryGetProperty("matchedInterfaces", out _));
        Assert.True(first.TryGetProperty("baseTypeChain", out _));
        Assert.True(first.TryGetProperty("assemblyPath", out _));
    }

    [Fact]
    public void FindImplementationsOf_InvalidProjection_ReturnsError()
    {
        var result = ReverseLookupTools.FindImplementationsOf(
            _svc,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "ISampleEventReader",
            projection: "partial",
            noCache: true).Text();

        Assert.Contains("InvalidProjection", result);
    }

    [Fact]
    public void FindImplementationsOf_AssemblyNotFound_ReturnsError()
    {
        var result = ReverseLookupTools.FindImplementationsOf(
            _svc,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: "/tmp/does-not-exist.dll",
            typeName: "ISampleEventReader",
            noCache: true).Text();

        Assert.Contains("AssemblyNotFound", result);
    }

    [Fact]
    public void FindImplementationsOf_MissingAdditionalAssembly_ReturnsError()
    {
        var result = ReverseLookupTools.FindImplementationsOf(
            _svc,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "ISampleEventReader",
            additionalAssemblies: new[] { "/tmp/also-missing.dll" },
            noCache: true).Text();

        Assert.Contains("AssemblyNotFound", result);
        Assert.Contains("also-missing", result);
    }

    [Fact]
    public void FindImplementationsOf_ContinuationToken_RoundTrips()
    {
        var page1 = ReverseLookupTools.FindImplementationsOf(
            _svc,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "ISampleEventReader",
            maxItems: 1,
            noCache: true).Text();

        Assert.DoesNotContain("\"error\"", page1);
        var page1Data = JsonElement.Parse(page1).GetProperty("data");
        if (page1Data.GetProperty("total").GetInt32() < 2) return;

        var nextToken = page1Data.GetProperty("nextToken").GetString();
        Assert.False(string.IsNullOrEmpty(nextToken));

        var page2 = ReverseLookupTools.FindImplementationsOf(
            _svc,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "ISampleEventReader",
            maxItems: 1,
            continuationToken: nextToken,
            noCache: true).Text();

        Assert.DoesNotContain("InvalidContinuationToken", page2);
        Assert.DoesNotContain("\"error\"", page2);
        Assert.Equal(1, JsonElement.Parse(page2).GetProperty("data").GetProperty("count").GetInt32());
    }

    [Fact]
    public void FindMethodsReturning_Envelope_Summary()
    {
        var result = ReverseLookupTools.FindMethodsReturning(
            _svc,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "Snapshot",
            noCache: true).Text();

        Assert.DoesNotContain("\"error\"", result);
        var doc = JsonDocument.Parse(result);
        Assert.Equal("reverselookup.returning", doc.RootElement.GetProperty("kind").GetString());

        var data = doc.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("total").GetInt32() > 0);
        var first = data.GetProperty("results")[0];
        Assert.True(first.TryGetProperty("declaringType", out _));
        Assert.True(first.TryGetProperty("methodName", out _));
        Assert.True(first.TryGetProperty("signature", out _));
        Assert.False(first.TryGetProperty("isStatic", out _));
    }

    [Fact]
    public void FindMethodsReturning_FullIncludesExtraFields()
    {
        var result = ReverseLookupTools.FindMethodsReturning(
            _svc,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "Snapshot",
            projection: "full",
            noCache: true).Text();

        var data = JsonElement.Parse(result).GetProperty("data");
        var first = data.GetProperty("results")[0];
        Assert.True(first.TryGetProperty("returnType", out _));
        Assert.True(first.TryGetProperty("isStatic", out _));
        Assert.True(first.TryGetProperty("assemblyPath", out _));
    }

    [Fact]
    public void FindExtensionMethodsFor_Envelope_Summary()
    {
        var result = ReverseLookupTools.FindExtensionMethodsFor(
            _svc,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "string",
            noCache: true).Text();

        Assert.DoesNotContain("\"error\"", result);
        var doc = JsonDocument.Parse(result);
        Assert.Equal("reverselookup.extensions", doc.RootElement.GetProperty("kind").GetString());

        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("summary", data.GetProperty("projection").GetString());
        Assert.True(data.GetProperty("total").GetInt32() > 0);
        var first = data.GetProperty("results")[0];
        Assert.True(first.TryGetProperty("declaringType", out _));
        Assert.True(first.TryGetProperty("methodName", out _));
        Assert.True(first.TryGetProperty("signature", out _));
        Assert.False(first.TryGetProperty("extendedType", out _));
        Assert.False(first.TryGetProperty("assemblyPath", out _));
    }

    [Fact]
    public void FindExtensionMethodsFor_FullIncludesExtraFields()
    {
        var result = ReverseLookupTools.FindExtensionMethodsFor(
            _svc,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "string",
            projection: "full",
            noCache: true).Text();

        var data = JsonElement.Parse(result).GetProperty("data");
        Assert.Equal("full", data.GetProperty("projection").GetString());
        var first = data.GetProperty("results")[0];
        Assert.True(first.TryGetProperty("extendedType", out _));
        Assert.True(first.TryGetProperty("assemblyPath", out _));
    }

    [Fact]
    public void FindExtensionMethodsFor_OpenGeneric_MatchesExtension()
    {
        var result = ReverseLookupTools.FindExtensionMethodsFor(
            _svc,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "IEnumerable<>",
            noCache: true).Text();

        Assert.DoesNotContain("\"error\"", result);
        Assert.Contains("CountAll", result);
    }

    [Fact]
    public void FindExtensionMethodsFor_ContinuationToken_RoundTrips()
    {
        var page1 = ReverseLookupTools.FindExtensionMethodsFor(
            _svc,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "string",
            maxItems: 1,
            noCache: true).Text();

        var page1Data = JsonElement.Parse(page1).GetProperty("data");
        if (page1Data.GetProperty("total").GetInt32() < 2) return;

        var firstMethod = page1Data.GetProperty("results")[0].GetProperty("methodName").GetString();
        var nextToken = page1Data.GetProperty("nextToken").GetString();
        Assert.False(string.IsNullOrEmpty(nextToken));

        var page2 = ReverseLookupTools.FindExtensionMethodsFor(
            _svc,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "string",
            maxItems: 1,
            continuationToken: nextToken,
            noCache: true).Text();

        Assert.DoesNotContain("InvalidContinuationToken", page2);
        var page2Data = JsonElement.Parse(page2).GetProperty("data");
        Assert.Equal(1, page2Data.GetProperty("count").GetInt32());
        var secondMethod = page2Data.GetProperty("results")[0].GetProperty("methodName").GetString();
        Assert.NotEqual(firstMethod, secondMethod);
    }

    [Fact]
    public void FindReferencesTo_Envelope_IncludesTruncatedFlag()
    {
        var result = ReverseLookupTools.FindReferencesTo(
            _svc,
            _il,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "RecordedEvent",
            noCache: true).Text();

        Assert.DoesNotContain("\"error\"", result);
        var doc = JsonDocument.Parse(result);
        Assert.Equal("reverselookup.references", doc.RootElement.GetProperty("kind").GetString());

        var data = doc.RootElement.GetProperty("data");
        Assert.True(data.TryGetProperty("truncated", out _));
        Assert.True(data.TryGetProperty("hardCap", out _));
    }

    [Fact]
    public void FindReferencesTo_SmallMaxItems_ReportsFloor500HardCap()
    {
        var result = ReverseLookupTools.FindReferencesTo(
            _svc,
            _il,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "RecordedEvent",
            maxItems: 1,
            noCache: true).Text();

        var data = JsonElement.Parse(result).GetProperty("data");
        var hardCap = data.GetProperty("hardCap").GetInt32();
        Assert.Equal(500, hardCap);
        Assert.False(data.GetProperty("truncated").GetBoolean(),
            "Small test assembly should not exceed the 500-hit floor.");
    }

    [Fact]
    public void FindReferencesTo_LargeMaxItems_ScalesHardCapAboveFloor()
    {
        var result = ReverseLookupTools.FindReferencesTo(
            _svc,
            _il,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "RecordedEvent",
            maxItems: 200,
            noCache: true).Text();

        var data = JsonElement.Parse(result).GetProperty("data");
        Assert.Equal(800, data.GetProperty("hardCap").GetInt32());
    }

    [Fact]
    public void FindReferencesTo_ContinuationToken_RoundTrips()
    {
        var page1 = ReverseLookupTools.FindReferencesTo(
            _svc,
            _il,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "RecordedEvent",
            maxItems: 1,
            noCache: true).Text();

        var page1Data = JsonElement.Parse(page1).GetProperty("data");
        if (page1Data.GetProperty("total").GetInt32() < 2) return;

        var nextToken = page1Data.GetProperty("nextToken").GetString();
        Assert.False(string.IsNullOrEmpty(nextToken));

        var page2 = ReverseLookupTools.FindReferencesTo(
            _svc,
            _il,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "RecordedEvent",
            maxItems: 1,
            continuationToken: nextToken,
            noCache: true).Text();

        Assert.DoesNotContain("InvalidContinuationToken", page2);
        Assert.Equal(1, JsonElement.Parse(page2).GetProperty("data").GetProperty("count").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FindReferencesTo_IlDepth_PropagatesExplicitTruncatedFlag(bool inboundTruncated)
    {
        var hits = Enumerable.Range(0, 500)
            .Select(i => new InboundCallHit(
                _testAssemblyPath, "Test.Caller", $"Call{i}", "ilCall", "Test.Target.Run"))
            .ToArray();
        var stubIl = new FixedInboundIlAnalysisService(new InboundCallersResult(hits, inboundTruncated));

        var result = ReverseLookupTools.FindReferencesTo(
            _svc,
            stubIl,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "NonExistentSignatureTarget",
            analysisDepth: "il",
            maxItems: 10,
            noCache: true).Text();

        var data = JsonElement.Parse(result).GetProperty("data");
        Assert.Equal(500, data.GetProperty("hardCap").GetInt32());
        Assert.Equal(inboundTruncated, data.GetProperty("truncated").GetBoolean());
    }

    private sealed class FixedInboundIlAnalysisService(InboundCallersResult result) : IIlAnalysisService
    {
        public MethodCallsResult? GetMethodCalls(
            string assemblyPath, string typeName, string methodName, IlAnalysisOptions options,
            IReadOnlyList<string>? additionalSearchDirectories = null, CancellationToken cancellationToken = default) => null;

        public CallGraph? GetCallGraph(
            string assemblyPath, string typeName, string methodName, IlAnalysisOptions options,
            int depth, int maxNodes, IReadOnlyList<string>? additionalSearchDirectories = null, CancellationToken cancellationToken = default) => null;

        public InboundCallersResult FindInboundCallers(
            string[] assemblyPaths, string typeName, ReverseLookupOptions options,
            IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) => result;
    }
}

using System.Reflection;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Caching;
using Sherlock.MCP.Runtime.Telemetry;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Resources;
using Sherlock.MCP.Server.Shared;
using Sherlock.MCP.Server.Tools;
using Sherlock.MCP.Tests.ResourceLinkFixtures;

namespace Sherlock.MCP.Tests;

public class AssemblyResourcesTests
{
    private const string UriPrefix = "sherlock://assembly/";

    private readonly ITypeAnalysisService _typeAnalysis = new TypeAnalysisService();
    private readonly IXmlDocService _xmlDocs = new XmlDocService();
    private readonly ISearchService _search = new SearchService();
    private readonly IReverseLookupService _reverseLookup = new ReverseLookupService();
    private readonly RuntimeOptions _runtimeOptions = new();
    private readonly ToolMiddleware _middleware;
    private readonly string _testAssemblyPath = Assembly.GetExecutingAssembly().Location;

    public AssemblyResourcesTests() =>
        _middleware = new ToolMiddleware(new InMemoryToolResponseCache(), new NoopTelemetry(), _runtimeOptions);

    [Fact]
    public void TypeUri_RoundTripsPathAndName()
    {
        var uri = ResourceUris.Type(_testAssemblyPath, "Outer+Inner`1");

        var (path, kind, value) = ParseUri(uri);

        Assert.Equal(Path.GetFullPath(_testAssemblyPath), path);
        Assert.Equal("type", kind);
        Assert.Equal("Outer+Inner`1", value);
    }

    [Fact]
    public void ReadType_KnownType_ReturnsTypeInfoEnvelope()
    {
        var json = AssemblyResources.ReadType(_typeAnalysis, _middleware, _testAssemblyPath, typeof(TestSampleClass).FullName!);

        var root = JsonElement.Parse(json);
        Assert.Equal("type.info", root.GetProperty("kind").GetString());
    }

    [Fact]
    public void ReadType_IncludesHintsAndMatchesGetTypeInfo()
    {
        var typeName = typeof(Outer).FullName!;
        var resource = AssemblyResources.ReadType(_typeAnalysis, TestMiddleware.Fresh, _testAssemblyPath, typeName);
        var tool = TypeAnalysisTools.GetTypeInfo(
            _typeAnalysis, new Sherlock.MCP.Runtime.Inspection.SharedInspectionContextProvider(_runtimeOptions),
            TestMiddleware.Fresh, TestHandles.Registry, typeName: typeName, assemblyPath: _testAssemblyPath).Text();

        Assert.Equal(tool, resource);
        var hints = JsonElement.Parse(resource).GetProperty("hints").EnumerateArray().Select(h => h.GetProperty("tool").GetString()).ToArray();
        Assert.Contains("get_nested_types", hints);
    }

    [Fact]
    public void ReadType_SharesCacheWithGetTypeInfo()
    {
        var middleware = TestMiddleware.Fresh;
        var typeName = typeof(TestSampleClass).FullName!;
        var calls = 0;
        var counting = new CountingTypeAnalysisService(_typeAnalysis, () => calls++);

        var first = AssemblyResources.ReadType(counting, middleware, _testAssemblyPath, typeName);
        var second = AssemblyResources.ReadType(counting, middleware, _testAssemblyPath, typeName);
        var viaTool = TypeAnalysisTools.GetTypeInfo(
            counting, new Sherlock.MCP.Runtime.Inspection.SharedInspectionContextProvider(_runtimeOptions),
            middleware, TestHandles.Registry, typeName: typeName, assemblyPath: _testAssemblyPath).Text();

        Assert.Equal(1, calls);
        Assert.Equal(first, second);
        Assert.Equal(first, viaTool);
    }

    [Fact]
    public void ReadType_FriendlyGenericName_Resolves()
    {
        var coreLib = typeof(string).Assembly.Location;

        var json = AssemblyResources.ReadType(_typeAnalysis, _middleware, coreLib, "System.Collections.Generic.List<T>");

        Assert.Equal("type.info", JsonElement.Parse(json).GetProperty("kind").GetString());
    }

    [Fact]
    public void ReadType_UnknownType_ThrowsInvalidParams()
    {
        var ex = Assert.Throws<McpProtocolException>(() =>
            AssemblyResources.ReadType(_typeAnalysis, _middleware, _testAssemblyPath, "Does.Not.Exist"));

        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
    }

    [Fact]
    public void ReadType_MissingAssembly_ThrowsInvalidParams()
    {
        var ex = Assert.Throws<McpProtocolException>(() =>
            AssemblyResources.ReadType(_typeAnalysis, _middleware, Path.Combine(Path.GetTempPath(), "missing-sherlock.dll"), "X"));

        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
    }

    [Fact]
    public void ReadDocs_DocumentedType_ReturnsSummary()
    {
        var json = AssemblyResources.ReadDocs(_xmlDocs, _middleware, _testAssemblyPath, $"T:{typeof(TestSampleClass).FullName}");

        var data = JsonElement.Parse(json).GetProperty("data");
        Assert.Contains("Sample class", data.GetProperty("docs").GetProperty("summary").GetString());
    }

    [Fact]
    public void ReadDocs_UnknownId_ThrowsInvalidParams()
    {
        var ex = Assert.Throws<McpProtocolException>(() =>
            AssemblyResources.ReadDocs(_xmlDocs, _middleware, _testAssemblyPath, "T:Does.Not.Exist"));

        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
    }

    [Fact]
    public void SearchMembers_ReturnsDistinctTypeLinks_ThatResolve()
    {
        var result = SearchTools.SearchMembers(
            _search,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            nameContains: "Method",
            noCache: true);

        var links = result.Links();
        Assert.NotEmpty(links);
        Assert.Equal(links.Length, links.Select(l => l.Uri).Distinct().Count());
        foreach (var link in links)
            AssertLinkResolves(link);
    }

    [Fact]
    public void SearchMembers_CachedResponse_KeepsLinks()
    {
        var first = SearchTools.SearchMembers(_search, _middleware, _runtimeOptions, TestHandles.Registry, assemblyPath: _testAssemblyPath, nameContains: "Method");
        var second = SearchTools.SearchMembers(_search, _middleware, _runtimeOptions, TestHandles.Registry, assemblyPath: _testAssemblyPath, nameContains: "Method");

        Assert.Equal(first.Text(), second.Text());
        Assert.Equal(first.Links().Select(l => l.Uri), second.Links().Select(l => l.Uri));
        Assert.NotEmpty(second.Links());
    }

    [Fact]
    public void FindImplementationsOf_LinksEachImplementer()
    {
        var result = ReverseLookupTools.FindImplementationsOf(
            _reverseLookup,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: "ISampleEventReader",
            noCache: true);

        var resultCount = JsonElement.Parse(result.Text()).GetProperty("data").GetProperty("results")
            .GetArrayLength();
        var links = result.Links();
        Assert.Equal(resultCount, links.Length);
        foreach (var link in links)
            AssertLinkResolves(link);
    }

    [Fact]
    public void GetTypesFromAssembly_LinksEveryTypeOnThePage()
    {
        var result = TypeAnalysisTools.GetTypesFromAssembly(_typeAnalysis, TestMiddleware.Fresh, _runtimeOptions, TestHandles.Registry, assemblyPath: _testAssemblyPath, maxItems: 5);

        var data = JsonElement.Parse(result.Text()).GetProperty("data");
        Assert.Equal(data.GetProperty("returnedTypeCount").GetInt32(), result.Links().Length);
        AssertLinkResolves(result.Links()[0]);
    }

    [Fact]
    public void SearchMembers_NestedTypeInGenericOuter_LinksToItsOwnType()
    {
        var result = SearchTools.SearchMembers(
            _search,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            nameContains: "Linked",
            memberKinds: "method",
            noCache: true);

        var names = result.Links().Select(l => l.Name).ToHashSet();
        Assert.Equal(
            new HashSet<string> { typeof(GenericOuter<>).FullName!, typeof(GenericOuter<>.LinkedInner).FullName! },
            names);

        var innerLink = result.Links().Single(l => l.Name == typeof(GenericOuter<>.LinkedInner).FullName);
        var (path, _, fullName) = ParseUri(innerLink.Uri);
        var json = AssemblyResources.ReadType(_typeAnalysis, _middleware, path, fullName);
        var data = JsonElement.Parse(json).GetProperty("data");
        Assert.Equal("LinkedInner", data.GetProperty("name").GetString());
        Assert.Equal("Sherlock.MCP.Tests.ResourceLinkFixtures.GenericOuter<T>+LinkedInner", data.GetProperty("fullName").GetString());
    }

    [Theory]
    [InlineData("Sherlock.MCP.Tests.ResourceLinkFixtures.GenericOuter<T>", "GenericOuter`1")]
    [InlineData("Sherlock.MCP.Tests.ResourceLinkFixtures.GenericOuter<T>+LinkedInner", "LinkedInner")]
    public void ReadType_FriendlyNamesOfNestedGenerics_ResolveToDistinctTypes(string friendlyName, string expectedName)
    {
        var json = AssemblyResources.ReadType(_typeAnalysis, _middleware, _testAssemblyPath, friendlyName);

        var data = JsonElement.Parse(json).GetProperty("data");
        Assert.Equal(expectedName, data.GetProperty("name").GetString());
    }

    [Fact]
    public void GetTypesFromAssembly_GenericTypeLink_UsesMetadataNameWithoutExposingIt()
    {
        var metadataName = typeof(GenericOuter<>).FullName!;
        ResourceLinkBlock? link = null;
        string? continuationToken = null;

        do
        {
            var result = TypeAnalysisTools.GetTypesFromAssembly(
                _typeAnalysis,
                TestMiddleware.Fresh,
                _runtimeOptions,
                TestHandles.Registry,
                assemblyPath: _testAssemblyPath,
                maxItems: 5,
                continuationToken: continuationToken,
                projection: "full");

            Assert.DoesNotContain("MetadataName", result.Text());
            link = result.Links().SingleOrDefault(l => l.Name == metadataName);
            continuationToken = JsonElement.Parse(result.Text()).GetProperty("data").GetProperty("nextToken").GetString();
        }
        while (link == null && continuationToken != null);

        Assert.NotNull(link);
        AssertLinkResolves(link);
    }

    [Fact]
    public void GetTypesFromAssembly_WithAdditionalAssemblies_OmitsLinks()
    {
        var dependency = typeof(TypeAnalysisService).Assembly.Location;

        var result = TypeAnalysisTools.GetTypesFromAssembly(
            _typeAnalysis,
            TestMiddleware.Fresh,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            maxItems: 5,
            additionalAssemblies: [dependency]);

        Assert.Equal("type.list", JsonElement.Parse(result.Text()).GetProperty("kind").GetString());
        Assert.Empty(result.Links());
    }

    [Fact]
    public void ErrorResponse_HasNoLinks()
    {
        var result = SearchTools.SearchMembers(
            _search,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            nameContains: "Method",
            memberKinds: "bogus");

        Assert.Contains("\"error\"", result.Text());
        Assert.Empty(result.Links());
    }

    private void AssertLinkResolves(ResourceLinkBlock link)
    {
        Assert.Equal(ResourceUris.JsonMimeType, link.MimeType);
        var (path, kind, fullName) = ParseUri(link.Uri);
        Assert.Equal("type", kind);
        Assert.Equal(link.Name, fullName);

        var json = AssemblyResources.ReadType(_typeAnalysis, _middleware, path, fullName);
        Assert.Equal("type.info", JsonElement.Parse(json).GetProperty("kind").GetString());
    }

    private sealed class CountingTypeAnalysisService(ITypeAnalysisService inner, Action onGetTypeInfo) : ITypeAnalysisService
    {
        public Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeInfo GetTypeInfo(Type type) => inner.GetTypeInfo(type);
        public Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeInfo? GetTypeInfo(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null)
        {
            onGetTypeInfo();
            return inner.GetTypeInfo(assemblyPath, typeName, additionalSearchDirectories);
        }
        public Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeHierarchy GetTypeHierarchy(Type type) => inner.GetTypeHierarchy(type);
        public Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeHierarchy? GetTypeHierarchy(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null) => inner.GetTypeHierarchy(assemblyPath, typeName, additionalSearchDirectories);
        public Sherlock.MCP.Runtime.Contracts.TypeAnalysis.GenericTypeInfo GetGenericTypeInfo(Type type) => inner.GetGenericTypeInfo(type);
        public Sherlock.MCP.Runtime.Contracts.TypeAnalysis.GenericTypeInfo? GetGenericTypeInfo(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null) => inner.GetGenericTypeInfo(assemblyPath, typeName, additionalSearchDirectories);
        public Sherlock.MCP.Runtime.Contracts.TypeAnalysis.AttributeInfo[] GetTypeAttributes(Type type) => inner.GetTypeAttributes(type);
        public (string TypeFullName, Sherlock.MCP.Runtime.Contracts.TypeAnalysis.AttributeInfo[] Attributes)? GetTypeAttributes(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null) => inner.GetTypeAttributes(assemblyPath, typeName, additionalSearchDirectories);
        public Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeInfo[] GetNestedTypes(Type parentType) => inner.GetNestedTypes(parentType);
        public (string TypeFullName, Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeInfo[] NestedTypes)? GetNestedTypes(string assemblyPath, string typeName, IReadOnlyList<string>? additionalSearchDirectories = null) => inner.GetNestedTypes(assemblyPath, typeName, additionalSearchDirectories);
        public Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeInfo[] GetTypesFromAssembly(string assemblyPath, IReadOnlyList<string>? additionalSearchDirectories = null) => inner.GetTypesFromAssembly(assemblyPath, additionalSearchDirectories);
        public Sherlock.MCP.Runtime.Contracts.Common.PagedResult<Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeSummary> GetTypeSummariesPage(string assemblyPath, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null) => inner.GetTypeSummariesPage(assemblyPath, offset, pageSize, additionalSearchDirectories);
        public Sherlock.MCP.Runtime.Contracts.Common.PagedResult<Sherlock.MCP.Runtime.Contracts.TypeAnalysis.TypeInfo> GetTypesPage(string assemblyPath, int offset, int pageSize, IReadOnlyList<string>? additionalSearchDirectories = null) => inner.GetTypesPage(assemblyPath, offset, pageSize, additionalSearchDirectories);
    }

    private static (string Path, string Kind, string Value) ParseUri(string uri)
    {
        Assert.StartsWith(UriPrefix, uri);
        var segments = uri[UriPrefix.Length..].Split('/');
        Assert.Equal(3, segments.Length);
        return (Uri.UnescapeDataString(segments[0]), segments[1], Uri.UnescapeDataString(segments[2]));
    }
}

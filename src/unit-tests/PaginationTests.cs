using System.Text.Json;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Caching;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.Telemetry;
using Sherlock.MCP.Server.Tools;
using Sherlock.MCP.Server.Middleware;
using System.Reflection;

namespace Sherlock.MCP.Tests;

public class PaginationTests
{
    private readonly ITypeAnalysisService _typeAnalysisService = new TypeAnalysisService();
    private readonly IMemberAnalysisService _memberAnalysisService = new MemberAnalysisService();
    private readonly RuntimeOptions _runtimeOptions = new RuntimeOptions();
    private readonly IInspectionContextProvider _contexts;
    private readonly ToolMiddleware _middleware;
    private readonly string _testAssemblyPath;

    public PaginationTests()
    {
        var cache = new InMemoryToolResponseCache();
        var telemetry = new NoopTelemetry();
        _middleware = new ToolMiddleware(cache, telemetry, _runtimeOptions);
        _contexts = new SharedInspectionContextProvider(_runtimeOptions);
        _testAssemblyPath = Assembly.GetExecutingAssembly().Location;
    }

    [Fact]
    public void AnalyzeAssembly_WithPagination_ReturnsCorrectPageSize()
    {
        // Act
        var result = ReflectionTools.AnalyzeAssembly(_contexts, TestMiddleware.Fresh, _runtimeOptions, TestHandles.Registry, assemblyPath: _testAssemblyPath, maxItems: 5);

        // Assert
        Assert.NotNull(result);
        Assert.DoesNotContain("\"error\"", result);

        // Parse JSON to check pagination
        var jsonDoc = JsonDocument.Parse(result);
        var data = jsonDoc.RootElement.GetProperty("data");

        var totalTypes = data.GetProperty("totalTypeCount").GetInt32();
        var returnedTypes = data.GetProperty("returnedTypeCount").GetInt32();
        var types = data.GetProperty("types");

        Assert.True(totalTypes > 5, "Should have more than 5 total types");
        Assert.Equal(5, returnedTypes);
        Assert.Equal(5, types.GetArrayLength());
        Assert.True(data.TryGetProperty("nextToken", out var nextTokenProp), "Should have nextToken when more data available");
    }

    [Fact]
    public void GetTypesFromAssembly_WithPagination_ReturnsCorrectPageSize()
    {
        // Act
        var result = TypeAnalysisTools.GetTypesFromAssembly(_typeAnalysisService, TestMiddleware.Fresh, _runtimeOptions, TestHandles.Registry, assemblyPath: _testAssemblyPath, maxItems: 3).Text();

        // Assert
        Assert.NotNull(result);
        Assert.DoesNotContain("\"error\"", result);

        // Parse JSON to check pagination
        var jsonDoc = JsonDocument.Parse(result);
        var data = jsonDoc.RootElement.GetProperty("data");

        var totalTypes = data.GetProperty("totalTypeCount").GetInt32();
        var returnedTypes = data.GetProperty("returnedTypeCount").GetInt32();
        var types = data.GetProperty("types");

        Assert.True(totalTypes > 3, "Should have more than 3 total types");
        Assert.Equal(3, returnedTypes);
        Assert.Equal(3, types.GetArrayLength());
        Assert.True(data.TryGetProperty("nextToken", out var nextTokenProp), "Should have nextToken when more data available");
    }

    [Fact]
    public void GetTypeMembers_PropertiesWithPagination_ReturnsCorrectPageSize()
    {
        // Arrange
        var typeName = typeof(TestSampleClass).FullName!;

        // Act
        var result = MemberAnalysisTools.GetTypeMembers(
            _memberAnalysisService,
            _contexts,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: typeName,
            kinds: "property",
            maxItems: 2).Text();

        // Assert
        Assert.NotNull(result);
        Assert.DoesNotContain("\"error\"", result);

        // Parse JSON to check pagination
        var jsonDoc = JsonDocument.Parse(result);
        var data = jsonDoc.RootElement.GetProperty("data");

        var total = data.GetProperty("total").GetInt32();
        var count = data.GetProperty("count").GetInt32();
        var members = data.GetProperty("members");

        Assert.True(count <= 2, "Should return at most 2 properties");
        Assert.Equal(count, members.GetArrayLength());

        if (total > 2)
        {
            Assert.True(data.TryGetProperty("nextToken", out _), "Should have nextToken when more data available");
        }
    }

    [Fact]
    public void ContinuationToken_WithInvalidToken_ReturnsError()
    {
        // Act
        var result = ReflectionTools.AnalyzeAssembly(_contexts, TestMiddleware.Fresh, _runtimeOptions, TestHandles.Registry, assemblyPath: _testAssemblyPath, maxItems: 5, continuationToken: "invalid-token");

        // Assert
        Assert.NotNull(result);
        Assert.Contains("InvalidContinuationToken", result);
    }

    [Fact]
    public void GetTypesFromAssembly_DefaultProjection_IsSummary()
    {
        var result = TypeAnalysisTools.GetTypesFromAssembly(_typeAnalysisService, TestMiddleware.Fresh, _runtimeOptions, TestHandles.Registry, assemblyPath: _testAssemblyPath, maxItems: 3).Text();

        Assert.DoesNotContain("\"error\"", result);
        var jsonDoc = JsonDocument.Parse(result);
        var data = jsonDoc.RootElement.GetProperty("data");

        Assert.Equal("summary", data.GetProperty("projection").GetString());

        var types = data.GetProperty("types");
        Assert.True(types.GetArrayLength() > 0, "Expected at least one type in the page");
        var first = types[0];

        Assert.True(first.TryGetProperty("fullName", out _), "Summary type should have fullName");
        Assert.True(first.TryGetProperty("namespace", out _), "Summary type should have namespace");
        Assert.True(first.TryGetProperty("kind", out _), "Summary type should have kind");

        Assert.False(first.TryGetProperty("attributes", out _), "Summary type should NOT include attributes");
        Assert.False(first.TryGetProperty("interfaces", out _), "Summary type should NOT include interfaces");
        Assert.False(first.TryGetProperty("genericParameters", out _), "Summary type should NOT include genericParameters");
        Assert.False(first.TryGetProperty("nestedTypes", out _), "Summary type should NOT include nestedTypes");
    }

    [Fact]
    public void GetTypesFromAssembly_FullProjection_IncludesHeavyFields()
    {
        var result = TypeAnalysisTools.GetTypesFromAssembly(_typeAnalysisService, TestMiddleware.Fresh, _runtimeOptions, TestHandles.Registry, assemblyPath: _testAssemblyPath, maxItems: 3, projection: "full").Text();

        Assert.DoesNotContain("\"error\"", result);
        var jsonDoc = JsonDocument.Parse(result);
        var data = jsonDoc.RootElement.GetProperty("data");

        Assert.Equal("full", data.GetProperty("projection").GetString());

        var types = data.GetProperty("types");
        Assert.True(types.GetArrayLength() > 0, "Expected at least one type in the page");
        var first = types[0];

        Assert.True(first.TryGetProperty("attributes", out _), "Full type should include attributes");
        Assert.True(first.TryGetProperty("interfaces", out _), "Full type should include interfaces");
        Assert.True(first.TryGetProperty("genericParameters", out _), "Full type should include genericParameters");
    }

    [Fact]
    public void GetTypesFromAssembly_InvalidProjection_ReturnsError()
    {
        var result = TypeAnalysisTools.GetTypesFromAssembly(_typeAnalysisService, TestMiddleware.Fresh, _runtimeOptions, TestHandles.Registry, assemblyPath: _testAssemblyPath, projection: "partial").Text();

        Assert.Contains("InvalidProjection", result);
    }

    [Fact]
    public void GetTypeMembers_DefaultProjection_IsSummary()
    {
        var typeName = typeof(TestSampleClass).FullName!;

        var result = MemberAnalysisTools.GetTypeMembers(
            _memberAnalysisService,
            _contexts,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: typeName,
            kinds: "method",
            maxItems: 3).Text();

        Assert.DoesNotContain("\"error\"", result);
        var jsonDoc = JsonDocument.Parse(result);
        var data = jsonDoc.RootElement.GetProperty("data");

        Assert.Equal("summary", data.GetProperty("projection").GetString());

        var members = data.GetProperty("members");
        Assert.True(members.GetArrayLength() > 0, "Expected at least one method in the page");
        var first = members[0];

        Assert.True(first.TryGetProperty("name", out _), "Summary method should have name");
        Assert.True(first.TryGetProperty("signature", out _), "Summary method should have signature");

        Assert.False(first.TryGetProperty("parameters", out _), "Summary method should NOT include parameters");
        Assert.False(first.TryGetProperty("attributes", out _), "Summary method should NOT include attributes");
        Assert.False(first.TryGetProperty("returnType", out _), "Summary method should NOT include returnType");
    }

    [Fact]
    public void GetTypeMembers_FullProjection_IncludesParameters()
    {
        var typeName = typeof(TestSampleClass).FullName!;

        var result = MemberAnalysisTools.GetTypeMembers(
            _memberAnalysisService,
            _contexts,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: typeName,
            kinds: "method",
            maxItems: 3,
            projection: "full").Text();

        Assert.DoesNotContain("\"error\"", result);
        var jsonDoc = JsonDocument.Parse(result);
        var data = jsonDoc.RootElement.GetProperty("data");

        Assert.Equal("full", data.GetProperty("projection").GetString());

        var members = data.GetProperty("members");
        Assert.True(members.GetArrayLength() > 0, "Expected at least one method in the page");
        var first = members[0];

        Assert.True(first.TryGetProperty("parameters", out _), "Full method should include parameters");
        Assert.True(first.TryGetProperty("returnType", out _), "Full method should include returnType");
        Assert.True(first.TryGetProperty("attributes", out _), "Full method should include attributes");
    }

    [Fact]
    public void GetTypeMembers_MethodsContinuationToken_RoundTripsToNextPage()
    {
        var typeName = typeof(TestSampleClass).FullName!;

        var page1 = MemberAnalysisTools.GetTypeMembers(
            _memberAnalysisService,
            _contexts,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: typeName,
            kinds: "method",
            maxItems: 1,
            noCache: true).Text();

        Assert.DoesNotContain("\"error\"", page1);
        var page1Doc = JsonDocument.Parse(page1);
        var page1Data = page1Doc.RootElement.GetProperty("data");
        Assert.True(page1Data.GetProperty("total").GetInt32() > 1, "Need >1 method on TestSampleClass for round-trip test");

        var nextToken = page1Data.GetProperty("nextToken").GetString();
        Assert.False(string.IsNullOrEmpty(nextToken), "Page 1 should mint a nextToken when more pages remain");

        var page2 = MemberAnalysisTools.GetTypeMembers(
            _memberAnalysisService,
            _contexts,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: typeName,
            kinds: "method",
            maxItems: 1,
            continuationToken: nextToken,
            noCache: true).Text();

        Assert.DoesNotContain("InvalidContinuationToken", page2);
        Assert.DoesNotContain("\"error\"", page2);
        var page2Data = JsonElement.Parse(page2).GetProperty("data");
        Assert.Equal(1, page2Data.GetProperty("count").GetInt32());
    }

    [Fact]
    public void GetTypeMembers_PropertiesContinuationToken_RoundTripsToNextPage()
    {
        var typeName = typeof(TestSampleClass).FullName!;

        var page1 = MemberAnalysisTools.GetTypeMembers(
            _memberAnalysisService,
            _contexts,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: typeName,
            kinds: "property",
            includeNonPublic: true,
            maxItems: 1,
            noCache: true).Text();

        Assert.DoesNotContain("\"error\"", page1);
        var page1Data = JsonElement.Parse(page1).GetProperty("data");
        Assert.True(page1Data.GetProperty("total").GetInt32() > 1, "Need >1 property on TestSampleClass for round-trip test");

        var nextToken = page1Data.GetProperty("nextToken").GetString();
        Assert.False(string.IsNullOrEmpty(nextToken), "Page 1 should mint a nextToken when more pages remain");

        var page2 = MemberAnalysisTools.GetTypeMembers(
            _memberAnalysisService,
            _contexts,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: typeName,
            kinds: "property",
            includeNonPublic: true,
            maxItems: 1,
            continuationToken: nextToken,
            noCache: true).Text();

        Assert.DoesNotContain("InvalidContinuationToken", page2);
        Assert.DoesNotContain("\"error\"", page2);
        var page2Data = JsonElement.Parse(page2).GetProperty("data");
        Assert.Equal(1, page2Data.GetProperty("count").GetInt32());
    }

    [Fact]
    public void GetTypeMembers_InvalidProjection_ReturnsError()
    {
        var typeName = typeof(TestSampleClass).FullName!;

        var result = MemberAnalysisTools.GetTypeMembers(
            _memberAnalysisService,
            _contexts,
            _middleware,
            _runtimeOptions,
            TestHandles.Registry,
            assemblyPath: _testAssemblyPath,
            typeName: typeName,
            projection: "partial").Text();

        Assert.Contains("InvalidProjection", result);
    }

    [Fact]
    public void DefaultPageSize_UsesConfiguredValue()
    {
        // Arrange
        var originalDefaultMaxItems = _runtimeOptions.DefaultMaxItems;
        _runtimeOptions.DefaultMaxItems = 5; // Use a smaller page size for testing

        try
        {
            // Act - don't specify maxItems to test default
            var result = ReflectionTools.AnalyzeAssembly(_contexts, TestMiddleware.Fresh, _runtimeOptions, TestHandles.Registry, assemblyPath: _testAssemblyPath);

            // Assert
            Assert.NotNull(result);
            Assert.DoesNotContain("\"error\"", result);

            // Parse JSON to check default page size is applied
            var jsonDoc = JsonDocument.Parse(result);
            var data = jsonDoc.RootElement.GetProperty("data");

            var returnedTypes = data.GetProperty("returnedTypeCount").GetInt32();
            var totalTypes = data.GetProperty("totalTypeCount").GetInt32();

            // Should return either all types (if total <= 5) or exactly 5 types
            var expectedCount = Math.Min(totalTypes, 5);
            Assert.Equal(expectedCount, returnedTypes);

            // If there are more types than our page size, should have pagination
            if (totalTypes > 5)
            {
                Assert.True(data.TryGetProperty("nextToken", out var nextTokenProp), "Should have nextToken when more data available");
            }
        }
        finally
        {
            // Restore original value
            _runtimeOptions.DefaultMaxItems = originalDefaultMaxItems;
        }
    }
}
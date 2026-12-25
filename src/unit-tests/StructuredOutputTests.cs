using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.ApiDiff;
using Sherlock.MCP.Runtime.Caching;
using Sherlock.MCP.Runtime.Decompilation;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.SourceLink;
using Sherlock.MCP.Runtime.Telemetry;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Shared;
using Sherlock.MCP.Server.Tools;
using Sherlock.MCP.Tests.Golden;
using Sherlock.MCP.Tests.IlAnalysisFixtures;

namespace Sherlock.MCP.Tests;

public class StructuredOutputTests
{
    private static readonly string TestAssemblyPath = Assembly.GetExecutingAssembly().Location;
    private static readonly RuntimeOptions Options = new();
    private static readonly IInspectionContextProvider Contexts = new SharedInspectionContextProvider(Options);
    private static readonly ToolMiddleware Middleware = new(new InMemoryToolResponseCache(), new NoopTelemetry(), Options);
    private static readonly IReverseLookupService ReverseLookup = new ReverseLookupService();
    private static readonly ApiDiffPair ApiDiffPair = ApiDiffFixtures.EmitPair();

    private static readonly string[] StructuredTools =
    [
        nameof(SearchTools.SearchMembers),
        nameof(TypeAnalysisTools.GetTypesFromAssembly),
        nameof(TypeAnalysisTools.GetTypeInfo),
        nameof(TypeAnalysisTools.GetTypeHierarchy),
        nameof(MemberAnalysisTools.GetTypeMembers),
        nameof(ReflectionTools.GetAssemblyInfo),
        nameof(ReflectionTools.AnalyzeMethod),
        nameof(ReflectionTools.FindAssemblyByClassName),
        nameof(ReflectionTools.FindAssemblyByFileName),
        nameof(ReflectionTools.FindAssemblyByNugetPackage),
        nameof(XmlDocTools.GetXmlDocsForType),
        nameof(XmlDocTools.GetXmlDocsForMember),
        nameof(ProjectAnalysisTools.GetProjectOutputPaths),
        nameof(IlAnalysisTools.GetMethodCalls),
        nameof(DecompilationTools.DecompileMember),
        nameof(SourceTools.GetMemberSource),
        nameof(ReverseLookupTools.FindImplementationsOf),
        nameof(ReverseLookupTools.FindMethodsReturning),
        nameof(ReverseLookupTools.FindExtensionMethodsFor),
        nameof(ReverseLookupTools.FindReferencesTo),
        nameof(HandleTools.OpenAssembly),
        nameof(ApiDiffTools.CompareApiSurface)
    ];

    private static readonly IReadOnlyDictionary<string, McpServerTool> ToolsByMethodName = ToolCatalog.ByMethodName;

    public static TheoryData<string, string> ToolCalls => new()
    {
        { nameof(SearchTools.SearchMembers), "summary" },
        { nameof(TypeAnalysisTools.GetTypesFromAssembly), "summary" },
        { nameof(TypeAnalysisTools.GetTypesFromAssembly), "full" },
        { nameof(TypeAnalysisTools.GetTypeInfo), "summary" },
        { nameof(TypeAnalysisTools.GetTypeHierarchy), "summary" },
        { nameof(TypeAnalysisTools.GetTypeHierarchy), "derived-types" },
        { nameof(TypeAnalysisTools.GetTypeHierarchy), "mermaid" },
        { nameof(MemberAnalysisTools.GetTypeMembers), "summary" },
        { nameof(MemberAnalysisTools.GetTypeMembers), "full" },
        { nameof(ReflectionTools.GetAssemblyInfo), "summary" },
        { nameof(ReflectionTools.GetAssemblyInfo), "full" },
        { nameof(ReflectionTools.AnalyzeMethod), "summary" },
        { nameof(ReflectionTools.FindAssemblyByClassName), "summary" },
        { nameof(ReflectionTools.FindAssemblyByFileName), "summary" },
        { nameof(ReflectionTools.FindAssemblyByNugetPackage), "summary" },
        { nameof(XmlDocTools.GetXmlDocsForType), "summary" },
        { nameof(XmlDocTools.GetXmlDocsForMember), "summary" },
        { nameof(ProjectAnalysisTools.GetProjectOutputPaths), "summary" },
        { nameof(IlAnalysisTools.GetMethodCalls), "summary" },
        { nameof(IlAnalysisTools.GetMethodCalls), "full" },
        { nameof(IlAnalysisTools.GetMethodCalls), "mermaid" },
        { nameof(DecompilationTools.DecompileMember), "summary" },
        { nameof(SourceTools.GetMemberSource), "summary" },
        { nameof(ReverseLookupTools.FindImplementationsOf), "summary" },
        { nameof(ReverseLookupTools.FindImplementationsOf), "full" },
        { nameof(ReverseLookupTools.FindMethodsReturning), "summary" },
        { nameof(ReverseLookupTools.FindMethodsReturning), "full" },
        { nameof(ReverseLookupTools.FindExtensionMethodsFor), "summary" },
        { nameof(ReverseLookupTools.FindExtensionMethodsFor), "full" },
        { nameof(ReverseLookupTools.FindReferencesTo), "summary" },
        { nameof(ReverseLookupTools.FindReferencesTo), "full" },
        { nameof(HandleTools.OpenAssembly), "summary" },
        { nameof(ApiDiffTools.CompareApiSurface), "summary" },
        { nameof(ApiDiffTools.CompareApiSurface), "full" }
    };

    [Fact]
    public void EveryNonLoaderCoreToolAndOnlyThosePublishAnOutputSchema()
    {
        var withSchema = ToolsByMethodName
            .Where(pair => pair.Value.ProtocolTool.OutputSchema is not null)
            .Select(pair => pair.Key)
            .Order(StringComparer.Ordinal);

        Assert.Equal(StructuredTools.Order(StringComparer.Ordinal), withSchema);

        var wireNamesWithSchema = ToolsByMethodName.Values
            .Where(t => t.ProtocolTool.OutputSchema is not null)
            .Select(t => t.ProtocolTool.Name)
            .Order(StringComparer.Ordinal);

        var expectedWireNames = ToolProfile.CoreToolNames
            .Except(ToolProfile.LoaderToolNames, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

        Assert.Equal(expectedWireNames, wireNamesWithSchema);
    }

    [Theory]
    [MemberData(nameof(StructuredToolNames))]
    public void OutputSchema_IsCompactedAndDescribesTheEnvelope(string methodName)
    {
        var schema = ToolsByMethodName[methodName].ProtocolTool.OutputSchema!.Value;
        var raw = schema.GetRawText();

        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.Equal("object", schema.GetProperty("properties").GetProperty("data").GetProperty("type").GetString());
        var required = schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Equal<string>(["kind", "version", "data"], required);
        Assert.DoesNotContain("#/properties/", raw, StringComparison.Ordinal);
        Assert.False(HasNestedRequired(schema, isRoot: true), $"{methodName} outputSchema still contains nested required arrays.");
    }

    [Theory]
    [InlineData(nameof(ApiDiffTools.CompareApiSurface))]
    [InlineData(nameof(MemberAnalysisTools.GetTypeMembers))]
    [InlineData(nameof(ReflectionTools.AnalyzeMethod))]
    [InlineData(nameof(XmlDocTools.GetXmlDocsForType))]
    [InlineData(nameof(XmlDocTools.GetXmlDocsForMember))]
    public void OutputSchema_HoistsRepeatedSubSchemasIntoDefs(string methodName)
    {
        var schema = ToolsByMethodName[methodName].ProtocolTool.OutputSchema!.Value;

        Assert.True(schema.TryGetProperty("$defs", out var defs), $"{methodName} should hoist repeated sub-schemas into $defs.");
        Assert.True(defs.EnumerateObject().Any());
        Assert.Contains("#/$defs/", schema.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void OutputSchema_OnlyHintedToolsDeclareHints()
    {
        string[] hintedTools =
        [
            nameof(TypeAnalysisTools.GetTypeInfo),
            nameof(ReverseLookupTools.FindImplementationsOf),
            nameof(ReverseLookupTools.FindExtensionMethodsFor),
            nameof(ReverseLookupTools.FindReferencesTo),
            nameof(ProjectAnalysisTools.GetProjectOutputPaths),
            nameof(DecompilationTools.DecompileMember)
        ];

        var actualHinted = StructuredTools
            .Where(name => ToolsByMethodName[name].ProtocolTool.OutputSchema!.Value
                .GetProperty("properties")
                .TryGetProperty("hints", out _))
            .Order(StringComparer.Ordinal);

        Assert.Equal(hintedTools.Order(StringComparer.Ordinal), actualHinted);
    }

    public static TheoryData<string> StructuredToolNames() => new(StructuredTools);

    [Theory]
    [MemberData(nameof(ToolCalls))]
    public void StructuredContent_MatchesTextAndValidatesAgainstSchema(string methodName, string projection)
    {
        var tool = ToolsByMethodName[methodName];
        var result = StructuredOutput.Apply(Invoke(methodName, projection), tool);

        Assert.NotEqual(true, result.IsError);
        Assert.NotNull(result.StructuredContent);

        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        Assert.DoesNotContain("\n", text);
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(text), result.StructuredContent!.Value));

        ToolCatalog.AssertMatchesOutputSchema(methodName, result.StructuredContent!.Value, $"{methodName} ({projection})");
    }

    [Fact]
    public void ErrorResult_HasNoStructuredContent()
    {
        var tool = ToolsByMethodName[nameof(SearchTools.SearchMembers)];
        var result = ToolErrorFlag.Apply(SearchTools.SearchMembers(
            new SearchService(),
            Middleware,
            Options,
            TestHandles.Registry,
            assemblyPath: "/no/such/assembly.dll",
            nameContains: "Method"));

        result = StructuredOutput.Apply(result, tool);

        Assert.True(result.IsError);
        Assert.Null(result.StructuredContent);
    }

    [Fact]
    public void ToolWithoutSchema_HasNoStructuredContent()
    {
        var tool = ToolsByMethodName[nameof(TypeAnalysisTools.GetNestedTypes)];
        var result = StructuredOutput.Apply(
            ToolResponse.Result(TypeAnalysisTools.GetNestedTypes(new TypeAnalysisService(), Contexts, TestMiddleware.Fresh, TestHandles.Registry, assemblyPath: TestAssemblyPath, typeName: typeof(Outer).FullName!)),
            tool);

        Assert.Null(result.StructuredContent);
    }

    [Fact]
    public void LoaderTools_OmitOutputSchema_AndStructuredOutputFollowsInnerTool()
    {
        var loadTools = ToolsByMethodName[nameof(ToolGroupTools.LoadTools)];
        var invokeTool = ToolsByMethodName[nameof(ToolGroupTools.InvokeTool)];
        Assert.Null(loadTools.ProtocolTool.OutputSchema);
        Assert.Null(invokeTool.ProtocolTool.OutputSchema);

        var structuredInner = ToolsByMethodName[nameof(TypeAnalysisTools.GetTypeInfo)];
        var structuredResult = StructuredOutput.Apply(
            ToolErrorFlag.Apply(Invoke(nameof(TypeAnalysisTools.GetTypeInfo), "summary")),
            structuredInner);
        Assert.NotNull(structuredResult.StructuredContent);
        // Passing through the outer invoke_tool filter preserves inner StructuredContent
        var afterOuterFilter = StructuredOutput.Apply(structuredResult, invokeTool);
        Assert.NotNull(afterOuterFilter.StructuredContent);

        var unstructuredInner = ToolsByMethodName[nameof(TypeAnalysisTools.GetNestedTypes)];
        var unstructuredResult = StructuredOutput.Apply(
            ToolErrorFlag.Apply(ToolResponse.Result(TypeAnalysisTools.GetNestedTypes(new TypeAnalysisService(), Contexts, TestMiddleware.Fresh, TestHandles.Registry, assemblyPath: TestAssemblyPath, typeName: typeof(Outer).FullName!))),
            unstructuredInner);
        Assert.Null(unstructuredResult.StructuredContent);

        var errorResult = StructuredOutput.Apply(
            ToolErrorFlag.Apply(ToolResponse.Result(JsonHelpers.Error("ToolNotLoaded", "not loaded"))),
            structuredInner);
        Assert.True(errorResult.IsError);
        Assert.Null(errorResult.StructuredContent);
    }

    private static CallToolResult Invoke(string methodName, string projection) => methodName switch
    {
        nameof(SearchTools.SearchMembers) =>
            SearchTools.SearchMembers(new SearchService(), Middleware, Options, TestHandles.Registry, assemblyPath: TestAssemblyPath, nameContains: "Method", noCache: true),
        nameof(TypeAnalysisTools.GetTypesFromAssembly) =>
            TypeAnalysisTools.GetTypesFromAssembly(new TypeAnalysisService(), TestMiddleware.Fresh, Options, TestHandles.Registry, assemblyPath: TestAssemblyPath, maxItems: 10, projection: projection),
        nameof(TypeAnalysisTools.GetTypeInfo) =>
            TypeAnalysisTools.GetTypeInfo(new TypeAnalysisService(), Contexts, TestMiddleware.Fresh, TestHandles.Registry, assemblyPath: TestAssemblyPath, typeName: typeof(TestSampleClass).FullName!),
        nameof(TypeAnalysisTools.GetTypeHierarchy) =>
            TypeAnalysisTools.GetTypeHierarchy(
                new TypeAnalysisService(), Contexts, ReverseLookup, TestMiddleware.Fresh, TestHandles.Registry,
                typeName: "BaseSample",
                assemblyPath: TestAssemblyPath,
                additionalAssemblies: projection == "derived-types" ? [TestAssemblyPath] : null,
                format: projection == "mermaid" ? "mermaid" : "json"),
        nameof(MemberAnalysisTools.GetTypeMembers) =>
            MemberAnalysisTools.GetTypeMembers(new MemberAnalysisService(), Contexts, Middleware, Options, TestHandles.Registry, assemblyPath: TestAssemblyPath, typeName: typeof(TestSampleClass).FullName!, projection: projection, noCache: true),
        nameof(ReflectionTools.GetAssemblyInfo) =>
            ReflectionTools.GetAssemblyInfo(Contexts, TestMiddleware.Fresh, TestHandles.Registry, assemblyPath: TestAssemblyPath, projection: projection),
        nameof(ReflectionTools.AnalyzeMethod) =>
            ReflectionTools.AnalyzeMethod(Contexts, TestMiddleware.Fresh, TestHandles.Registry, typeName: typeof(TestSampleClass).FullName!, methodName: nameof(TestSampleClass.MethodWithParameters), assemblyPath: TestAssemblyPath),
        nameof(ReflectionTools.FindAssemblyByClassName) =>
            ReflectionTools.FindAssemblyByClassName("OrderProcessor", GoldenFixture.Shared.Root),
        nameof(ReflectionTools.FindAssemblyByFileName) =>
            ReflectionTools.FindAssemblyByFileName($"{GoldenFixture.AssemblyName}.dll", GoldenFixture.Shared.Root),
        nameof(ReflectionTools.FindAssemblyByNugetPackage) =>
            InvokeFindNugetPackage(),
        nameof(XmlDocTools.GetXmlDocsForType) =>
            XmlDocTools.GetXmlDocsForType(new XmlDocService(), Contexts, TestMiddleware.Fresh, TestHandles.Registry, typeName: typeof(TestSampleClass).FullName!, assemblyPath: TestAssemblyPath),
        nameof(XmlDocTools.GetXmlDocsForMember) =>
            XmlDocTools.GetXmlDocsForMember(new XmlDocService(), Contexts, TestMiddleware.Fresh, TestHandles.Registry, typeName: typeof(TestSampleClass).FullName!, memberName: nameof(TestSampleClass.MethodWithParameters), assemblyPath: TestAssemblyPath),
        nameof(ProjectAnalysisTools.GetProjectOutputPaths) =>
            ProjectAnalysisTools.GetProjectOutputPaths(new ProjectAnalysisService(), TestMiddleware.Fresh, GoldenFixture.Shared.Project.ProjectFile, noCache: true).GetAwaiter().GetResult(),
        nameof(IlAnalysisTools.GetMethodCalls) =>
            IlAnalysisTools.GetMethodCalls(new IlAnalysisService(), Middleware, TestHandles.Registry, assemblyPath: TestAssemblyPath, typeName: typeof(IlSampleSubject).FullName!, methodName: nameof(IlSampleSubject.DoWork), projection: projection == "mermaid" ? "summary" : projection, format: projection == "mermaid" ? "mermaid" : "json", depth: projection == "mermaid" ? 2 : 1, noCache: true),
        nameof(DecompilationTools.DecompileMember) =>
            DecompilationTools.DecompileMember(new DecompilerService(), Contexts, Middleware, TestHandles.Registry, assemblyPath: TestAssemblyPath, typeName: typeof(IlSampleSubject).FullName!, memberName: nameof(IlSampleSubject.Helper), noCache: true),
        nameof(SourceTools.GetMemberSource) =>
            SourceTools.GetMemberSource(new OriginalSourceService(new SourceFetcher(Options, new HttpClient())), new DecompilerService(), Contexts, Middleware, TestHandles.Registry, assemblyPath: TestAssemblyPath, typeName: typeof(IlSampleSubject).FullName!, memberName: nameof(IlSampleSubject.Helper), noCache: true).GetAwaiter().GetResult(),
        nameof(ReverseLookupTools.FindImplementationsOf) =>
            ReverseLookupTools.FindImplementationsOf(ReverseLookup, Middleware, Options, TestHandles.Registry, assemblyPath: TestAssemblyPath, typeName: "ISampleEventReader", projection: projection, noCache: true),
        nameof(ReverseLookupTools.FindMethodsReturning) =>
            ReverseLookupTools.FindMethodsReturning(ReverseLookup, Middleware, Options, TestHandles.Registry, assemblyPath: TestAssemblyPath, typeName: "Snapshot", projection: projection, noCache: true),
        nameof(ReverseLookupTools.FindExtensionMethodsFor) =>
            ReverseLookupTools.FindExtensionMethodsFor(ReverseLookup, Middleware, Options, TestHandles.Registry, assemblyPath: TestAssemblyPath, typeName: "string", projection: projection, noCache: true),
        nameof(ReverseLookupTools.FindReferencesTo) =>
            ReverseLookupTools.FindReferencesTo(ReverseLookup, new IlAnalysisService(), Middleware, Options, TestHandles.Registry, assemblyPath: TestAssemblyPath, typeName: "Snapshot", projection: projection, noCache: true),
        nameof(HandleTools.OpenAssembly) =>
            HandleTools.OpenAssembly(TestHandles.Registry, Contexts, TestAssemblyPath),
        nameof(ApiDiffTools.CompareApiSurface) =>
            ApiDiffTools.CompareApiSurface(new ApiDiffService(Contexts), new ProjectAnalysisService(), Middleware, Options, TestHandles.Registry, ApiDiffPair.LeftPath, ApiDiffPair.RightPath, projection: projection, noCache: true).GetAwaiter().GetResult(),
        _ => throw new ArgumentOutOfRangeException(nameof(methodName), methodName, null)
    };

    [Fact]
    public void JsonHelpers_UnnamedEnumAndFlagValues_SerializeAsStrings()
    {
        var json = JsonHelpers.Serialize(new
        {
            zeroTarget = (AttributeTargets)0,
            namedFlags = AttributeTargets.Class | AttributeTargets.Struct,
            unknownFlags = (GenericParameterAttributes)0x1000,
            namedNone = GenericParameterAttributes.None
        });

        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.String, doc.RootElement.GetProperty("zeroTarget").ValueKind);
        Assert.Equal("0", doc.RootElement.GetProperty("zeroTarget").GetString());
        Assert.Equal("class, struct", doc.RootElement.GetProperty("namedFlags").GetString());
        Assert.Equal(JsonValueKind.String, doc.RootElement.GetProperty("unknownFlags").ValueKind);
        Assert.Equal("4096", doc.RootElement.GetProperty("unknownFlags").GetString());
        Assert.Equal("none", doc.RootElement.GetProperty("namedNone").GetString());
    }

    private static bool HasNestedRequired(JsonElement element, bool isRoot) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Any(prop =>
            (!isRoot && prop.Name == "required") || HasNestedRequired(prop.Value, isRoot: false)),
        JsonValueKind.Array => element.EnumerateArray().Any(item => HasNestedRequired(item, isRoot: false)),
        _ => false
    };

    private static CallToolResult InvokeFindNugetPackage()
    {
        using var cache = new TempDir();
        var libDir = Path.Combine(cache.Path, "sample.pkg", "1.0.0", "lib", "net10.0");
        Directory.CreateDirectory(libDir);
        File.WriteAllText(Path.Combine(libDir, "Sample.Pkg.dll"), "");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);
        return ReflectionTools.FindAssemblyByNugetPackage(new ProjectAnalysisService(), "Sample.Pkg", "1.0.0").GetAwaiter().GetResult();
    }
}

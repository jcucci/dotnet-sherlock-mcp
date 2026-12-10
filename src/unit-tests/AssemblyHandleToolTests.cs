using System.Reflection;
using System.Text.Json;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Caching;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.Telemetry;
using Sherlock.MCP.Server.Middleware;
using Sherlock.MCP.Server.Tools;

namespace Sherlock.MCP.Tests;

public sealed class AssemblyHandleToolTests : IDisposable
{
    private static readonly string TestAssemblyPath = Assembly.GetExecutingAssembly().Location;
    private static readonly RuntimeOptions Options = new();
    private static readonly IInspectionContextProvider Contexts = new SharedInspectionContextProvider(Options);

    private readonly string _stateDirectory = TestHandles.NewStateDirectory();
    private readonly string _workDirectory = TestHandles.NewStateDirectory();
    private readonly Sherlock.MCP.Runtime.Handles.AssemblyHandleRegistry _handles;

    public AssemblyHandleToolTests()
    {
        Directory.CreateDirectory(_workDirectory);
        _handles = TestHandles.Create(_stateDirectory);
    }

    public void Dispose()
    {
        foreach (var directory in new[] { _stateDirectory, _workDirectory })
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void OpenAssembly_ReturnsHandleAndIdentity()
    {
        var data = Data(HandleTools.OpenAssembly(_handles, Contexts, TestAssemblyPath).Text());

        Assert.Matches("^asm_[0-9a-f]{12}$", data.GetProperty("handle").GetString());
        Assert.Equal(Assembly.GetExecutingAssembly().GetName().Name, data.GetProperty("name").GetString());
        Assert.StartsWith(".NETCoreApp", data.GetProperty("targetFramework").GetString());
        Assert.Equal(Path.GetFullPath(TestAssemblyPath), data.GetProperty("assemblyPath").GetString());
    }

    [Fact]
    public void OpenAssembly_MissingFile_ReturnsAssemblyNotFound() =>
        Assert.Equal("AssemblyNotFound", Code(HandleTools.OpenAssembly(_handles, Contexts, "/no/such/assembly.dll").Text()));

    [Fact]
    public void GetTypeInfo_ViaHandle_MatchesViaPath()
    {
        var handle = Open(TestAssemblyPath);
        var typeName = typeof(TestSampleClass).FullName!;

        var viaPath = TypeAnalysisTools.GetTypeInfo(new TypeAnalysisService(), Contexts, TestMiddleware.Fresh, _handles, typeName: typeName, assemblyPath: TestAssemblyPath).Text();
        var viaHandle = TypeAnalysisTools.GetTypeInfo(new TypeAnalysisService(), Contexts, TestMiddleware.Fresh, _handles, typeName: typeName, assemblyHandle: handle).Text();

        Assert.Equal(viaPath, viaHandle);
    }

    [Fact]
    public void FindImplementationsOf_ViaHandle_UsesHandleScope()
    {
        var dependency = CopyAssembly("Extra.dll");
        var handle = Open(TestAssemblyPath, dependency);
        var middleware = new ToolMiddleware(new InMemoryToolResponseCache(), new NoopTelemetry(), Options);

        var viaPath = ReverseLookupTools.FindImplementationsOf(
            new ReverseLookupService(), middleware, Options, _handles,
            typeName: "ISampleEventReader",
            assemblyPath: TestAssemblyPath,
            additionalAssemblies: [dependency],
            noCache: true).Text();
        var viaHandle = ReverseLookupTools.FindImplementationsOf(
            new ReverseLookupService(), middleware, Options, _handles,
            typeName: "ISampleEventReader",
            assemblyHandle: handle,
            noCache: true).Text();

        Assert.Equal(viaPath, viaHandle);
        Assert.Equal(2, Data(viaHandle).GetProperty("scope").GetArrayLength());
    }

    [Fact]
    public void Tool_UnknownHandle_ReturnsGuidance()
    {
        var result = TypeAnalysisTools.GetTypeInfo(new TypeAnalysisService(), Contexts, TestMiddleware.Fresh, _handles, typeName: "X", assemblyHandle: "asm_000000000000").Text();

        using var doc = JsonDocument.Parse(result);
        Assert.Equal("UnknownAssemblyHandle", doc.RootElement.GetProperty("code").GetString());
        Assert.Equal(["open_assembly"], doc.RootElement.GetProperty("alternativeTools").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void Tool_StaleHandle_RecommendsReopenParams()
    {
        var primary = CopyAssembly("Primary.dll");
        var dependency = CopyAssembly("Dependency.dll");
        var handle = Open(primary, dependency);
        File.SetLastWriteTimeUtc(primary, File.GetLastWriteTimeUtc(primary).AddMinutes(1));

        var result = TypeAnalysisTools.GetTypeInfo(new TypeAnalysisService(), Contexts, TestMiddleware.Fresh, _handles, typeName: "X", assemblyHandle: handle).Text();

        using var doc = JsonDocument.Parse(result);
        Assert.Equal("StaleAssemblyHandle", doc.RootElement.GetProperty("code").GetString());
        var recommended = doc.RootElement.GetProperty("recommendedParams");
        Assert.Equal(Path.GetFullPath(primary), recommended.GetProperty("assemblyPath").GetString());
        Assert.Equal([Path.GetFullPath(dependency)], recommended.GetProperty("additionalAssemblies").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void Tool_HandleWithDeletedFile_ListsMissingFilesInsteadOfReopenParams()
    {
        var primary = CopyAssembly("Primary.dll");
        var dependency = CopyAssembly("Dependency.dll");
        var handle = Open(primary, dependency);
        File.Delete(dependency);

        var result = TypeAnalysisTools.GetTypeInfo(new TypeAnalysisService(), Contexts, TestMiddleware.Fresh, _handles, typeName: "X", assemblyHandle: handle).Text();

        using var doc = JsonDocument.Parse(result);
        Assert.Equal("StaleAssemblyHandle", doc.RootElement.GetProperty("code").GetString());
        Assert.False(doc.RootElement.TryGetProperty("recommendedParams", out _));
        Assert.Equal([Path.GetFullPath(dependency)], doc.RootElement.GetProperty("details").GetProperty("missingFiles").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("find_assembly_by_file_name", doc.RootElement.GetProperty("alternativeTools").EnumerateArray().Select(e => e.GetString()));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", "")]
    [InlineData("/some/path.dll", "asm_000000000000")]
    public void Tool_NeitherOrBothTargets_ReturnsInvalidArgument(string? assemblyPath, string? assemblyHandle) =>
        Assert.Equal("InvalidArgument", Code(TypeAnalysisTools.GetTypeInfo(
            new TypeAnalysisService(), Contexts, TestMiddleware.Fresh, _handles, typeName: "X", assemblyPath: assemblyPath, assemblyHandle: assemblyHandle).Text()));

    [Fact]
    public void FindImplementationsOf_HandlePlusExplicitAdditional_MergesScopes()
    {
        var fromHandle = CopyAssembly("FromHandle.dll");
        var explicitPath = CopyAssembly("Explicit.dll");
        var handle = Open(TestAssemblyPath, fromHandle);
        var middleware = new ToolMiddleware(new InMemoryToolResponseCache(), new NoopTelemetry(), Options);

        var result = ReverseLookupTools.FindImplementationsOf(
            new ReverseLookupService(), middleware, Options, _handles,
            typeName: "ISampleEventReader",
            assemblyHandle: handle,
            additionalAssemblies: [explicitPath],
            noCache: true).Text();

        var scope = Data(result).GetProperty("scope").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Equal([Path.GetFullPath(TestAssemblyPath), Path.GetFullPath(fromHandle), Path.GetFullPath(explicitPath)], scope);
    }

    [Fact]
    public void HandleAdditionalAssemblies_ForwardedAcrossHandleAcceptingTools()
    {
        var isolatedDir = Path.Combine(_workDirectory, "isolated");
        Directory.CreateDirectory(isolatedDir);
        var isolatedDll = Path.Combine(isolatedDir, Path.GetFileName(TestAssemblyPath));
        File.Copy(TestAssemblyPath, isolatedDll, overwrite: true);
        var sourceXml = Path.ChangeExtension(TestAssemblyPath, ".xml");
        if (File.Exists(sourceXml))
            File.Copy(sourceXml, Path.ChangeExtension(isolatedDll, ".xml"), overwrite: true);

        var dependencyDll = typeof(TypeAnalysisService).Assembly.Location;
        var typeName = typeof(RuntimeDerivedFixture).FullName!;
        var methodName = nameof(TypeAnalysisService.GetTypeInfo);

        var withoutDep = TypeAnalysisTools.GetTypeInfo(
            new TypeAnalysisService(Contexts), Contexts, TestMiddleware.Fresh, _handles,
            typeName: typeName, assemblyPath: isolatedDll, noCache: true).Text();
        Assert.Equal("error", JsonElement.Parse(withoutDep).GetProperty("kind").GetString());

        var handle = Open(isolatedDll, dependencyDll);
        var typeService = new TypeAnalysisService(Contexts);
        var memberService = new MemberAnalysisService(Contexts);
        var searchService = new SearchService(Contexts);
        var ilService = new IlAnalysisService(Contexts, (SharedInspectionContextProvider)Contexts);
        var xmlService = new XmlDocService();

        var typeInfo = TypeAnalysisTools.GetTypeInfo(typeService, Contexts, TestMiddleware.Fresh, _handles, typeName: typeName, assemblyHandle: handle, noCache: true).Text();
        Assert.Equal("type.info", JsonElement.Parse(typeInfo).GetProperty("kind").GetString());
        Assert.Equal(typeof(TypeAnalysisService).FullName, Data(typeInfo).GetProperty("baseType").GetString());

        var hierarchy = TypeAnalysisTools.GetTypeHierarchy(typeService, Contexts, new ReverseLookupService(Contexts), TestMiddleware.Fresh, _handles, typeName: typeName, assemblyHandle: handle, noCache: true).Text();
        Assert.Equal("type.hierarchy", JsonElement.Parse(hierarchy).GetProperty("kind").GetString());

        var genericInfo = TypeAnalysisTools.GetGenericTypeInfo(typeService, Contexts, TestMiddleware.Fresh, _handles, typeName: typeName, assemblyHandle: handle, noCache: true);
        Assert.Equal("type.generic", JsonElement.Parse(genericInfo).GetProperty("kind").GetString());

        var typeAttrs = TypeAnalysisTools.GetTypeAttributes(typeService, Contexts, TestMiddleware.Fresh, _handles, typeName: typeName, assemblyHandle: handle, noCache: true);
        Assert.Equal("type.attributes", JsonElement.Parse(typeAttrs).GetProperty("kind").GetString());

        var nestedTypes = TypeAnalysisTools.GetNestedTypes(typeService, Contexts, TestMiddleware.Fresh, _handles, typeName: typeName, assemblyHandle: handle, noCache: true);
        Assert.Equal("type.nested", JsonElement.Parse(nestedTypes).GetProperty("kind").GetString());

        var members = MemberAnalysisTools.GetTypeMembers(memberService, Contexts, TestMiddleware.Fresh, Options, _handles, typeName: typeName, assemblyHandle: handle, noCache: true).Text();
        Assert.Equal("member.members", JsonElement.Parse(members).GetProperty("kind").GetString());
        Assert.True(Data(members).GetProperty("total").GetInt32() > 0);

        var memberAttrs = MemberAnalysisTools.GetMemberAttributes(Contexts, TestMiddleware.Fresh, _handles, typeName: typeName, memberKind: "method", memberName: methodName, assemblyHandle: handle, noCache: true);
        Assert.Equal("member.attributes", JsonElement.Parse(memberAttrs).GetProperty("kind").GetString());

        var paramAttrs = MemberAnalysisTools.GetParameterAttributes(Contexts, TestMiddleware.Fresh, _handles, typeName: typeName, methodName: methodName, parameterIndex: 0, assemblyHandle: handle, noCache: true);
        Assert.Equal("parameter.attributes", JsonElement.Parse(paramAttrs).GetProperty("kind").GetString());

        var analyzedMethod = ReflectionTools.AnalyzeMethod(Contexts, TestMiddleware.Fresh, _handles, typeName: typeName, methodName: methodName, assemblyHandle: handle, noCache: true).Text();
        Assert.Equal("reflection.method", JsonElement.Parse(analyzedMethod).GetProperty("kind").GetString());

        var analyzedAssembly = ReflectionTools.AnalyzeAssembly(Contexts, TestMiddleware.Fresh, Options, _handles, assemblyHandle: handle, maxItems: 5, noCache: true);
        Assert.Equal("reflection.assembly", JsonElement.Parse(analyzedAssembly).GetProperty("kind").GetString());

        var assemblyInfo = ReflectionTools.GetAssemblyInfo(Contexts, TestMiddleware.Fresh, _handles, assemblyHandle: handle, noCache: true).Text();
        Assert.Equal("reflection.assemblyInfo", JsonElement.Parse(assemblyInfo).GetProperty("kind").GetString());

        var searched = SearchTools.SearchMembers(searchService, TestMiddleware.Fresh, Options, _handles, nameContains: nameof(RuntimeDerivedFixture), assemblyHandle: handle, memberKinds: "type", noCache: true).Text();
        Assert.Equal("search.members", JsonElement.Parse(searched).GetProperty("kind").GetString());
        Assert.True(Data(searched).GetProperty("total").GetInt32() > 0);

        var calls = IlAnalysisTools.GetMethodCalls(ilService, TestMiddleware.Fresh, _handles, typeName: typeName, methodName: ".ctor", assemblyHandle: handle, noCache: true).Text();
        Assert.Equal("il.methodCalls", JsonElement.Parse(calls).GetProperty("kind").GetString());

        var xmlType = XmlDocTools.GetXmlDocsForType(xmlService, Contexts, TestMiddleware.Fresh, _handles, typeName: typeof(TestSampleClass).FullName!, assemblyHandle: handle, noCache: true).Text();
        Assert.Equal("xml.type", JsonElement.Parse(xmlType).GetProperty("kind").GetString());

        var xmlMember = XmlDocTools.GetXmlDocsForMember(xmlService, Contexts, TestMiddleware.Fresh, _handles, typeName: typeof(TestSampleClass).FullName!, memberName: nameof(TestSampleClass.MethodWithParameters), assemblyHandle: handle, noCache: true).Text();
        Assert.Equal("xml.member", JsonElement.Parse(xmlMember).GetProperty("kind").GetString());
    }

    private string Open(string assemblyPath, params string[] additionalAssemblies) =>
        Data(HandleTools.OpenAssembly(_handles, Contexts, assemblyPath, additionalAssemblies).Text()).GetProperty("handle").GetString()!;

    private string CopyAssembly(string fileName)
    {
        var destination = Path.Combine(_workDirectory, fileName);
        File.Copy(TestAssemblyPath, destination, overwrite: true);
        return destination;
    }

    private static JsonElement Data(string json) => JsonElement.Parse(json).GetProperty("data").Clone();

    private static string? Code(string json) => JsonElement.Parse(json).GetProperty("code").GetString();
}

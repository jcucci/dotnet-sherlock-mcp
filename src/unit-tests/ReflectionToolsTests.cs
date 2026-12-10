using System.Reflection;
using System.Text.Json;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Server.Tools;

namespace Sherlock.MCP.Tests;

public class ReflectionToolsTests : IDisposable
{
    private readonly SharedInspectionContextProvider _contexts = new(new RuntimeOptions());
    private readonly string _testAssemblyPath = Assembly.GetExecutingAssembly().Location;

    public void Dispose() => _contexts.Dispose();

    [Fact]
    public void GetAssemblyInfo_Summary_EnvelopeAndShape()
    {
        var result = ReflectionTools.GetAssemblyInfo(_contexts, TestMiddleware.Fresh, TestHandles.Registry, assemblyPath: _testAssemblyPath).Text();

        Assert.DoesNotContain("\"error\"", result);
        var doc = JsonDocument.Parse(result);
        Assert.Equal("reflection.assemblyInfo", doc.RootElement.GetProperty("kind").GetString());

        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("summary", data.GetProperty("projection").GetString());
        Assert.False(string.IsNullOrEmpty(data.GetProperty("name").GetString()));
        Assert.False(string.IsNullOrEmpty(data.GetProperty("version").GetString()));
        Assert.False(string.IsNullOrEmpty(data.GetProperty("targetFramework").GetString()));
        Assert.True(data.GetProperty("referencedAssemblies").GetArrayLength() > 0);
        Assert.False(data.TryGetProperty("attributes", out _), "Summary should not include attributes");
    }

    [Fact]
    public void GetAssemblyInfo_ReportsReferencePackResolution()
    {
        var result = ReflectionTools.GetAssemblyInfo(_contexts, TestMiddleware.Fresh, TestHandles.Registry, assemblyPath: _testAssemblyPath).Text();

        var resolution = JsonElement.Parse(result).GetProperty("data").GetProperty("frameworkResolution");
        Assert.Equal("referencePack", resolution.GetProperty("kind").GetString());
        Assert.Equal("System.Runtime", resolution.GetProperty("coreAssembly").GetString());
        Assert.StartsWith("net", resolution.GetProperty("targetFramework").GetString());
        var pack = resolution.GetProperty("packs")[0];
        Assert.Equal("Microsoft.NETCore.App.Ref", pack.GetProperty("name").GetString());
        Assert.True(Directory.Exists(pack.GetProperty("path").GetString()));
        Assert.Equal(0, resolution.GetProperty("missingFrameworks").GetArrayLength());
    }

    [Fact]
    public void GetAssemblyInfo_Full_IncludesAttributes()
    {
        var result = ReflectionTools.GetAssemblyInfo(_contexts, TestMiddleware.Fresh, TestHandles.Registry, assemblyPath: _testAssemblyPath, projection: "full").Text();

        Assert.DoesNotContain("\"error\"", result);
        var data = JsonElement.Parse(result).GetProperty("data");
        Assert.Equal("full", data.GetProperty("projection").GetString());
        Assert.True(data.GetProperty("attributes").GetArrayLength() > 0);
    }

    [Fact]
    public void GetAssemblyInfo_InvalidProjection_ReturnsInvalidProjection()
    {
        var result = ReflectionTools.GetAssemblyInfo(_contexts, TestMiddleware.Fresh, TestHandles.Registry, assemblyPath: _testAssemblyPath, projection: "verbose").Text();

        var doc = JsonDocument.Parse(result);
        Assert.Equal("error", doc.RootElement.GetProperty("kind").GetString());
        Assert.Equal("InvalidProjection", doc.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public void GetAssemblyInfo_ProjectionIsNormalized()
    {
        var result = ReflectionTools.GetAssemblyInfo(_contexts, TestMiddleware.Fresh, TestHandles.Registry, assemblyPath: _testAssemblyPath, projection: "  FULL  ").Text();

        Assert.DoesNotContain("\"error\"", result);
        var data = JsonElement.Parse(result).GetProperty("data");
        Assert.Equal("full", data.GetProperty("projection").GetString());
        Assert.True(data.GetProperty("attributes").GetArrayLength() > 0);
    }

    [Fact]
    public void GetAssemblyInfo_MissingFile_ReturnsAssemblyNotFound()
    {
        var result = ReflectionTools.GetAssemblyInfo(_contexts, TestMiddleware.Fresh, TestHandles.Registry, assemblyPath: "/no/such/assembly.dll").Text();

        var doc = JsonDocument.Parse(result);
        Assert.Equal("error", doc.RootElement.GetProperty("kind").GetString());
        Assert.Equal("AssemblyNotFound", doc.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public void AnalyzeMethod_ReturnsFriendlySignatureAndStructuredAttributes()
    {
        var result = ReflectionTools.AnalyzeMethod(
            _contexts, TestMiddleware.Fresh, TestHandles.Registry,
            typeName: typeof(TestSampleClass).FullName!,
            methodName: nameof(TestSampleClass.MethodWithParameters),
            assemblyPath: _testAssemblyPath).Text();

        var data = JsonElement.Parse(result).GetProperty("data");
        Assert.Equal(typeof(TestSampleClass).FullName, data.GetProperty("typeName").GetString());
        var overload = Assert.Single(data.GetProperty("overloads").EnumerateArray());
        Assert.Contains("public void MethodWithParameters(", overload.GetProperty("signature").GetString());
        Assert.Equal("void", overload.GetProperty("returnType").GetString());
        Assert.Equal("public", overload.GetProperty("accessModifier").GetString());
        Assert.Contains(overload.GetProperty("attributes").EnumerateArray(), a => a.GetProperty("attributeType").GetString() == typeof(SampleAttribute).FullName);
        var firstParam = overload.GetProperty("parameters").EnumerateArray().First();
        Assert.Contains(firstParam.GetProperty("attributes").EnumerateArray(), a => a.GetProperty("attributeType").GetString() == typeof(SampleAttribute).FullName);
    }

    [Fact]
    public void AnalyzeMethod_IncludeNonPublic_FindsPrivateMethodAndInternalType()
    {
        var nonPublicDenied = ReflectionTools.AnalyzeMethod(
            _contexts, TestMiddleware.Fresh, TestHandles.Registry,
            typeName: typeof(TestSampleClass).FullName!,
            methodName: "ProtectedInternalMethod",
            assemblyPath: _testAssemblyPath).Text();
        Assert.Equal("MemberNotFound", JsonElement.Parse(nonPublicDenied).GetProperty("code").GetString());

        var nonPublicAllowed = ReflectionTools.AnalyzeMethod(
            _contexts, TestMiddleware.Fresh, TestHandles.Registry,
            typeName: typeof(TestSampleClass).FullName!,
            methodName: "ProtectedInternalMethod",
            assemblyPath: _testAssemblyPath,
            includeNonPublic: true).Text();
        var protectedOverload = Assert.Single(JsonElement.Parse(nonPublicAllowed).GetProperty("data").GetProperty("overloads").EnumerateArray());
        Assert.Equal("protected internal", protectedOverload.GetProperty("accessModifier").GetString());

        var internalDenied = ReflectionTools.AnalyzeMethod(
            _contexts, TestMiddleware.Fresh, TestHandles.Registry,
            typeName: nameof(InternalAnalyzeSubject),
            methodName: "Secret",
            assemblyPath: _testAssemblyPath).Text();
        Assert.Equal("MemberNotFound", JsonElement.Parse(internalDenied).GetProperty("code").GetString());

        var internalAllowed = ReflectionTools.AnalyzeMethod(
            _contexts, TestMiddleware.Fresh, TestHandles.Registry,
            typeName: nameof(InternalAnalyzeSubject),
            methodName: "Secret",
            assemblyPath: _testAssemblyPath,
            includeNonPublic: true).Text();
        var privateOverload = Assert.Single(JsonElement.Parse(internalAllowed).GetProperty("data").GetProperty("overloads").EnumerateArray());
        Assert.Equal("private", privateOverload.GetProperty("accessModifier").GetString());
    }

    [Fact]
    public void AnalyzeMethod_CaseSensitive_RespectsFlag()
    {
        var insensitive = ReflectionTools.AnalyzeMethod(
            _contexts, TestMiddleware.Fresh, TestHandles.Registry,
            typeName: typeof(TestSampleClass).FullName!,
            methodName: "methodwithparameters",
            assemblyPath: _testAssemblyPath,
            caseSensitive: false).Text();
        Assert.Equal("reflection.method", JsonElement.Parse(insensitive).GetProperty("kind").GetString());
        Assert.Equal(nameof(TestSampleClass.MethodWithParameters), JsonElement.Parse(insensitive).GetProperty("data").GetProperty("methodName").GetString());

        var sensitive = ReflectionTools.AnalyzeMethod(
            _contexts, TestMiddleware.Fresh, TestHandles.Registry,
            typeName: typeof(TestSampleClass).FullName!,
            methodName: "methodwithparameters",
            assemblyPath: _testAssemblyPath,
            caseSensitive: true).Text();
        Assert.Equal("MemberNotFound", JsonElement.Parse(sensitive).GetProperty("code").GetString());
    }

    [Fact]
    public void AnalyzeMethod_ExtensionBlock_SurfacesDeclaredSignatureReceiverAndAttributes()
    {
        var assemblyPath = ExtensionBlockFixtures.Emit();

        var pairResult = ReflectionTools.AnalyzeMethod(
            _contexts, TestMiddleware.Fresh, TestHandles.Registry,
            typeName: "Acme.Text.TextExtensions",
            methodName: "Pair",
            assemblyPath: assemblyPath).Text();

        var pairOverload = Assert.Single(JsonElement.Parse(pairResult).GetProperty("data").GetProperty("overloads").EnumerateArray());
        Assert.StartsWith("extension(string) public static string Pair(", pairOverload.GetProperty("signature").GetString());
        Assert.Equal("string", pairOverload.GetProperty("receiver").GetString());
        Assert.True(pairOverload.GetProperty("isExtensionMethod").GetBoolean());
        var attrTypes = pairOverload.GetProperty("attributes").EnumerateArray().Select(a => a.GetProperty("attributeType").GetString()).ToArray();
        Assert.Contains("System.ObsoleteAttribute", attrTypes);
        Assert.DoesNotContain("System.Runtime.CompilerServices.ExtensionMarkerAttribute", attrTypes);

        var foldResult = ReflectionTools.AnalyzeMethod(
            _contexts, TestMiddleware.Fresh, TestHandles.Registry,
            typeName: "Acme.Text.TextExtensions",
            methodName: "Fold",
            assemblyPath: assemblyPath).Text();

        var foldOverload = Assert.Single(JsonElement.Parse(foldResult).GetProperty("data").GetProperty("overloads").EnumerateArray());
        Assert.StartsWith("extension<T>(List<T> list)", foldOverload.GetProperty("signature").GetString());
        Assert.Equal("List<T> list", foldOverload.GetProperty("receiver").GetString());
        Assert.True(foldOverload.GetProperty("isExtensionMethod").GetBoolean());
    }
}

internal sealed class InternalAnalyzeSubject
{
    private int Secret() => 42;
}

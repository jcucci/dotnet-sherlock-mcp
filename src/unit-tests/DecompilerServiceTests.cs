using System.Reflection;
using Microsoft.CodeAnalysis;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Decompilation;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Tests.DecompilationFixtures;

namespace Sherlock.MCP.Tests;

public class DecompilerServiceTests
{
    private static readonly string TestAssemblyPath = Assembly.GetExecutingAssembly().Location;
    private readonly IDecompilerService _decompiler = new DecompilerService();

    [Fact]
    public void DecompileMembers_ReturnsMethodBody()
    {
        var method = typeof(DecompileSubject).GetMethod(nameof(DecompileSubject.Total))!;

        var source = Assert.Single(_decompiler.DecompileMembers(TestAssemblyPath, [method.MetadataToken]));

        Assert.Contains("foreach", source);
        Assert.Contains("Scale(", source);
    }

    [Fact]
    public void DecompileMembers_ReturnsOneSourcePerToken()
    {
        var tokens = typeof(DecompileSubject).GetMethods()
            .Where(m => m.Name == nameof(DecompileSubject.Format))
            .Select(m => m.MetadataToken)
            .ToArray();

        var sources = _decompiler.DecompileMembers(TestAssemblyPath, tokens);

        Assert.Equal(3, sources.Count);
        Assert.All(sources, source => Assert.Contains("Format(", source));
    }

    [Fact]
    public void DecompileMembers_HandlesPropertiesAndStaticConstructors()
    {
        var property = typeof(DecompileSubject).GetProperty(nameof(DecompileSubject.Seed))!;
        var cctor = typeof(DecompileSubject).TypeInitializer!;

        var sources = _decompiler.DecompileMembers(TestAssemblyPath, [property.MetadataToken, cctor.MetadataToken]);

        Assert.Contains("* 3", sources[0]);
        Assert.Contains("hello-from-cctor", sources[1]);
    }

    [Fact]
    public void DecompileType_IncludesEveryMemberAndNestedType()
    {
        var source = _decompiler.DecompileType(TestAssemblyPath, typeof(DecompileSubject).MetadataToken);

        Assert.Contains("class DecompileSubject", source);
        Assert.Contains("1234", source);
        Assert.Contains("inner-describe", source);
    }

    [Fact]
    public void DecompileMembers_ThrowsWhenCancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var method = typeof(DecompileSubject).GetMethod(nameof(DecompileSubject.Total))!;

        Assert.ThrowsAny<OperationCanceledException>(() =>
            _decompiler.DecompileMembers(TestAssemblyPath, [method.MetadataToken], cancellationToken: cts.Token));
    }

    [Theory]
    [InlineData("string", 1)]
    [InlineData("System.String", 1)]
    [InlineData("string, int", 1)]
    [InlineData("Dictionary<string,int>", 1)]
    [InlineData("System.Collections.Generic.Dictionary<System.String, System.Int32>", 1)]
    [InlineData("bool", 0)]
    [InlineData(null, 3)]
    public void SelectMembers_FiltersOverloadsByParameterTypes(string? parameterTypes, int expected)
    {
        var members = DecompilationTargets.SelectMembers(
            typeof(DecompileSubject), "format", parameterTypes, StringComparison.OrdinalIgnoreCase, includeNonPublic: true);

        Assert.Equal(expected, members.Count);
    }

    [Fact]
    public void SelectMembers_EmptyParameterTypesSelectsParameterlessConstructor()
    {
        var members = DecompilationTargets.SelectMembers(
            typeof(DecompileSubject), ".ctor", "", StringComparison.Ordinal, includeNonPublic: true);

        var ctor = Assert.IsAssignableFrom<ConstructorInfo>(Assert.Single(members));
        Assert.Empty(ctor.GetParameters());
    }

    [Fact]
    public void SelectMembers_ResolvesStaticConstructorAndHidesNonPublicWhenAsked()
    {
        Assert.Single(DecompilationTargets.SelectMembers(
            typeof(DecompileSubject), ".cctor", null, StringComparison.Ordinal, includeNonPublic: true));
        Assert.Empty(DecompilationTargets.SelectMembers(
            typeof(DecompileSubject), ".cctor", null, StringComparison.Ordinal, includeNonPublic: false));
        Assert.Empty(DecompilationTargets.SelectMembers(
            typeof(DecompileSubject), "Scale", null, StringComparison.Ordinal, includeNonPublic: false));
    }

    [Fact]
    public void FormatSignature_RendersFriendlyTypes()
    {
        var method = typeof(DecompileSubject).GetMethod(nameof(DecompileSubject.Format), [typeof(string), typeof(int)])!;

        Assert.Equal("string Format(string value, int count)", DecompilationTargets.FormatSignature(method));
    }

    [Fact]
    public void SplitParameterTypes_PreservesTupleAndModifierBoundaries()
    {
        Assert.Equal(
            ["(int, string)", "out int"],
            DecompilationTargets.SplitParameterTypes("(int, string), out int"));
        Assert.Equal(
            ["(int a, (string b, bool c))", "Dictionary<string, int>", "ref readonly DateTime"],
            DecompilationTargets.SplitParameterTypes("(int a, (string b, bool c)), Dictionary<string, int>, ref readonly DateTime"));
        Assert.Empty(DecompilationTargets.SplitParameterTypes(""));
    }

    [Theory]
    [InlineData("(int, string)", 1)]
    [InlineData("(int count, string name)", 1)]
    [InlineData("(System.Int32, System.String)", 1)]
    [InlineData("ValueTuple<int, string>", 1)]
    [InlineData("(int, (string, bool))", 1)]
    [InlineData("out int", 1)]
    [InlineData("out System.Int32", 1)]
    [InlineData("ref string", 1)]
    [InlineData("in Guid", 1)]
    [InlineData("ref readonly DateTime", 1)]
    [InlineData("int&", 1)]
    [InlineData("Nullable<int>", 1)]
    [InlineData("System.Nullable<int>", 1)]
    [InlineData("System.Nullable<System.Int32>", 1)]
    [InlineData("int?", 1)]
    [InlineData("System.Int32?", 1)]
    [InlineData("List<Nullable<int>>", 1)]
    [InlineData("List<int?>", 1)]
    [InlineData("out (int, string)", 1)]
    [InlineData("Output", 1)]
    [InlineData("Input", 1)]
    [InlineData("NestedBox<int>.InnerGeneric<Nullable<int>>", 1)]
    [InlineData("NestedBox<int>+InnerGeneric<int?>", 1)]
    [InlineData("NestedBox<Nullable<int>>.InnerPlain", 1)]
    [InlineData("NestedBox<int?>.InnerPlain", 1)]
    [InlineData("ref readonly Guid", 0)]
    [InlineData("in DateTime", 0)]
    [InlineData("ref int", 0)]
    [InlineData("out string", 0)]
    [InlineData("int", 0)]
    public void SelectMembers_MatchesTupleByRefAndNullableParameterFilters(string parameterTypes, int expected)
    {
        var members = DecompilationTargets.SelectMembers(
            typeof(FilterSubject), nameof(FilterSubject.Parse), parameterTypes, StringComparison.OrdinalIgnoreCase, includeNonPublic: true);

        Assert.Equal(expected, members.Count);
    }

    [Fact]
    public void SelectMembers_NullableFilterWithUnresolvedParameterBaseType_DoesNotThrow()
    {
        var depDir = TestHandles.NewStateDirectory();
        var depPath = ExtensionBlockFixtures.Emit("""
            namespace MissingBaseDep
            {
                public class MissingBase { }
            }
            """, directory: depDir, assemblyName: "MissingBaseDep");

        var mainDir = TestHandles.NewStateDirectory();
        var mainPath = ExtensionBlockFixtures.Emit("""
            using MissingBaseDep;

            namespace Acme.UnresolvedBase
            {
                public class Derived : MissingBase { }

                public class Holder
                {
                    public void Use(Derived value) { }
                    public void Use(string? value) { }
                }
            }
            """, directory: mainDir, extraReferences: [MetadataReference.CreateFromFile(depPath)], assemblyName: "UnresolvedBaseMain");

        File.Delete(depPath);

        var contexts = new SharedInspectionContextProvider(new RuntimeOptions());
        using var lease = contexts.Acquire(mainPath);
        var holder = lease.Assembly.GetType("Acme.UnresolvedBase.Holder")!;

        Assert.Empty(DecompilationTargets.SelectMembers(holder, "Use", "Derived?", StringComparison.Ordinal, includeNonPublic: true));
        Assert.Single(DecompilationTargets.SelectMembers(holder, "Use", "string?", StringComparison.Ordinal, includeNonPublic: true));
    }

    [Fact]
    public void SelectMembers_ResolvesExtensionPropertiesAndSkeletonParameterFilters()
    {
        var assemblyPath = ExtensionBlockFixtures.Emit();
        var contexts = new SharedInspectionContextProvider(new RuntimeOptions());
        using var lease = contexts.Acquire(assemblyPath);
        var container = lease.Assembly.GetType("Acme.Text.TextExtensions")!;

        Assert.Single(DecompilationTargets.SelectMembers(container, "IsBlank", parameterTypes: null, StringComparison.Ordinal, includeNonPublic: false));
        Assert.Single(DecompilationTargets.SelectMembers(container, "IsBlank", parameterTypes: "", StringComparison.Ordinal, includeNonPublic: false));
        Assert.Single(DecompilationTargets.SelectMembers(container, "IsBlank", parameterTypes: "string", StringComparison.Ordinal, includeNonPublic: false));
        Assert.Empty(DecompilationTargets.SelectMembers(container, "IsBlank", parameterTypes: "int", StringComparison.Ordinal, includeNonPublic: false));

        Assert.Single(DecompilationTargets.SelectMembers(container, "Item", parameterTypes: "int, bool", StringComparison.Ordinal, includeNonPublic: false));
        Assert.Single(DecompilationTargets.SelectMembers(container, "Item", parameterTypes: "string, int, bool", StringComparison.Ordinal, includeNonPublic: false));

        Assert.Single(DecompilationTargets.SelectMembers(container, "Shout", parameterTypes: "", StringComparison.Ordinal, includeNonPublic: false));
        Assert.Single(DecompilationTargets.SelectMembers(container, "Shout", parameterTypes: "string", StringComparison.Ordinal, includeNonPublic: false));
        Assert.Single(DecompilationTargets.SelectMembers(container, "Shout", parameterTypes: "int", StringComparison.Ordinal, includeNonPublic: false));

        Assert.Single(DecompilationTargets.SelectMembers(container, "AddTwice", parameterTypes: "T", StringComparison.Ordinal, includeNonPublic: false));
        Assert.Single(DecompilationTargets.SelectMembers(container, "AddTwice", parameterTypes: "List<T>, T", StringComparison.Ordinal, includeNonPublic: false));
    }
}

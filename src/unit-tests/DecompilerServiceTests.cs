using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Decompilation;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Tests.DecompilationFixtures;

namespace Sherlock.MCP.Tests;

public class DecompilerServiceTests : IDisposable
{
    private static readonly string TestAssemblyPath = Assembly.GetExecutingAssembly().Location;
    private static readonly string RuntimeAssemblyPath = typeof(RuntimeOptions).Assembly.Location;
    private readonly DecompilerService _decompiler = new();

    public void Dispose() => _decompiler.Dispose();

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

    [Fact]
    public void DecompileType_ClassLibraryWithRestoredNuGetPackage_ResolvesFlagsEnumExtensionMethodAndTupleNames()
    {
        using var fixture = new AssetsFixture();
        var (consumerPath, typeToken) = EmitClassLibraryWithNuGetDependency(fixture);

        using var decompiler = new DecompilerService();
        var resolvedSource = decompiler.DecompileType(consumerPath, typeToken);

        Assert.Contains("AccessFlags.Read | AccessFlags.Write", resolvedSource);
        Assert.Contains("input.Shout()", resolvedSource);
        Assert.Contains(".Count", resolvedSource);
        Assert.Contains(".Label", resolvedSource);

        File.Delete(fixture.AssetsPath);
        using var withoutAssetsDecompiler = new DecompilerService();
        var unresolvedSource = withoutAssetsDecompiler.DecompileType(consumerPath, typeToken);

        Assert.DoesNotContain("AccessFlags.Read | AccessFlags.Write", unresolvedSource);
        Assert.DoesNotContain("input.Shout()", unresolvedSource);
        Assert.DoesNotContain(".Count", unresolvedSource);
        Assert.DoesNotContain(".Label", unresolvedSource);
    }

    [Fact]
    public void Decompile_UnchangedAssembly_ReusesCachedTypeSystem()
    {
        using var decompiler = new DecompilerService();
        var method = typeof(DecompileSubject).GetMethod(nameof(DecompileSubject.Total))!;

        var first = decompiler.DecompileMembers(TestAssemblyPath, [method.MetadataToken]);
        var second = decompiler.DecompileMembers(TestAssemblyPath, [method.MetadataToken]);
        var typeSource = decompiler.DecompileType(TestAssemblyPath, typeof(DecompileSubject).MetadataToken);

        Assert.Equal(first, second);
        Assert.Contains("class DecompileSubject", typeSource);
        Assert.Equal(1, decompiler.BuildCount);
        Assert.Equal(1, decompiler.CachedTypeSystemCount);
    }

    [Fact]
    public void Decompile_SearchDirectories_NormalizeAndSeparateCacheKeys()
    {
        using var decompiler = new DecompilerService();
        var method = typeof(DecompileSubject).GetMethod(nameof(DecompileSubject.Total))!;
        var dirA = Path.GetDirectoryName(TestAssemblyPath)!;
        var dirB = Path.GetDirectoryName(typeof(object).Assembly.Location)!;

        decompiler.DecompileMembers(TestAssemblyPath, [method.MetadataToken]);
        decompiler.DecompileMembers(TestAssemblyPath, [method.MetadataToken], [dirA, dirB]);
        decompiler.DecompileMembers(TestAssemblyPath, [method.MetadataToken], [dirB + Path.DirectorySeparatorChar, dirA + Path.DirectorySeparatorChar, dirA]);

        Assert.Equal(2, decompiler.BuildCount);
        Assert.Equal(2, decompiler.CachedTypeSystemCount);
    }

    [Fact]
    public void Decompile_DeletedCachedAssembly_ThrowsAndRetiresEntry()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sherlock-decompile-del-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        using var decompiler = new DecompilerService();
        try
        {
            var assemblyPath = ExtensionBlockFixtures.Emit("""
                namespace Acme.Delete { public class Sample { public int Value() => 7; } }
                """, directory: dir, assemblyName: "DeleteSubject");
            var token = GetTypeToken(assemblyPath, "Acme.Delete.Sample");

            decompiler.DecompileType(assemblyPath, token);
            Assert.Equal(1, decompiler.CachedTypeSystemCount);

            File.Delete(assemblyPath);

            Assert.Throws<FileNotFoundException>(() => decompiler.DecompileType(assemblyPath, token));
            Assert.Equal(0, decompiler.CachedTypeSystemCount);
        }
        finally
        {
            decompiler.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DecompileType_RestoredNuGetPackage_IsNotShadowedByProjectReferenceSiblingDll()
    {
        using var fixture = new AssetsFixture();
        var stagingDir = Path.Combine(fixture.Root, "staging");

        var restoredDepSource = """
            using System;
            namespace Acme.ShadowDep
            {
                [Flags]
                public enum ModeFlags { None = 0, RestoredAlpha = 1, RestoredBeta = 2 }
            }
            """;
        var stagedRestored = ExtensionBlockFixtures.Emit(restoredDepSource, directory: stagingDir, assemblyName: "Acme.ShadowDep");
        var packageAsset = fixture.AddPackageFile("Acme.ShadowDep", "2.0.0", "lib/net10.0/Acme.ShadowDep.dll", stagedRestored);

        // Place a different version of Acme.ShadowDep.dll next to a referenced project's output.
        var refBinDir = Directory.CreateDirectory(Path.Combine(fixture.Root, "Ref", "bin", "Debug", "net10.0")).FullName;
        ExtensionBlockFixtures.Emit("""
            namespace Acme.RefProj { public class Helper { } }
            """, directory: refBinDir, assemblyName: "Ref");
        ExtensionBlockFixtures.Emit("""
            using System;
            namespace Acme.ShadowDep
            {
                [Flags]
                public enum ModeFlags { None = 0, StaleSiblingA = 1, StaleSiblingB = 2 }
            }
            """, directory: refBinDir, assemblyName: "Acme.ShadowDep");
        Directory.Delete(stagingDir, recursive: true);

        // List Ref before Acme.ShadowDep in targets so a directory-based search would hit Ref's bin/ first.
        fixture.WriteAssets(
            targets: new JsonObject
            {
                ["net10.0"] = new JsonObject
                {
                    ["Ref/1.0.0"] = new JsonObject { ["type"] = "project", ["compile"] = new JsonObject { ["bin/placeholder/Ref.dll"] = new JsonObject() } },
                    ["Acme.ShadowDep/2.0.0"] = AssetsFixture.Package(compile: "lib/net10.0/Acme.ShadowDep.dll")
                }
            },
            libraries: new JsonObject
            {
                ["Ref/1.0.0"] = AssetsFixture.Library("project", "../Ref/Ref.csproj"),
                ["Acme.ShadowDep/2.0.0"] = AssetsFixture.Library("package", "acme.shadowdep/2.0.0")
            },
            frameworks: new JsonObject
            {
                ["net10.0"] = AssetsFixture.Framework("net10.0", ("Acme.ShadowDep", "[2.0.0, )"))
            });

        var binDir = fixture.BinDirectory("Debug", "net10.0");
        var consumerPath = ExtensionBlockFixtures.Emit("""
            using Acme.ShadowDep;
            namespace Acme.ShadowConsumer
            {
                public class Consumer
                {
                    public ModeFlags GetMode() => ModeFlags.RestoredAlpha | ModeFlags.RestoredBeta;
                }
            }
            """, directory: binDir, extraReferences: [MetadataReference.CreateFromFile(packageAsset)], assemblyName: "ShadowConsumer");

        using var decompiler = new DecompilerService();
        var source = decompiler.DecompileType(consumerPath, GetTypeToken(consumerPath, "Acme.ShadowConsumer.Consumer"));

        Assert.Contains("ModeFlags.RestoredAlpha | ModeFlags.RestoredBeta", source);
        Assert.DoesNotContain("StaleSibling", source);
    }

    [Fact]
    public void Decompile_InstallingMissingTargetingPack_InvalidatesCachedTypeSystem()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sherlock-decompile-packs-{Guid.NewGuid():N}");
        var dotnetRoot = Path.Combine(dir, "dotnet");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(dotnetRoot);

        using var probeScope = NuGetCacheProbe.BeginTestScope();
        var previousDotnetRoot = FrameworkReferenceResolver.DotnetRootOverride;
        FrameworkReferenceResolver.DotnetRootOverride = dotnetRoot;
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var decompiler = new DecompilerService(new RuntimeOptions(), clock);
        try
        {
            var netCoreRefDir = Path.Combine(dotnetRoot, "packs", "Microsoft.NETCore.App.Ref", "8.0.10", "ref", "net8.0");
            Directory.CreateDirectory(netCoreRefDir);

            var assemblyPath = ExtensionBlockFixtures.Emit("""
                [assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
                namespace Acme.Packs { public class Widget { public int Value() => 1; } }
                """, directory: dir, assemblyName: "PacksSubject");
            File.WriteAllText(
                Path.ChangeExtension(assemblyPath, ".runtimeconfig.json"),
                """{"runtimeOptions":{"frameworks":[{"name":"Microsoft.NETCore.App","version":"8.0.0"},{"name":"Acme.CustomFramework.App","version":"8.0.0"}]}}""");
            var token = GetTypeToken(assemblyPath, "Acme.Packs.Widget");

            decompiler.DecompileType(assemblyPath, token);
            Assert.Equal(1, decompiler.BuildCount);

            var customRefDir = Path.Combine(dotnetRoot, "packs", "Acme.CustomFramework.App.Ref", "8.0.10", "ref", "net8.0");
            Directory.CreateDirectory(customRefDir);

            // Within recheck interval: still cached.
            decompiler.DecompileType(assemblyPath, token);
            Assert.Equal(1, decompiler.BuildCount);

            // Past recheck interval: pack presence invalidates cache.
            clock.Advance(SharedInspectionContextProvider.DefaultPacksRecheckInterval + TimeSpan.FromSeconds(1));
            decompiler.DecompileType(assemblyPath, token);
            Assert.Equal(2, decompiler.BuildCount);
            Assert.Equal(1, decompiler.CachedTypeSystemCount);
        }
        finally
        {
            FrameworkReferenceResolver.DotnetRootOverride = previousDotnetRoot;
            decompiler.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Decompile_RebuiltAssembly_InvalidatesCacheAndReturnsUpdatedSource()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sherlock-decompile-rebuild-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        using var decompiler = new DecompilerService();
        try
        {
            var assemblyPath = ExtensionBlockFixtures.Emit("""
                namespace Acme.Rebuild
                {
                    public class Widget
                    {
                        public string Marker() => "v1-initial-marker";
                    }
                }
                """, directory: dir, assemblyName: "RebuildSubject");

            var tokenV1 = GetTypeToken(assemblyPath, "Acme.Rebuild.Widget");
            var first = decompiler.DecompileType(assemblyPath, tokenV1);

            Assert.Contains("v1-initial-marker", first);
            Assert.Equal(1, decompiler.BuildCount);

            ExtensionBlockFixtures.Emit("""
                namespace Acme.Rebuild
                {
                    public class Widget
                    {
                        public string Marker() => "v2-rebuilt-marker";
                    }
                }
                """, directory: dir, assemblyName: "RebuildSubject");
            File.SetLastWriteTimeUtc(assemblyPath, DateTime.UtcNow.AddSeconds(5));

            var tokenV2 = GetTypeToken(assemblyPath, "Acme.Rebuild.Widget");
            var second = decompiler.DecompileType(assemblyPath, tokenV2);

            Assert.Contains("v2-rebuilt-marker", second);
            Assert.DoesNotContain("v1-initial-marker", second);
            Assert.Equal(2, decompiler.BuildCount);
            Assert.Equal(1, decompiler.CachedTypeSystemCount);
        }
        finally
        {
            decompiler.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Decompile_AssetsFileUpdated_InvalidatesCachedTypeSystem()
    {
        using var fixture = new AssetsFixture();
        var (consumerPath, typeToken) = EmitClassLibraryWithNuGetDependency(fixture);
        using var decompiler = new DecompilerService();

        var first = decompiler.DecompileType(consumerPath, typeToken);
        Assert.Contains("AccessFlags.Read | AccessFlags.Write", first);
        Assert.Equal(1, decompiler.BuildCount);

        File.SetLastWriteTimeUtc(fixture.AssetsPath, DateTime.UtcNow.AddMinutes(1));
        var second = decompiler.DecompileType(consumerPath, typeToken);

        Assert.Contains("AccessFlags.Read | AccessFlags.Write", second);
        Assert.Equal(2, decompiler.BuildCount);
        Assert.Equal(1, decompiler.CachedTypeSystemCount);
    }

    [Fact]
    public void Decompile_RuntimeConfigUpdated_InvalidatesCachedTypeSystem()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sherlock-decompile-rtcfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        using var decompiler = new DecompilerService();
        try
        {
            var assemblyPath = ExtensionBlockFixtures.Emit("""
                namespace Acme.RuntimeCfg
                {
                    public class Sample
                    {
                        public int Answer() => 42;
                    }
                }
                """, directory: dir, assemblyName: "RuntimeCfgSubject");
            var token = GetTypeToken(assemblyPath, "Acme.RuntimeCfg.Sample");
            var configPath = Path.ChangeExtension(assemblyPath, ".runtimeconfig.json");
            File.WriteAllText(configPath, """{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}""");

            decompiler.DecompileType(assemblyPath, token);
            Assert.Equal(1, decompiler.BuildCount);

            File.WriteAllText(configPath, """{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"10.0.1"}}}""");
            File.SetLastWriteTimeUtc(configPath, DateTime.UtcNow.AddMinutes(1));

            decompiler.DecompileType(assemblyPath, token);
            Assert.Equal(2, decompiler.BuildCount);
            Assert.Equal(1, decompiler.CachedTypeSystemCount);
        }
        finally
        {
            decompiler.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Decompile_OverCapacity_EvictsLeastRecentlyUsedEntries()
    {
        var thirdAssemblyPath = typeof(Sherlock.MCP.Server.Shared.CacheKeyHelper).Assembly.Location;
        using var decompiler = new DecompilerService(new RuntimeOptions { MaxLoadedAssemblies = 2 });

        var testToken = typeof(DecompileSubject).MetadataToken;
        var runtimeToken = typeof(RuntimeOptions).MetadataToken;
        var serverToken = typeof(Sherlock.MCP.Server.Shared.CacheKeyHelper).MetadataToken;

        decompiler.DecompileType(TestAssemblyPath, testToken);
        decompiler.DecompileType(RuntimeAssemblyPath, runtimeToken);
        Assert.Equal(2, decompiler.BuildCount);
        Assert.Equal(2, decompiler.CachedTypeSystemCount);

        // Refresh TestAssemblyPath so RuntimeAssemblyPath becomes least recently used.
        decompiler.DecompileType(TestAssemblyPath, testToken);
        Assert.Equal(2, decompiler.BuildCount);

        // Loading a third assembly evicts RuntimeAssemblyPath.
        decompiler.DecompileType(thirdAssemblyPath, serverToken);
        Assert.Equal(3, decompiler.BuildCount);
        Assert.Equal(2, decompiler.CachedTypeSystemCount);

        // TestAssemblyPath is still cached; RuntimeAssemblyPath must be rebuilt.
        decompiler.DecompileType(TestAssemblyPath, testToken);
        Assert.Equal(3, decompiler.BuildCount);

        decompiler.DecompileType(RuntimeAssemblyPath, runtimeToken);
        Assert.Equal(4, decompiler.BuildCount);
        Assert.Equal(2, decompiler.CachedTypeSystemCount);
    }

    [Fact]
    public void Decompile_ConcurrentCallsOnSameAssembly_CoalesceBuildAndMatchSerialResult()
    {
        using var decompiler = new DecompilerService();
        var method = typeof(DecompileSubject).GetMethod(nameof(DecompileSubject.Total))!;
        var expected = _decompiler.DecompileMembers(TestAssemblyPath, [method.MetadataToken])[0];

        var results = new string[16];
        Parallel.For(0, results.Length, i =>
            results[i] = decompiler.DecompileMembers(TestAssemblyPath, [method.MetadataToken])[0]);

        Assert.All(results, r => Assert.Equal(expected, r));
        Assert.Equal(1, decompiler.BuildCount);
        Assert.Equal(1, decompiler.CachedTypeSystemCount);
    }

    [Fact]
    public void Decompile_CaseDistinctPaths_DoNotCollideOnCaseSensitiveFileSystem()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) return;

        var dir = Path.Combine(Path.GetTempPath(), $"sherlock-decompile-case-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        using var decompiler = new DecompilerService();
        try
        {
            var upper = ExtensionBlockFixtures.Emit("""
                namespace Acme.Case { public class Item { public string Tag() => "UPPER-TAG"; } }
                """, directory: dir, assemblyName: "CaseSample");
            var lower = ExtensionBlockFixtures.Emit("""
                namespace Acme.Case { public class Item { public string Tag() => "lower-tag"; } }
                """, directory: dir, assemblyName: "casesample");

            var upperSource = decompiler.DecompileType(upper, GetTypeToken(upper, "Acme.Case.Item"));
            var lowerSource = decompiler.DecompileType(lower, GetTypeToken(lower, "Acme.Case.Item"));

            Assert.Contains("UPPER-TAG", upperSource);
            Assert.Contains("lower-tag", lowerSource);
            Assert.Equal(2, decompiler.CachedTypeSystemCount);
        }
        finally
        {
            decompiler.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Decompile_MissingOrInvalidImage_ThrowsAndIsNotCached()
    {
        using var decompiler = new DecompilerService();
        var missingPath = Path.Combine(Path.GetTempPath(), $"sherlock-decompile-missing-{Guid.NewGuid():N}.dll");
        Assert.Throws<FileNotFoundException>(() => decompiler.DecompileType(missingPath, typeof(DecompileSubject).MetadataToken));
        Assert.Equal(0, decompiler.CachedTypeSystemCount);

        var tempPath = Path.Combine(Path.GetTempPath(), $"sherlock-decompile-invalid-{Guid.NewGuid():N}.dll");
        try
        {
            File.WriteAllBytes(tempPath, [0x4D, 0x5A, 0x00, 0x01, 0x02, 0x03]);
            Assert.Throws<BadImageFormatException>(() => decompiler.DecompileType(tempPath, typeof(DecompileSubject).MetadataToken));
            Assert.Equal(0, decompiler.CachedTypeSystemCount);

            File.Copy(TestAssemblyPath, tempPath, overwrite: true);
            File.SetLastWriteTimeUtc(tempPath, DateTime.UtcNow.AddSeconds(5));
            var source = decompiler.DecompileType(tempPath, typeof(DecompileSubject).MetadataToken);

            Assert.Contains("class DecompileSubject", source);
            Assert.Equal(1, decompiler.CachedTypeSystemCount);
        }
        finally
        {
            decompiler.Dispose();
            try { File.Delete(tempPath); } catch { }
        }
    }

    [Fact]
    public void Dispose_IsIdempotentAndRejectsSubsequentCalls()
    {
        var decompiler = new DecompilerService();
        var method = typeof(DecompileSubject).GetMethod(nameof(DecompileSubject.Total))!;
        decompiler.DecompileMembers(TestAssemblyPath, [method.MetadataToken]);
        Assert.Equal(1, decompiler.CachedTypeSystemCount);

        decompiler.Dispose();
        decompiler.Dispose();

        Assert.Equal(0, decompiler.CachedTypeSystemCount);
        Assert.Throws<ObjectDisposedException>(() => decompiler.DecompileMembers(TestAssemblyPath, [method.MetadataToken]));
        Assert.Throws<ObjectDisposedException>(() => decompiler.DecompileType(TestAssemblyPath, typeof(DecompileSubject).MetadataToken));
    }

    [Fact]
    public async Task Dispose_RacingWithConcurrentDecompiles_DoesNotHangOrCorruptState()
    {
        var paths = new[]
        {
            (Path: TestAssemblyPath, Token: typeof(DecompileSubject).MetadataToken),
            (Path: RuntimeAssemblyPath, Token: typeof(RuntimeOptions).MetadataToken)
        };

        for (var iteration = 0; iteration < 6; iteration++)
        {
            var decompiler = new DecompilerService(new RuntimeOptions { MaxLoadedAssemblies = 2 });
            using var start = new ManualResetEventSlim();

            var tasks = Enumerable.Range(0, 6).Select(i => Task.Run(() =>
            {
                start.Wait();
                try
                {
                    var target = paths[i % paths.Length];
                    decompiler.DecompileType(target.Path, target.Token);
                }
                catch (ObjectDisposedException)
                {
                }
            })).ToArray();

            var disposeTask = Task.Run(() =>
            {
                start.Wait();
                decompiler.Dispose();
            });

            start.Set();
            await Task.WhenAll([.. tasks, disposeTask]);
            Assert.Equal(0, decompiler.CachedTypeSystemCount);
        }
    }

    [Fact]
    public void DependencyInjection_UsesRegisteredRuntimeOptions()
    {
        var services = new ServiceCollection()
            .AddSingleton(new RuntimeOptions { MaxLoadedAssemblies = 1 })
            .AddSingleton<IDecompilerService, DecompilerService>()
            .BuildServiceProvider();

        using (services)
        {
            var decompiler = Assert.IsType<DecompilerService>(services.GetRequiredService<IDecompilerService>());
            decompiler.DecompileType(TestAssemblyPath, typeof(DecompileSubject).MetadataToken);
            decompiler.DecompileType(RuntimeAssemblyPath, typeof(RuntimeOptions).MetadataToken);

            Assert.Equal(1, decompiler.CachedTypeSystemCount);
        }
    }

    private static (string ConsumerPath, int TypeToken) EmitClassLibraryWithNuGetDependency(AssetsFixture fixture)
    {
        var stagingDir = Path.Combine(fixture.Root, "staging");
        var depSource = """
            using System;

            namespace Acme.NuGetDep
            {
                [Flags]
                public enum AccessFlags
                {
                    None = 0,
                    Read = 1,
                    Write = 2,
                    Execute = 4
                }

                public static class StringExtras
                {
                    public static string Shout(this string value) => value.ToUpperInvariant();
                }

                public static class TupleProvider
                {
                    public static (int Count, string Label) Describe(string text) => (text.Length, text);
                }
            }
            """;

        var stagedDep = ExtensionBlockFixtures.Emit(depSource, directory: stagingDir, assemblyName: "Acme.NuGetDep");
        var packageAsset = fixture.AddPackageFile("Acme.NuGetDep", "1.0.0", "lib/net10.0/Acme.NuGetDep.dll", stagedDep);
        Directory.Delete(stagingDir, recursive: true);

        fixture.WriteAssets(
            targets: new JsonObject
            {
                ["net10.0"] = new JsonObject
                {
                    ["Acme.NuGetDep/1.0.0"] = AssetsFixture.Package(compile: "lib/net10.0/Acme.NuGetDep.dll")
                }
            },
            libraries: new JsonObject
            {
                ["Acme.NuGetDep/1.0.0"] = AssetsFixture.Library("package", "acme.nugetdep/1.0.0")
            },
            frameworks: new JsonObject
            {
                ["net10.0"] = AssetsFixture.Framework("net10.0", ("Acme.NuGetDep", "[1.0.0, )"))
            });

        var binDir = fixture.BinDirectory("Debug", "net10.0");
        var consumerSource = """
            using Acme.NuGetDep;

            namespace Acme.Consumer
            {
                public class ConsumerService
                {
                    public AccessFlags DefaultFlags() => AccessFlags.Read | AccessFlags.Write;

                    public int ShoutingCount(string input) => TupleProvider.Describe(input.Shout()).Count;

                    public string DescribedLabel(string input) => TupleProvider.Describe(input).Label;
                }
            }
            """;

        var consumerPath = ExtensionBlockFixtures.Emit(
            consumerSource,
            directory: binDir,
            extraReferences: [MetadataReference.CreateFromFile(packageAsset)],
            assemblyName: "ConsumerLib");

        Assert.False(File.Exists(Path.Combine(binDir, "Acme.NuGetDep.dll")));
        return (consumerPath, GetTypeToken(consumerPath, "Acme.Consumer.ConsumerService"));
    }

    private static int GetTypeToken(string assemblyPath, string typeName)
    {
        using var contexts = new SharedInspectionContextProvider(new RuntimeOptions());
        using var lease = contexts.Acquire(assemblyPath);
        return lease.Assembly.GetType(typeName)!.MetadataToken;
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        private long _ticks;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan delta)
        {
            _now += delta;
            _ticks += delta.Ticks;
        }
    }
}

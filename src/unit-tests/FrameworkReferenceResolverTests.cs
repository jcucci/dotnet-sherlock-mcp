using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.ProjectAssets;

namespace Sherlock.MCP.Tests;

[Collection(nameof(EnvVarCollection))]
public sealed class FrameworkReferenceResolverTests : IDisposable
{
    private const string NetCoreRef = "Microsoft.NETCore.App.Ref";
    private const string AspNetCoreRef = "Microsoft.AspNetCore.App.Ref";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"sherlock_fx_{Guid.NewGuid():N}");

    public FrameworkReferenceResolverTests()
    {
        Directory.CreateDirectory(DotnetRoot);
        Directory.CreateDirectory(NuGetRoot);
    }

    private string DotnetRoot => Path.Combine(_root, "dotnet");

    private string NuGetRoot => Path.Combine(_root, "nuget");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void NetCore_PicksHighestStablePatchOfTheTargetMajorMinor()
    {
        AddPack(NetCoreRef, "8.0.1", "net8.0");
        var expected = AddPack(NetCoreRef, "8.0.10", "net8.0");
        AddPack(NetCoreRef, "8.0.11-preview.1", "net8.0");
        AddPack(NetCoreRef, "9.0.0", "net9.0");

        var resolution = Resolve(Emit(".NETCoreApp,Version=v8.0"));

        Assert.Equal(FrameworkResolutionKind.ReferencePack, resolution.Kind);
        Assert.Equal("net8.0", resolution.TargetFramework);
        Assert.Equal("System.Runtime", resolution.CoreAssemblyName);
        var pack = Assert.Single(resolution.Packs);
        Assert.Equal(new FrameworkPack(NetCoreRef, "8.0.10", expected), pack);
        Assert.Equal([expected], resolution.SearchDirectories);
        Assert.Empty(resolution.MissingFrameworks);
    }

    [Fact]
    public void NetCore_BuildMetadataWithHyphen_IsTreatedAsStable()
    {
        AddPack(NetCoreRef, "8.0.1", "net8.0");
        var expected = AddPack(NetCoreRef, "8.0.10+abc-def", "net8.0");

        var resolution = Resolve(Emit(".NETCoreApp,Version=v8.0"));

        var pack = Assert.Single(resolution.Packs);
        Assert.Equal(new FrameworkPack(NetCoreRef, "8.0.10+abc-def", expected), pack);
    }

    [Fact]
    public void NetCore_FindsTargetingPackDownloadedToTheNuGetCache()
    {
        var expected = AddCachedPack("microsoft.netcore.app.ref", "7.0.20", "ref", "net7.0");

        var resolution = Resolve(Emit(".NETCoreApp,Version=v7.0"));

        Assert.Equal(FrameworkResolutionKind.ReferencePack, resolution.Kind);
        Assert.Equal(expected, Assert.Single(resolution.Packs).Directory);
    }

    [Fact]
    public void NetCore_NoPack_FallsBackToHostRuntime()
    {
        AddPack(NetCoreRef, "8.0.10", "net8.0");

        var resolution = Resolve(Emit(".NETCoreApp,Version=v6.0"));

        Assert.Equal(FrameworkResolutionKind.HostRuntime, resolution.Kind);
        Assert.Equal("net6.0", resolution.TargetFramework);
        Assert.Equal("System.Private.CoreLib", resolution.CoreAssemblyName);
        Assert.Empty(resolution.Packs);
        Assert.Equal(["Microsoft.NETCore.App"], resolution.MissingFrameworks);
        Assert.Equal(FrameworkReferenceResolver.HostRuntimeDirectory(), resolution.SearchDirectories[0]);
    }

    [Fact]
    public void MissingPack_FillsAssembliesTheFrameworkWouldProvideFromTheNuGetCache()
    {
        var moved = Emit(".NETCoreApp,Version=v11.0", Path.Combine(NuGetRoot, "acme.moved", "11.0.0", "lib", "net11.0"),
            "namespace Acme.Moved { public abstract class Service { } }", assemblyName: "Acme.Moved");
        var app = Emit(".NETCoreApp,Version=v11.0", source: "namespace Fx { public sealed class Worker : Acme.Moved.Service { } }",
            references: [.. PdbFixtures.PlatformReferences(), MetadataReference.CreateFromFile(moved)]);
        NuGetCacheProbe.ResetCache();

        var baseType = WithFakeRoots(() =>
        {
            var (resolver, framework) = MetadataResolverFactory.Create(app);
            Assert.Equal(["Microsoft.NETCore.App"], framework.MissingFrameworks);
            using var context = new System.Reflection.MetadataLoadContext(resolver, framework.CoreAssemblyName);
            return context.LoadFromAssemblyPath(app).GetType("Fx.Worker")!.BaseType!.FullName;
        });

        Assert.Equal("Acme.Moved.Service", baseType);
    }

    [Fact]
    public void RuntimeConfig_AddsSharedFrameworkPacks()
    {
        var netCore = AddPack(NetCoreRef, "8.0.10", "net8.0");
        var aspNetCore = AddPack(AspNetCoreRef, "8.0.10", "net8.0");
        var assembly = Emit(".NETCoreApp,Version=v8.0");
        WriteRuntimeConfig(assembly, "Microsoft.NETCore.App", "Microsoft.AspNetCore.App");

        var resolution = Resolve(assembly);

        Assert.Equal([netCore, aspNetCore], resolution.Packs.Select(pack => pack.Directory));
        Assert.Empty(resolution.MissingFrameworks);
    }

    [Fact]
    public void MissingSharedFrameworkPack_IsReportedWithoutLosingTheCorePack()
    {
        AddPack(NetCoreRef, "8.0.10", "net8.0");
        var assembly = Emit(".NETCoreApp,Version=v8.0");
        WriteRuntimeConfig(assembly, "Microsoft.AspNetCore.App");

        var resolution = Resolve(assembly);

        Assert.Equal(FrameworkResolutionKind.ReferencePack, resolution.Kind);
        Assert.Equal(NetCoreRef, Assert.Single(resolution.Packs).Name);
        Assert.Equal(["Microsoft.AspNetCore.App"], resolution.MissingFrameworks);
    }

    [Fact]
    public void ProjectAssets_FrameworkReferencesAndPinnedVersionsWin()
    {
        using var fixture = new AssetsFixture();
        var pinned = AddPack(NetCoreRef, "8.0.1", "net8.0");
        AddPack(NetCoreRef, "8.0.10", "net8.0");
        var aspNetCore = AddPack(AspNetCoreRef, "8.0.10", "net8.0");
        fixture.WriteAssets(
            targets: new JsonObject { ["net8.0"] = new JsonObject() },
            libraries: new JsonObject(),
            frameworks: new JsonObject
            {
                ["net8.0"] = new JsonObject
                {
                    ["targetAlias"] = "net8.0",
                    ["frameworkReferences"] = new JsonObject { ["Microsoft.AspNetCore.App"] = new JsonObject() },
                    ["downloadDependencies"] = new JsonArray(new JsonObject { ["name"] = NetCoreRef, ["version"] = "[8.0.1, 8.0.1]" })
                }
            });
        var assembly = Emit(".NETCoreApp,Version=v8.0", fixture.BinDirectory("Debug", "net8.0"));

        var resolution = Resolve(assembly, ProjectAssetsLocator.Locate(assembly));

        Assert.Equal([pinned, aspNetCore], resolution.Packs.Select(pack => pack.Directory));
    }

    [Fact]
    public void ProjectAssets_WindowsDesktopAliases_ResolveTheWindowsDesktopPack()
    {
        using var fixture = new AssetsFixture();
        AddPack(NetCoreRef, "8.0.10", "net8.0");
        var desktop = AddPack("Microsoft.WindowsDesktop.App.Ref", "8.0.10", "net8.0");
        WriteFrameworkAssets(fixture, new JsonObject
        {
            ["Microsoft.WindowsDesktop.App.WPF"] = new JsonObject(),
            ["Microsoft.WindowsDesktop.App.WindowsForms"] = new JsonObject()
        });
        var assembly = Emit(".NETCoreApp,Version=v8.0", fixture.BinDirectory("Debug", "net8.0"));

        var resolution = Resolve(assembly, ProjectAssetsLocator.Locate(assembly));

        Assert.Equal(desktop, Assert.Single(resolution.Packs, pack => pack.Name == "Microsoft.WindowsDesktop.App.Ref").Directory);
        Assert.Equal(2, resolution.Packs.Count);
        Assert.Empty(resolution.MissingFrameworks);
    }

    [Fact]
    public void ProjectAssets_PackRestoredToTheProjectPackageFolder_IsFound()
    {
        using var fixture = new AssetsFixture();
        var expected = Directory.CreateDirectory(Path.Combine(fixture.PackageFolder, "microsoft.netcore.app.ref", "8.0.5", "ref", "net8.0")).FullName;
        WriteFrameworkAssets(fixture, new JsonObject(), (NetCoreRef, "[8.0.5, 8.0.5]"));
        var assembly = Emit(".NETCoreApp,Version=v8.0", fixture.BinDirectory("Debug", "net8.0"));

        var resolution = Resolve(assembly, ProjectAssetsLocator.Locate(assembly));

        Assert.Equal(new FrameworkPack(NetCoreRef, "8.0.5", expected), Assert.Single(resolution.Packs));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"text\"")]
    public void NonObjectRuntimeConfig_IsIgnored(string json)
    {
        AddPack(NetCoreRef, "8.0.10", "net8.0");
        var assembly = Emit(".NETCoreApp,Version=v8.0");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(assembly)!, "Other.runtimeconfig.json"), json);

        var resolution = Resolve(assembly);

        Assert.Equal(FrameworkResolutionKind.ReferencePack, resolution.Kind);
        Assert.Equal(NetCoreRef, Assert.Single(resolution.Packs).Name);
    }

    [Fact]
    public void NetStandard21_UsesTheNetStandardReferencePack()
    {
        var expected = AddPack("NETStandard.Library.Ref", "2.1.0", "netstandard2.1");

        var resolution = Resolve(Emit(".NETStandard,Version=v2.1"));

        Assert.Equal(FrameworkResolutionKind.ReferencePack, resolution.Kind);
        Assert.Equal("netstandard", resolution.CoreAssemblyName);
        Assert.Equal(expected, Assert.Single(resolution.Packs).Directory);
    }

    [Fact]
    public void NetStandard20_UsesTheNetStandardLibraryPackageInTheNuGetCache()
    {
        AddCachedPack("netstandard.library", "2.0.1", "build", "netstandard2.0", "ref");
        var expected = AddCachedPack("netstandard.library", "2.0.3", "build", "netstandard2.0", "ref");

        var resolution = Resolve(Emit(".NETStandard,Version=v2.0"));

        Assert.Equal("netstandard", resolution.CoreAssemblyName);
        Assert.Equal(new FrameworkPack("NETStandard.Library", "2.0.3", expected), Assert.Single(resolution.Packs));
    }

    [Fact]
    public void SelfContainedOutput_ResolvesAppLocal()
    {
        AddPack(NetCoreRef, "8.0.10", "net8.0");
        var assembly = Emit(".NETCoreApp,Version=v8.0");
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(assembly)!, "System.Private.CoreLib.dll"), []);

        var resolution = Resolve(assembly);

        Assert.Equal(FrameworkResolutionKind.AppLocal, resolution.Kind);
        Assert.Equal("System.Private.CoreLib", resolution.CoreAssemblyName);
        Assert.Empty(resolution.SearchDirectories);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(".NETFramework,Version=v4.8")]
    public void UnsupportedOrMissingTargetFramework_FallsBackToHostRuntime(string? frameworkName)
    {
        AddPack(NetCoreRef, "8.0.10", "net8.0");

        var resolution = Resolve(Emit(frameworkName));

        Assert.Equal(FrameworkResolutionKind.HostRuntime, resolution.Kind);
        Assert.Empty(resolution.MissingFrameworks);
    }

    [Fact]
    public void InspectionContext_ResolvesFrameworkTypesFromTheInstalledReferencePack()
    {
        if (InstalledPack(NetCoreRef) is not { } pack) return;

        var assembly = Emit(
            FrameworkNameFor(pack.Tfm),
            source: "namespace Fx { public class Widget : System.Exception { } }",
            references: Directory.GetFiles(pack.Directory, "*.dll").Select(path => MetadataReference.CreateFromFile(path)));

        using var context = new MetadataOnlyInspectionContext(assembly);

        Assert.Equal(FrameworkResolutionKind.ReferencePack, context.Framework.Kind);
        var baseType = context.Assembly.GetType("Fx.Widget")!.BaseType!;
        Assert.Equal("System.Exception", baseType.FullName);
        Assert.Contains(context.Framework.Packs, framework => AssemblyLocations.Of(baseType.Assembly).StartsWith(framework.Directory, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void InspectionContext_ResolvesAspNetCoreBaseTypesThroughTheRuntimeConfig()
    {
        if (InstalledPack(NetCoreRef) is not { } netCore || InstalledPack(AspNetCoreRef, netCore.Version) is not { } aspNetCore) return;

        var references = Directory.GetFiles(netCore.Directory, "*.dll").Concat(Directory.GetFiles(aspNetCore.Directory, "*.dll"))
            .Select(path => MetadataReference.CreateFromFile(path));
        var assembly = Emit(
            FrameworkNameFor(netCore.Tfm),
            source: "namespace Fx { public class HomeController : Microsoft.AspNetCore.Mvc.ControllerBase { } }",
            references: references);
        WriteRuntimeConfig(assembly, "Microsoft.AspNetCore.App");

        using var context = new MetadataOnlyInspectionContext(assembly);

        var controller = Assert.Single(context.GetTypes(), type => type.Name == "HomeController");
        Assert.Equal("Microsoft.AspNetCore.Mvc.ControllerBase", controller.BaseType!.FullName);
        Assert.Empty(context.UnresolvedDependencies);
        Assert.Contains(context.Framework.Packs, pack => pack.Name == AspNetCoreRef);
    }

    [Fact]
    public void Resolver_RestoredPackageNewerThanTheReferencePack_Wins()
    {
        if (InstalledPack(NetCoreRef) is not { } installed) return;

        using var fixture = new AssetsFixture();
        var packReferences = Directory.GetFiles(installed.Directory, "*.dll").Select(path => MetadataReference.CreateFromFile(path)).ToArray();
        var fakePack = AddPack(NetCoreRef, installed.Version, installed.Tfm);
        foreach (var dll in Directory.GetFiles(installed.Directory, "*.dll"))
            File.Copy(dll, Path.Combine(fakePack, Path.GetFileName(dll)));
        var sharedSource = "namespace Fx.Shared { public class Base { } }";
        Emit(null, fakePack, sharedSource, packReferences, "Fx.Shared", "1.0.0.0");
        var sharedV2 = Emit(null, Path.Combine(_root, "shared-v2"), sharedSource, packReferences, "Fx.Shared", "2.0.0.0");
        var packageAsset = $"lib/{installed.Tfm}/Fx.Shared.dll";
        fixture.AddPackageFile("Fx.Shared", "2.0.0", packageAsset, sharedV2);
        fixture.WriteAssets(
            targets: new JsonObject { [installed.Tfm] = new JsonObject { ["Fx.Shared/2.0.0"] = AssetsFixture.Package(compile: packageAsset) } },
            libraries: new JsonObject { ["Fx.Shared/2.0.0"] = AssetsFixture.Library("package", "fx.shared/2.0.0") },
            frameworks: new JsonObject { [installed.Tfm] = AssetsFixture.Framework(installed.Tfm, ("Fx.Shared", "[2.0.0, )")) });
        var assembly = Emit(
            FrameworkNameFor(installed.Tfm),
            fixture.BinDirectory("Debug", installed.Tfm),
            "namespace Fx { public class Derived : Fx.Shared.Base { } }",
            packReferences.Append(MetadataReference.CreateFromFile(sharedV2)));

        var baseType = WithFakeRoots(() =>
        {
            using var context = new MetadataOnlyInspectionContext(assembly);
            return context.Assembly.GetType("Fx.Derived")!.BaseType!.Assembly.GetName().Version;
        });

        Assert.Equal(new Version(2, 0, 0, 0), baseType);
    }

    [Fact]
    public void SharedProvider_InstallingAMissingPack_RebuildsTheContext()
    {
        using var _ = NuGetCacheProbe.BeginTestScope();
        AddPack(NetCoreRef, "8.0.10", "net8.0");
        var assembly = Emit(".NETCoreApp,Version=v8.0");
        WriteRuntimeConfig(assembly, "Microsoft.AspNetCore.App");
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var provider = new SharedInspectionContextProvider(new Sherlock.MCP.Runtime.RuntimeOptions(), recentAssemblies: null, clock);

        var before = WithFakeRoots(() => { using var lease = provider.Acquire(assembly); return lease.Framework; });
        AddPack(AspNetCoreRef, "8.0.10", "net8.0");

        var throttled = WithFakeRoots(() => { using var lease = provider.Acquire(assembly); return lease.Framework; });
        clock.Advance(SharedInspectionContextProvider.DefaultPacksRecheckInterval + TimeSpan.FromSeconds(1));
        var after = WithFakeRoots(() => { using var lease = provider.Acquire(assembly); return lease.Framework; });

        Assert.Equal(["Microsoft.AspNetCore.App"], before.MissingFrameworks);
        Assert.Equal(["Microsoft.AspNetCore.App"], throttled.MissingFrameworks);
        Assert.Empty(after.MissingFrameworks);
        Assert.Contains(after.Packs, pack => pack.Name == AspNetCoreRef);
    }

    [Fact]
    public void SharedProvider_InstallingAMissingPack_RebuildsImmediatelyAfterCacheInvalidation()
    {
        using var _ = NuGetCacheProbe.BeginTestScope();
        AddPack(NetCoreRef, "8.0.10", "net8.0");
        var assembly = Emit(".NETCoreApp,Version=v8.0");
        WriteRuntimeConfig(assembly, "Microsoft.AspNetCore.App");
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var provider = new SharedInspectionContextProvider(new Sherlock.MCP.Runtime.RuntimeOptions(), recentAssemblies: null, clock);

        var before = WithFakeRoots(() => { using var lease = provider.Acquire(assembly); return lease.Framework; });
        AddPack(AspNetCoreRef, "8.0.10", "net8.0");
        NuGetCacheProbe.InvalidateCache();
        var after = WithFakeRoots(() => { using var lease = provider.Acquire(assembly); return lease.Framework; });

        Assert.Equal(["Microsoft.AspNetCore.App"], before.MissingFrameworks);
        Assert.Empty(after.MissingFrameworks);
        Assert.Contains(after.Packs, pack => pack.Name == AspNetCoreRef);
    }

    [Fact]
    public void PacksChanged_HostRuntimeWithOnlySecondaryPackInstalled_ReturnsFalseUntilCorePackExists()
    {
        var assembly = Emit(".NETCoreApp,Version=v8.0");
        WriteRuntimeConfig(assembly, "Microsoft.AspNetCore.App");

        var initial = Resolve(assembly);
        Assert.Equal(FrameworkResolutionKind.HostRuntime, initial.Kind);
        Assert.Contains("Microsoft.NETCore.App", initial.MissingFrameworks);
        Assert.Contains("Microsoft.AspNetCore.App", initial.MissingFrameworks);

        AddPack(AspNetCoreRef, "8.0.10", "net8.0");
        Assert.False(WithFakeRoots(() => FrameworkReferenceResolver.PacksChanged(assembly, initial)));

        AddPack(NetCoreRef, "8.0.10", "net8.0");
        Assert.True(WithFakeRoots(() => FrameworkReferenceResolver.PacksChanged(assembly, initial)));
    }

    [Fact]
    public void RuntimeConfigStamp_SiblingConfigs_AreSortedDeterministically()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "siblings")).FullName;
        var assembly = Emit(".NETCoreApp,Version=v8.0", dir);
        File.WriteAllText(Path.Combine(dir, "Zebra.runtimeconfig.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "Alpha.runtimeconfig.json"), "{}");

        var stamp = FrameworkReferenceResolver.RuntimeConfigStamp(assembly);
        var parts = stamp.Split(';');

        Assert.Equal(2, parts.Length);
        Assert.Contains("Alpha.runtimeconfig.json", parts[0]);
        Assert.Contains("Zebra.runtimeconfig.json", parts[1]);
    }

    [Fact]
    public void TryGetHostDotnetRoot_ValidatesSharedFrameworkLayout()
    {
        var validRuntime = Path.Combine(_root, "dotnet-valid", "shared", "Microsoft.NETCore.App", "10.0.0");
        var selfContained = Path.Combine(_root, "app", "publish");

        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "dotnet-valid")), FrameworkReferenceResolver.TryGetHostDotnetRoot(validRuntime));
        Assert.Null(FrameworkReferenceResolver.TryGetHostDotnetRoot(selfContained));
        Assert.Null(FrameworkReferenceResolver.HostSharedDirectory("Microsoft.AspNetCore.App", selfContained));
    }

    [Fact]
    public void HostSharedDirectory_NonVersionHostDirectory_DoesNotMatchNonVersionDirectories()
    {
        var fakeDotnet = Path.Combine(_root, "dotnet-nonver");
        var runtimeDir = Directory.CreateDirectory(Path.Combine(fakeDotnet, "shared", "Microsoft.NETCore.App", "notaversion")).FullName;
        Directory.CreateDirectory(Path.Combine(fakeDotnet, "shared", "Microsoft.AspNetCore.App", "junk"));
        Directory.CreateDirectory(Path.Combine(fakeDotnet, "shared", "Microsoft.AspNetCore.App", "10.0.0"));

        Assert.Null(FrameworkReferenceResolver.HostSharedDirectory("Microsoft.AspNetCore.App", runtimeDir));
    }

    [Fact]
    public void MetadataResolverFactory_DisambiguatesCandidatesByPublicKeyToken()
    {
        var appDir = Directory.CreateDirectory(Path.Combine(_root, "pkt-app")).FullName;
        var signedDir = Directory.CreateDirectory(Path.Combine(_root, "pkt-signed")).FullName;
        var keyBytes = CreateStrongNameKeyPair();

        var unsignedLib = Emit(null, appDir, "namespace Pkt { public class BaseType { } }", assemblyName: "PktLib", assemblyVersion: "1.0.0.0");
        var signedLib = EmitSigned(signedDir, "namespace Pkt { public class BaseType { } }", "PktLib", "1.0.0.0", keyBytes);
        var app = Emit(
            ".NETCoreApp,Version=v10.0",
            appDir,
            "namespace PktApp { public class Derived : Pkt.BaseType { } }",
            references: [.. PdbFixtures.PlatformReferences(), MetadataReference.CreateFromFile(signedLib)],
            assemblyName: "PktApp");

        using var context = new MetadataOnlyInspectionContext(app, additionalSearchDirectories: [signedDir]);
        var baseType = context.Assembly.GetType("PktApp.Derived")!.BaseType!;

        Assert.Equal("Pkt.BaseType", baseType.FullName);
        Assert.Equal(Path.GetFullPath(signedLib), AssemblyLocations.Of(baseType.Assembly));
        Assert.NotEqual(Path.GetFullPath(unsignedLib), AssemblyLocations.Of(baseType.Assembly));
    }

    [Fact]
    public void MetadataResolverFactory_NuGetCacheProbe_SelectsHighestVersionAcrossPackages()
    {
        var v1 = Emit(".NETCoreApp,Version=v10.0", Path.Combine(NuGetRoot, "a_older", "1.0.0", "lib", "net10.0"),
            "namespace SharedPkg { public class SharedBase { } }", assemblyName: "SharedDep", assemblyVersion: "1.0.0.0");
        var v2 = Emit(".NETCoreApp,Version=v10.0", Path.Combine(NuGetRoot, "z_newer", "2.0.0", "lib", "net10.0"),
            "namespace SharedPkg { public class SharedBase { } }", assemblyName: "SharedDep", assemblyVersion: "2.0.0.0");
        var consumer = Emit(
            ".NETCoreApp,Version=v10.0",
            Path.Combine(NuGetRoot, "consumer", "1.0.0", "lib", "net10.0"),
            "namespace Consumer { public class Child : SharedPkg.SharedBase { } }",
            references: [.. PdbFixtures.PlatformReferences(), MetadataReference.CreateFromFile(v2)],
            assemblyName: "Consumer");
        NuGetCacheProbe.InvalidateCache();

        var resolvedVersion = WithFakeRoots(() =>
        {
            using var context = new MetadataOnlyInspectionContext(consumer);
            return context.Assembly.GetType("Consumer.Child")!.BaseType!.Assembly.GetName().Version;
        });

        Assert.Equal(new Version(2, 0, 0, 0), resolvedVersion);
        Assert.True(File.Exists(v1));
    }

    [Fact]
    public void SharedProvider_ChangedRuntimeConfig_RebuildsTheContext()
    {
        AddPack(NetCoreRef, "8.0.10", "net8.0");
        AddPack(AspNetCoreRef, "8.0.10", "net8.0");
        var assembly = Emit(".NETCoreApp,Version=v8.0");
        WriteRuntimeConfig(assembly, "Microsoft.NETCore.App");
        using var provider = new SharedInspectionContextProvider(new Sherlock.MCP.Runtime.RuntimeOptions());

        var before = WithFakeRoots(() => { using var lease = provider.Acquire(assembly); return lease.Framework; });
        WriteRuntimeConfig(assembly, "Microsoft.NETCore.App", "Microsoft.AspNetCore.App", "Changed.Framework");
        var after = WithFakeRoots(() => { using var lease = provider.Acquire(assembly); return lease.Framework; });

        Assert.Single(before.Packs);
        Assert.Equal(2, after.Packs.Count);
    }

    private FrameworkResolution Resolve(string assemblyPath, ProjectAssetsMatch? assets = null) =>
        WithFakeRoots(() => FrameworkReferenceResolver.Resolve(assemblyPath, assets));

    private T WithFakeRoots<T>(Func<T> action)
    {
        using var _ = new EnvVar("NUGET_PACKAGES", NuGetRoot);
        FrameworkReferenceResolver.DotnetRootOverride = DotnetRoot;
        try
        {
            return action();
        }
        finally
        {
            FrameworkReferenceResolver.DotnetRootOverride = null;
        }
    }

    private string AddPack(string name, string version, string tfm) =>
        Directory.CreateDirectory(Path.Combine(DotnetRoot, "packs", name, version, "ref", tfm)).FullName;

    private string AddCachedPack(string id, string version, params string[] relative) =>
        Directory.CreateDirectory(Path.Combine([NuGetRoot, id, version, .. relative])).FullName;

    private string Emit(
        string? frameworkName,
        string? directory = null,
        string? source = null,
        IEnumerable<MetadataReference>? references = null,
        string assemblyName = "Fx.App",
        string? assemblyVersion = null)
    {
        directory ??= Path.Combine(_root, "app", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var attribute = frameworkName is null ? "" : $"[assembly: System.Runtime.Versioning.TargetFramework(\"{frameworkName}\")]\n";
        if (assemblyVersion != null) attribute += $"[assembly: System.Reflection.AssemblyVersion(\"{assemblyVersion}\")]\n";
        var assemblyPath = Path.Combine(directory, $"{assemblyName}.dll");
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(attribute + (source ?? "namespace Fx { public class Widget { } }"))],
            references ?? PdbFixtures.PlatformReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var peStream = File.Create(assemblyPath);
        var result = compilation.Emit(peStream);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return assemblyPath;
    }

    private static void WriteFrameworkAssets(AssetsFixture fixture, JsonObject frameworkReferences, params (string Name, string Version)[] downloads) =>
        fixture.WriteAssets(
            targets: new JsonObject { ["net8.0"] = new JsonObject() },
            libraries: new JsonObject(),
            frameworks: new JsonObject
            {
                ["net8.0"] = new JsonObject
                {
                    ["targetAlias"] = "net8.0",
                    ["frameworkReferences"] = frameworkReferences,
                    ["downloadDependencies"] = new JsonArray(downloads
                        .Select(download => (JsonNode)new JsonObject { ["name"] = download.Name, ["version"] = download.Version })
                        .ToArray())
                }
            });

    private static void WriteRuntimeConfig(string assemblyPath, params string[] frameworks) =>
        File.WriteAllText(
            Path.ChangeExtension(assemblyPath, ".runtimeconfig.json"),
            new JsonObject
            {
                ["runtimeOptions"] = new JsonObject
                {
                    ["frameworks"] = new JsonArray(frameworks.Select(name => (JsonNode)new JsonObject { ["name"] = name }).ToArray())
                }
            }.ToJsonString());

    private static string FrameworkNameFor(string tfm) => $".NETCoreApp,Version=v{tfm["net".Length..]}";

    private string EmitSigned(string directory, string source, string assemblyName, string assemblyVersion, byte[] keyPair)
    {
        Directory.CreateDirectory(directory);
        var assemblyPath = Path.Combine(directory, $"{assemblyName}.dll");
        var fullSource = $"[assembly: System.Reflection.AssemblyVersion(\"{assemblyVersion}\")]\n{source}";
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(fullSource)],
            PdbFixtures.PlatformReferences(),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                cryptoKeyFile: null,
                strongNameProvider: null,
                cryptoPublicKey: default));
        var snkPath = Path.Combine(directory, $"{assemblyName}.snk");
        File.WriteAllBytes(snkPath, keyPair);
        compilation = compilation.WithOptions(new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            cryptoKeyFile: snkPath,
            strongNameProvider: new DesktopStrongNameProvider()));

        using var peStream = File.Create(assemblyPath);
        var result = compilation.Emit(peStream);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return assemblyPath;
    }

    private static byte[] CreateStrongNameKeyPair()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(1024);
        var p = rsa.ExportParameters(includePrivateParameters: true);
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write((byte)0x07); // PRIVATEKEYBLOB
        bw.Write((byte)0x02); // CUR_BLOB_VERSION
        bw.Write((ushort)0);
        bw.Write((uint)0x00002400); // CALG_RSA_SIGN
        bw.Write(0x32415352u); // "RSA2"
        bw.Write((uint)(p.Modulus!.Length * 8));
        var exponent = new byte[4];
        for (var i = 0; i < p.Exponent!.Length; i++)
            exponent[i] = p.Exponent[p.Exponent.Length - 1 - i];
        bw.Write(exponent);
        WriteReversed(bw, p.Modulus);
        WriteReversed(bw, p.P!);
        WriteReversed(bw, p.Q!);
        WriteReversed(bw, p.DP!);
        WriteReversed(bw, p.DQ!);
        WriteReversed(bw, p.InverseQ!);
        WriteReversed(bw, p.D!);
        return ms.ToArray();
    }

    private static void WriteReversed(BinaryWriter writer, byte[] data)
    {
        var copy = (byte[])data.Clone();
        Array.Reverse(copy);
        writer.Write(copy);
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

    private static (string Version, string Tfm, string Directory)? InstalledPack(string name, string? version = null)
    {
        var packRoot = Path.GetFullPath(Path.Combine(FrameworkReferenceResolver.HostRuntimeDirectory(), "..", "..", "..", "packs", name));
        if (!Directory.Exists(packRoot)) return null;

        var hostMajorMinor = $"{Environment.Version.Major}.{Environment.Version.Minor}.";
        return Directory.GetDirectories(packRoot)
            .Where(directory => version is null ? Path.GetFileName(directory).StartsWith(hostMajorMinor, StringComparison.Ordinal) : Path.GetFileName(directory) == version)
            .Select(directory => Path.Combine(directory, "ref", $"net{Environment.Version.Major}.{Environment.Version.Minor}"))
            .Where(Directory.Exists)
            .Select(directory => ((string Version, string Tfm, string Directory)?)(
                Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(directory))!), Path.GetFileName(directory), directory))
            .FirstOrDefault();
    }
}

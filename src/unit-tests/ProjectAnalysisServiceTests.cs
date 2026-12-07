using Microsoft.Extensions.Logging;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Contracts.ProjectAnalysis;

namespace Sherlock.MCP.Tests;

[CollectionDefinition(nameof(EnvVarCollection), DisableParallelization = true)]
public class EnvVarCollection { }

[Collection(nameof(EnvVarCollection))]
public class ProjectAnalysisServiceTests
{
    private readonly IProjectAnalysisService _service = new ProjectAnalysisService();

    [Fact]
    public async Task AnalyzeSolutionFile_Parses_ManagedProjects()
    {
        using var temp = new TempDir();
        var slnPath = Path.Combine(temp.Path, "Test.sln");
        var projRel = Path.Combine("src", "App", "App.csproj");
        var projDir = Path.Combine(temp.Path, "src", "App");
        Directory.CreateDirectory(projDir);
        await File.WriteAllTextAsync(Path.Combine(projDir, "App.csproj"), MinimalCsproj());

        var sln = string.Format(
            "Project(\"{{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}}\") = \"App\", \"{0}\", \"{{D2C1C5A0-9A7F-4B8C-9E7A-111111111111}}\"\nEndProject\n",
            projRel.Replace("\\", "/"));
        await File.WriteAllTextAsync(slnPath, sln);

        var projects = await _service.AnalyzeSolutionFileAsync(slnPath);
        Assert.Single(projects);
        var p = projects[0];
        Assert.Equal("App", p.Name);
        Assert.EndsWith(projRel.Replace('\\', '/'), p.RelativePath.Replace('\\', '/'));
        Assert.True(File.Exists(p.FullPath));
    }

    [Fact]
    public async Task AnalyzeSolutionFile_Parses_Slnx_Projects_Including_Nested_And_Filtered()
    {
        using var temp = new TempDir();
        var appDir = Path.Combine(temp.Path, "src", "App");
        var libDir = Path.Combine(temp.Path, "src", "Lib");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(libDir);
        await File.WriteAllTextAsync(Path.Combine(appDir, "App.csproj"), MinimalCsproj());
        await File.WriteAllTextAsync(Path.Combine(libDir, "Lib.csproj"), MinimalCsproj());

        var slnx = """
<Solution>
  <Project Path="src/App/App.csproj" />
  <Folder Name="/Libraries/">
    <Project Path="src/Lib/Lib.csproj" />
  </Folder>
  <Project Path="docs/readme.md" />
</Solution>
""";
        var slnxPath = Path.Combine(temp.Path, "Test.slnx");
        await File.WriteAllTextAsync(slnxPath, slnx);

        var projects = await _service.AnalyzeSolutionFileAsync(slnxPath);

        Assert.Equal(2, projects.Length);
        var app = projects.Single(p => p.Name == "App");
        var lib = projects.Single(p => p.Name == "Lib");
        Assert.EndsWith("src/App/App.csproj", app.RelativePath.Replace('\\', '/'));
        Assert.EndsWith("src/Lib/Lib.csproj", lib.RelativePath.Replace('\\', '/'));
        Assert.True(File.Exists(app.FullPath));
        Assert.True(File.Exists(lib.FullPath));
    }

    [Theory]
    [InlineData("<TargetFrameworks>net10.0;net11.0</TargetFrameworks>", "", new[] { "net10.0", "net11.0" })]
    [InlineData("<TargetFrameworks>$(NetCurrent);net11.0</TargetFrameworks>", "", new[] { "net11.0" })]
    [InlineData("<TargetFrameworks>net10.0;net11.0</TargetFrameworks>", "<TargetFramework>net11.0</TargetFramework>", new[] { "net11.0" })]
    [InlineData("<LangVersion>latest</LangVersion>", "", new[] { "net10.0" })]
    public async Task AnalyzeProjectFile_XmlFallback_ReadsTargetFrameworksFromDirectoryBuildProps(
        string propsProperty, string projectProperty, string[] expected)
    {
        using var temp = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "Directory.Build.props"), $"<Project><PropertyGroup>{propsProperty}</PropertyGroup></Project>");
        var projDir = Path.Combine(temp.Path, "src", "App");
        Directory.CreateDirectory(projDir);
        var projPath = Path.Combine(projDir, "App.csproj");
        await File.WriteAllTextAsync(projPath, $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>{projectProperty}</PropertyGroup></Project>");

        var result = await _service.AnalyzeProjectFileAsync(projPath);

        Assert.Equal(expected, result.TargetFrameworks);
        Assert.Equal(expected[0], result.TargetFramework);
        Assert.Equal(expected.Select(tfm => Path.Combine(projDir, "bin", "Debug", tfm)), result.OutputPaths.Where(p => p.Contains("Debug", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AnalyzeProjectFile_XmlFallback_ReportsFirstOfTargetFrameworks()
    {
        using var temp = new TempDir();
        var projPath = Path.Combine(temp.Path, "Multi.csproj");
        await File.WriteAllTextAsync(projPath, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFrameworks>net11.0;net10.0</TargetFrameworks></PropertyGroup></Project>");

        var result = await _service.AnalyzeProjectFileAsync(projPath);

        Assert.Equal("net11.0", result.TargetFramework);
    }

    [Fact]
    public async Task AnalyzeProjectFile_Parses_Metadata_And_References()
    {
        using var temp = new TempDir();
        var projDir = Path.Combine(temp.Path, "src", "Lib");
        Directory.CreateDirectory(projDir);
        var projPath = Path.Combine(projDir, "Lib.csproj");
        var refProjDir = Path.Combine(temp.Path, "src", "Other");
        Directory.CreateDirectory(refProjDir);
        var refProjRel = Path.Combine("..", "Other", "Other.csproj");
        await File.WriteAllTextAsync(Path.Combine(refProjDir, "Other.csproj"), MinimalCsproj());

        var csproj = string.Format(
            """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net9.0</TargetFramework>
    <OutputType>Library</OutputType>
    <RootNamespace>MyRoot</RootNamespace>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="{0}" />
    <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
  </ItemGroup>
</Project>
""",
            refProjRel.Replace("\\", "/"));
        await File.WriteAllTextAsync(projPath, csproj);

        var result = await _service.AnalyzeProjectFileAsync(projPath);
        Assert.Equal("Lib", result.ProjectName);
        Assert.Equal("net9.0", result.TargetFramework);
        Assert.Contains("net9.0", result.TargetFrameworks);
        Assert.Equal("Library", result.OutputType);
        Assert.Equal("Lib", result.AssemblyName);
        Assert.Equal("MyRoot", result.RootNamespace);
        Assert.Single(result.ProjectReferences);
        Assert.Contains(result.PackageReferences, p => p.Name == "Newtonsoft.Json");
    }

    [Fact]
    public async Task ResolvePackageReferences_Returns_Entry_For_Requested_Package()
    {
        using var temp = new TempDir();
        var projDir = Path.Combine(temp.Path, "src", "Lib");
        Directory.CreateDirectory(projDir);
        var projPath = Path.Combine(projDir, "Lib.csproj");
        var csproj = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net9.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
  </ItemGroup>
</Project>
""";
        await File.WriteAllTextAsync(projPath, csproj);

        var resolved = (await _service.ResolvePackageReferencesAsync(projPath, "Newtonsoft.Json")).Packages;
        Assert.Single(resolved);
        Assert.Equal("Newtonsoft.Json", resolved[0].Name);
        Assert.Equal("13.0.3", resolved[0].Version);
        // IsResolved may be true or false depending on local cache, both acceptable.
        Assert.NotNull(resolved[0].AssemblyPaths);
    }

    [Fact]
    public async Task ResolvePackageReferences_LowercasesVersion_ForCaseSensitiveNuGetCache()
    {
        using var temp = new TempDir();
        using var cache = new TempDir();
        SeedPackage(cache.Path, "PreRelease.Pkg", "1.0.0-beta.1", "net9.0");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var projPath = Path.Combine(temp.Path, "App.csproj");
        await File.WriteAllTextAsync(projPath, """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net9.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="PreRelease.Pkg" Version="1.0.0-Beta.1" />
  </ItemGroup>
</Project>
""");

        var resolved = (await _service.ResolvePackageReferencesAsync(projPath)).Packages;
        var package = Assert.Single(resolved);
        Assert.True(package.IsResolved);
        var assemblyPath = Assert.Single(package.AssemblyPaths);
        Assert.EndsWith(Path.Combine("prerelease.pkg", "1.0.0-beta.1", "lib", "net9.0", "PreRelease.Pkg.dll"), assemblyPath);
    }

    [Theory]
    [InlineData("../../outside", "1.0.0")]
    [InlineData("Some.Pkg", "../../outside")]
    [InlineData("Some/Pkg", "1.0.0")]
    [InlineData("Some.Pkg", "1.0.0/../../outside")]
    [InlineData("Some\\Pkg", "1.0.0")]
    [InlineData("Some.Pkg", "")]
    public async Task ResolvePackageReferences_RejectsPathTraversal_InPackageNameOrVersion(string name, string version)
    {
        using var root = new TempDir();
        var cacheRoot = Path.Combine(root.Path, "cache", "packages");
        Directory.CreateDirectory(cacheRoot);

        // Seed an actual DLL outside cacheRoot so resolution would succeed if traversal were not blocked.
        var outsideLib = Path.Combine(root.Path, "outside", "lib", "net9.0");
        Directory.CreateDirectory(outsideLib);
        await File.WriteAllBytesAsync(Path.Combine(outsideLib, "Evil.dll"), [0x4D, 0x5A]);
        var outsideVersionLib = Path.Combine(root.Path, "outside", "1.0.0", "lib", "net9.0");
        Directory.CreateDirectory(outsideVersionLib);
        await File.WriteAllBytesAsync(Path.Combine(outsideVersionLib, "Evil.dll"), [0x4D, 0x5A]);

        using var _ = new EnvVar("NUGET_PACKAGES", cacheRoot);

        var projPath = Path.Combine(root.Path, "App.csproj");
        await File.WriteAllTextAsync(projPath, $"""
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net9.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="{name}" Version="{version}" />
  </ItemGroup>
</Project>
""");

        var resolved = (await _service.ResolvePackageReferencesAsync(projPath)).Packages;
        var package = Assert.Single(resolved);
        Assert.False(package.IsResolved);
        Assert.Empty(package.AssemblyPaths);
    }

    [Fact]
    public async Task ResolvePackageReferences_RejectsRootedVersionPath()
    {
        using var root = new TempDir();
        var cacheRoot = Path.Combine(root.Path, "cache");
        Directory.CreateDirectory(cacheRoot);
        var externalDir = Path.Combine(root.Path, "external");
        var externalLib = Path.Combine(externalDir, "lib", "net9.0");
        Directory.CreateDirectory(externalLib);
        await File.WriteAllBytesAsync(Path.Combine(externalLib, "Evil.dll"), [0x4D, 0x5A]);

        using var _ = new EnvVar("NUGET_PACKAGES", cacheRoot);

        var projPath = Path.Combine(root.Path, "App.csproj");
        await File.WriteAllTextAsync(projPath, $"""
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net9.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Some.Pkg" Version="{externalDir}" />
  </ItemGroup>
</Project>
""");

        var resolved = (await _service.ResolvePackageReferencesAsync(projPath)).Packages;
        var package = Assert.Single(resolved);
        Assert.False(package.IsResolved);
        Assert.Empty(package.AssemblyPaths);
    }

    [Fact]
    public async Task GetProjectOutputPaths_Computes_Default_And_Custom()
    {
        using var temp = new TempDir();
        var projDir = Path.Combine(temp.Path, "src", "App");
        Directory.CreateDirectory(projDir);
        var projPath = Path.Combine(projDir, "App.csproj");

        var csproj = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net9.0</TargetFramework>
  </PropertyGroup>
</Project>
""";
        await File.WriteAllTextAsync(projPath, csproj);

        var defaults = (await _service.GetProjectOutputPathsAsync(projPath)).Paths;
        Assert.Contains(Path.Combine(projDir, "bin", "Debug", "net9.0"), defaults);
        Assert.Contains(Path.Combine(projDir, "bin", "Release", "net9.0"), defaults);

        var csprojCustom = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net9.0</TargetFramework>
    <OutputPath>out/custom</OutputPath>
  </PropertyGroup>
</Project>
""";
        await File.WriteAllTextAsync(projPath, csprojCustom);
        var custom = (await _service.GetProjectOutputPathsAsync(projPath, "Debug")).Paths;
        Assert.Single(custom);
        Assert.Equal(Path.GetFullPath(Path.Combine(projDir, "out", "custom")), custom[0]);
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_Returns_ExactMatch_When_Version_And_Tfm_Provided()
    {
        using var cache = new TempDir();
        SeedPackage(cache.Path, "Sharp.Events", "41.0.1", "net9.0");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var result = await _service.FindAssemblyInNugetCacheAsync("Sharp.Events", "41.0.1", "net9.0");

        Assert.Null(result.Failure);
        Assert.Equal("41.0.1", result.ResolvedVersion);
        Assert.Equal("net9.0", result.ResolvedTfm);
        Assert.NotNull(result.FoundAssembly);
        Assert.EndsWith(Path.Combine("lib", "net9.0", "Sharp.Events.dll"), result.FoundAssembly);
        Assert.True(File.Exists(result.FoundAssembly));
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_Picks_Highest_Version_When_Omitted()
    {
        using var cache = new TempDir();
        SeedPackage(cache.Path, "Sharp.Events", "41.0.1", "net9.0");
        SeedPackage(cache.Path, "Sharp.Events", "41.2.0", "net9.0");
        SeedPackage(cache.Path, "Sharp.Events", "40.9.5", "net9.0");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var result = await _service.FindAssemblyInNugetCacheAsync("Sharp.Events");

        Assert.Null(result.Failure);
        Assert.Equal("41.2.0", result.ResolvedVersion);
        Assert.Contains("41.2.0", result.AvailableVersions);
        Assert.Contains("41.0.1", result.AvailableVersions);
        Assert.Contains("40.9.5", result.AvailableVersions);
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_Picks_Best_Tfm_When_Omitted()
    {
        using var cache = new TempDir();
        SeedPackage(cache.Path, "Some.Pkg", "1.0.0", "netstandard2.0");
        SeedPackage(cache.Path, "Some.Pkg", "1.0.0", "net8.0");
        SeedPackage(cache.Path, "Some.Pkg", "1.0.0", "net9.0");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var result = await _service.FindAssemblyInNugetCacheAsync("Some.Pkg", "1.0.0");

        Assert.Null(result.Failure);
        Assert.Equal("net9.0", result.ResolvedTfm);
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_Falls_Back_To_Compatible_Tfm()
    {
        using var cache = new TempDir();
        SeedPackage(cache.Path, "Legacy.Pkg", "1.0.0", "netstandard2.0");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var result = await _service.FindAssemblyInNugetCacheAsync("Legacy.Pkg", "1.0.0", "net9.0");

        Assert.Null(result.Failure);
        Assert.Equal("netstandard2.0", result.ResolvedTfm);
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_Reports_PackageNotFound()
    {
        using var cache = new TempDir();
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var result = await _service.FindAssemblyInNugetCacheAsync("Does.Not.Exist");

        Assert.Equal(NugetLookupFailure.PackageNotFound, result.Failure);
        Assert.Null(result.FoundAssembly);
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_Reports_VersionNotFound_With_Available()
    {
        using var cache = new TempDir();
        SeedPackage(cache.Path, "Sharp.Events", "41.0.1", "net9.0");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var result = await _service.FindAssemblyInNugetCacheAsync("Sharp.Events", "99.0.0");

        Assert.Equal(NugetLookupFailure.VersionNotFound, result.Failure);
        Assert.Contains("41.0.1", result.AvailableVersions);
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_Reports_AssemblyNotFound_When_Tfm_Missing()
    {
        using var cache = new TempDir();
        SeedPackage(cache.Path, "Sharp.Events", "41.0.1", "net6.0");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var result = await _service.FindAssemblyInNugetCacheAsync("Sharp.Events", "41.0.1", "net481");

        Assert.Equal(NugetLookupFailure.AssemblyNotFound, result.Failure);
        Assert.Contains("net6.0", result.AvailableTfms);
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_Does_Not_Rank_Net48_Above_Net9()
    {
        using var cache = new TempDir();
        SeedPackage(cache.Path, "Some.Pkg", "1.0.0", "net48");
        SeedPackage(cache.Path, "Some.Pkg", "1.0.0", "net9.0");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var result = await _service.FindAssemblyInNugetCacheAsync("Some.Pkg", "1.0.0");

        Assert.Null(result.Failure);
        Assert.Equal("net9.0", result.ResolvedTfm);
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_Prefers_Stable_Over_PreRelease()
    {
        using var cache = new TempDir();
        SeedPackage(cache.Path, "Some.Pkg", "1.2.3", "net9.0");
        SeedPackage(cache.Path, "Some.Pkg", "1.2.3-preview1", "net9.0");
        SeedPackage(cache.Path, "Some.Pkg", "1.2.4-preview1", "net9.0");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var result = await _service.FindAssemblyInNugetCacheAsync("Some.Pkg");

        Assert.Null(result.Failure);
        Assert.Equal("1.2.3", result.ResolvedVersion);
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("Some/Pkg")]
    [InlineData("Some\\Pkg")]
    [InlineData("/absolute/path")]
    [InlineData("Pkg!Name")]
    public async Task FindAssemblyInNugetCache_Rejects_Invalid_PackageId(string packageId)
    {
        using var cache = new TempDir();
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _service.FindAssemblyInNugetCacheAsync(packageId));
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_Honors_NUGET_PACKAGES_Env_Var()
    {
        using var cache = new TempDir();
        SeedPackage(cache.Path, "EnvVar.Pkg", "2.0.0", "net9.0");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var result = await _service.FindAssemblyInNugetCacheAsync("EnvVar.Pkg");

        Assert.Null(result.Failure);
        Assert.Equal(cache.Path, result.CacheRoot);
        Assert.StartsWith(cache.Path, result.FoundAssembly!);
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_Picks_Highest_PreRelease_When_No_Stable()
    {
        using var cache = new TempDir();
        SeedPackage(cache.Path, "Pre.Pkg", "2.0.0-alpha", "net9.0");
        SeedPackage(cache.Path, "Pre.Pkg", "2.0.0-beta", "net9.0");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var result = await _service.FindAssemblyInNugetCacheAsync("Pre.Pkg");

        Assert.Null(result.Failure);
        Assert.Equal("2.0.0-beta", result.ResolvedVersion);
    }

    [Fact]
    public async Task AnalyzeSolutionFile_WindowsBackslashesInSln_ResolvesFullPathCrossPlatform()
    {
        using var temp = new TempDir();
        var projDir = Path.Combine(temp.Path, "src", "App");
        Directory.CreateDirectory(projDir);
        var expectedProjPath = Path.Combine(projDir, "App.csproj");
        await File.WriteAllTextAsync(expectedProjPath, MinimalCsproj());

        var slnPath = Path.Combine(temp.Path, "Win.sln");
        var sln = "Project(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"App\", \"src\\App\\App.csproj\", \"{D2C1C5A0-9A7F-4B8C-9E7A-111111111111}\"\nEndProject\n";
        await File.WriteAllTextAsync(slnPath, sln);

        var projects = await _service.AnalyzeSolutionFileAsync(slnPath);

        var project = Assert.Single(projects);
        Assert.Equal(Path.GetFullPath(expectedProjPath), project.FullPath);
        Assert.True(File.Exists(project.FullPath));
    }

    [Fact]
    public async Task AnalyzeProjectFile_XmlFallback_NormalizesWindowsBackslashesInReferencesAndOutputPath()
    {
        using var temp = new TempDir();
        var projDir = Path.Combine(temp.Path, "src", "App");
        var otherDir = Path.Combine(temp.Path, "src", "Other");
        Directory.CreateDirectory(projDir);
        Directory.CreateDirectory(otherDir);
        var otherProj = Path.Combine(otherDir, "Other.csproj");
        await File.WriteAllTextAsync(otherProj, MinimalCsproj());

        var projPath = Path.Combine(projDir, "App.csproj");
        await File.WriteAllTextAsync(projPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <OutputPath>out\custom\</OutputPath>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\Other\Other.csproj" />
              </ItemGroup>
            </Project>
            """);

        var result = await _service.AnalyzeProjectFileAsync(projPath);

        var reference = Assert.Single(result.ProjectReferences);
        Assert.Equal("Other", reference.Name);
        Assert.Equal(Path.GetFullPath(otherProj), reference.FullPath);
        Assert.Equal([Path.GetFullPath(Path.Combine(projDir, "out", "custom"))], result.OutputPaths);
    }

    [Fact]
    public async Task AnalyzeProjectFile_BareRelativePath_SucceedsWithoutThrowing()
    {
        var bareFileName = $"sherlock-bare-{Guid.NewGuid():N}.csproj";
        var fullProjectPath = Path.Combine(Environment.CurrentDirectory, bareFileName);
        var projectName = Path.GetFileNameWithoutExtension(bareFileName);
        await File.WriteAllTextAsync(
            fullProjectPath,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");

        try
        {
            var result = await _service.AnalyzeProjectFileAsync(bareFileName);
            var outputs = await _service.GetProjectOutputPathsAsync(bareFileName, "Debug");

            Assert.Equal(projectName, result.ProjectName);
            Assert.Equal("net11.0", result.TargetFramework);
            Assert.Equal(["net11.0"], result.TargetFrameworks);
            Assert.Equal([Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "bin", "Debug", "net11.0"))], outputs.Paths);
        }
        finally
        {
            try { File.Delete(fullProjectPath); } catch { }
        }
    }

    [Fact]
    public async Task AnalyzeProjectFile_XmlFallback_LegacyMsBuild2003Namespace_ParsesPropertiesAndReferences()
    {
        using var temp = new TempDir();
        var projDir = Path.Combine(temp.Path, "src", "Legacy");
        var libDir = Path.Combine(temp.Path, "src", "Lib");
        Directory.CreateDirectory(projDir);
        Directory.CreateDirectory(libDir);
        await File.WriteAllTextAsync(Path.Combine(libDir, "Lib.csproj"), MinimalCsproj());

        var projPath = Path.Combine(projDir, "Legacy.csproj");
        await File.WriteAllTextAsync(projPath, """
            <Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <PropertyGroup>
                <TargetFrameworkVersion>v4.7.2</TargetFrameworkVersion>
                <OutputType>Exe</OutputType>
                <AssemblyName>Legacy.Tool</AssemblyName>
                <RootNamespace>Legacy.Root</RootNamespace>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\Lib\Lib.csproj" />
                <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
              </ItemGroup>
            </Project>
            """);

        var result = await _service.AnalyzeProjectFileAsync(projPath);

        Assert.Equal("net472", result.TargetFramework);
        Assert.Equal(["net472"], result.TargetFrameworks);
        Assert.Equal("Exe", result.OutputType);
        Assert.Equal("Legacy.Tool", result.AssemblyName);
        Assert.Equal("Legacy.Root", result.RootNamespace);
        var projectRef = Assert.Single(result.ProjectReferences);
        Assert.Equal("Lib", projectRef.Name);
        Assert.Equal(Path.GetFullPath(Path.Combine(libDir, "Lib.csproj")), projectRef.FullPath);
        var packageRef = Assert.Single(result.PackageReferences);
        Assert.Equal("Newtonsoft.Json", packageRef.Name);
        Assert.Equal("13.0.3", packageRef.Version);
    }

    [Fact]
    public async Task AnalyzeProjectFile_XmlFallback_HandlesUpdateRemoveAndVersionOverride()
    {
        using var temp = new TempDir();
        var projDir = Path.Combine(temp.Path, "App");
        Directory.CreateDirectory(projDir);
        var projPath = Path.Combine(projDir, "App.csproj");
        await File.WriteAllTextAsync(projPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="AttrOverride.Pkg" Version="1.0.0" VersionOverride="2.0.0" />
                <PackageReference Include="AttrOverride.Pkg" />
                <PackageReference Include="ChildOverride.Pkg">
                  <Version>1.0.0</Version>
                  <VersionOverride>2.5.0</VersionOverride>
                </PackageReference>
                <PackageReference Include="Updated.Pkg" Version="1.0.0" />
                <PackageReference Update="Updated.Pkg" Version="1.5.0" />
                <PackageReference Update="Implicit.Pkg" PrivateAssets="all" />
                <PackageReference Include="Removed.Pkg" Version="1.0.0" />
                <PackageReference Remove="Removed.Pkg" />
                <ProjectReference Include="..\Keep\Keep.csproj" />
                <ProjectReference Update="..\Keep\Keep.csproj" Private="false" />
                <ProjectReference Include="..\Drop\Drop.csproj" />
                <ProjectReference Remove="..\Drop\Drop.csproj" />
              </ItemGroup>
            </Project>
            """);

        var result = await _service.AnalyzeProjectFileAsync(projPath);

        Assert.Equal(
            ["AttrOverride.Pkg@2.0.0", "ChildOverride.Pkg@2.5.0", "Updated.Pkg@1.5.0"],
            result.PackageReferences.Select(p => $"{p.Name}@{p.Version}"));
        var projectRef = Assert.Single(result.ProjectReferences);
        Assert.Equal("Keep", projectRef.Name);
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_LegacyTfms_DoNotOutrankNetCoreAppOrNetStandard()
    {
        using var cache = new TempDir();
        SeedPackage(cache.Path, "Legacy.Mix", "1.0.0", "netcore45");
        SeedPackage(cache.Path, "Legacy.Mix", "1.0.0", "net40-client");
        SeedPackage(cache.Path, "Legacy.Mix", "1.0.0", "netstandard2.1");
        SeedPackage(cache.Path, "Legacy.Mix", "1.0.0", "netcoreapp3.1");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var result = await _service.FindAssemblyInNugetCacheAsync("Legacy.Mix", "1.0.0");

        Assert.Null(result.Failure);
        Assert.Equal("netcoreapp3.1", result.ResolvedTfm);
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_OsSpecificTfm_DoesNotOutrankPlatformNeutral()
    {
        using var cache = new TempDir();
        SeedPackage(cache.Path, "Platform.Pkg", "1.0.0", "net8.0");
        SeedPackage(cache.Path, "Platform.Pkg", "1.0.0", "net9.0-android");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var best = await _service.FindAssemblyInNugetCacheAsync("Platform.Pkg", "1.0.0");
        var forNet9 = await _service.FindAssemblyInNugetCacheAsync("Platform.Pkg", "1.0.0", "net9.0");
        var forAndroid = await _service.FindAssemblyInNugetCacheAsync("Platform.Pkg", "1.0.0", "net9.0-android");

        Assert.Equal("net8.0", best.ResolvedTfm);
        Assert.Equal("net8.0", forNet9.ResolvedTfm);
        Assert.Equal("net9.0-android", forAndroid.ResolvedTfm);
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_DownLevelNetTfmAndNet48NetStandardCompatibility()
    {
        using var cache = new TempDir();
        SeedPackage(cache.Path, "Compat.Pkg", "1.0.0", "net8.0");
        SeedPackage(cache.Path, "Compat.Pkg", "1.0.0", "netstandard2.1");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var forNet10 = await _service.FindAssemblyInNugetCacheAsync("Compat.Pkg", "1.0.0", "net10.0");
        var forNet10Upper = await _service.FindAssemblyInNugetCacheAsync("Compat.Pkg", "1.0.0", "NET10.0");
        var forNet48 = await _service.FindAssemblyInNugetCacheAsync("Compat.Pkg", "1.0.0", "net48");

        Assert.Equal("net8.0", forNet10.ResolvedTfm);
        Assert.Equal("net8.0", forNet10Upper.ResolvedTfm);
        Assert.Equal(NugetLookupFailure.AssemblyNotFound, forNet48.Failure);
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_SemVerPrereleaseAndBuildMetadata_PicksHighest()
    {
        using var cache = new TempDir();
        SeedPackage(cache.Path, "PreOrder.Pkg", "1.0.0-preview.2", "net10.0");
        SeedPackage(cache.Path, "PreOrder.Pkg", "1.0.0-preview.10", "net10.0");
        SeedPackage(cache.Path, "Meta.Pkg", "9.0.0", "net10.0");
        SeedPackage(cache.Path, "Meta.Pkg", "10.0.0+abc-def", "net10.0");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var preResult = await _service.FindAssemblyInNugetCacheAsync("PreOrder.Pkg");
        var metaResult = await _service.FindAssemblyInNugetCacheAsync("Meta.Pkg");

        Assert.Equal("1.0.0-preview.10", preResult.ResolvedVersion);
        Assert.Equal("10.0.0+abc-def", metaResult.ResolvedVersion);
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_ReferenceOnlyPackage_ResolvesFromRefDirectory()
    {
        using var cache = new TempDir();
        var refTfmDir = Path.Combine(cache.Path, "refonly.pkg", "1.0.0", "ref", "net10.0");
        Directory.CreateDirectory(refTfmDir);
        await File.WriteAllBytesAsync(Path.Combine(refTfmDir, "RefOnly.Pkg.dll"), [0x4D, 0x5A]);
        var libPlaceholderDir = Path.Combine(cache.Path, "refonly.pkg", "1.0.0", "lib", "net10.0");
        Directory.CreateDirectory(libPlaceholderDir);
        await File.WriteAllTextAsync(Path.Combine(libPlaceholderDir, "_._"), "");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var result = await _service.FindAssemblyInNugetCacheAsync("RefOnly.Pkg", "1.0.0");

        Assert.Null(result.Failure);
        Assert.Equal("net10.0", result.ResolvedTfm);
        Assert.EndsWith(Path.Combine("ref", "net10.0", "RefOnly.Pkg.dll"), result.FoundAssembly);
    }

    [Fact]
    public async Task FindAssemblyInNugetCache_PrefersLibOverRef_WhenBothExistForSameTfm()
    {
        using var cache = new TempDir();
        SeedPackage(cache.Path, "Dual.Pkg", "1.0.0", "net10.0");
        var refTfmDir = Path.Combine(cache.Path, "dual.pkg", "1.0.0", "ref", "net10.0");
        Directory.CreateDirectory(refTfmDir);
        await File.WriteAllBytesAsync(Path.Combine(refTfmDir, "Dual.Pkg.dll"), [0x4D, 0x5A]);
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var result = await _service.FindAssemblyInNugetCacheAsync("Dual.Pkg", "1.0.0", "net10.0");

        Assert.Null(result.Failure);
        Assert.EndsWith(Path.Combine("lib", "net10.0", "Dual.Pkg.dll"), result.FoundAssembly);
    }

    [Fact]
    public async Task ResolvePackageReferences_UsesProperTfmCompatibility()
    {
        using var temp = new TempDir();
        using var cache = new TempDir();
        SeedPackage(cache.Path, "DownLevel.Pkg", "1.0.0", "net8.0");
        SeedPackage(cache.Path, "Std21.Pkg", "1.0.0", "netstandard2.1");
        using var _ = new EnvVar("NUGET_PACKAGES", cache.Path);

        var net10Proj = Path.Combine(temp.Path, "Modern.csproj");
        await File.WriteAllTextAsync(net10Proj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="DownLevel.Pkg" Version="1.0.0" /></ItemGroup>
            </Project>
            """);

        var net48Proj = Path.Combine(temp.Path, "Desktop.csproj");
        await File.WriteAllTextAsync(net48Proj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="Std21.Pkg" Version="1.0.0" /></ItemGroup>
            </Project>
            """);

        var modernResolved = Assert.Single((await _service.ResolvePackageReferencesAsync(net10Proj)).Packages);
        var desktopResolved = Assert.Single((await _service.ResolvePackageReferencesAsync(net48Proj)).Packages);

        Assert.True(modernResolved.IsResolved);
        Assert.Contains(modernResolved.AssemblyPaths, p => p.EndsWith(Path.Combine("lib", "net8.0", "DownLevel.Pkg.dll"), StringComparison.OrdinalIgnoreCase));
        Assert.False(desktopResolved.IsResolved);
        Assert.Empty(desktopResolved.AssemblyPaths);
    }

    private static void SeedPackage(string cacheRoot, string packageId, string version, string tfm)
    {
        var tfmDir = Path.Combine(cacheRoot, packageId.ToLowerInvariant(), version, "lib", tfm);
        Directory.CreateDirectory(tfmDir);
        File.WriteAllBytes(Path.Combine(tfmDir, packageId + ".dll"), new byte[] { 0x4D, 0x5A });
    }

    [Fact]
    public async Task FindDepsJson_Parses_TargetsAndLibraries_When_File_Exists()
    {
        using var temp = new TempDir();
        var projDir = Path.Combine(temp.Path, "proj");
        Directory.CreateDirectory(projDir);
        var projPath = Path.Combine(projDir, "App.csproj");
        await File.WriteAllTextAsync(projPath, MinimalCsproj());

        var outDir = Path.Combine(projDir, "bin", "Debug", "net9.0");
        Directory.CreateDirectory(outDir);
        var depsPath = Path.Combine(outDir, "App.deps.json");
        var depsJson = """
            {
              "runtimeTarget": { "name": ".NETCoreApp,Version=v9.0", "signature": "" },
              "targets": {
                ".NETCoreApp,Version=v9.0": {
                  "App/1.0.0": {
                    "dependencies": {
                      "Newtonsoft.Json": "13.0.3",
                      "Native.Pkg": "2.0.0"
                    },
                    "runtime": {
                      "App.dll": {}
                    }
                  },
                  "Newtonsoft.Json/13.0.3": {
                    "runtime": {
                      "lib/netstandard2.0/Newtonsoft.Json.dll": {
                        "assemblyVersion": "13.0.0.0",
                        "fileVersion": "13.0.3.27908"
                      }
                    }
                  },
                  "Native.Pkg/2.0.0": {
                    "runtime": {
                      "lib/net9.0/_._": {}
                    },
                    "runtimeTargets": {
                      "runtimes/linux-x64/lib/net9.0/Native.Pkg.dll": {
                        "rid": "linux-x64",
                        "assetType": "runtime"
                      },
                      "runtimes/linux-x64/native/libnative.so": {
                        "rid": "linux-x64",
                        "assetType": "native"
                      }
                    }
                  },
                  "Meta.Pkg/1.0.0": {
                    "runtime": {
                      "lib/net9.0/_._": {}
                    }
                  }
                }
              },
              "libraries": {
                "App/1.0.0": { "type": "project", "serviceable": false, "sha512": "" },
                "Newtonsoft.Json/13.0.3": { "type": "package", "serviceable": true, "path": "newtonsoft.json/13.0.3" },
                "Native.Pkg/2.0.0": { "type": "package" },
                "Meta.Pkg/1.0.0": { "type": "package" }
              }
            }
            """;
        await File.WriteAllTextAsync(depsPath, depsJson);

        var deps = await _service.FindDepsJsonFilesAsync(projPath, "Debug");

        var app = Assert.Single(deps, d => d.Name == "App");
        Assert.Equal("1.0.0", app.Version);
        Assert.Equal("project", app.Type);
        Assert.Equal("App.dll", app.AssemblyPath);
        Assert.Equal(["Newtonsoft.Json/13.0.3", "Native.Pkg/2.0.0"], app.Dependencies);
        Assert.Equal(["net9.0"], app.TargetFrameworks!);

        var jsonNet = Assert.Single(deps, d => d.Name == "Newtonsoft.Json");
        Assert.Equal("13.0.3", jsonNet.Version);
        Assert.Equal("package", jsonNet.Type);
        Assert.Equal("lib/netstandard2.0/Newtonsoft.Json.dll", jsonNet.AssemblyPath);
        Assert.Empty(jsonNet.Dependencies);
        Assert.Equal(["net9.0"], jsonNet.TargetFrameworks!);

        var nativePkg = Assert.Single(deps, d => d.Name == "Native.Pkg");
        Assert.Equal("package", nativePkg.Type);
        Assert.Equal("runtimes/linux-x64/lib/net9.0/Native.Pkg.dll", nativePkg.AssemblyPath);
        Assert.Equal(["net9.0"], nativePkg.TargetFrameworks!);

        var metaPkg = Assert.Single(deps, d => d.Name == "Meta.Pkg");
        Assert.Equal(string.Empty, metaPkg.AssemblyPath);
    }

    [Fact]
    public async Task FindDepsJson_CustomAssemblyNameInCsproj_ResolvesCustomDepsFile()
    {
        using var temp = new TempDir();
        var projDir = Path.Combine(temp.Path, "proj");
        Directory.CreateDirectory(projDir);
        var projPath = Path.Combine(projDir, "App.csproj");
        await File.WriteAllTextAsync(projPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AssemblyName>Custom.Product.App</AssemblyName>
              </PropertyGroup>
            </Project>
            """);

        var outDir = Path.Combine(projDir, "bin", "Debug", "net10.0");
        Directory.CreateDirectory(outDir);
        await File.WriteAllTextAsync(Path.Combine(outDir, "Custom.Product.App.deps.json"), """
            {
              "runtimeTarget": { "name": ".NETCoreApp,Version=v10.0" },
              "targets": {
                ".NETCoreApp,Version=v10.0": {
                  "Custom.Product.App/1.0.0": {
                    "runtime": { "Custom.Product.App.dll": {} }
                  }
                }
              },
              "libraries": {
                "Custom.Product.App/1.0.0": { "type": "project", "serviceable": false }
              }
            }
            """);

        var deps = await _service.FindDepsJsonFilesAsync(projPath, "Debug");

        var dep = Assert.Single(deps);
        Assert.Equal("Custom.Product.App", dep.Name);
        Assert.Equal("Custom.Product.App.dll", dep.AssemblyPath);
    }

    [Fact]
    public async Task FindDepsJson_FallbackDiscovery_FindsDepsFileWhenAssemblyNameUsesMsBuildProperty()
    {
        using var temp = new TempDir();
        var projDir = Path.Combine(temp.Path, "proj");
        Directory.CreateDirectory(projDir);
        var projPath = Path.Combine(projDir, "App.csproj");
        await File.WriteAllTextAsync(projPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AssemblyName>$(MSBuildProjectName).Dynamic</AssemblyName>
              </PropertyGroup>
            </Project>
            """);

        var outDir = Path.Combine(projDir, "bin", "Debug", "net10.0");
        Directory.CreateDirectory(outDir);
        await File.WriteAllTextAsync(Path.Combine(outDir, "App.Dynamic.deps.json"), """
            {
              "runtimeTarget": { "name": ".NETCoreApp,Version=v10.0" },
              "targets": {
                ".NETCoreApp,Version=v10.0": {
                  "App.Dynamic/1.0.0": { "runtime": { "App.Dynamic.dll": {} } }
                }
              },
              "libraries": {
                "App.Dynamic/1.0.0": { "type": "project" }
              }
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(outDir, "testhost.deps.json"), """
            {
              "runtimeTarget": { "name": ".NETCoreApp,Version=v10.0" },
              "targets": {
                ".NETCoreApp,Version=v10.0": {
                  "testhost/1.0.0": { "runtime": { "testhost.dll": {} } }
                }
              },
              "libraries": {
                "testhost/1.0.0": { "type": "package" }
              }
            }
            """);

        var deps = await _service.FindDepsJsonFilesAsync(projPath, "Debug");

        var dep = Assert.Single(deps);
        Assert.Equal("App.Dynamic", dep.Name);
    }

    [Fact]
    public async Task FindDepsJson_MultiTfm_DeduplicatesSharedAndTagsTargetFrameworks()
    {
        using var temp = new TempDir();
        var projDir = Path.Combine(temp.Path, "proj");
        Directory.CreateDirectory(projDir);
        var projPath = Path.Combine(projDir, "App.csproj");
        await File.WriteAllTextAsync(projPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
              </PropertyGroup>
            </Project>
            """);

        var net10Dir = Path.Combine(projDir, "bin", "Debug", "net10.0");
        var net11Dir = Path.Combine(projDir, "bin", "Debug", "net11.0");
        Directory.CreateDirectory(net10Dir);
        Directory.CreateDirectory(net11Dir);

        await File.WriteAllTextAsync(Path.Combine(net10Dir, "App.deps.json"), """
            {
              "runtimeTarget": { "name": ".NETCoreApp,Version=v10.0" },
              "targets": {
                ".NETCoreApp,Version=v10.0": {
                  "App/1.0.0": {
                    "dependencies": { "Shared.Pkg": "1.0.0", "Net10.Only": "1.0.0" },
                    "runtime": { "App.dll": {} }
                  },
                  "Shared.Pkg/1.0.0": {
                    "runtime": { "lib/netstandard2.0/Shared.Pkg.dll": {} }
                  },
                  "Net10.Only/1.0.0": {
                    "runtime": { "lib/net10.0/Net10.Only.dll": {} }
                  }
                }
              },
              "libraries": {
                "App/1.0.0": { "type": "project" },
                "Shared.Pkg/1.0.0": { "type": "package" },
                "Net10.Only/1.0.0": { "type": "package" }
              }
            }
            """);

        await File.WriteAllTextAsync(Path.Combine(net11Dir, "App.deps.json"), """
            {
              "runtimeTarget": { "name": ".NETCoreApp,Version=v11.0" },
              "targets": {
                ".NETCoreApp,Version=v11.0": {
                  "App/1.0.0": {
                    "dependencies": { "Shared.Pkg": "1.0.0", "Net11.Only": "2.0.0" },
                    "runtime": { "App.dll": {} }
                  },
                  "Shared.Pkg/1.0.0": {
                    "runtime": { "lib/netstandard2.0/Shared.Pkg.dll": {} }
                  },
                  "Net11.Only/2.0.0": {
                    "runtime": { "lib/net11.0/Net11.Only.dll": {} }
                  }
                }
              },
              "libraries": {
                "App/1.0.0": { "type": "project" },
                "Shared.Pkg/1.0.0": { "type": "package" },
                "Net11.Only/2.0.0": { "type": "package" }
              }
            }
            """);

        var deps = await _service.FindDepsJsonFilesAsync(projPath, "Debug");

        var shared = Assert.Single(deps, d => d.Name == "Shared.Pkg");
        Assert.Equal(["net10.0", "net11.0"], shared.TargetFrameworks!);

        var net10Only = Assert.Single(deps, d => d.Name == "Net10.Only");
        Assert.Equal(["net10.0"], net10Only.TargetFrameworks!);

        var net11Only = Assert.Single(deps, d => d.Name == "Net11.Only");
        Assert.Equal(["net11.0"], net11Only.TargetFrameworks!);

        var appEntries = deps.Where(d => d.Name == "App").ToArray();
        Assert.Equal(2, appEntries.Length);
        Assert.Contains(appEntries, d => d.TargetFrameworks is ["net10.0"] && d.Dependencies.Contains("Net10.Only/1.0.0"));
        Assert.Contains(appEntries, d => d.TargetFrameworks is ["net11.0"] && d.Dependencies.Contains("Net11.Only/2.0.0"));
    }

    [Fact]
    public async Task FindDepsJson_MalformedJson_LogsWarningAndDoesNotWriteToStdout()
    {
        using var temp = new TempDir();
        var projDir = Path.Combine(temp.Path, "proj");
        Directory.CreateDirectory(projDir);
        var projPath = Path.Combine(projDir, "App.csproj");
        await File.WriteAllTextAsync(projPath, MinimalCsproj());

        var outDir = Path.Combine(projDir, "bin", "Debug", "net9.0");
        Directory.CreateDirectory(outDir);
        var depsPath = Path.Combine(outDir, "App.deps.json");
        await File.WriteAllTextAsync(depsPath, "{ not valid json");

        var logger = new RecordingLogger<ProjectAnalysisService>();
        var service = new ProjectAnalysisService(logger: logger);

        var originalOut = Console.Out;
        using var stdout = new StringWriter();
        Console.SetOut(stdout);
        try
        {
            var deps = await service.FindDepsJsonFilesAsync(projPath, "Debug");
            Assert.Empty(deps);
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        var written = stdout.ToString();
        Assert.DoesNotContain("deps.json", written, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Error parsing", written, StringComparison.OrdinalIgnoreCase);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains(depsPath, entry.Message);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"runtimeTarget": 123, "targets": "bad", "libraries": []}""")]
    [InlineData("""{"runtimeTarget": {"name": 42}, "targets": {".NETCoreApp,Version=v9.0": {"Pkg/1.0.0": {"runtime": "bad", "dependencies": ["a"]}}}, "libraries": {"Pkg/1.0.0": {"type": 999, "serviceable": "yes"}}}""")]
    public async Task FindDepsJson_UnexpectedJsonValueKinds_DoesNotThrow(string json)
    {
        using var temp = new TempDir();
        var projDir = Path.Combine(temp.Path, "proj");
        Directory.CreateDirectory(projDir);
        var projPath = Path.Combine(projDir, "App.csproj");
        await File.WriteAllTextAsync(projPath, MinimalCsproj());

        var outDir = Path.Combine(projDir, "bin", "Debug", "net9.0");
        Directory.CreateDirectory(outDir);
        await File.WriteAllTextAsync(Path.Combine(outDir, "App.deps.json"), json);

        var logger = new RecordingLogger<ProjectAnalysisService>();
        var service = new ProjectAnalysisService(logger: logger);

        var deps = await service.FindDepsJsonFilesAsync(projPath, "Debug");

        Assert.NotNull(deps);
        if (json.Contains("Pkg/1.0.0"))
        {
            var pkg = Assert.Single(deps);
            Assert.Equal("Pkg", pkg.Name);
            Assert.Equal("1.0.0", pkg.Version);
            Assert.Equal("unknown", pkg.Type);
            Assert.Equal(string.Empty, pkg.AssemblyPath);
            Assert.Empty(pkg.Dependencies);
        }
    }

    private static string MinimalCsproj() => """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net9.0</TargetFramework>
  </PropertyGroup>
</Project>
""";
}

internal sealed class TempDir : IDisposable
{
    public string Path { get; }
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sherlock-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch { }
    }
}

internal sealed class EnvVar : IDisposable
{
    private readonly string _name;
    private readonly string? _previous;
    public EnvVar(string name, string? value)
    {
        _name = name;
        _previous = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }
    public void Dispose() => Environment.SetEnvironmentVariable(_name, _previous);
}

internal sealed class RecordingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Add((logLevel, formatter(state, exception), exception));
}

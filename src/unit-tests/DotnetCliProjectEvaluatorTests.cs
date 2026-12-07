using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Contracts.ProjectAnalysis;
using Sherlock.MCP.Runtime.ProjectEvaluation;

namespace Sherlock.MCP.Tests;

public class DotnetCliProjectEvaluatorTests
{
    private static readonly IReadOnlyDictionary<string, string> NoGlobalProperties = new Dictionary<string, string>();

    [Fact]
    public void Parse_ReadsPropertiesAndItemMetadata()
    {
        var result = DotnetCliProjectEvaluator.Parse("""
            {
              "Properties": { "TargetFrameworks": "net8.0;net10.0", "AssemblyName": "App" },
              "Items": {
                "PackageReference": [ { "Identity": "Newtonsoft.Json", "Version": "13.0.3", "FullPath": "/x" } ],
                "ProjectReference": []
              }
            }
            """);

        Assert.True(result.Success);
        Assert.Equal("net8.0;net10.0", result.GetProperty("targetframeworks"));
        var package = Assert.Single(result.GetItems("PackageReference"));
        Assert.Equal("Newtonsoft.Json", package.Identity);
        Assert.Equal("13.0.3", package.GetMetadata("version"));
        Assert.Empty(result.GetItems("ProjectReference"));
        Assert.Empty(result.GetItems("PackageVersion"));
    }

    [Fact]
    public void Parse_SkipsLeadingNoiseAndTreatsEmptyPropertiesAsMissing()
    {
        var result = DotnetCliProjectEvaluator.Parse("Some banner\n{ \"Properties\": { \"TargetFramework\": \"\" } }");

        Assert.True(result.Success);
        Assert.Null(result.GetProperty("TargetFramework"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("net8.0")]
    [InlineData("{ not json")]
    public void Parse_UnreadableOutput_Fails(string output)
    {
        var result = DotnetCliProjectEvaluator.Parse(output);

        Assert.False(result.Success);
        Assert.NotNull(result.FailureReason);
    }

    [Fact]
    public async Task EvaluateAsync_NoDotnet_ReportsSdkNotFound()
    {
        var evaluator = new DotnetCliProjectEvaluator(locateDotnet: () => null);

        var result = await evaluator.EvaluateAsync("/nowhere/App.csproj", NoGlobalProperties, ["TargetFramework"], []);

        Assert.False(result.Success);
        Assert.Equal(DotnetCliProjectEvaluator.SdkNotFoundReason, result.FailureReason);
    }

    [Fact]
    public async Task EvaluateAsync_CancelledToken_Throws()
    {
        var evaluator = new DotnetCliProjectEvaluator();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            evaluator.EvaluateAsync("/nowhere/App.csproj", NoGlobalProperties, ["TargetFramework"], [], cancelled.Token));
    }

    [Fact]
    public async Task EvaluateAsync_MissingProject_FailsWithMsBuildError()
    {
        using var temp = new TempDir();

        var result = await new DotnetCliProjectEvaluator().EvaluateAsync(
            Path.Combine(temp.Path, "Missing.csproj"), NoGlobalProperties, ["TargetFramework"], []);

        Assert.False(result.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.FailureReason));
    }

    [Theory]
    [InlineData("Debug;CustomBeforeMicrosoftCommonProps=/tmp/evil.props")]
    [InlineData("Debug,CustomBeforeMicrosoftCommonProps=/tmp/evil.props")]
    [InlineData("Debug=Release")]
    [InlineData("Debug\nCustomBeforeMicrosoftCommonProps=/tmp/evil.props")]
    [InlineData("Debug\r\nCustomBeforeMicrosoftCommonProps=/tmp/evil.props")]
    [InlineData("Debug\0Injected")]
    [InlineData("Debug\" ;Injected=1")]
    public async Task EvaluateAsync_InvalidGlobalPropertyValue_ThrowsArgumentException(string value)
    {
        var evaluator = new DotnetCliProjectEvaluator(locateDotnet: () => throw new InvalidOperationException("should not locate dotnet"));
        var globalProperties = new Dictionary<string, string> { ["Configuration"] = value };

        await Assert.ThrowsAsync<ArgumentException>(() =>
            evaluator.EvaluateAsync("/nowhere/App.csproj", globalProperties, ["TargetDir"], []));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1Invalid")]
    [InlineData("Config;Evil")]
    [InlineData("Config=Evil")]
    [InlineData("Config\nEvil")]
    public async Task EvaluateAsync_InvalidGlobalPropertyName_ThrowsArgumentException(string name)
    {
        var evaluator = new DotnetCliProjectEvaluator(locateDotnet: () => throw new InvalidOperationException("should not locate dotnet"));
        var globalProperties = new Dictionary<string, string> { [name] = "Debug" };

        await Assert.ThrowsAsync<ArgumentException>(() =>
            evaluator.EvaluateAsync("/nowhere/App.csproj", globalProperties, ["TargetDir"], []));
    }

    [Fact]
    public void BuildStartInfo_ValidGlobalProperties_BuildsPropertyArguments()
    {
        var globalProperties = new Dictionary<string, string>
        {
            ["Configuration"] = "Release_x64",
            ["TargetFramework"] = "net10.0-windows10.0.19041.0"
        };

        var startInfo = DotnetCliProjectEvaluator.BuildStartInfo(
            "dotnet",
            "/tmp/App.csproj",
            globalProperties,
            ["TargetDir", "TargetPath"],
            []);

        Assert.Contains("-property:Configuration=Release_x64", startInfo.ArgumentList);
        Assert.Contains("-property:TargetFramework=net10.0-windows10.0.19041.0", startInfo.ArgumentList);
    }

    [Fact]
    public async Task AnalyzeProject_WithRealSdk_HonoursDirectoryBuildPropsAndCentralPackageManagement()
    {
        using var temp = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "Directory.Build.props"), """
            <Project>
              <PropertyGroup>
                <TargetFrameworks>net8.0;netstandard2.0</TargetFrameworks>
                <AssemblyName>Evaluated.App</AssemblyName>
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "Directory.Packages.props"), """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Newtonsoft.Json" Version="13.0.3" />
              </ItemGroup>
            </Project>
            """);
        var projectDirectory = Path.Combine(temp.Path, "src", "App");
        Directory.CreateDirectory(projectDirectory);
        var projectPath = Path.Combine(projectDirectory, "App.csproj");
        await File.WriteAllTextAsync(projectPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Newtonsoft.Json" />
                <ProjectReference Include="../Lib/Lib.csproj" />
              </ItemGroup>
            </Project>
            """);
        var service = new ProjectAnalysisService(new RuntimeOptions { ProjectEvaluation = ProjectEvaluationMode.Auto }, new DotnetCliProjectEvaluator());

        var result = await service.AnalyzeProjectFileAsync(projectPath);

        Assert.Equal(ProjectEvaluationInfo.MsBuild, result.Evaluation);
        Assert.Equal("Evaluated.App", result.AssemblyName);
        Assert.Equal(["net8.0", "netstandard2.0"], result.TargetFrameworks);
        var package = Assert.Single(result.PackageReferences);
        Assert.Equal("Newtonsoft.Json", package.Name);
        Assert.Equal("13.0.3", package.Version);
        var reference = Assert.Single(result.ProjectReferences);
        Assert.Equal("Lib", reference.Name);
        Assert.EndsWith(Path.Combine("src", "Lib", "Lib.csproj"), reference.FullPath);
        Assert.Equal(4, result.OutputPaths.Length);
        Assert.Contains(result.OutputPaths, path => path.EndsWith(Path.Combine("src", "App", "bin", "Release", "netstandard2.0"), StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_HandlesPreJsonBracesUnrelatedJsonAndTrailingText()
    {
        var withGuidAndTrailing = """
            Building project {FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}...
            {"banner": "ignore me"}
            {
              "Properties": { "TargetFramework": "net10.0", "AssemblyName": "Demo" }
            }
            Build succeeded with 0 warnings.
            """;

        var result = DotnetCliProjectEvaluator.Parse(withGuidAndTrailing);

        Assert.True(result.Success);
        Assert.Equal("net10.0", result.GetProperty("TargetFramework"));
        Assert.Equal("Demo", result.GetProperty("AssemblyName"));
    }

    [Fact]
    public void Parse_JsonWithoutPropertiesOrItems_Fails()
    {
        var result = DotnetCliProjectEvaluator.Parse("{\"unrelated\": 123}");

        Assert.False(result.Success);
        Assert.NotNull(result.FailureReason);
    }

    [Fact]
    public void BuildStartInfo_SingleMsBuildProjectFullPath_DoesNotDuplicateSentinel()
    {
        var startInfo = DotnetCliProjectEvaluator.BuildStartInfo(
            "dotnet",
            "/tmp/App.csproj",
            NoGlobalProperties,
            ["MSBuildProjectFullPath"],
            []);

        var getProperties = startInfo.ArgumentList
            .Where(a => a.StartsWith("-getProperty:", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(2, getProperties.Length);
        Assert.Equal(2, getProperties.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains("-getProperty:MSBuildProjectFullPath", getProperties);
        Assert.Contains("-getProperty:MSBuildProjectName", getProperties);
    }

    [Fact]
    public void BuildStartInfo_EmptyPropertiesAndItems_AppendsTwoSentinelsForJsonOutput()
    {
        var startInfo = DotnetCliProjectEvaluator.BuildStartInfo(
            "dotnet",
            "/tmp/App.csproj",
            NoGlobalProperties,
            [],
            []);

        var getProperties = startInfo.ArgumentList
            .Where(a => a.StartsWith("-getProperty:", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(2, getProperties.Length);
        Assert.Contains("-getProperty:MSBuildProjectFullPath", getProperties);
        Assert.Contains("-getProperty:MSBuildProjectName", getProperties);
    }

    [Fact]
    public async Task EvaluateAsync_NonMissingExecutableStartFailure_ReportsActualErrorInsteadOfSdkNotFound()
    {
        using var temp = new TempDir();
        var nonExecutable = Path.Combine(temp.Path, "not-executable-dotnet");
        await File.WriteAllTextAsync(nonExecutable, "not a binary");
        var projPath = Path.Combine(temp.Path, "App.csproj");
        await File.WriteAllTextAsync(projPath, "<Project />");

        using var evaluator = new DotnetCliProjectEvaluator(locateDotnet: () => nonExecutable);
        var result = await evaluator.EvaluateAsync(projPath, NoGlobalProperties, ["TargetFramework"], []);

        Assert.False(result.Success);
        Assert.NotEqual(DotnetCliProjectEvaluator.SdkNotFoundReason, result.FailureReason);
        Assert.StartsWith("Failed to start dotnet msbuild:", result.FailureReason);
    }

    [Fact]
    public async Task EvaluateAsync_Timeout_KillsProcessAndReturnsTimeoutFailure()
    {
        if (OperatingSystem.IsWindows())
            return;

        var sleepPath = File.Exists("/bin/sleep") ? "/bin/sleep" : "/usr/bin/sleep";
        if (!File.Exists(sleepPath))
            return;

        using var temp = new TempDir();
        var scriptPath = Path.Combine(temp.Path, "slow-dotnet.sh");
        await File.WriteAllTextAsync(scriptPath, "#!/bin/sh\necho starting\nexec sleep 30\n");
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var projPath = Path.Combine(temp.Path, "App.csproj");
        await File.WriteAllTextAsync(projPath, "<Project />");

        using var evaluator = new DotnetCliProjectEvaluator(timeout: TimeSpan.FromMilliseconds(200), locateDotnet: () => scriptPath);
        var result = await evaluator.EvaluateAsync(projPath, NoGlobalProperties, ["TargetFramework"], []);

        Assert.False(result.Success);
        Assert.Contains("timed out", result.FailureReason, StringComparison.OrdinalIgnoreCase);
    }
}

[Collection(nameof(EnvVarCollection))]
public class DotnetCliProjectEvaluatorCacheTests
{
    [Fact]
    public void LocateDotnet_CachesResolvedPathUntilCacheResetOrEnvChange()
    {
        using var temp = new TempDir();
        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var fakeDotnet = Path.Combine(temp.Path, executable);
        File.WriteAllText(fakeDotnet, "");

        using var _host = new EnvVar("DOTNET_HOST_PATH", fakeDotnet);
        DotnetCliProjectEvaluator.ResetDotnetLocationCache();
        try
        {
            var first = DotnetCliProjectEvaluator.LocateDotnet();
            Assert.Equal(fakeDotnet, first);

            File.Delete(fakeDotnet);

            var cached = DotnetCliProjectEvaluator.LocateDotnet();
            Assert.Equal(fakeDotnet, cached);

            DotnetCliProjectEvaluator.ResetDotnetLocationCache();
            var afterReset = DotnetCliProjectEvaluator.LocateDotnet();
            Assert.NotEqual(fakeDotnet, afterReset);
        }
        finally
        {
            DotnetCliProjectEvaluator.ResetDotnetLocationCache();
        }
    }
}

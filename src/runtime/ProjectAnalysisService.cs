using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Sherlock.MCP.Runtime.Contracts.ProjectAnalysis;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.ProjectAssets;
using Sherlock.MCP.Runtime.ProjectEvaluation;

namespace Sherlock.MCP.Runtime;

public class ProjectAnalysisService : IProjectAnalysisService
{
    private const string DefaultTargetFramework = "net10.0";
    internal const int DefaultMaxConcurrentEvaluations = 4;

    private static readonly Regex SolutionProjectRegex = new(
        @"Project\(""\{(?<TypeGuid>[A-F0-9\-]+)\}""\)\s*=\s*""(?<Name>[^""]+)""\s*,\s*""(?<Path>[^""]+)""\s*,\s*""\{(?<Guid>[A-F0-9\-]+)\}""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );
    private static readonly string[] SupportedProjectExtensions = { ".csproj", ".vbproj", ".fsproj" };
    private static readonly IReadOnlyDictionary<string, string> NoGlobalProperties = new Dictionary<string, string>();
    private static readonly string[] ProjectProperties = ["AssemblyName", "RootNamespace", "OutputType", "TargetFramework", "TargetFrameworks"];
    private static readonly string[] ProjectItems = ["PackageReference", "PackageVersion", "ProjectReference"];
    private static readonly string[] FrameworkProperties = ["AssemblyName", "TargetFramework", "TargetFrameworks"];
    private static readonly string[] OutputProperties = ["TargetDir", "TargetPath", "AssemblyName"];

    private static readonly Action<ILogger, string, JsonValueKind, Exception?> LogInvalidDepsJsonRoot =
        LoggerMessage.Define<string, JsonValueKind>(
            LogLevel.Warning,
            new EventId(1, nameof(LogInvalidDepsJsonRoot)),
            "Skipping deps.json file '{DepsJsonPath}': expected JSON object root but found {ValueKind}.");
    private static readonly Action<ILogger, string, Exception?> LogDepsJsonParseFailure =
        LoggerMessage.Define<string>(
            LogLevel.Warning,
            new EventId(2, nameof(LogDepsJsonParseFailure)),
            "Failed to parse deps.json file '{DepsJsonPath}'.");

    private readonly RuntimeOptions? _options;
    private readonly IProjectEvaluator? _evaluator;
    private readonly ILogger<ProjectAnalysisService> _logger;

    public ProjectAnalysisService(
        RuntimeOptions? options = null,
        IProjectEvaluator? evaluator = null,
        ILogger<ProjectAnalysisService>? logger = null)
    {
        _options = options;
        _evaluator = evaluator;
        _logger = logger ?? NullLogger<ProjectAnalysisService>.Instance;
    }

    public async Task<ProjectInfo[]> AnalyzeSolutionFileAsync(string solutionFilePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(solutionFilePath))
        {
            throw new FileNotFoundException($"Solution file not found: {solutionFilePath}");
        }
        var fullSolutionPath = Path.GetFullPath(solutionFilePath);
        var solutionDirectory = Path.GetDirectoryName(fullSolutionPath) ?? string.Empty;
        var content = await File.ReadAllTextAsync(fullSolutionPath, cancellationToken);
        return Path.GetExtension(fullSolutionPath).Equals(".slnx", StringComparison.OrdinalIgnoreCase)
            ? ParseSlnxProjects(content, solutionDirectory)
            : ParseSlnProjects(content, solutionDirectory);
    }

    private static ProjectInfo[] ParseSlnProjects(string content, string solutionDirectory)
    {
        var projects = new List<ProjectInfo>();
        var matches = SolutionProjectRegex.Matches(content);
        foreach (Match match in matches)
        {
            var name = match.Groups["Name"].Value;
            var relativePath = match.Groups["Path"].Value;
            var projectGuid = match.Groups["Guid"].Value;
            var projectTypeGuid = match.Groups["TypeGuid"].Value;
            if (!SupportedProjectExtensions.Any(ext => relativePath.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            var normalized = NormalizePathSeparators(relativePath);
            var fullPath = Path.GetFullPath(Path.Combine(solutionDirectory, normalized));
            projects.Add(new ProjectInfo(
                name,
                relativePath,
                fullPath,
                projectGuid,
                projectTypeGuid
            ));
        }
        return projects.ToArray();
    }

    private static ProjectInfo[] ParseSlnxProjects(string content, string solutionDirectory)
    {
        var doc = XDocument.Parse(content);
        var projects = new List<ProjectInfo>();
        foreach (var element in DescendantsByLocalName(doc, "Project"))
        {
            var relativePath = element.Attribute("Path")?.Value;
            if (string.IsNullOrWhiteSpace(relativePath))
                continue;
            if (!SupportedProjectExtensions.Any(ext => relativePath.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                continue;
            var normalized = NormalizePathSeparators(relativePath);
            var fullPath = Path.GetFullPath(Path.Combine(solutionDirectory, normalized));
            projects.Add(new ProjectInfo(
                Path.GetFileNameWithoutExtension(normalized),
                relativePath,
                fullPath,
                string.Empty,
                string.Empty
            ));
        }
        return projects.ToArray();
    }

    public async Task<ProjectAnalysisResult> AnalyzeProjectFileAsync(string projectFilePath, CancellationToken cancellationToken = default)
    {
        EnsureProjectExists(projectFilePath);
        var fullProjectPath = Path.GetFullPath(projectFilePath);
        var (evaluation, evaluationInfo) = await EvaluateAsync(fullProjectPath, NoGlobalProperties, ProjectProperties, ProjectItems, cancellationToken);
        if (evaluation is null)
            return await AnalyzeFromXmlAsync(fullProjectPath, evaluationInfo, cancellationToken);

        var analysis = AnalyzeFromEvaluation(fullProjectPath, evaluation);
        var outputs = await EvaluateOutputPathsAsync(fullProjectPath, Configurations(null), OutputFrameworks(evaluation), cancellationToken);
        return outputs.Paths is null
            ? await AnalyzeFromXmlAsync(fullProjectPath, ProjectEvaluationInfo.Xml(outputs.FailureReason!), cancellationToken)
            : analysis with { OutputPaths = outputs.Paths, Evaluation = ProjectEvaluationInfo.MsBuild };
    }

    public async Task<ProjectOutputPaths> GetProjectOutputPathsAsync(string projectFilePath, string? configuration = null, CancellationToken cancellationToken = default)
    {
        EnsureProjectExists(projectFilePath);
        if (configuration is not null)
        {
            ValidateOptionalPathSegment(configuration, nameof(configuration));
            DotnetCliProjectEvaluator.ValidateGlobalProperty("Configuration", configuration);
        }
        var fullProjectPath = Path.GetFullPath(projectFilePath);
        var configurations = Configurations(configuration);
        var (evaluation, evaluationInfo) = await EvaluateAsync(fullProjectPath, NoGlobalProperties, FrameworkProperties, [], cancellationToken);
        if (evaluation is null)
            return await XmlOutputPathsAsync(fullProjectPath, configurations, evaluationInfo, cancellationToken);

        var outputs = await EvaluateOutputPathsAsync(fullProjectPath, configurations, OutputFrameworks(evaluation), cancellationToken);
        if (outputs.Paths is null)
            return await XmlOutputPathsAsync(fullProjectPath, configurations, ProjectEvaluationInfo.Xml(outputs.FailureReason!), cancellationToken);

        var assemblyName = outputs.AssemblyName
            ?? evaluation.GetProperty("AssemblyName")
            ?? Path.GetFileNameWithoutExtension(fullProjectPath);
        return new ProjectOutputPaths(outputs.Paths, ProjectEvaluationInfo.MsBuild, assemblyName);
    }

    public async Task<ResolvedPackageReferences> ResolvePackageReferencesAsync(string projectFilePath, string? packageName = null, CancellationToken cancellationToken = default)
    {
        var analysisResult = await AnalyzeProjectFileAsync(projectFilePath, cancellationToken);
        var resolvedPackages = new List<PackageReference>();
        var packagesToResolve = packageName != null
            ? analysisResult.PackageReferences.Where(p => p.Name.Equals(packageName, StringComparison.OrdinalIgnoreCase))
            : analysisResult.PackageReferences;
        foreach (var package in packagesToResolve)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var assemblyPaths = await ResolvePackageAssemblyPathsAsync(package, analysisResult.TargetFrameworks);
            resolvedPackages.Add(package with
            {
                AssemblyPaths = assemblyPaths,
                IsResolved = assemblyPaths.Length > 0
            });
        }
        return new ResolvedPackageReferences(resolvedPackages.ToArray(), analysisResult.Evaluation);
    }

    public async Task<RuntimeDependency[]> FindDepsJsonFilesAsync(string projectFilePath, string configuration = "Debug", CancellationToken cancellationToken = default)
    {
        var outputs = await GetProjectOutputPathsAsync(projectFilePath, configuration, cancellationToken);
        return await ReadDepsJsonFilesAsync(projectFilePath, outputs.Paths, outputs.AssemblyName, cancellationToken);
    }

    public Task<RuntimeDependency[]> ReadDepsJsonFilesAsync(string projectFilePath, IReadOnlyList<string> outputPaths, CancellationToken cancellationToken = default) =>
        ReadDepsJsonFilesAsync(projectFilePath, outputPaths, assemblyName: null, cancellationToken);

    public async Task<RuntimeDependency[]> ReadDepsJsonFilesAsync(string projectFilePath, IReadOnlyList<string> outputPaths, string? assemblyName, CancellationToken cancellationToken = default)
    {
        var discovery = await DiscoverDepsJsonFilesAsync(projectFilePath, outputPaths, assemblyName, cancellationToken);
        return await ParseDepsJsonFilesAsync(discovery.Files, cancellationToken);
    }

    public async Task<RuntimeDependency[]> ParseDepsJsonFilesAsync(IReadOnlyList<string> depsJsonPaths, CancellationToken cancellationToken = default)
    {
        var entries = new List<MergedRuntimeDependency>();
        var indexByKey = new Dictionary<DependencyMergeKey, MergedRuntimeDependency>(DependencyMergeKeyComparer.Instance);

        foreach (var depsJsonPath in depsJsonPaths)
        {
            var parsed = await ParseDepsJsonFileAsync(depsJsonPath, cancellationToken);
            foreach (var item in parsed)
                MergeDependency(entries, indexByKey, item.Dependency, item.TargetFramework);
        }

        return entries.Select(entry => entry.ToRuntimeDependency()).ToArray();
    }

    public static async Task<(string[] Files, string[] StampPaths)> DiscoverDepsJsonFilesAsync(
        string projectFilePath,
        IReadOnlyList<string> outputPaths,
        string? assemblyName = null,
        CancellationToken cancellationToken = default)
    {
        var fullProjectPath = Path.GetFullPath(projectFilePath);
        var projectName = Path.GetFileNameWithoutExtension(fullProjectPath);
        var effectiveAssemblyName = await ResolveAssemblyNameAsync(fullProjectPath, assemblyName, cancellationToken);
        var files = new List<string>();
        var stampPaths = new List<string>();
        var seenDirs = new HashSet<string>(PathComparers.Comparer);
        var seenFiles = new HashSet<string>(PathComparers.Comparer);

        foreach (var outputPath in outputPaths)
        {
            if (string.IsNullOrWhiteSpace(outputPath))
                continue;

            var normalizedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputPath));
            if (!seenDirs.Add(normalizedDir))
                continue;

            var discovered = FindDepsJsonInDirectory(normalizedDir, effectiveAssemblyName, projectName);
            if (discovered.Length == 0)
            {
                stampPaths.Add(Path.Combine(normalizedDir, $"{effectiveAssemblyName}.deps.json"));
                continue;
            }

            foreach (var file in discovered)
            {
                var fullFile = Path.GetFullPath(file);
                if (seenFiles.Add(fullFile))
                {
                    files.Add(fullFile);
                    stampPaths.Add(fullFile);
                }
            }
        }

        return (files.ToArray(), stampPaths.ToArray());
    }

    private async Task<(ProjectEvaluationResult? Result, ProjectEvaluationInfo Info)> EvaluateAsync(
        string projectFilePath,
        IReadOnlyDictionary<string, string> globalProperties,
        IReadOnlyList<string> properties,
        IReadOnlyList<string> items,
        CancellationToken cancellationToken)
    {
        if (!EvaluationEnabled)
            return (null, ProjectEvaluationInfo.Xml(ProjectEvaluationInfo.DisabledReason));

        var result = await _evaluator!.EvaluateAsync(projectFilePath, globalProperties, properties, items, cancellationToken);
        return result.Success
            ? (result, ProjectEvaluationInfo.MsBuild)
            : (null, ProjectEvaluationInfo.Xml(result.FailureReason ?? "MSBuild evaluation failed"));
    }

    public string EvaluationMode => EvaluationEnabled ? ProjectEvaluationInfo.MsBuildMode : ProjectEvaluationInfo.XmlMode;

    private bool EvaluationEnabled =>
        _evaluator is not null && _options?.ProjectEvaluation != ProjectEvaluationMode.Off;

    private async Task<(string[]? Paths, string? AssemblyName, string? FailureReason)> EvaluateOutputPathsAsync(
        string projectFilePath,
        string[] configurations,
        string?[] frameworks,
        CancellationToken cancellationToken)
    {
        var requests = configurations
            .SelectMany(configuration => frameworks.Select(framework => OutputGlobalProperties(configuration, framework)))
            .ToArray();
        if (requests.Length == 0)
            return (null, null, "MSBuild evaluation reported no TargetDir");

        var results = new ProjectEvaluationResult?[requests.Length];
        var maxConcurrency = Math.Min(DefaultMaxConcurrentEvaluations, requests.Length);
        using var semaphore = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        using var failFastCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        string? firstFailure = null;

        var tasks = requests.Select((globalProperties, index) => EvaluateOneOutputAsync(
            projectFilePath, globalProperties, index, results, semaphore, failFastCts,
            reason =>
            {
                Interlocked.CompareExchange(ref firstFailure, reason, null);
                try { failFastCts.Cancel(); } catch (ObjectDisposedException) { }
            },
            cancellationToken));

        await Task.WhenAll(tasks);
        cancellationToken.ThrowIfCancellationRequested();

        if (firstFailure is not null)
            return (null, null, firstFailure);

        var projectDirectory = Path.GetDirectoryName(Path.GetFullPath(projectFilePath))!;
        var paths = results
            .Where(result => result is not null)
            .Select(result => result!.GetProperty("TargetDir"))
            .Where(targetDir => !string.IsNullOrWhiteSpace(targetDir))
            .Select(targetDir => Path.TrimEndingDirectorySeparator(Path.GetFullPath(NormalizePathSeparators(targetDir!), projectDirectory)))
            .Distinct(PathComparers.Comparer)
            .ToArray();
        var assemblyName = results
            .Where(result => result is not null)
            .Select(result => result!.GetProperty("AssemblyName") ?? AssemblyNameFromTargetPath(result.GetProperty("TargetPath")))
            .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
        return paths.Length > 0 ? (paths, assemblyName, null) : (null, null, "MSBuild evaluation reported no TargetDir");
    }

    private async Task EvaluateOneOutputAsync(
        string projectFilePath,
        Dictionary<string, string> globalProperties,
        int index,
        ProjectEvaluationResult?[] results,
        SemaphoreSlim semaphore,
        CancellationTokenSource failFastCts,
        Action<string> recordFailure,
        CancellationToken callerToken)
    {
        var acquired = false;
        try
        {
            await semaphore.WaitAsync(failFastCts.Token);
            acquired = true;

            var result = await _evaluator!.EvaluateAsync(projectFilePath, globalProperties, OutputProperties, [], failFastCts.Token);
            results[index] = result;
            if (!result.Success)
                recordFailure(result.FailureReason ?? "MSBuild evaluation failed");
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
        }
        catch
        {
            try { failFastCts.Cancel(); } catch (ObjectDisposedException) { }
            throw;
        }
        finally
        {
            if (acquired)
                semaphore.Release();
        }
    }

    private static string? AssemblyNameFromTargetPath(string? targetPath) =>
        string.IsNullOrWhiteSpace(targetPath) ? null : Path.GetFileNameWithoutExtension(targetPath);

    private static Dictionary<string, string> OutputGlobalProperties(string configuration, string? targetFramework)
    {
        var globalProperties = new Dictionary<string, string> { ["Configuration"] = configuration };
        if (targetFramework is not null)
            globalProperties["TargetFramework"] = targetFramework;
        return globalProperties;
    }

    private static ProjectAnalysisResult AnalyzeFromEvaluation(string projectFilePath, ProjectEvaluationResult evaluation)
    {
        var targetFrameworks = TargetFrameworksOf(evaluation);
        var targetFramework = evaluation.GetProperty("TargetFramework") ?? targetFrameworks.FirstOrDefault() ?? string.Empty;
        var assemblyName = evaluation.GetProperty("AssemblyName") ?? Path.GetFileNameWithoutExtension(projectFilePath);
        return new ProjectAnalysisResult(
            assemblyName,
            targetFramework,
            targetFrameworks,
            evaluation.GetProperty("OutputType") ?? "Library",
            assemblyName,
            evaluation.GetProperty("RootNamespace") ?? assemblyName,
            EvaluatedProjectReferences(projectFilePath, evaluation),
            EvaluatedPackageReferences(evaluation),
            [],
            ProjectEvaluationInfo.MsBuild);
    }

    private static string?[] OutputFrameworks(ProjectEvaluationResult evaluation) =>
        SplitList(evaluation.GetProperty("TargetFrameworks")) is { Length: > 0 } frameworks ? [.. frameworks] : [null];

    private static string[] TargetFrameworksOf(ProjectEvaluationResult evaluation) =>
        SplitList(evaluation.GetProperty("TargetFrameworks")) is { Length: > 0 } frameworks
            ? frameworks
            : SplitList(evaluation.GetProperty("TargetFramework"));

    private static string[] SplitList(string? value) =>
        value?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

    private static ProjectReference[] EvaluatedProjectReferences(string projectFilePath, ProjectEvaluationResult evaluation)
    {
        var projectDirectory = Path.GetDirectoryName(Path.GetFullPath(projectFilePath)) ?? string.Empty;
        return evaluation.GetItems("ProjectReference")
            .Select(item =>
            {
                var normalizedIdentity = NormalizePathSeparators(item.Identity);
                return new ProjectReference(
                    Path.GetFileNameWithoutExtension(normalizedIdentity),
                    item.Identity,
                    item.GetMetadata("FullPath") ?? Path.GetFullPath(Path.Combine(projectDirectory, normalizedIdentity)));
            })
            .ToArray();
    }

    private static PackageReference[] EvaluatedPackageReferences(ProjectEvaluationResult evaluation)
    {
        var centralVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var packageVersion in evaluation.GetItems("PackageVersion"))
            if (packageVersion.GetMetadata("Version") is { } version)
                centralVersions[packageVersion.Identity] = version;

        return evaluation.GetItems("PackageReference")
            .Where(item => !string.Equals(item.GetMetadata("IsImplicitlyDefined"), "true", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(item => item.Identity, StringComparer.OrdinalIgnoreCase)
            .Select(item => new PackageReference(
                item.Identity,
                item.GetMetadata("VersionOverride") ?? item.GetMetadata("Version") ?? centralVersions.GetValueOrDefault(item.Identity) ?? string.Empty,
                Array.Empty<string>(),
                false))
            .ToArray();
    }

    private static async Task<ProjectAnalysisResult> AnalyzeFromXmlAsync(string projectFilePath, ProjectEvaluationInfo evaluationInfo, CancellationToken cancellationToken)
    {
        var fullProjectPath = Path.GetFullPath(projectFilePath);
        var projectDirectory = Path.GetDirectoryName(fullProjectPath) ?? string.Empty;
        var content = await File.ReadAllTextAsync(fullProjectPath, cancellationToken);
        var doc = XDocument.Parse(content);
        var propertyGroups = DescendantsByLocalName(doc, "PropertyGroup").ToArray();
        var targetFrameworks = TargetFrameworksOf(doc, projectDirectory);
        var targetFramework = targetFrameworks[0];
        var outputType = GetPropertyValue(propertyGroups, "OutputType") ?? "Library";
        var assemblyName = GetPropertyValue(propertyGroups, "AssemblyName") ?? Path.GetFileNameWithoutExtension(fullProjectPath);
        var rootNamespace = GetPropertyValue(propertyGroups, "RootNamespace") ?? assemblyName;
        var projectReferences = XmlProjectReferences(doc, projectDirectory);
        var packageReferences = XmlPackageReferences(doc);
        var outputPaths = XmlOutputPaths(doc, projectDirectory, Configurations(null));
        return new ProjectAnalysisResult(
            assemblyName,
            targetFramework,
            targetFrameworks,
            outputType,
            assemblyName,
            rootNamespace,
            projectReferences,
            packageReferences,
            outputPaths,
            evaluationInfo
        );
    }

    private static ProjectReference[] XmlProjectReferences(XDocument doc, string projectDirectory)
    {
        var references = new List<ProjectReference>();
        foreach (var element in DescendantsByLocalName(doc, "ProjectReference"))
        {
            if (element.Attribute("Include")?.Value is { } includeValue)
            {
                foreach (var includePath in SplitList(includeValue))
                {
                    var normalized = NormalizePathSeparators(includePath);
                    var fullPath = Path.GetFullPath(Path.Combine(projectDirectory, normalized));
                    var name = Path.GetFileNameWithoutExtension(normalized);
                    if (!references.Any(r => r.FullPath.Equals(fullPath, PathComparers.Comparison)))
                        references.Add(new ProjectReference(name, includePath, fullPath));
                }
            }

            if (element.Attribute("Remove")?.Value is { } removeValue)
            {
                foreach (var removePath in SplitList(removeValue))
                {
                    var normalized = NormalizePathSeparators(removePath);
                    var fullPath = Path.GetFullPath(Path.Combine(projectDirectory, normalized));
                    references.RemoveAll(r =>
                        r.FullPath.Equals(fullPath, PathComparers.Comparison)
                        || r.RelativePath.Equals(removePath, StringComparison.OrdinalIgnoreCase));
                }
            }
        }
        return references.ToArray();
    }

    private static PackageReference[] XmlPackageReferences(XDocument doc)
    {
        var packages = new List<PackageReference>();
        foreach (var element in DescendantsByLocalName(doc, "PackageReference"))
        {
            var version = GetAttributeOrChildValue(element, "VersionOverride")
                ?? GetAttributeOrChildValue(element, "Version");

            if (element.Attribute("Include")?.Value is { } includeValue)
            {
                foreach (var packageId in SplitList(includeValue))
                {
                    var existingIndex = packages.FindIndex(p => p.Name.Equals(packageId, StringComparison.OrdinalIgnoreCase));
                    if (existingIndex >= 0)
                    {
                        if (!string.IsNullOrEmpty(version))
                            packages[existingIndex] = packages[existingIndex] with { Version = version };
                    }
                    else
                    {
                        packages.Add(new PackageReference(packageId, version ?? string.Empty, Array.Empty<string>(), false));
                    }
                }
            }
            else if (element.Attribute("Update")?.Value is { } updateValue && !string.IsNullOrEmpty(version))
            {
                foreach (var packageId in SplitList(updateValue))
                {
                    var existingIndex = packages.FindIndex(p => p.Name.Equals(packageId, StringComparison.OrdinalIgnoreCase));
                    if (existingIndex >= 0)
                        packages[existingIndex] = packages[existingIndex] with { Version = version };
                }
            }

            if (element.Attribute("Remove")?.Value is { } removeValue)
            {
                foreach (var packageId in SplitList(removeValue))
                    packages.RemoveAll(p => p.Name.Equals(packageId, StringComparison.OrdinalIgnoreCase));
            }
        }
        return packages.ToArray();
    }

    private static async Task<ProjectOutputPaths> XmlOutputPathsAsync(
        string projectFilePath,
        string[] configurations,
        ProjectEvaluationInfo evaluationInfo,
        CancellationToken cancellationToken)
    {
        var fullProjectPath = Path.GetFullPath(projectFilePath);
        var projectDirectory = Path.GetDirectoryName(fullProjectPath) ?? string.Empty;
        var content = await File.ReadAllTextAsync(fullProjectPath, cancellationToken);
        var doc = XDocument.Parse(content);
        var paths = XmlOutputPaths(doc, projectDirectory, configurations);
        var assemblyName = XmlAssemblyName(doc, projectDirectory, fullProjectPath);
        return new ProjectOutputPaths(paths, evaluationInfo, assemblyName);
    }

    private static string XmlAssemblyName(XDocument project, string projectDirectory, string projectFilePath)
    {
        foreach (var source in NearestDirectoryBuildProps(projectDirectory) is { } props ? [project, props] : new[] { project })
        {
            var value = GetPropertyValue(DescendantsByLocalName(source, "PropertyGroup"), "AssemblyName")?.Trim();
            if (!string.IsNullOrEmpty(value) && !value.Contains("$(", StringComparison.Ordinal))
                return value;
        }
        return Path.GetFileNameWithoutExtension(projectFilePath);
    }

    private static string[] XmlOutputPaths(XDocument doc, string projectDirectory, string[] configurations)
    {
        var outputPaths = new List<string>();
        var seen = new HashSet<string>(PathComparers.Comparer);
        var propertyGroups = DescendantsByLocalName(doc, "PropertyGroup").ToArray();
        var targetFrameworks = TargetFrameworksOf(doc, projectDirectory);
        var customOutputPath = GetPropertyValue(propertyGroups, "OutputPath");
        var normalizedCustomOutputPath = string.IsNullOrWhiteSpace(customOutputPath)
            ? null
            : NormalizePathSeparators(customOutputPath.Trim());
        foreach (var config in configurations)
        {
            foreach (var framework in targetFrameworks)
            {
                var rawPath = normalizedCustomOutputPath is not null
                    ? Path.Combine(projectDirectory, normalizedCustomOutputPath)
                    : Path.Combine(projectDirectory, "bin", config, framework);
                var outputPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPath));
                if (seen.Add(outputPath))
                    outputPaths.Add(outputPath);
            }
        }
        return outputPaths.ToArray();
    }

    private static string[] Configurations(string? configuration) =>
        configuration != null ? [configuration] : ["Debug", "Release"];

    private static void EnsureProjectExists(string projectFilePath)
    {
        if (!File.Exists(projectFilePath))
            throw new FileNotFoundException($"Project file not found: {projectFilePath}");
    }

    public Task<NugetAssemblyLookup> FindAssemblyInNugetCacheAsync(string packageId, string? version = null, string? tfm = null)
    {
        ValidatePackageId(packageId);
        ValidateOptionalPathSegment(version, nameof(version));
        ValidateOptionalPathSegment(tfm, nameof(tfm));
        var cacheRoot = NuGetCacheProbe.GetCacheRoot();
        var packageDir = Path.Combine(cacheRoot, packageId.ToLowerInvariant());
        if (!Directory.Exists(packageDir))
        {
            return Task.FromResult(new NugetAssemblyLookup(
                packageId,
                version,
                tfm,
                ResolvedVersion: null,
                ResolvedTfm: null,
                cacheRoot,
                FoundAssembly: null,
                AvailableVersions: Array.Empty<string>(),
                AvailableTfms: Array.Empty<string>(),
                Failure: NugetLookupFailure.PackageNotFound));
        }

        var availableVersions = Directory.GetDirectories(packageDir)
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrEmpty(n))
            .Cast<string>()
            .ToArray();

        string? resolvedVersion;
        if (version is not null)
        {
            resolvedVersion = availableVersions
                .FirstOrDefault(v => v.Equals(version, StringComparison.OrdinalIgnoreCase));
            if (resolvedVersion is null)
            {
                return Task.FromResult(new NugetAssemblyLookup(
                    packageId,
                    version,
                    tfm,
                    ResolvedVersion: null,
                    ResolvedTfm: null,
                    cacheRoot,
                    FoundAssembly: null,
                    AvailableVersions: NuGetVersions.SortDescending(availableVersions),
                    AvailableTfms: Array.Empty<string>(),
                    Failure: NugetLookupFailure.VersionNotFound));
            }
        }
        else
        {
            resolvedVersion = NuGetVersions.PickHighest(availableVersions);
            if (resolvedVersion is null)
            {
                return Task.FromResult(new NugetAssemblyLookup(
                    packageId,
                    version,
                    tfm,
                    ResolvedVersion: null,
                    ResolvedTfm: null,
                    cacheRoot,
                    FoundAssembly: null,
                    AvailableVersions: Array.Empty<string>(),
                    AvailableTfms: Array.Empty<string>(),
                    Failure: NugetLookupFailure.VersionNotFound));
            }
        }

        var versionDir = Path.Combine(packageDir, resolvedVersion);
        var libTfmDirs = CollectTfmDirectoriesWithDlls(Path.Combine(versionDir, "lib"));
        var refTfmDirs = CollectTfmDirectoriesWithDlls(Path.Combine(versionDir, "ref"));

        var availableTfms = libTfmDirs.Keys
            .Union(refTfmDirs.Keys, StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (availableTfms.Length == 0)
        {
            return Task.FromResult(new NugetAssemblyLookup(
                packageId,
                version,
                tfm,
                resolvedVersion,
                ResolvedTfm: null,
                cacheRoot,
                FoundAssembly: null,
                AvailableVersions: NuGetVersions.SortDescending(availableVersions),
                AvailableTfms: Array.Empty<string>(),
                Failure: NugetLookupFailure.AssemblyNotFound));
        }

        var resolvedTfm = tfm is not null
            ? TargetFrameworkNames.PickCompatible(availableTfms, tfm)
            : TargetFrameworkNames.PickBest(availableTfms);

        if (resolvedTfm is null)
        {
            return Task.FromResult(new NugetAssemblyLookup(
                packageId,
                version,
                tfm,
                resolvedVersion,
                ResolvedTfm: null,
                cacheRoot,
                FoundAssembly: null,
                AvailableVersions: NuGetVersions.SortDescending(availableVersions),
                AvailableTfms: availableTfms,
                Failure: NugetLookupFailure.AssemblyNotFound));
        }

        var tfmDir = libTfmDirs.TryGetValue(resolvedTfm, out var libTfmDir)
            ? libTfmDir
            : refTfmDirs[resolvedTfm];
        var dlls = Directory.GetFiles(tfmDir, "*.dll", SearchOption.TopDirectoryOnly);
        var foundAssembly = PickAssemblyForPackage(dlls, packageId);

        return Task.FromResult(new NugetAssemblyLookup(
            packageId,
            version,
            tfm,
            resolvedVersion,
            resolvedTfm,
            cacheRoot,
            foundAssembly,
            AvailableVersions: NuGetVersions.SortDescending(availableVersions),
            AvailableTfms: availableTfms,
            Failure: foundAssembly is null ? NugetLookupFailure.AssemblyNotFound : null));
    }

    private static readonly char[] PathSeparators = { '/', '\\' };

    private static void ValidatePackageId(string packageId)
    {
        if (!TryValidatePackageId(packageId, out var error))
            throw new ArgumentException(error, nameof(packageId));
    }

    private static void ValidateOptionalPathSegment(string? value, string paramName)
    {
        if (value is null)
            return;
        if (!TryValidatePathSegment(value, paramName, out var error))
            throw new ArgumentException(error, paramName);
    }

    private static bool TryValidatePackageId(string? packageId, out string? error)
    {
        if (string.IsNullOrWhiteSpace(packageId))
        {
            error = "packageId must be provided.";
            return false;
        }
        if (!TryValidatePathSegment(packageId, nameof(packageId), out error))
            return false;
        foreach (var ch in packageId)
        {
            if (!IsValidNugetIdChar(ch))
            {
                error = $"packageId contains invalid character '{ch}'. NuGet ids allow letters, digits, '.', '_', and '-'.";
                return false;
            }
        }
        error = null;
        return true;
    }

    private static bool TryValidatePathSegment(string? value, string paramName, out string? error)
    {
        if (string.IsNullOrWhiteSpace(value))
            error = $"{paramName} must not be whitespace.";
        else if (Path.IsPathRooted(value))
            error = $"{paramName} must not be a rooted path.";
        else if (value.IndexOfAny(PathSeparators) >= 0)
            error = $"{paramName} must not contain path separators.";
        else if (value == ".." || value == "." || value.Contains(".."))
            error = $"{paramName} must not contain parent-directory segments.";
        else if (value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            error = $"{paramName} contains invalid path characters.";
        else
        {
            error = null;
            return true;
        }
        return false;
    }

    private static bool IsValidNugetIdChar(char ch) =>
        char.IsLetterOrDigit(ch) || ch == '.' || ch == '_' || ch == '-';

    private static string EnsureTrailingSeparator(string path) =>
        Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;

    public static string? PickBestTargetFramework(IEnumerable<string> availableTfms) =>
        TargetFrameworkNames.PickBest(availableTfms);

    private static Dictionary<string, string> CollectTfmDirectoriesWithDlls(string assetRoot)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(assetRoot))
            return result;

        foreach (var dir in Directory.GetDirectories(assetRoot))
        {
            var tfm = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(tfm))
                continue;
            if (Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly).Any())
                result.TryAdd(tfm, dir);
        }
        return result;
    }

    private static string NormalizePathSeparators(string path) =>
        path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);

    private static string? PickAssemblyForPackage(string[] dlls, string packageId)
    {
        if (dlls.Length == 0)
            return null;
        var preferredName = packageId + ".dll";
        var preferred = dlls.FirstOrDefault(d =>
            Path.GetFileName(d).Equals(preferredName, StringComparison.OrdinalIgnoreCase));
        return preferred ?? dlls.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).First();
    }

    private static string[] TargetFrameworksOf(XDocument project, string projectDirectory)
    {
        foreach (var source in NearestDirectoryBuildProps(projectDirectory) is { } props ? [project, props] : new[] { project })
        {
            var groups = DescendantsByLocalName(source, "PropertyGroup").ToArray();
            if (LiteralFrameworks(GetPropertyValue(groups, "TargetFramework")) is [var single, ..])
                return [single];
            if (LiteralFrameworks(GetPropertyValue(groups, "TargetFrameworks")) is { Length: > 0 } multiple)
                return multiple;
            if (LegacyTargetFrameworkVersion(GetPropertyValue(groups, "TargetFrameworkVersion")) is { } legacy)
                return [legacy];
        }
        return [DefaultTargetFramework];
    }

    private static string? LegacyTargetFrameworkVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains("$(", StringComparison.Ordinal))
            return null;

        return TargetFrameworkNames.ToShortName($".NETFramework,Version={value.Trim()}");
    }

    private static string[] LiteralFrameworks(string? value) =>
        (value ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(framework => !framework.Contains("$(", StringComparison.Ordinal))
            .ToArray();

    private static XDocument? NearestDirectoryBuildProps(string projectDirectory)
    {
        if (string.IsNullOrWhiteSpace(projectDirectory))
            return null;

        for (var directory = new DirectoryInfo(projectDirectory); directory != null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "Directory.Build.props");
            if (!File.Exists(path)) continue;
            try
            {
                return XDocument.Load(path);
            }
            catch (Exception ex) when (ex is System.Xml.XmlException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        return null;
    }

    private static IEnumerable<XElement> DescendantsByLocalName(XContainer container, string localName) =>
        container.Descendants().Where(e => e.Name.LocalName.Equals(localName, StringComparison.Ordinal));

    private static IEnumerable<XElement> ElementsByLocalName(XElement element, string localName) =>
        element.Elements().Where(e => e.Name.LocalName.Equals(localName, StringComparison.Ordinal));

    private static string? GetPropertyValue(IEnumerable<XElement> propertyGroups, string propertyName) =>
        propertyGroups
            .SelectMany(pg => ElementsByLocalName(pg, propertyName))
            .Select(e => e.Value)
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static string? GetAttributeOrChildValue(XElement element, string name)
    {
        var attribute = element.Attribute(name)?.Value;
        if (!string.IsNullOrWhiteSpace(attribute))
            return attribute.Trim();

        var child = ElementsByLocalName(element, name).FirstOrDefault()?.Value;
        return string.IsNullOrWhiteSpace(child) ? null : child.Trim();
    }

    private static async Task<string[]> ResolvePackageAssemblyPathsAsync(PackageReference package, string[] targetFrameworks)
    {
        var nugetCachePath = NuGetCacheProbe.GetCacheRoot();
        if (string.IsNullOrWhiteSpace(nugetCachePath) || !Directory.Exists(nugetCachePath))
            return Array.Empty<string>();
        if (!TryValidatePackageId(package.Name, out _) || !TryValidatePathSegment(package.Version, nameof(package.Version), out _))
            return Array.Empty<string>();

        var fullCacheRoot = Path.GetFullPath(nugetCachePath);
        var cacheRootPrefix = EnsureTrailingSeparator(fullCacheRoot);
        var packagePath = Path.GetFullPath(Path.Combine(
            fullCacheRoot,
            package.Name.ToLowerInvariant(),
            package.Version.ToLowerInvariant()));
        if (!packagePath.StartsWith(cacheRootPrefix, PathComparers.Comparison) || !Directory.Exists(packagePath))
            return Array.Empty<string>();

        var assemblyPaths = new List<string>();
        var libPath = Path.Combine(packagePath, "lib");
        if (Directory.Exists(libPath))
        {
            foreach (var framework in targetFrameworks)
            {
                var frameworkPaths = await FindBestMatchingFrameworkPathAsync(libPath, framework);
                assemblyPaths.AddRange(frameworkPaths);
            }
        }
        var refPath = Path.Combine(packagePath, "ref");
        if (Directory.Exists(refPath))
        {
            foreach (var framework in targetFrameworks)
            {
                var frameworkPaths = await FindBestMatchingFrameworkPathAsync(refPath, framework);
                assemblyPaths.AddRange(frameworkPaths);
            }
        }
        return assemblyPaths.Distinct().ToArray();
    }

    private static Task<string[]> FindBestMatchingFrameworkPathAsync(string basePath, string targetFramework)
    {
        if (!Directory.Exists(basePath))
            return Task.FromResult(Array.Empty<string>());

        var frameworks = Directory.GetDirectories(basePath)
            .Select(Path.GetFileName)
            .Where(f => !string.IsNullOrEmpty(f))
            .Cast<string>()
            .ToArray();

        foreach (var framework in TargetFrameworkNames.OrderCompatible(frameworks, targetFramework))
        {
            var frameworkPath = Path.Combine(basePath, framework);
            var dlls = Directory.GetFiles(frameworkPath, "*.dll", SearchOption.TopDirectoryOnly);
            if (dlls.Length > 0)
                return Task.FromResult(dlls);
        }

        return Task.FromResult(Array.Empty<string>());
    }

    private async Task<ParsedRuntimeDependency[]> ParseDepsJsonFileAsync(string depsJsonPath, CancellationToken cancellationToken)
    {
        try
        {
            var json = await File.ReadAllTextAsync(depsJsonPath, cancellationToken);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                LogInvalidDepsJsonRoot(_logger, depsJsonPath, root.ValueKind, null);
                return [];
            }

            var runtimeTargetName = Text(Property(root, "runtimeTarget"), "name");
            var targetSection = SelectTargetSection(Property(root, "targets"), ref runtimeTargetName);
            var targetFramework = FormatTargetFramework(runtimeTargetName);
            var libraryMetadata = ReadLibraryMetadata(Property(root, "libraries"));

            var dependencies = new List<ParsedRuntimeDependency>();
            if (targetSection.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in targetSection.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.Object)
                        continue;

                    libraryMetadata.TryGetValue(entry.Name, out var libraryInfo);
                    dependencies.Add(CreateParsedDependency(entry.Name, entry.Value, libraryInfo, targetFramework));
                }
            }

            if (dependencies.Count == 0)
            {
                foreach (var (libraryKey, libraryInfo) in libraryMetadata)
                    dependencies.Add(CreateParsedDependency(libraryKey, default, libraryInfo, targetFramework));
            }

            return dependencies.ToArray();
        }
        catch (JsonException ex)
        {
            LogDepsJsonParseFailure(_logger, depsJsonPath, ex);
            return [];
        }
    }

    private static async Task<string> ResolveAssemblyNameAsync(string projectFilePath, string? assemblyName, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(assemblyName))
        {
            var trimmed = assemblyName.Trim();
            if (TryValidatePathSegment(trimmed, nameof(assemblyName), out _))
                return trimmed;
        }

        if (File.Exists(projectFilePath))
        {
            try
            {
                var content = await File.ReadAllTextAsync(projectFilePath, cancellationToken);
                var doc = XDocument.Parse(content);
                var projectDirectory = Path.GetDirectoryName(Path.GetFullPath(projectFilePath)) ?? string.Empty;
                var xmlName = XmlAssemblyName(doc, projectDirectory, projectFilePath);
                if (TryValidatePathSegment(xmlName, nameof(assemblyName), out _))
                    return xmlName;
            }
            catch (Exception ex) when (ex is System.Xml.XmlException or IOException or UnauthorizedAccessException)
            {
            }
        }

        return Path.GetFileNameWithoutExtension(projectFilePath);
    }

    private static string[] FindDepsJsonInDirectory(string outputDirectory, string assemblyName, string projectName)
    {
        var primary = Path.Combine(outputDirectory, $"{assemblyName}.deps.json");
        if (File.Exists(primary))
            return [primary];

        if (!string.Equals(assemblyName, projectName, StringComparison.OrdinalIgnoreCase))
        {
            var byProjectName = Path.Combine(outputDirectory, $"{projectName}.deps.json");
            if (File.Exists(byProjectName))
                return [byProjectName];
        }

        if (!Directory.Exists(outputDirectory))
            return [];

        var candidates = Directory.EnumerateFiles(outputDirectory, "*.deps.json", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (candidates.Length <= 1)
            return candidates;

        var nonTestHost = candidates
            .Where(path => !Path.GetFileName(path).Equals("testhost.deps.json", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return nonTestHost.Length > 0 ? nonTestHost : candidates;
    }

    private static JsonElement SelectTargetSection(JsonElement targets, ref string? runtimeTargetName)
    {
        if (targets.ValueKind != JsonValueKind.Object)
            return default;

        if (!string.IsNullOrEmpty(runtimeTargetName))
        {
            if (targets.TryGetProperty(runtimeTargetName, out var exact) && exact.ValueKind == JsonValueKind.Object)
                return exact;

            foreach (var target in targets.EnumerateObject())
            {
                if (target.Value.ValueKind == JsonValueKind.Object &&
                    target.Name.Equals(runtimeTargetName, StringComparison.OrdinalIgnoreCase))
                {
                    return target.Value;
                }
            }

            return default;
        }

        foreach (var target in targets.EnumerateObject())
        {
            if (target.Value.ValueKind == JsonValueKind.Object)
            {
                runtimeTargetName = target.Name;
                return target.Value;
            }
        }

        return default;
    }

    private static Dictionary<string, JsonElement> ReadLibraryMetadata(JsonElement libraries)
    {
        var metadata = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (libraries.ValueKind != JsonValueKind.Object)
            return metadata;

        foreach (var library in libraries.EnumerateObject())
        {
            if (library.Value.ValueKind == JsonValueKind.Object)
                metadata.TryAdd(library.Name, library.Value);
        }

        return metadata;
    }

    private static ParsedRuntimeDependency CreateParsedDependency(
        string libraryKey,
        JsonElement targetEntry,
        JsonElement libraryInfo,
        string? targetFramework)
    {
        var separator = libraryKey.IndexOf('/');
        var name = separator >= 0 ? libraryKey[..separator] : libraryKey;
        var version = separator >= 0 ? libraryKey[(separator + 1)..] : "unknown";
        var type = Text(libraryInfo, "type") ?? Text(targetEntry, "type") ?? "unknown";
        var assemblyPath = ExtractAssemblyPath(targetEntry);
        var deps = ExtractDependencies(targetEntry);
        return new ParsedRuntimeDependency(
            new RuntimeDependency(name, version, type, assemblyPath, deps),
            targetFramework);
    }

    private static string ExtractAssemblyPath(JsonElement targetEntry)
    {
        var runtime = Property(targetEntry, "runtime");
        if (runtime.ValueKind == JsonValueKind.Object)
        {
            foreach (var asset in runtime.EnumerateObject())
            {
                if (asset.Value.ValueKind == JsonValueKind.Object && !IsPlaceholderAsset(asset.Name))
                    return asset.Name;
            }
        }

        var runtimeTargets = Property(targetEntry, "runtimeTargets");
        if (runtimeTargets.ValueKind == JsonValueKind.Object)
        {
            foreach (var asset in runtimeTargets.EnumerateObject())
            {
                if (asset.Value.ValueKind == JsonValueKind.Object &&
                    string.Equals(Text(asset.Value, "assetType"), "runtime", StringComparison.OrdinalIgnoreCase) &&
                    !IsPlaceholderAsset(asset.Name))
                {
                    return asset.Name;
                }
            }
        }

        return string.Empty;
    }

    private static bool IsPlaceholderAsset(string assetPath) =>
        Path.GetFileName(assetPath.Replace('\\', '/')).Equals("_._", StringComparison.Ordinal);

    private static string[] ExtractDependencies(JsonElement targetEntry)
    {
        var deps = Property(targetEntry, "dependencies");
        if (deps.ValueKind != JsonValueKind.Object)
            return [];

        var list = new List<string>();
        foreach (var dep in deps.EnumerateObject())
        {
            var version = dep.Value.ValueKind == JsonValueKind.String ? dep.Value.GetString() : null;
            list.Add(string.IsNullOrEmpty(version) ? dep.Name : $"{dep.Name}/{version}");
        }
        return list.ToArray();
    }

    private static string? FormatTargetFramework(string? runtimeTargetName)
    {
        if (string.IsNullOrWhiteSpace(runtimeTargetName))
            return null;

        var trimmed = runtimeTargetName.Trim();
        var separator = trimmed.IndexOf('/');
        var framework = separator < 0 ? trimmed : trimmed[..separator];
        var rid = separator < 0 ? null : trimmed[(separator + 1)..];
        var shortName = TargetFrameworkNames.ToShortName(framework) ?? framework;
        return string.IsNullOrEmpty(rid) ? shortName : $"{shortName}/{rid}";
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static void MergeDependency(
        List<MergedRuntimeDependency> entries,
        Dictionary<DependencyMergeKey, MergedRuntimeDependency> indexByKey,
        RuntimeDependency dependency,
        string? targetFramework)
    {
        var key = DependencyMergeKey.Create(dependency);
        if (!indexByKey.TryGetValue(key, out var merged))
        {
            merged = new MergedRuntimeDependency(dependency);
            indexByKey[key] = merged;
            entries.Add(merged);
        }

        if (!string.IsNullOrWhiteSpace(targetFramework))
            merged.AddTargetFramework(targetFramework);
    }

    private readonly record struct ParsedRuntimeDependency(RuntimeDependency Dependency, string? TargetFramework);

    private readonly record struct DependencyMergeKey(
        string Name,
        string Version,
        string Type,
        string AssemblyPath,
        string DependenciesKey)
    {
        public static DependencyMergeKey Create(RuntimeDependency dependency)
        {
            var normalizedDeps = dependency.Dependencies.Length == 0
                ? string.Empty
                : string.Join('\0', dependency.Dependencies.OrderBy(d => d, StringComparer.OrdinalIgnoreCase));
            return new DependencyMergeKey(
                dependency.Name,
                dependency.Version,
                dependency.Type,
                dependency.AssemblyPath,
                normalizedDeps);
        }
    }

    private sealed class DependencyMergeKeyComparer : IEqualityComparer<DependencyMergeKey>
    {
        public static DependencyMergeKeyComparer Instance { get; } = new();

        public bool Equals(DependencyMergeKey x, DependencyMergeKey y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Name, y.Name) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.Version, y.Version) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.Type, y.Type) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.AssemblyPath, y.AssemblyPath) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.DependenciesKey, y.DependenciesKey);

        public int GetHashCode(DependencyMergeKey obj)
        {
            var hash = new HashCode();
            hash.Add(obj.Name, StringComparer.OrdinalIgnoreCase);
            hash.Add(obj.Version, StringComparer.OrdinalIgnoreCase);
            hash.Add(obj.Type, StringComparer.OrdinalIgnoreCase);
            hash.Add(obj.AssemblyPath, StringComparer.OrdinalIgnoreCase);
            hash.Add(obj.DependenciesKey, StringComparer.OrdinalIgnoreCase);
            return hash.ToHashCode();
        }
    }

    private sealed class MergedRuntimeDependency(RuntimeDependency dependency)
    {
        private readonly List<string> _targetFrameworks = [];
        private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);

        public void AddTargetFramework(string targetFramework)
        {
            if (_seen.Add(targetFramework))
                _targetFrameworks.Add(targetFramework);
        }

        public RuntimeDependency ToRuntimeDependency() =>
            _targetFrameworks.Count > 0
                ? dependency with { TargetFrameworks = _targetFrameworks.ToArray() }
                : dependency;
    }
}

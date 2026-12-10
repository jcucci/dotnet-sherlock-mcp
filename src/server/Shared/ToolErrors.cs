using System.Reflection;
using System.Text.RegularExpressions;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Handles;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.ExtensionMembers;

namespace Sherlock.MCP.Server.Shared;

public static partial class ToolErrors
{
    private static readonly string[] AssemblyDiscoveryTools =
    [
        "find_assembly_by_class_name",
        "find_assembly_by_file_name",
        "find_assembly_by_nuget_package",
        "get_project_output_paths"
    ];

    private static readonly string[] TypeDiscoveryTools = ["search_members", "get_types_from_assembly"];

    private const string AdditionalAssembliesHint =
        "Point assemblyPath at a copy of the assembly in a build-output folder (e.g. bin/Debug/<tfm>/Name.dll) whose sibling DLLs include these dependencies; tools that accept additionalAssemblies can instead be given the dependency DLL paths there.";

    private const string PackageGraphHint =
        "If the assembly is a project's build output, get_package_graph lists the package versions that project restored (it is in the 'project' tool group; call load_tools with groups=['project'] if it is not in your tool list).";

    private static readonly string[] DependencyTools = [.. AssemblyDiscoveryTools, "get_package_graph"];

    private static readonly string[] AssemblyExtensions = [".dll", ".exe"];

    public static string AssemblyNotFound(string assemblyPath)
    {
        var similarFiles = SimilarFiles(assemblyPath);
        return JsonHelpers.ErrorWithGuidance(
            "AssemblyNotFound",
            $"Assembly file not found: {assemblyPath}",
            suggestion: similarFiles.Length > 0
                ? "Check the path; similar assemblies exist in the same directory (see recommendedParams.similarFiles)."
                : "Locate the assembly first: search by a class it contains, by file name, by NuGet package, or from a project's build output.",
            alternativeTools: AssemblyDiscoveryTools,
            recommendedParams: similarFiles.Length > 0 ? new { similarFiles } : null);
    }

    public static string UnknownAssemblyHandle(string handleId) =>
        JsonHelpers.ErrorWithGuidance(
            "UnknownAssemblyHandle",
            $"Assembly handle not found: {handleId}",
            suggestion: "The handle was never issued here or has been evicted. Call open_assembly with the assembly path to get a handle, or pass assemblyPath directly.",
            alternativeTools: ["open_assembly"]);

    public static string StaleAssemblyHandle(
        AssemblyHandle handle,
        IReadOnlyList<string>? changedFiles = null,
        IReadOnlyList<string>? missingFiles = null)
    {
        if (changedFiles is null || missingFiles is null)
        {
            var inspected = handle.InspectChanges();
            changedFiles ??= inspected.ChangedFiles;
            missingFiles ??= inspected.MissingFiles;
        }

        return missingFiles.Count > 0
            ? JsonHelpers.ErrorWithGuidance(
                "StaleAssemblyHandle",
                $"Assembly handle {handle.Id} is stale: {string.Join(", ", missingFiles)} no longer exists",
                suggestion: "The assembly was moved or deleted. Locate its current path, then call open_assembly with it.",
                alternativeTools: [.. AssemblyDiscoveryTools, "open_assembly"],
                details: new { missingFiles })
            : RebuiltAssemblyHandle(handle, changedFiles);
    }

    private static string RebuiltAssemblyHandle(AssemblyHandle handle, IReadOnlyList<string> changedFiles) =>
        JsonHelpers.ErrorWithGuidance(
            "StaleAssemblyHandle",
            $"Assembly handle {handle.Id} is stale: {string.Join(", ", changedFiles)} changed since it was opened",
            suggestion: "The assembly was rebuilt. Call open_assembly again with recommendedParams to get a fresh handle.",
            alternativeTools: ["open_assembly"],
            recommendedParams: new { assemblyPath = handle.AssemblyPath, additionalAssemblies = handle.AdditionalAssemblies });

    public static string TypeNotFound(
        IInspectionContextProvider contexts,
        string assemblyPath,
        string typeName,
        IReadOnlyList<string>? additionalSearchDirectories = null)
    {
        try
        {
            using var lease = contexts.Acquire(assemblyPath, additionalSearchDirectories);
            return TypeNotFound(lease.Context, typeName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return TypeNotFound(typeName, candidates: [], unresolvedDependencies: [], frameworkHint: null);
        }
    }

    public static string TypeNotFound(IAssemblyInspectionContext context, string typeName, IEnumerable<Type>? searchedTypes = null)
    {
        var loadableTypes = LoadableTypes(context);
        var candidates = SafeSuggest(() => NameSuggestions.ForTypes(searchedTypes ?? loadableTypes, typeName));
        return TypeNotFound(typeName, candidates, context.UnresolvedDependencies, FrameworkHint(context.Framework));
    }

    public static string MemberNotFound(
        Type type,
        string memberName,
        string? memberKind = null,
        string? message = null,
        BindingFlags bindingFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
    {
        var candidates = SafeSuggest(() => NameSuggestions.ForMembers(type, memberName, memberKind, bindingFlags));
        return JsonHelpers.ErrorWithGuidance(
            "MemberNotFound",
            message ?? $"Member '{memberName}' not found in type '{type.FullName ?? type.Name}'",
            suggestion: candidates.Count > 0
                ? $"Did you mean {FormatChoices(candidates)}?"
                : "List the type's members to find the exact name.",
            alternativeTools: MemberDiscoveryTools(memberKind),
            recommendedParams: candidates.Count > 0 ? new { candidates } : null);
    }

    public static string FromException(Exception ex, string operation, string fileNotFoundCode = "DependencyNotFound") => ex switch
    {
        DependencyResolutionException dependency => JsonHelpers.ErrorWithGuidance(
            "DependencyResolutionFailed",
            dependency.Message,
            suggestion: DependencyResolutionHint(dependency.UnresolvedDependencies),
            alternativeTools: ["get_package_graph"]),
        BadImageFormatException => JsonHelpers.ErrorWithGuidance(
            "InvalidAssembly",
            $"Failed to {operation}: {ex.Message}",
            suggestion: "The file is not a managed .NET assembly (it may be a native DLL or a corrupt file). Point assemblyPath at the managed .dll/.exe produced by the build."),
        FileLoadException => DependencyNotFound(ex, operation),
        FileNotFoundException when fileNotFoundCode == "DependencyNotFound" => DependencyNotFound(ex, operation),
        FileNotFoundException => JsonHelpers.ErrorWithGuidance(
            fileNotFoundCode,
            $"Failed to {operation}: {ex.Message}",
            suggestion: "Check the path; it must point at an existing file."),
        UnauthorizedAccessException => JsonHelpers.ErrorWithGuidance(
            "AccessDenied",
            $"Failed to {operation}: {ex.Message}",
            suggestion: "The server process cannot read this path. Check file permissions or copy the file somewhere readable."),
        ArgumentException => JsonHelpers.Error("InvalidArgument", $"Failed to {operation}: {ex.Message}"),
        _ => JsonHelpers.Error("InternalError", $"Failed to {operation}: {ex.Message}")
    };

    private static string DependencyNotFound(Exception ex, string operation) =>
        JsonHelpers.ErrorWithGuidance(
            "DependencyNotFound",
            $"Failed to {operation}: {ex.Message}",
            suggestion: $"A referenced assembly{FileNameClause(ex)} could not be loaded.{NewerFrameworkHint(ex)} {AdditionalAssembliesHint} {PackageGraphHint}",
            alternativeTools: DependencyTools);

    private static string TypeNotFound(
        string typeName, IReadOnlyList<string> candidates, IReadOnlyList<string> unresolvedDependencies, string? frameworkHint)
    {
        var message = $"Type '{typeName}' not found in assembly";
        if (unresolvedDependencies.Count > 0 && candidates.Count == 0)
            return JsonHelpers.ErrorWithGuidance(
                "DependencyResolutionFailed",
                $"{message}; some of its types could not be loaded because dependencies are missing: {string.Join(", ", unresolvedDependencies)}.",
                suggestion: DependencyResolutionHint(unresolvedDependencies, frameworkHint),
                alternativeTools: ["get_package_graph"],
                details: new { unresolvedDependencies });

        var suggestion = candidates.Count > 0
            ? $"Did you mean {FormatChoices(candidates)}? Retry with one of recommendedParams.candidates as typeName."
            : "Browse the assembly's types or search by member name to find the declaring type.";
        if (unresolvedDependencies.Count > 0)
            suggestion += $" If none of these is the type you meant, it may have been skipped because dependencies are missing: {DependencyResolutionHint(unresolvedDependencies, frameworkHint)}";

        return JsonHelpers.ErrorWithGuidance(
            "TypeNotFound",
            message,
            suggestion: suggestion,
            alternativeTools: TypeDiscoveryTools,
            recommendedParams: candidates.Count > 0 ? new { candidates } : null,
            details: unresolvedDependencies.Count > 0 ? new { unresolvedDependencies } : null);
    }

    private static string DependencyResolutionHint(IReadOnlyList<string> unresolvedDependencies, string? frameworkHint = null) =>
        $"The dependencies ({string.Join(", ", unresolvedDependencies)}) were not found next to the assembly or in the NuGet cache. {AdditionalAssembliesHint} {PackageGraphHint}"
        + (frameworkHint is null ? "" : $" {frameworkHint}");

    private static string? FrameworkHint(FrameworkResolution? framework) =>
        framework is null || framework.MissingFrameworks.Count == 0
            ? null
            : $"No reference pack was found for {string.Join(", ", framework.MissingFrameworks)} ({framework.TargetFramework ?? "unknown target framework"}), so those framework types were resolved against the server's runtime; install the matching targeting pack or restore the project.";

    private static string[] MemberDiscoveryTools(string? memberKind) => memberKind?.ToLowerInvariant() switch
    {
        "method" or "property" or "field" or "event" => ["get_type_members", "search_members"],
        "constructor" => ["get_type_members"],
        _ => ["search_members", "get_type_members"]
    };

    private static string[] SimilarFiles(string assemblyPath)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(assemblyPath));
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return [];

            var files = Directory.EnumerateFiles(directory)
                .Where(file => AssemblyExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                .GroupBy(file => Path.GetFileNameWithoutExtension(file), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderBy(file => IsDll(file) ? 0 : 1).First(),
                    StringComparer.OrdinalIgnoreCase);
            return NameSuggestions.Closest(files.Keys, Path.GetFileNameWithoutExtension(assemblyPath), compareSimpleNames: false)
                .Select(name => files[name])
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }

    private static bool IsDll(string file) =>
        string.Equals(Path.GetExtension(file), ".dll", StringComparison.OrdinalIgnoreCase);

    private static Type[] LoadableTypes(IAssemblyInspectionContext context)
    {
        try
        {
            return context.GetTypes().Where(t => !ExtensionMemberReader.IsSkeletonType(t)).ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> SafeSuggest(Func<IReadOnlyList<string>> suggest)
    {
        try
        {
            return suggest();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private static string FormatChoices(IReadOnlyList<string> candidates) =>
        string.Join(" or ", candidates.Take(3).Select(candidate => $"'{candidate}'"));

    private static readonly HashSet<string> FrameworkPublicKeyTokens =
        new(["b03f5f7f11d50a3a", "adb9793829ddae60", "cc7b13ffcd2ddd51", "7cec85d7bea7798e", "31bf3856ad364e35"], StringComparer.OrdinalIgnoreCase);

    private static string NewerFrameworkHint(Exception ex)
    {
        var fileName = ex switch
        {
            FileNotFoundException { FileName: { Length: > 0 } name } => name,
            FileLoadException { FileName: { Length: > 0 } name } => name,
            _ => QuotedAssemblyName().Match(ex.Message) is { Success: true } match ? match.Groups[1].Value : null
        };
        if (fileName == null || !TryParseAssemblyName(fileName, out var assemblyName)) return "";
        var token = Convert.ToHexString(assemblyName.GetPublicKeyToken() ?? []);
        if (assemblyName.Version is not { } version || version.Major <= Environment.Version.Major || !FrameworkPublicKeyTokens.Contains(token)) return "";
        return $" It is a .NET {version.Major} framework assembly, newer than the server's .NET {Environment.Version.Major} runtime, and .NET {version.Major} apps get it from the shared framework rather than their build output:"
            + $" install the .NET {version.Major} SDK or targeting pack (Microsoft.NETCore.App.Ref {version.Major}.0) where the server runs, or restore the package of the same name so the NuGet cache has it; get_assembly_info reports frameworkResolution.";
    }

    [GeneratedRegex(@"'([^']+, Version=[^']+)'")]
    private static partial Regex QuotedAssemblyName();

    private static bool TryParseAssemblyName(string fileName, out AssemblyName assemblyName)
    {
        try
        {
            assemblyName = new AssemblyName(fileName);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or FileLoadException)
        {
            assemblyName = null!;
            return false;
        }
    }

    private static string FileNameClause(Exception ex) => ex switch
    {
        FileNotFoundException { FileName: { Length: > 0 } name } => $" ('{name}')",
        FileLoadException { FileName: { Length: > 0 } name } => $" ('{name}')",
        _ => ""
    };
}

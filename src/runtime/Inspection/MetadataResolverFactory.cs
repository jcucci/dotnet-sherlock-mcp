using System.Reflection;
using Sherlock.MCP.Runtime.ProjectAssets;

namespace Sherlock.MCP.Runtime.Inspection;

internal static class MetadataResolverFactory
{
    private const int TierAssemblyDirectory = 0;
    private const int TierFrameworkAndAssets = 1;
    private const int TierAdditionalDirectories = 2;
    private const int TierNuGetCache = 3;
    private const int TierHostRuntime = 4;

    public static (MetadataAssemblyResolver Resolver, FrameworkResolution Framework) Create(
        string assemblyPath, IReadOnlyList<string>? additionalSearchDirectories = null)
    {
        var seenPaths = new HashSet<string>(PathComparers.Comparer);
        var candidates = new List<AssemblyCandidate>();

        var fullPath = Path.GetFullPath(assemblyPath);
        if (File.Exists(fullPath)) AddPath(candidates, seenPaths, fullPath, TierAssemblyDirectory);

        AddDllsFromDirectory(candidates, seenPaths, Path.GetDirectoryName(fullPath), TierAssemblyDirectory);

        var assets = ProjectAssetsLocator.Locate(fullPath);
        var framework = FrameworkReferenceResolver.Resolve(fullPath, assets);
        foreach (var directory in framework.SearchDirectories)
            AddDllsFromDirectory(candidates, seenPaths, directory, TierFrameworkAndAssets);
        if (assets != null)
            AddPaths(candidates, seenPaths, assets.ResolveDependencyPaths(), TierFrameworkAndAssets);

        if (additionalSearchDirectories != null)
            foreach (var directory in additionalSearchDirectories)
                AddDllsFromDirectory(candidates, seenPaths, directory, TierAdditionalDirectories);

        if (assets == null && NuGetCacheProbe.TryParseCacheLayout(fullPath, out var consumingTfm, out var packageId))
            AddPaths(candidates, seenPaths, NuGetCacheProbe.EnumerateCandidateDependencyDlls(consumingTfm, packageId), TierNuGetCache);
        else if (framework.MissingFrameworks.Count > 0 && framework.TargetFramework is { } targetFramework)
            AddPaths(candidates, seenPaths, NuGetCacheProbe.EnumerateCandidateDependencyDlls(targetFramework, excludePackageId: string.Empty), TierNuGetCache);

        if (framework.Kind == FrameworkResolutionKind.ReferencePack)
            AddDllsFromDirectory(candidates, seenPaths, FrameworkReferenceResolver.HostRuntimeDirectory(), TierHostRuntime);

        return (new InMemoryAssemblyResolver(candidates), framework);
    }

    private static void AddDllsFromDirectory(
        List<AssemblyCandidate> candidates, HashSet<string> seenPaths, string? directory, int tier)
    {
        foreach (var dll in EnumerateDlls(directory))
            AddPath(candidates, seenPaths, dll, tier);
    }

    private static void AddPaths(
        List<AssemblyCandidate> candidates, HashSet<string> seenPaths, IEnumerable<string> dlls, int tier)
    {
        foreach (var dll in dlls)
            AddPath(candidates, seenPaths, dll, tier);
    }

    private static string[] EnumerateDlls(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return [];

        try
        {
            return Directory.Exists(directory) ? Directory.GetFiles(directory, "*.dll", SearchOption.TopDirectoryOnly) : [];
        }
        catch { return []; }
    }

    private static void AddPath(List<AssemblyCandidate> candidates, HashSet<string> seenPaths, string dll, int tier)
    {
        string normalized;
        try { normalized = Path.GetFullPath(dll); }
        catch { return; }

        if (seenPaths.Add(normalized))
            candidates.Add(new AssemblyCandidate(normalized, tier));
    }
}

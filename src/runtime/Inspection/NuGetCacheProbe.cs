using System.Collections.Concurrent;
using Sherlock.MCP.Runtime.ProjectAssets;

namespace Sherlock.MCP.Runtime.Inspection;

public static class NuGetCacheProbe
{
    internal static string GetCacheRoot()
    {
        var overridePath = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (!string.IsNullOrWhiteSpace(overridePath)) return overridePath;
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(userProfile, ".nuget", "packages");
    }

    internal static bool TryParseCacheLayout(string fullAssemblyPath, out string consumingTfm, out string packageId)
    {
        consumingTfm = "";
        packageId = "";

        var cacheRoot = GetCacheRoot();
        if (string.IsNullOrWhiteSpace(cacheRoot) || !Directory.Exists(cacheRoot)) return false;

        var fullCacheRoot = Path.GetFullPath(cacheRoot);
        var normalized = Path.GetFullPath(fullAssemblyPath);
        if (!normalized.StartsWith(EnsureTrailingSeparator(fullCacheRoot), PathComparers.Comparison)) return false;

        var relative = Path.GetRelativePath(fullCacheRoot, normalized);
        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Length < 5) return false;

        var folderKind = segments[2];
        if (!folderKind.Equals("lib", StringComparison.OrdinalIgnoreCase) && !folderKind.Equals("ref", StringComparison.OrdinalIgnoreCase))
            return false;

        packageId = segments[0];
        consumingTfm = segments[3];
        return true;
    }

    internal static List<string> EnumerateCandidateDependencyDlls(string consumingTfm, string excludePackageId)
    {
        var cacheRoot = GetCacheRoot();
        if (string.IsNullOrWhiteSpace(cacheRoot) || !Directory.Exists(cacheRoot)) return [];

        var snapshot = GetSnapshot(Path.GetFullPath(cacheRoot));
        var cached = snapshot.Results.GetOrAdd(
            consumingTfm,
            tfm => new Lazy<CandidateDll[]>(() => ResolveCandidates(snapshot.Packages, tfm), LazyThreadSafetyMode.ExecutionAndPublication));
        var all = cached.Value;
        var hasExclude = !string.IsNullOrEmpty(excludePackageId);
        var result = new List<string>(all.Length);
        foreach (var candidate in all)
        {
            if (!hasExclude || !candidate.PackageId.Equals(excludePackageId, StringComparison.OrdinalIgnoreCase))
                result.Add(candidate.Path);
        }
        return result;
    }

    public static void InvalidateCache()
    {
        var state = CurrentState;
        Volatile.Write(ref state.Snapshot, null);
        Interlocked.Increment(ref state.InvalidationCount);
    }

    internal static long InvalidationCount => Volatile.Read(ref CurrentState.InvalidationCount);

    internal static TimeProvider Clock { get; set; } = TimeProvider.System;

    internal static void ResetCache() => InvalidateCache();

    internal static IDisposable BeginTestScope()
    {
        var previous = ScopedState.Value;
        ScopedState.Value = new ProbeState();
        return new ScopeRestorer(previous);
    }

    private static CacheSnapshot GetSnapshot(string root)
    {
        var state = CurrentState;
        var rootWriteTime = SafeGetLastWriteTimeUtc(root);
        var current = Volatile.Read(ref state.Snapshot);
        if (current is not null && current.IsValidFor(root, rootWriteTime)) return current;

        lock (state.Lock)
        {
            current = Volatile.Read(ref state.Snapshot);
            if (current is not null && current.IsValidFor(root, rootWriteTime)) return current;

            var rebuilt = new CacheSnapshot(root, rootWriteTime, Clock.GetTimestamp(), BuildPackageIndex(root));
            Volatile.Write(ref state.Snapshot, rebuilt);
            return rebuilt;
        }
    }

    private static PackageEntry[] BuildPackageIndex(string root)
    {
        var packages = new List<PackageEntry>();
        foreach (var packageDir in SafeEnumerateDirectories(root).OrderBy(d => d, StringComparer.Ordinal))
        {
            try
            {
                var version = NuGetVersions.PickHighest(SafeEnumerateDirectories(packageDir).Select(Path.GetFileName).Where(n => n is not null).Cast<string>());
                if (version is null) continue;

                var libDir = Path.Combine(packageDir, version, "lib");
                if (!Directory.Exists(libDir)) continue;

                var tfms = SafeEnumerateDirectories(libDir).Select(Path.GetFileName).Where(n => n is not null).Cast<string>().ToArray();
                packages.Add(new PackageEntry(Path.GetFileName(packageDir), libDir, tfms));
            }
            catch { }
        }
        return [.. packages];
    }

    private static CandidateDll[] ResolveCandidates(PackageEntry[] packages, string consumingTfm)
    {
        var candidates = new List<CandidateDll>();
        foreach (var package in packages)
        {
            var tfm = TargetFrameworkNames.PickCompatible(package.Tfms, consumingTfm);
            if (tfm is null) continue;

            try
            {
                var dlls = Directory.GetFiles(Path.Combine(package.LibDir, tfm), "*.dll", SearchOption.TopDirectoryOnly);
                Array.Sort(dlls, StringComparer.Ordinal);
                foreach (var dll in dlls)
                    candidates.Add(new CandidateDll(package.PackageId, dll));
            }
            catch { }
        }
        return [.. candidates];
    }

    private static DateTime SafeGetLastWriteTimeUtc(string directory)
    {
        try
        {
            return Directory.GetLastWriteTimeUtc(directory);
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    private static readonly TimeSpan SnapshotTtl = TimeSpan.FromMinutes(5);

    private static readonly ProbeState GlobalState = new();

    private static readonly AsyncLocal<ProbeState?> ScopedState = new();

    private static ProbeState CurrentState => ScopedState.Value ?? GlobalState;

    private sealed class ProbeState
    {
        public readonly object Lock = new();
        public CacheSnapshot? Snapshot;
        public long InvalidationCount;
    }

    private sealed class ScopeRestorer(ProbeState? previous) : IDisposable
    {
        public void Dispose() => ScopedState.Value = previous;
    }

    private readonly record struct CandidateDll(string PackageId, string Path);

    private sealed record PackageEntry(string PackageId, string LibDir, string[] Tfms);

    private sealed class CacheSnapshot(string root, DateTime rootWriteTimeUtc, long builtAtTimestamp, PackageEntry[] packages)
    {
        public PackageEntry[] Packages { get; } = packages;

        public ConcurrentDictionary<string, Lazy<CandidateDll[]>> Results { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool IsValidFor(string candidateRoot, DateTime candidateWriteTimeUtc) =>
            string.Equals(root, candidateRoot, PathComparers.Comparison)
            && rootWriteTimeUtc == candidateWriteTimeUtc
            && Clock.GetElapsedTime(builtAtTimestamp) < SnapshotTtl;
    }

    private static string[] SafeEnumerateDirectories(string directory)
    {
        try
        {
            return Directory.GetDirectories(directory);
        }
        catch
        {
            return [];
        }
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;
}

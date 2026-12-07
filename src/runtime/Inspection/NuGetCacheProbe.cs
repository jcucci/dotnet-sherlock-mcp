using System.Collections.Concurrent;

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
                var version = PickHighestVersion(SafeEnumerateDirectories(packageDir).Select(Path.GetFileName).Where(n => n is not null).Cast<string>().ToArray());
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
            var tfm = PickCompatibleTfm(package.Tfms, consumingTfm);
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

    private static string? PickHighestVersion(string[] versions)
    {
        if (versions.Length == 0) return null;
        var parsed = versions
            .Select(v => (raw: v, parsed: TryParseVersion(v), isStable: !v.Contains('-')))
            .Where(p => p.parsed is not null)
            .ToArray();
        if (parsed.Length > 0)
            return parsed
                .OrderByDescending(p => p.isStable)
                .ThenByDescending(p => p.parsed!)
                .ThenByDescending(p => p.raw, StringComparer.OrdinalIgnoreCase)
                .First().raw;
        return versions.OrderByDescending(v => v, StringComparer.OrdinalIgnoreCase).First();
    }

    private static Version? TryParseVersion(string raw)
    {
        var core = raw.AsSpan();
        var cut = core.IndexOfAny('-', '+');
        if (cut >= 0) core = core[..cut];
        return Version.TryParse(core, out var v) ? v : null;
    }

    private static string? PickCompatibleTfm(string[] availableTfms, string requested)
    {
        var exact = availableTfms.FirstOrDefault(t => t.Equals(requested, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;

        var target = ParseTfm(requested);
        return availableTfms
            .Select(t => (raw: t, parsed: ParseTfm(t)))
            .Where(t => IsCompatible(t.parsed, target))
            .OrderByDescending(t => CompatibilityRank(t.parsed.family, target.family))
            .ThenByDescending(t => t.parsed.version)
            .ThenBy(t => t.raw, StringComparer.OrdinalIgnoreCase)
            .Select(t => t.raw)
            .FirstOrDefault();
    }

    private static bool IsCompatible((TfmFamily family, Version version) available, (TfmFamily family, Version version) target) =>
        target.family switch
        {
            TfmFamily.NetCore => available.family switch
            {
                TfmFamily.NetCore => available.version <= target.version,
                TfmFamily.NetCoreApp => true,
                TfmFamily.NetStandard => available.version <= new Version(2, 1),
                _ => false
            },
            TfmFamily.NetCoreApp => available.family switch
            {
                TfmFamily.NetCoreApp => available.version <= target.version,
                TfmFamily.NetStandard => available.version <= new Version(2, 1),
                _ => false
            },
            TfmFamily.NetStandard => available.family == TfmFamily.NetStandard && available.version <= target.version,
            TfmFamily.NetFramework => (available.family == TfmFamily.NetFramework && available.version <= target.version)
                || (available.family == TfmFamily.NetStandard && available.version <= new Version(2, 0)),
            _ => false
        };

    private static int CompatibilityRank(TfmFamily available, TfmFamily target)
    {
        if (available == target) return 3;
        return available switch
        {
            TfmFamily.NetCore or TfmFamily.NetCoreApp => 2,
            TfmFamily.NetStandard => 1,
            _ => 0
        };
    }

    private enum TfmFamily { NetCore, NetCoreApp, NetStandard, NetFramework, Unknown }

    private static (TfmFamily family, Version version) ParseTfm(string tfm)
    {
        var lower = tfm.ToLowerInvariant();
        if (lower.StartsWith("netstandard", StringComparison.Ordinal))
            return (TfmFamily.NetStandard, TryParseVersion(lower[11..]) ?? new Version(0, 0));
        if (lower.StartsWith("netcoreapp", StringComparison.Ordinal))
            return (TfmFamily.NetCoreApp, TryParseVersion(lower[10..]) ?? new Version(0, 0));
        if (lower.StartsWith("net", StringComparison.Ordinal) && !lower.Contains("framework"))
        {
            var rest = lower[3..];
            if (IsFrameworkStyleTfm(rest))
                return (TfmFamily.NetFramework, ParseFrameworkStyleVersion(rest));
            var version = TryParseVersion(rest);
            if (version is not null) return (TfmFamily.NetCore, version);
        }
        return (TfmFamily.Unknown, new Version(0, 0));
    }

    private static bool IsFrameworkStyleTfm(string rest)
    {
        if (rest.Length is not (2 or 3)) return false;
        foreach (var ch in rest)
            if (!char.IsDigit(ch)) return false;
        return rest[0] is >= '1' and <= '4';
    }

    private static Version ParseFrameworkStyleVersion(string rest)
    {
        var major = rest[0] - '0';
        var minor = rest[1] - '0';
        if (rest.Length == 2) return new Version(major, minor);
        return new Version(major, minor, rest[2] - '0');
    }
}

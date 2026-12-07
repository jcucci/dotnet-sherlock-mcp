using System.Collections.Concurrent;
using System.Reflection;
using Sherlock.MCP.Runtime.ExtensionMembers;
using Sherlock.MCP.Runtime.Inspection;

namespace Sherlock.MCP.Runtime.Completions;

public sealed class CompletionService : ICompletionService
{
    public const int MaxValues = 100;

    internal const int MaxCachedTypeNameLists = 32;

    private static readonly TimeSpan PackageIdsCacheTtl = TimeSpan.FromSeconds(30);

    private static readonly EnumerationOptions DirectoryEnumeration = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false
    };

    private sealed class CachedTypeNames(long stampTicks, long length, string[] names, long lastAccess)
    {
        public long StampTicks { get; } = stampTicks;

        public long Length { get; } = length;

        public string[] Names { get; } = names;

        public long LastAccess = lastAccess;
    }

    private sealed record CachedPackageIds(string Root, DateTime LastWriteUtc, long BuiltAtTimestamp, string[] Names);

    private readonly ConcurrentDictionary<string, CachedTypeNames> _typeNames = new(PathComparers.Comparer);
    private readonly IInspectionContextProvider _contexts;
    private readonly IXmlDocService _xmlDocs;
    private readonly IRecentAssemblyRegistry _recentAssemblies;
    private readonly TimeProvider _time;
    private readonly object _packageIdsLock = new();
    private CachedPackageIds? _packageIdsCache;
    private long _typeNamesAccessCounter;
    private int _evictingTypeNames;
    private int _packageIdScanCount;

    public CompletionService(IInspectionContextProvider contexts, IXmlDocService xmlDocs, IRecentAssemblyRegistry recentAssemblies)
        : this(contexts, xmlDocs, recentAssemblies, TimeProvider.System)
    {
    }

    internal CompletionService(
        IInspectionContextProvider contexts,
        IXmlDocService xmlDocs,
        IRecentAssemblyRegistry recentAssemblies,
        TimeProvider time)
    {
        _contexts = contexts;
        _xmlDocs = xmlDocs;
        _recentAssemblies = recentAssemblies;
        _time = time;
    }

    internal int CachedTypeNameCount => _typeNames.Count;

    internal int PackageIdScanCount => Volatile.Read(ref _packageIdScanCount);

    public CompletionValues CompleteAssemblyPath(string value)
    {
        var expanded = ExpandHome(value);
        var normalizedQuery = expanded.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0
            ? TryGetFullPath(expanded)
            : null;
        var recent = _recentAssemblies.GetRecent()
            .Where(path => MatchesRecent(path, expanded, normalizedQuery))
            .OrderBy(path => StartsWithRecent(path, expanded, normalizedQuery) ? 0 : 1);
        var listed = ListDirectoryCandidates(expanded);
        return Page(recent.Concat(listed).Distinct(PathComparers.Comparer));
    }

    public CompletionValues CompleteTypeName(string assemblyPath, string value)
    {
        var expanded = ExpandHome(assemblyPath);
        var names = GetTypeNames(expanded);
        return names.Length == 0 ? CompletionValues.Empty : Page(Rank(names, value, SimpleTypeName));
    }

    public CompletionValues CompleteMemberId(string assemblyPath, string value)
    {
        var expanded = ExpandHome(assemblyPath);
        if (!File.Exists(expanded)) return CompletionValues.Empty;

        return Page(Rank(_xmlDocs.GetDocumentedMemberIds(expanded), value, SimpleMemberName));
    }

    public CompletionValues CompletePackageId(string value)
    {
        var packageIds = GetCachedPackageIds();
        return Page(Rank(packageIds, value, simpleName: null));
    }

    public CompletionValues CompletePackageVersion(string packageId, string value)
    {
        if (!IsSafeSegment(packageId)) return CompletionValues.Empty;

        var versions = SafeListDirectoryNames(Path.Combine(NuGetCacheProbe.GetCacheRoot(), packageId.ToLowerInvariant()))
            .Where(version => version.StartsWith(value, StringComparison.OrdinalIgnoreCase));
        return Page(NuGetVersions.SortDescending(versions));
    }

    private string[] GetCachedPackageIds()
    {
        var cacheRoot = NuGetCacheProbe.GetCacheRoot();
        if (string.IsNullOrWhiteSpace(cacheRoot)) return [];

        string fullRoot;
        try { fullRoot = Path.GetFullPath(cacheRoot); }
        catch { return []; }

        if (!Directory.Exists(fullRoot)) return [];

        var writeTime = SafeGetLastWriteTimeUtc(fullRoot);
        var current = Volatile.Read(ref _packageIdsCache);
        if (IsValidPackageIdsCache(current, fullRoot, writeTime))
            return current!.Names;

        lock (_packageIdsLock)
        {
            current = Volatile.Read(ref _packageIdsCache);
            if (IsValidPackageIdsCache(current, fullRoot, writeTime))
                return current!.Names;

            var names = SafeListDirectoryNames(fullRoot);
            Interlocked.Increment(ref _packageIdScanCount);
            var rebuilt = new CachedPackageIds(fullRoot, writeTime, _time.GetTimestamp(), names);
            Volatile.Write(ref _packageIdsCache, rebuilt);
            return names;
        }
    }

    private bool IsValidPackageIdsCache(CachedPackageIds? cached, string fullRoot, DateTime writeTime) =>
        cached is not null
        && string.Equals(cached.Root, fullRoot, PathComparers.Comparison)
        && cached.LastWriteUtc == writeTime
        && _time.GetElapsedTime(cached.BuiltAtTimestamp) < PackageIdsCacheTtl;

    private string[] GetTypeNames(string assemblyPath)
    {
        var file = TryGetFileInfo(assemblyPath);
        if (file is null || !file.Exists) return [];

        var key = file.FullName;
        var stampTicks = file.LastWriteTimeUtc.Ticks;
        if (_typeNames.TryGetValue(key, out var cached) && cached.StampTicks == stampTicks && cached.Length == file.Length)
        {
            Interlocked.Exchange(ref cached.LastAccess, Interlocked.Increment(ref _typeNamesAccessCounter));
            return cached.Names;
        }

        if (!TryLoadTypeNames(key, out var names, out var cacheable))
            return [];

        if (cacheable)
        {
            var access = Interlocked.Increment(ref _typeNamesAccessCounter);
            _typeNames[key] = new CachedTypeNames(stampTicks, file.Length, names, access);
            EvictTypeNamesOverflow();
        }
        return names;
    }

    private void EvictTypeNamesOverflow()
    {
        if (_typeNames.Count <= MaxCachedTypeNameLists) return;
        if (Interlocked.CompareExchange(ref _evictingTypeNames, 1, 0) != 0) return;

        try
        {
            var overflow = _typeNames.Count - MaxCachedTypeNameLists;
            if (overflow <= 0) return;

            var victims = _typeNames
                .OrderBy(pair => Interlocked.Read(ref pair.Value.LastAccess))
                .Take(overflow)
                .ToArray();

            foreach (var victim in victims)
                _typeNames.TryRemove(victim);
        }
        finally
        {
            Volatile.Write(ref _evictingTypeNames, 0);
        }
    }

    private bool TryLoadTypeNames(string assemblyPath, out string[] names, out bool cacheable)
    {
        try
        {
            using var lease = _contexts.Acquire(assemblyPath);
            IEnumerable<Type?> types;
            try
            {
                types = lease.Context.GetTypes().ToArray();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types;
            }

            names = types
                .OfType<Type>()
                .Where(type => (type.IsPublic || type.IsNestedPublic) && !ExtensionMemberReader.IsSkeletonType(type))
                .Select(type => type.FullName)
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            cacheable = true;
            return true;
        }
        catch (BadImageFormatException)
        {
            names = [];
            cacheable = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            names = [];
            cacheable = false;
            return false;
        }
    }

    private static IEnumerable<string> Rank(IEnumerable<string> candidates, string value, Func<string, string>? simpleName) =>
        candidates
            .Select(candidate => (candidate, rank: MatchRank(candidate, value, simpleName)))
            .Where(match => match.rank >= 0)
            .OrderBy(match => match.rank)
            .ThenBy(match => match.candidate, StringComparer.Ordinal)
            .Select(match => match.candidate);

    private static int MatchRank(string candidate, string value, Func<string, string>? simpleName)
    {
        if (candidate.StartsWith(value, StringComparison.OrdinalIgnoreCase)) return 0;
        if (simpleName is not null && simpleName(candidate).StartsWith(value, StringComparison.OrdinalIgnoreCase)) return 1;
        return candidate.Contains(value, StringComparison.OrdinalIgnoreCase) ? 2 : -1;
    }

    private static string SimpleTypeName(string fullName) =>
        fullName[(fullName.LastIndexOfAny(['.', '+']) + 1)..];

    private static string SimpleMemberName(string memberId)
    {
        var withoutPrefix = memberId.Length > 2 && memberId[1] == ':' ? memberId[2..] : memberId;
        var paren = withoutPrefix.IndexOf('(');
        var name = paren >= 0 ? withoutPrefix[..paren] : withoutPrefix;
        return name[(name.LastIndexOf('.') + 1)..];
    }

    private static CompletionValues Page(IEnumerable<string> ordered)
    {
        var all = ordered.ToArray();
        return new CompletionValues(all.Take(MaxValues).ToArray(), all.Length, all.Length > MaxValues);
    }

    private static bool MatchesRecent(string recentPath, string expanded, string? normalizedQuery) =>
        recentPath.Contains(expanded, StringComparison.OrdinalIgnoreCase)
        || (normalizedQuery is not null && recentPath.StartsWith(normalizedQuery, StringComparison.OrdinalIgnoreCase));

    private static bool StartsWithRecent(string recentPath, string expanded, string? normalizedQuery) =>
        recentPath.StartsWith(expanded, StringComparison.OrdinalIgnoreCase)
        || (normalizedQuery is not null && recentPath.StartsWith(normalizedQuery, StringComparison.OrdinalIgnoreCase));

    private static string[] ListDirectoryCandidates(string expanded)
    {
        var lastSeparator = expanded.LastIndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        if (lastSeparator < 0) return [];

        try
        {
            var rawDirectory = lastSeparator == 0 ? expanded[..1] : expanded[..(lastSeparator + 1)];
            var directory = Path.GetFullPath(rawDirectory);
            if (!Directory.Exists(directory)) return [];

            var fragment = expanded[(lastSeparator + 1)..];
            var results = new List<string>();
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", DirectoryEnumeration))
            {
                if (!entry.Name.StartsWith(fragment, StringComparison.OrdinalIgnoreCase)) continue;

                if (entry is DirectoryInfo)
                    results.Add(Path.TrimEndingDirectorySeparator(entry.FullName) + Path.DirectorySeparatorChar);
                else if (IsAssemblyExtension(entry.Extension))
                    results.Add(entry.FullName);
            }

            results.Sort(StringComparer.Ordinal);
            return [.. results];
        }
        catch
        {
            return [];
        }
    }

    private static bool IsAssemblyExtension(string extension) =>
        extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".exe", StringComparison.OrdinalIgnoreCase);

    private static FileInfo? TryGetFileInfo(string path)
    {
        try { return new FileInfo(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private static string? TryGetFullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private static DateTime SafeGetLastWriteTimeUtc(string directory)
    {
        try { return Directory.GetLastWriteTimeUtc(directory); }
        catch { return DateTime.MinValue; }
    }

    private static string ExpandHome(string value) =>
        value == "~" || value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith($"~{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + value[1..]
            : value;

    private static string[] SafeListDirectoryNames(string directory)
    {
        try
        {
            return Directory.Exists(directory)
                ? Directory.GetDirectories(directory).Select(Path.GetFileName).OfType<string>().ToArray()
                : [];
        }
        catch
        {
            return [];
        }
    }

    private static bool IsSafeSegment(string value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && value is not "." and not "..";
}

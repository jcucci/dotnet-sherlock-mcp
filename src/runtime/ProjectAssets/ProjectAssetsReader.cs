using System.Collections.Concurrent;
using System.Text.Json;
using Sherlock.MCP.Runtime.Inspection;

namespace Sherlock.MCP.Runtime.ProjectAssets;

public static class ProjectAssetsReader
{
    private const string Placeholder = "_._";

    internal const int MaxCachedFiles = 32;

    private static readonly ConcurrentDictionary<string, Lazy<CachedAssets>> Cache = new(PathComparers.Comparer);
    private static int _count;
    private static int _evicting;
    private static long _accessCounter;

    public static ProjectAssetsFile Read(string assetsPath)
    {
        var fullPath = Path.GetFullPath(assetsPath);
        var stamp = ReadStamp(fullPath);

        while (true)
        {
            if (!Cache.TryGetValue(fullPath, out var lazy))
            {
                var candidate = new Lazy<CachedAssets>(() => Load(fullPath), LazyThreadSafetyMode.ExecutionAndPublication);
                if (!Cache.TryAdd(fullPath, candidate))
                    continue;

                Interlocked.Increment(ref _count);
                lazy = candidate;
            }

            CachedAssets cached;
            try
            {
                cached = lazy.Value;
            }
            catch
            {
                RemoveEntry(fullPath, lazy);
                throw;
            }

            if (cached.Stamp != stamp)
            {
                stamp = ReadStamp(fullPath);
                if (cached.Stamp != stamp)
                {
                    RemoveEntry(fullPath, lazy);
                    continue;
                }
            }

            Interlocked.Exchange(ref cached.LastAccess, Interlocked.Increment(ref _accessCounter));
            EvictOverflow();
            return cached.File;
        }
    }

    internal static int CachedFileCount => Cache.Count;

    internal static void ResetCache()
    {
        Cache.Clear();
        Volatile.Write(ref _count, 0);
    }

    private static (long Ticks, long Length) ReadStamp(string fullPath)
    {
        var info = new FileInfo(fullPath);
        if (!info.Exists)
            throw new FileNotFoundException($"Assets file not found: {fullPath}", fullPath);

        return (info.LastWriteTimeUtc.Ticks, info.Length);
    }

    private static bool RemoveEntry(string fullPath, Lazy<CachedAssets> lazy)
    {
        if (!Cache.TryRemove(new KeyValuePair<string, Lazy<CachedAssets>>(fullPath, lazy)))
            return false;

        Interlocked.Decrement(ref _count);
        return true;
    }

    private static void EvictOverflow()
    {
        if (Volatile.Read(ref _count) <= MaxCachedFiles) return;
        if (Interlocked.CompareExchange(ref _evicting, 1, 0) != 0) return;

        try
        {
            var overflow = Volatile.Read(ref _count) - MaxCachedFiles;
            if (overflow <= 0) return;

            var victims = Cache
                .Where(pair => pair.Value.IsValueCreated)
                .OrderBy(pair => Interlocked.Read(ref pair.Value.Value.LastAccess))
                .Take(overflow)
                .ToArray();

            foreach (var pair in victims)
                RemoveEntry(pair.Key, pair.Value);
        }
        finally
        {
            Volatile.Write(ref _evicting, 0);
        }
    }

    private static CachedAssets Load(string fullPath)
    {
        try
        {
            using var stream = File.OpenRead(fullPath);
            var stamp = (File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks, stream.Length);
            using var document = JsonDocument.Parse(stream);
            return new CachedAssets(stamp, Parse(fullPath, document.RootElement));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"'{fullPath}' is not a valid project.assets.json file: {ex.Message}", ex);
        }
    }

    private static ProjectAssetsFile Parse(string fullPath, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"'{fullPath}' is not a valid project.assets.json file: the root is not an object.");

        var project = Property(root, "project");
        var restore = Property(project, "restore");
        var frameworks = Property(project, "frameworks");
        var aliasesByShortName = AliasesByShortName(frameworks);
        var distinctAliases = aliasesByShortName.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var libraryPaths = LibraryPaths(Property(root, "libraries"));

        var targets = ParseTargets(Property(root, "targets"), aliasesByShortName, distinctAliases, libraryPaths);
        var directDependencies = new Dictionary<string, IReadOnlyList<AssetsDependency>>(StringComparer.OrdinalIgnoreCase);
        var parsedFrameworks = new Dictionary<string, AssetsFramework>(StringComparer.OrdinalIgnoreCase);

        if (frameworks.ValueKind == JsonValueKind.Object)
        {
            foreach (var framework in frameworks.EnumerateObject())
            {
                var alias = AliasOf(framework.Name, framework.Value);
                directDependencies.TryAdd(alias, ParseDirectDependencies(framework.Value));
                parsedFrameworks.TryAdd(alias, ParseFramework(framework.Value));
            }
        }

        return new ProjectAssetsFile(
            AssetsPath: fullPath,
            ProjectName: Text(restore, "projectName"),
            ProjectPath: Text(restore, "projectPath"),
            PackageFolders: Names(Property(root, "packageFolders")),
            Targets: targets,
            DirectDependencies: directDependencies,
            Frameworks: parsedFrameworks);
    }

    private static AssetsTarget[] ParseTargets(
        JsonElement targetsElement,
        Dictionary<string, string> aliasesByShortName,
        string[] distinctAliases,
        Dictionary<string, string> libraryPaths)
    {
        if (targetsElement.ValueKind != JsonValueKind.Object) return [];

        var targets = new List<AssetsTarget>();
        foreach (var target in targetsElement.EnumerateObject())
            targets.Add(ParseTarget(target.Name, target.Value, aliasesByShortName, distinctAliases, libraryPaths));
        return [.. targets];
    }

    private static AssetsTarget ParseTarget(
        string key,
        JsonElement target,
        Dictionary<string, string> aliasesByShortName,
        string[] distinctAliases,
        Dictionary<string, string> libraryPaths)
    {
        var separator = key.IndexOf('/');
        var framework = separator < 0 ? key : key[..separator];
        var runtimeIdentifier = separator < 0 ? null : key[(separator + 1)..];
        var shortName = TargetFrameworkNames.ToShortName(framework) ?? framework;
        var alias = aliasesByShortName.TryGetValue(shortName, out var mapped)
            ? mapped
            : TargetFrameworkNames.AliasForTargetKey(distinctAliases, shortName) ?? framework;

        var libraries = new List<AssetsLibrary>();
        if (target.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in target.EnumerateObject())
            {
                if (ParseLibrary(entry.Name, entry.Value, libraryPaths) is { } library)
                    libraries.Add(library);
            }
        }

        return new AssetsTarget(alias, runtimeIdentifier, [.. libraries]);
    }

    private static AssetsLibrary? ParseLibrary(string key, JsonElement library, Dictionary<string, string> libraryPaths)
    {
        var separator = key.IndexOf('/');
        if (separator <= 0) return null;

        return new AssetsLibrary(
            Id: key[..separator],
            Version: key[(separator + 1)..],
            Type: Text(library, "type") ?? "package",
            Path: libraryPaths.GetValueOrDefault(key),
            Dependencies: ParseLibraryDependencies(Property(library, "dependencies")),
            CompileAssets: Assets(Property(library, "compile")),
            RuntimeAssets: Assets(Property(library, "runtime")),
            Framework: Text(library, "framework") is { } framework ? TargetFrameworkNames.ToShortName(framework) ?? framework : null);
    }

    private static AssetsDependency[] ParseLibraryDependencies(JsonElement dependenciesElement)
    {
        if (dependenciesElement.ValueKind != JsonValueKind.Object) return [];

        var dependencies = new List<AssetsDependency>();
        foreach (var dependency in dependenciesElement.EnumerateObject())
            dependencies.Add(new AssetsDependency(dependency.Name, dependency.Value.ValueKind == JsonValueKind.String ? dependency.Value.GetString() ?? "" : ""));
        return [.. dependencies];
    }

    private static AssetsDependency[] ParseDirectDependencies(JsonElement framework)
    {
        var dependenciesElement = Property(framework, "dependencies");
        if (dependenciesElement.ValueKind != JsonValueKind.Object) return [];

        var dependencies = new List<AssetsDependency>();
        foreach (var dependency in dependenciesElement.EnumerateObject())
        {
            if (string.Equals(Text(dependency.Value, "target"), "Reference", StringComparison.OrdinalIgnoreCase))
                continue;
            dependencies.Add(new AssetsDependency(dependency.Name, Text(dependency.Value, "version") ?? ""));
        }
        return [.. dependencies];
    }

    private static AssetsFramework ParseFramework(JsonElement framework)
    {
        var downloadsElement = Property(framework, "downloadDependencies");
        var downloads = new List<AssetsDependency>();
        if (downloadsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var dependency in downloadsElement.EnumerateArray())
            {
                if (Text(dependency, "name") is { } name)
                    downloads.Add(new AssetsDependency(name, Text(dependency, "version") ?? ""));
            }
        }

        return new AssetsFramework(
            FrameworkReferences: Names(Property(framework, "frameworkReferences")),
            DownloadDependencies: [.. downloads]);
    }

    private static Dictionary<string, string> AliasesByShortName(JsonElement frameworks)
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (frameworks.ValueKind != JsonValueKind.Object) return aliases;

        foreach (var framework in frameworks.EnumerateObject())
        {
            var alias = AliasOf(framework.Name, framework.Value);
            var shortName = TargetFrameworkNames.ToShortName(Text(framework.Value, "framework")) ?? framework.Name;
            aliases.TryAdd(shortName, alias);
            aliases.TryAdd(alias, alias);
        }
        return aliases;
    }

    private static string AliasOf(string name, JsonElement framework) => Text(framework, "targetAlias") ?? name;

    private static Dictionary<string, string> LibraryPaths(JsonElement libraries)
    {
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (libraries.ValueKind != JsonValueKind.Object) return paths;

        foreach (var library in libraries.EnumerateObject())
        {
            if (Text(library.Value, "path") is { } path)
                paths.TryAdd(library.Name, path);
        }
        return paths;
    }

    private static string[] Assets(JsonElement assets)
    {
        if (assets.ValueKind != JsonValueKind.Object) return [];

        var names = new List<string>();
        foreach (var property in assets.EnumerateObject())
        {
            if (!Path.GetFileName(property.Name).Equals(Placeholder, StringComparison.Ordinal))
                names.Add(property.Name);
        }
        return [.. names];
    }

    private static string[] Names(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return [];

        var names = new List<string>();
        foreach (var property in element.EnumerateObject())
            names.Add(property.Name);
        return [.. names];
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private sealed class CachedAssets((long Ticks, long Length) stamp, ProjectAssetsFile file)
    {
        public (long Ticks, long Length) Stamp { get; } = stamp;

        public ProjectAssetsFile File { get; } = file;

        public long LastAccess;
    }
}

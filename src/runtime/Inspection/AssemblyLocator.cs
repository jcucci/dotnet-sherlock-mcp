using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Sherlock.MCP.Runtime.Il;

namespace Sherlock.MCP.Runtime.Inspection;

public static class AssemblyLocator
{
    public static readonly IReadOnlyList<string> ExcludedDirectoryNames =
        ["obj", "ref", "refint", "node_modules", "packages", "TestResults"];

    private const int MaxNestedTypeDepth = 64;

    private static readonly HashSet<string> ExcludedDirectories =
        new(ExcludedDirectoryNames, StringComparer.OrdinalIgnoreCase);

    private static readonly EnumerationOptions SingleLevel = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        MatchCasing = MatchCasing.CaseInsensitive,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
    };

    public static IReadOnlyList<string> FindByFileName(
        string root, string fileName, CancellationToken cancellationToken = default) =>
        Rank(EnumerateAssemblyFiles(root, fileName, cancellationToken));

    public static IReadOnlyList<string> FindByClassName(
        string root, string className,
        IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var matcher = MetadataTypeNameMatcher.Compile(className, caseSensitive: false);
        if (!matcher.IsValid)
            return [];

        var files = EnumerateAllAssemblies(root, cancellationToken).ToList();

        var counter = new ProgressCounter(progress, files.Count);
        var matches = new ConcurrentBag<string>();
        Parallel.ForEach(
            files,
            new ParallelOptions { CancellationToken = cancellationToken },
            path =>
            {
                if (DeclaresVisibleType(path, matcher))
                    matches.Add(path);
                counter.Increment(Path.GetFileName(path));
            });

        return Rank(matches);
    }

    private static IEnumerable<string> EnumerateAssemblyFiles(
        string root, string pattern, CancellationToken cancellationToken)
    {
        foreach (var directory in EnumerateDirectoriesToScan(root, cancellationToken))
        {
            foreach (var file in SafeEnumerate(() => Directory.EnumerateFiles(directory, pattern, SingleLevel)))
                yield return file;
        }
    }

    private static IEnumerable<string> EnumerateAllAssemblies(string root, CancellationToken cancellationToken)
    {
        foreach (var directory in EnumerateDirectoriesToScan(root, cancellationToken))
        {
            foreach (var file in SafeEnumerate(() => Directory.EnumerateFiles(directory, "*", SingleLevel)))
            {
                if (IsAssemblyFile(file))
                    yield return file;
            }
        }
    }

    private static IEnumerable<string> EnumerateDirectoriesToScan(string root, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            yield return directory;

            foreach (var child in SafeEnumerate(() => Directory.EnumerateDirectories(directory, "*", SingleLevel)))
            {
                if (!IsExcluded(Path.GetFileName(child)))
                    pending.Push(child);
            }
        }
    }

    private static bool IsAssemblyFile(string path) =>
        path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    private static List<string> SafeEnumerate(Func<IEnumerable<string>> enumerate)
    {
        try
        {
            return enumerate().ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsExcluded(string directoryName) =>
        directoryName.StartsWith('.') || ExcludedDirectories.Contains(directoryName);

    private static List<string> Rank(IEnumerable<string> paths) =>
        paths
            .Select(path => (path, stamp: SafeLastWrite(path)))
            .OrderByDescending(entry => IsUnderBin(entry.path))
            .ThenByDescending(entry => entry.stamp)
            .ThenBy(entry => entry.path.Length)
            .ThenBy(entry => entry.path, StringComparer.Ordinal)
            .Select(entry => entry.path)
            .ToList();

    private static bool IsUnderBin(string path) =>
        Path.GetDirectoryName(path)?
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Contains("bin", StringComparer.OrdinalIgnoreCase) == true;

    private static DateTime SafeLastWrite(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }

    private static bool DeclaresVisibleType(string assemblyPath, CompiledTypeNameMatcher matcher)
    {
        try
        {
            using var stream = File.OpenRead(assemblyPath);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
                return false;

            var md = pe.GetMetadataReader();
            return md.TypeDefinitions.Any(handle =>
                TryGetVisibleName(md, handle, out var name) &&
                matcher.Matches(name));
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    internal static bool TryGetVisibleName(MetadataReader md, TypeDefinitionHandle handle, out string name)
    {
        name = string.Empty;
        if (handle.IsNil)
            return false;

        var type = md.GetTypeDefinition(handle);
        var visibility = type.Attributes & TypeAttributes.VisibilityMask;

        if (visibility == TypeAttributes.Public)
        {
            var ns = md.GetString(type.Namespace);
            var simpleName = md.GetString(type.Name);
            name = ns.Length == 0 ? simpleName : $"{ns}.{simpleName}";
            return true;
        }

        if (visibility != TypeAttributes.NestedPublic)
            return false;

        var nestedNames = new List<string> { md.GetString(type.Name) };
        var visited = new HashSet<TypeDefinitionHandle> { handle };
        var current = type.GetDeclaringType();

        while (!current.IsNil && nestedNames.Count < MaxNestedTypeDepth)
        {
            if (!visited.Add(current))
                return false;

            var parent = md.GetTypeDefinition(current);
            var parentVisibility = parent.Attributes & TypeAttributes.VisibilityMask;

            if (parentVisibility == TypeAttributes.Public)
            {
                var ns = md.GetString(parent.Namespace);
                var rootName = md.GetString(parent.Name);
                var fullRoot = ns.Length == 0 ? rootName : $"{ns}.{rootName}";
                nestedNames.Reverse();
                name = $"{fullRoot}+{string.Join('+', nestedNames)}";
                return true;
            }

            if (parentVisibility != TypeAttributes.NestedPublic)
                return false;

            nestedNames.Add(md.GetString(parent.Name));
            current = parent.GetDeclaringType();
        }

        return false;
    }
}

using Sherlock.MCP.Runtime.Inspection;

namespace Sherlock.MCP.Server.Shared;

internal sealed record DependencyScope(string Stamp, string[]? SearchDirectories, string? Error)
{
    public static DependencyScope Build(string assemblyPath, string[]? additionalAssemblies)
    {
        if (additionalAssemblies is not { Length: > 0 })
            return new DependencyScope(CacheKeyHelper.AssemblyStamp(assemblyPath), null, null);

        var scope = AssemblyScope.BuildAndValidate(assemblyPath, additionalAssemblies);
        if (scope.Error != null)
            return new DependencyScope("", null, scope.Error);

        return new DependencyScope(CacheKeyHelper.AssemblyScopeStamp(scope.Paths), SearchDirectoriesFor(scope.Paths), null);
    }

    public static string[]? SearchDirectoriesFor(string[] scopePaths)
    {
        if (scopePaths.Length <= 1)
            return null;

        var directories = scopePaths
            .Skip(1)
            .Select(Path.GetDirectoryName)
            .OfType<string>()
            .Where(directory => directory.Length > 0)
            .Distinct(PathComparers.Comparer)
            .ToArray();
        return directories.Length > 0 ? directories : null;
    }
}

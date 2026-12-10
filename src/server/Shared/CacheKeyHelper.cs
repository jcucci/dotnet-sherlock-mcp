using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Sherlock.MCP.Runtime.Inspection;
using Sherlock.MCP.Runtime.ProjectAssets;

namespace Sherlock.MCP.Server.Shared;

public static class CacheKeyHelper
{
    public static string Build(string kind, params object?[] parts)
    {
        var sb = new StringBuilder();
        AppendLengthPrefixed(sb, kind);
        AppendLengthPrefixed(sb, JsonHelpers.SchemaVersion);

        foreach (var part in parts)
        {
            if (part is null)
            {
                sb.Append("null;");
                continue;
            }

            AppendLengthPrefixed(sb, NormalizePart(part));
        }

        return $"{kind}:{Sha256(sb.ToString())}";
    }

    public static string FileStamp(string path)
    {
        try
        {
            var info = new FileInfo(Path.GetFullPath(path));
            return info.Exists ? $"{info.FullName}|{info.LastWriteTimeUtc.Ticks}|{info.Length}" : info.FullName;
        }
        catch
        {
            return path;
        }
    }

    public static string ScopeStamp(IEnumerable<string> paths) => string.Join(";", paths.Select(FileStamp));

    public static string AssemblyStamp(string assemblyPath) =>
        $"{FileStamp(assemblyPath)};{ProjectAssetsLocator.AssetsStamp(assemblyPath)};{FrameworkReferenceResolver.RuntimeConfigStamp(assemblyPath)}";

    public static string AssemblyScopeStamp(IEnumerable<string> assemblyPaths) => string.Join(";", assemblyPaths.Select(AssemblyStamp));

    public static string XmlDocStamp(string assemblyPath) =>
        XmlDocStamp(AssemblyStamp(assemblyPath), assemblyPath);

    public static string XmlDocStamp(string assemblyStamp, string assemblyPath) =>
        $"{assemblyStamp};{FileStamp(Path.ChangeExtension(assemblyPath, ".xml"))}";

    public static string PdbStamp(string assemblyStamp, string assemblyPath) =>
        $"{assemblyStamp};{FileStamp(Path.ChangeExtension(assemblyPath, ".pdb"))}";

    private static readonly string[] ProjectImportFileNames =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json"];

    public static string ProjectStamp(string projectFilePath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(projectFilePath)) ?? string.Empty;
        return $"{FileStamp(projectFilePath)};{FileStamp(Path.Combine(directory, "obj", "project.assets.json"))};{ProjectImportsStamp(directory)}";
    }

    private static string ProjectImportsStamp(string projectDirectory) =>
        string.Join(";", AncestorDirectories(projectDirectory)
            .SelectMany(directory => ProjectImportFileNames.Select(name => Path.Combine(directory, name)))
            .Where(File.Exists)
            .Select(FileStamp));

    private static IEnumerable<string> AncestorDirectories(string directory)
    {
        for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
            yield return current.FullName;
    }

    public static string Sha256(string input) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    private static void AppendLengthPrefixed(StringBuilder sb, string value) =>
        sb.Append(value.Length.ToString(CultureInfo.InvariantCulture))
            .Append(':')
            .Append(value)
            .Append(';');

    private static string NormalizePart(object part) =>
        part switch
        {
            bool b => b ? "true" : "false",
            string s => s,
            _ => Convert.ToString(part, CultureInfo.InvariantCulture) ?? string.Empty
        };
}


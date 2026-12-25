using System.Reflection;
using System.Text.Json;
using ICSharpCode.Decompiler.CSharp;
using ModelContextProtocol.Client;
using Sherlock.MCP.Footprint.Models;
using Sherlock.MCP.Runtime;

namespace Sherlock.MCP.Footprint;

public sealed class CorpusLocator : IDisposable
{
    public CorpusLocator()
    {
        RepoRoot = FindRepoRoot();
        ServerDllPath = ResolveServerDllPath();

        SherlockRuntimeDll = typeof(RuntimeOptions).Assembly.Location;
        MemberAnalysisSourcePath = Path.Combine(RepoRoot, "src", "runtime", "MemberAnalysisService.cs");
        CSharpMemberScannerSourcePath = Path.Combine(RepoRoot, "src", "runtime", "SourceLink", "CSharpMemberScanner.cs");

        (DecompilerDll, DecompilerXml) = ResolveNuGetAssembly(
            packageId: "icsharpcode.decompiler",
            assemblyFileName: "ICSharpCode.Decompiler.dll",
            assemblyVersion: typeof(CSharpDecompiler).Assembly.GetName().Version,
            preferredTfms: ["netstandard2.0", "net8.0", "net10.0"]);

        (ModelContextProtocolCoreDll, ModelContextProtocolCoreXml) = ResolveNuGetAssembly(
            packageId: "modelcontextprotocol.core",
            assemblyFileName: "ModelContextProtocol.Core.dll",
            assemblyVersion: typeof(McpClient).Assembly.GetName().Version,
            preferredTfms: ["net10.0", "net9.0", "net8.0", "netstandard2.0"]);

        (ModelContextProtocolDll, ModelContextProtocolXml) = ResolveNuGetAssembly(
            packageId: "modelcontextprotocol",
            assemblyFileName: "ModelContextProtocol.dll",
            assemblyVersion: typeof(McpClient).Assembly.GetName().Version,
            preferredTfms: ["net10.0", "net9.0", "net8.0", "netstandard2.0"]);

        (SystemTextJsonDll, SystemTextJsonXml) = ResolveNuGetAssembly(
            packageId: "system.text.json",
            assemblyFileName: "System.Text.Json.dll",
            assemblyVersion: typeof(JsonSerializer).Assembly.GetName().Version,
            preferredTfms: ["net10.0", "net11.0", "net9.0", "net8.0", "netstandard2.0"]);

        ApiDiffPair = ApiDiffCorpus.EmitDeterministicPair();
    }

    public string RepoRoot { get; }

    public string ServerDllPath { get; }

    public string SherlockRuntimeDll { get; }

    public string MemberAnalysisSourcePath { get; }

    public string CSharpMemberScannerSourcePath { get; }

    public string DecompilerDll { get; }

    public string DecompilerXml { get; }

    public string ModelContextProtocolCoreDll { get; }

    public string ModelContextProtocolCoreXml { get; }

    public string ModelContextProtocolDll { get; }

    public string ModelContextProtocolXml { get; }

    public string SystemTextJsonDll { get; }

    public string SystemTextJsonXml { get; }

    public ApiDiffCorpus ApiDiffPair { get; }

    public IReadOnlyList<PayloadEfficiencyReport.CorpusEntry> DescribeCorpus() =>
    [
        Describe("sherlock-runtime", SherlockRuntimeDll, xmlPath: null, source: "build output"),
        Describe("icsharpcode-decompiler", DecompilerDll, DecompilerXml, source: "NuGet cache"),
        Describe("modelcontextprotocol-core", ModelContextProtocolCoreDll, ModelContextProtocolCoreXml, source: "NuGet cache"),
        Describe("modelcontextprotocol", ModelContextProtocolDll, ModelContextProtocolXml, source: "NuGet cache"),
        Describe("system-text-json", SystemTextJsonDll, SystemTextJsonXml, source: "NuGet cache"),
        Describe("acme-platform-apidiff-v1", ApiDiffPair.LeftPath, xmlPath: null, source: "deterministic Roslyn fixture"),
        Describe("acme-platform-apidiff-v2", ApiDiffPair.RightPath, xmlPath: null, source: "deterministic Roslyn fixture")
    ];

    public void Dispose() => ApiDiffPair.Dispose();

    private static PayloadEfficiencyReport.CorpusEntry Describe(string id, string dllPath, string? xmlPath, string source) => new(
        Id: id,
        AssemblyName: Path.GetFileName(dllPath),
        AssemblyBytes: new FileInfo(dllPath).Length,
        XmlDocBytes: xmlPath is not null && File.Exists(xmlPath) ? new FileInfo(xmlPath).Length : null,
        Source: source);

    public static string ResolveServerDllPath()
    {
        var serverDllPath = Path.Combine(AppContext.BaseDirectory, "Sherlock.MCP.Server.dll");
        if (!File.Exists(serverDllPath))
            throw new FileNotFoundException($"Expected Sherlock.MCP.Server.dll at '{serverDllPath}'.", serverDllPath);

        return serverDllPath;
    }

    public static string? TryFindRepoRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Sherlock.MCP.slnx")))
                return dir.FullName;
        }

        return null;
    }

    public static string FindRepoRoot() =>
        TryFindRepoRoot()
            ?? throw new InvalidOperationException($"Could not locate src/Sherlock.MCP.slnx above '{AppContext.BaseDirectory}'.");

    public static string? TryFindDefaultBaselinePath()
    {
        var repoRoot = TryFindRepoRoot();
        if (repoRoot is null)
            return null;

        var candidate = Path.Combine(repoRoot, "src", "docs", "context-footprint.json");
        return File.Exists(candidate) ? candidate : null;
    }

    private static (string DllPath, string XmlPath) ResolveNuGetAssembly(
        string packageId,
        string assemblyFileName,
        Version? assemblyVersion,
        string[] preferredTfms)
    {
        var packageRoot = Path.Combine(GetNuGetCacheRoot(), packageId);
        if (!Directory.Exists(packageRoot))
            throw new DirectoryNotFoundException($"NuGet package '{packageId}' not found under '{packageRoot}'. Run 'dotnet restore' first.");

        var versionDirs = Directory.EnumerateDirectories(packageRoot)
            .OrderByDescending(dir => Path.GetFileName(dir), StringComparer.Ordinal)
            .ToArray();

        if (assemblyVersion is not null)
        {
            var prefix = $"{assemblyVersion.Major}.{assemblyVersion.Minor}.";
            var matched = versionDirs.Where(d => Path.GetFileName(d).StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            if (matched.Length > 0)
                versionDirs = matched;
        }

        foreach (var versionDir in versionDirs)
        {
            var libDir = Path.Combine(versionDir, "lib");
            if (!Directory.Exists(libDir))
                continue;

            foreach (var tfm in preferredTfms)
            {
                var dll = Path.Combine(libDir, tfm, assemblyFileName);
                var xml = Path.ChangeExtension(dll, ".xml");
                if (File.Exists(dll) && File.Exists(xml))
                    return (dll, xml);
            }

            foreach (var dll in Directory.EnumerateFiles(libDir, assemblyFileName, SearchOption.AllDirectories))
            {
                var xml = Path.ChangeExtension(dll, ".xml");
                if (File.Exists(xml))
                    return (dll, xml);
            }
        }

        throw new FileNotFoundException(
            $"Could not find '{assemblyFileName}' with an adjacent XML doc file under '{packageRoot}'.");
    }

    private static string GetNuGetCacheRoot()
    {
        var env = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (!string.IsNullOrWhiteSpace(env))
            return env;

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
    }
}

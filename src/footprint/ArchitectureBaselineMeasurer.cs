using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Sherlock.MCP.Footprint.Models;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.Inspection;

namespace Sherlock.MCP.Footprint;

public static class ArchitectureBaselineMeasurer
{
    public static async Task<ArchitectureBaselineReport> MeasureAsync(
        CorpusLocator corpus,
        int startupRuns,
        string? nupkgPath,
        string? benchmarksDirectory,
        CancellationToken cancellationToken = default)
    {
        var runs = Math.Max(1, startupRuns);
        var fullStartup = await MeasureStartupAsync(corpus.ServerDllPath, "full", runs, cancellationToken).ConfigureAwait(false);
        var coreStartup = await MeasureStartupAsync(corpus.ServerDllPath, "core", runs, cancellationToken).ConfigureAwait(false);
        var binaryFootprint = MeasureBinaryFootprint(corpus, nupkgPath);
        var isolation = VerifyMetadataLoadContextIsolation(corpus.ApiDiffPair.LeftPath);
        var benchmarks = LoadBenchmarkDotNetResults(benchmarksDirectory);

        return new ArchitectureBaselineReport(
            FullProfileStartup: fullStartup,
            CoreProfileStartup: coreStartup,
            BinaryFootprint: binaryFootprint,
            MetadataIsolation: isolation,
            Benchmarks: benchmarks);
    }

    internal static IReadOnlyList<ArchitectureBaselineReport.BenchmarkRow> LoadBenchmarkDotNetResults(string? benchmarksDirectory)
    {
        if (string.IsNullOrWhiteSpace(benchmarksDirectory) || !Directory.Exists(benchmarksDirectory))
            return [];

        var jsonFiles = Directory.EnumerateFiles(benchmarksDirectory, "*-report-brief.json", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(benchmarksDirectory, "*-report-full.json", SearchOption.TopDirectoryOnly))
            .GroupBy(f => Path.GetFileName(f).Replace("-report-brief.json", string.Empty, StringComparison.Ordinal)
                .Replace("-report-full.json", string.Empty, StringComparison.Ordinal), StringComparer.Ordinal)
            .Select(g => g.OrderBy(f => f.EndsWith("-report-brief.json", StringComparison.Ordinal) ? 0 : 1).First())
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();

        var rows = new List<ArchitectureBaselineReport.BenchmarkRow>();
        foreach (var file in jsonFiles)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (!doc.RootElement.TryGetProperty("Benchmarks", out var benchmarksEl) || benchmarksEl.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var entry in benchmarksEl.EnumerateArray())
            {
                var typeName = entry.TryGetProperty("Type", out var tProp) ? tProp.GetString() ?? string.Empty : string.Empty;
                var method = entry.TryGetProperty("Method", out var mProp) ? mProp.GetString() ?? string.Empty : string.Empty;
                var parameters = entry.TryGetProperty("Parameters", out var pProp) ? pProp.GetString() ?? string.Empty : string.Empty;

                if (!entry.TryGetProperty("Statistics", out var stats) || stats.ValueKind != JsonValueKind.Object)
                    continue;
                if (!stats.TryGetProperty("Mean", out var meanProp) || meanProp.ValueKind != JsonValueKind.Number)
                    continue;

                var meanNs = meanProp.GetDouble();
                double? medianNs = stats.TryGetProperty("Median", out var medProp) && medProp.ValueKind == JsonValueKind.Number
                    ? medProp.GetDouble()
                    : null;
                double? stdDevNs = stats.TryGetProperty("StandardDeviation", out var sdProp) && sdProp.ValueKind == JsonValueKind.Number
                    ? sdProp.GetDouble()
                    : null;

                long? allocatedBytes = null;
                if (entry.TryGetProperty("Memory", out var memProp) && memProp.ValueKind == JsonValueKind.Object
                    && memProp.TryGetProperty("BytesAllocatedPerOperation", out var allocProp) && allocProp.ValueKind == JsonValueKind.Number)
                {
                    allocatedBytes = (long)Math.Round(allocProp.GetDouble());
                }

                rows.Add(new ArchitectureBaselineReport.BenchmarkRow(
                    TypeName: typeName,
                    Method: method,
                    Parameters: parameters,
                    MeanNanoseconds: Math.Round(meanNs, 2),
                    MedianNanoseconds: medianNs.HasValue ? Math.Round(medianNs.Value, 2) : null,
                    StdDevNanoseconds: stdDevNs.HasValue ? Math.Round(stdDevNs.Value, 2) : null,
                    AllocatedBytes: allocatedBytes));
            }
        }

        return rows
            .OrderBy(r => r.TypeName, StringComparer.Ordinal)
            .ThenBy(r => r.Method, StringComparer.Ordinal)
            .ThenBy(r => r.Parameters, StringComparer.Ordinal)
            .ToArray();
    }

    internal static ArchitectureBaselineReport.MetadataIsolationCheck VerifyMetadataLoadContextIsolation(string assemblyPath)
    {
        var expectedName = Path.GetFileNameWithoutExtension(assemblyPath);
        var loadedBefore = IsLoadedInCurrentDomain(assemblyPath, expectedName);

        int typeCount;
        string actualName;
        using (var provider = new SharedInspectionContextProvider(new RuntimeOptions()))
        using (var lease = provider.Acquire(assemblyPath))
        {
            actualName = lease.Assembly.GetName().Name ?? expectedName;
            typeCount = lease.Assembly.GetTypes().Length;
        }

        var loadedAfter = IsLoadedInCurrentDomain(assemblyPath, actualName);
        return new ArchitectureBaselineReport.MetadataIsolationCheck(
            InspectedAssemblyPath: Path.GetFileName(assemblyPath),
            InspectedAssemblyName: actualName,
            InspectedTypeCount: typeCount,
            LoadedIntoAppDomainBefore: loadedBefore,
            LoadedIntoAppDomainAfter: loadedAfter,
            Isolated: !loadedBefore && !loadedAfter && typeCount > 0);
    }

    private static bool IsLoadedInCurrentDomain(string assemblyPath, string assemblyName)
    {
        var fullPath = Path.GetFullPath(assemblyPath);
        foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (string.Equals(loaded.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase))
                return true;

            if (!loaded.IsDynamic && !string.IsNullOrEmpty(loaded.Location)
                && string.Equals(Path.GetFullPath(loaded.Location), fullPath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<ArchitectureBaselineReport.StartupLatencyMetrics> MeasureStartupAsync(
        string serverDllPath,
        string profile,
        int runs,
        CancellationToken cancellationToken)
    {
        var samples = new List<double>(runs);
        for (var i = 0; i < runs; i++)
        {
            await using var session = await StdioMcpSession.StartAsync(
                serverDllPath,
                ["--profile", profile],
                cancellationToken).ConfigureAwait(false);
            samples.Add(Math.Round(session.StartupToInitializeMs, 1));
        }

        var sorted = samples.OrderBy(x => x).ToArray();
        return new ArchitectureBaselineReport.StartupLatencyMetrics(
            Profile: profile,
            Runs: runs,
            MinMs: sorted[0],
            MedianMs: Percentile(sorted, 0.50),
            P95Ms: Percentile(sorted, 0.95),
            MaxMs: sorted[^1],
            SamplesMs: samples);
    }

    private static ArchitectureBaselineReport.BinaryFootprintMetrics MeasureBinaryFootprint(
        CorpusLocator corpus,
        string? explicitNupkgPath)
    {
        var serverOutputDir = ResolveServerOutputDirectory(corpus);
        var dlls = Directory.EnumerateFiles(serverOutputDir, "*.dll", SearchOption.TopDirectoryOnly).ToArray();
        var serverDll = Path.Combine(serverOutputDir, "Sherlock.MCP.Server.dll");
        var runtimeDll = Path.Combine(serverOutputDir, "Sherlock.MCP.Runtime.dll");

        var serverBytes = File.Exists(serverDll) ? new FileInfo(serverDll).Length : 0;
        var runtimeBytes = File.Exists(runtimeDll) ? new FileInfo(runtimeDll).Length : 0;
        var totalDllBytes = dlls.Sum(path => new FileInfo(path).Length);

        var nupkg = ResolveNupkgPath(corpus.RepoRoot, explicitNupkgPath);
        long? nupkgBytes = nupkg is not null && File.Exists(nupkg) ? new FileInfo(nupkg).Length : null;
        string? nupkgName = nupkg is not null && File.Exists(nupkg) ? Path.GetFileName(nupkg) : null;

        var roslynInServer = ReferencesRoslyn(serverDll);
        var roslynInRuntime = ReferencesRoslyn(runtimeDll);

        var relativeDir = Path.GetRelativePath(corpus.RepoRoot, serverOutputDir).Replace('\\', '/');
        var notes = !roslynInServer && !roslynInRuntime
            ? "Post-#147 zero-dependency CSharpMemberScanner: neither Sherlock.MCP.Server nor Sherlock.MCP.Runtime references Microsoft.CodeAnalysis (Roslyn)."
            : "Warning: Microsoft.CodeAnalysis reference detected in server or runtime.";

        return new ArchitectureBaselineReport.BinaryFootprintMetrics(
            ServerOutputDirectory: relativeDir,
            OutputAssemblyCount: dlls.Length,
            ServerDllBytes: serverBytes,
            RuntimeDllBytes: runtimeBytes,
            TotalOutputDllBytes: totalDllBytes,
            NupkgBytes: nupkgBytes,
            NupkgFileName: nupkgName,
            RoslynReferencedByServer: roslynInServer,
            RoslynReferencedByRuntime: roslynInRuntime,
            Notes: notes);
    }

    private static string ResolveServerOutputDirectory(CorpusLocator corpus)
    {
        var tfm = Path.GetFileName(Path.GetDirectoryName(corpus.ServerDllPath) ?? "net10.0");
        string[] candidates =
        [
            Path.Combine(corpus.RepoRoot, "src", "server", "bin", "Release", tfm),
            Path.Combine(corpus.RepoRoot, "src", "server", "bin", "Debug", tfm),
            Path.GetDirectoryName(corpus.ServerDllPath) ?? AppContext.BaseDirectory
        ];

        return candidates.First(dir => Directory.Exists(dir) && File.Exists(Path.Combine(dir, "Sherlock.MCP.Server.dll")));
    }

    private static string? ResolveNupkgPath(string repoRoot, string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return explicitPath;

        var artifactsDir = Path.Combine(repoRoot, "artifacts");
        if (!Directory.Exists(artifactsDir))
            return null;

        // Prefer the current RID's binary package (e.g., Sherlock.MCP.Server.linux-x64.*.nupkg) over the
        // tiny 20 KB pointer meta-package, falling back to the largest matching .nupkg.
        var rid = RuntimeInformation.RuntimeIdentifier;
        var packages = Directory.EnumerateFiles(artifactsDir, "Sherlock.MCP.Server.*.nupkg", SearchOption.TopDirectoryOnly)
            .OrderByDescending(p => Path.GetFileName(p).Contains($".{rid}.", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(p => new FileInfo(p).Length)
            .ThenByDescending(p => File.GetLastWriteTimeUtc(p))
            .ToArray();

        return packages.FirstOrDefault();
    }

    private static bool ReferencesRoslyn(string assemblyPath)
    {
        if (!File.Exists(assemblyPath))
            return false;

        using var provider = new SharedInspectionContextProvider(new RuntimeOptions());
        using var lease = provider.Acquire(assemblyPath);
        return lease.Assembly.GetReferencedAssemblies()
            .Any(name => name.Name?.StartsWith("Microsoft.CodeAnalysis", StringComparison.OrdinalIgnoreCase) == true);
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0)
            return 0;
        if (sorted.Length == 1)
            return sorted[0];

        var index = (sorted.Length - 1) * p;
        var lo = (int)Math.Floor(index);
        var hi = (int)Math.Ceiling(index);
        if (lo == hi)
            return Math.Round(sorted[lo], 1);

        var weight = index - lo;
        return Math.Round(sorted[lo] + ((sorted[hi] - sorted[lo]) * weight), 1);
    }
}

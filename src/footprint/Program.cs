using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Sherlock.MCP.Footprint;
using Sherlock.MCP.Footprint.Models;

return await RunAsync(args).ConfigureAwait(false);

static async Task<int> RunAsync(string[] args)
{
    if (args.Contains("--help", StringComparer.OrdinalIgnoreCase) || args.Contains("-h", StringComparer.OrdinalIgnoreCase))
    {
        PrintHelp();
        return 0;
    }

    var options = ParseOptions(args);
    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    var counter = new TokenCounter();

    if (options.Check)
        return await RunCheckAsync(options, counter, cts.Token).ConfigureAwait(false);

    using var corpus = new CorpusLocator();

    Console.WriteLine("Measuring upfront MCP discovery & schema footprint...");
    var discoveryMeasurer = new DiscoveryFootprintMeasurer(counter);
    var discovery = await discoveryMeasurer.MeasureAsync(corpus, cts.Token).ConfigureAwait(false);

    string fullToolsListRawJson;
    await using (var fullSession = await StdioMcpSession.StartAsync(corpus.ServerDllPath, ["--profile", "full"], cts.Token).ConfigureAwait(false))
    {
        fullToolsListRawJson = await fullSession.ListToolsRawAsync(cts.Token).ConfigureAwait(false);
    }

    Console.WriteLine("Measuring per-call payload efficiency comparisons...");
    var payloadMeasurer = new PayloadEfficiencyMeasurer(counter);
    var payloadEfficiency = await payloadMeasurer.MeasureAsync(corpus, cts.Token).ConfigureAwait(false);

    Console.WriteLine("Measuring multi-step agent workflow comparisons (core and full profiles)...");
    var workflowMeasurer = new WorkflowComparisonMeasurer(counter);
    var workflows = await workflowMeasurer.MeasureAsync(corpus, discovery, payloadEfficiency, cts.Token).ConfigureAwait(false);

    Console.WriteLine($"Measuring startup latency ({options.StartupRuns} runs/profile) and architectural baselines...");
    var defaultBenchmarksDir = Path.Combine(corpus.RepoRoot, "BenchmarkDotNet.Artifacts", "results");
    var benchmarksDir = options.BenchmarksDir ?? (Directory.Exists(defaultBenchmarksDir) ? defaultBenchmarksDir : null);
    var architecture = await ArchitectureBaselineMeasurer.MeasureAsync(
        corpus,
        options.StartupRuns,
        options.NupkgPath,
        benchmarksDir,
        cts.Token).ConfigureAwait(false);

    if (options.PreserveArchitectureFrom is not null)
        architecture = MergePreservedArchitecture(architecture, options.PreserveArchitectureFrom);

    Console.WriteLine("Analyzing default profile recommendation & schema-trimming opportunities...");
    var recommendation = new ProfileRecommendationAnalyzer(counter).Analyze(discovery, fullToolsListRawJson);

    var serverAssembly = typeof(Sherlock.MCP.Server.Shared.ToolProfile).Assembly;
    var serverVersion = serverAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? serverAssembly.GetName().Version?.ToString()
        ?? "unknown";
    var tfm = Assembly.GetExecutingAssembly().GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName ?? "unknown";

    var report = new FootprintReport(
        SchemaVersion: "1.0.0",
        ServerVersion: serverVersion,
        TargetFramework: tfm,
        RuntimeVersion: RuntimeInformation.FrameworkDescription,
        OsPlatform: RuntimeInformation.OSDescription,
        GeneratedAtUtc: options.Deterministic ? null : DateTimeOffset.UtcNow.ToString("O"),
        Discovery: discovery,
        PayloadEfficiency: payloadEfficiency,
        Architecture: architecture,
        Recommendation: recommendation,
        Workflows: workflows);

    var outputDir = options.OutputDir ?? Path.Combine(corpus.RepoRoot, "artifacts", "footprint");
    var jsonPath = options.JsonPath ?? Path.Combine(outputDir, "footprint-report.json");
    var mdPath = options.MarkdownPath ?? Path.Combine(outputDir, "footprint-report.md");

    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(jsonPath))!);
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(mdPath))!);

    await File.WriteAllTextAsync(jsonPath, ReportWriter.ToJson(report), cts.Token).ConfigureAwait(false);
    await File.WriteAllTextAsync(mdPath, ReportWriter.ToMarkdown(report), cts.Token).ConfigureAwait(false);

    Console.WriteLine();
    Console.WriteLine($"JSON report:     {jsonPath}");
    Console.WriteLine($"Markdown report: {mdPath}");
    Console.WriteLine();
    Console.WriteLine($"Full tools/list: {discovery.FullProfile.ToolsListWireResult.Cl100kTokens:N0} cl100k / {discovery.FullProfile.ToolsListWireResult.O200kTokens:N0} o200k ({discovery.FullProfile.ToolCount} tools)");
    Console.WriteLine($"Core tools/list: {discovery.CoreProfile.ToolsListWireResult.Cl100kTokens:N0} cl100k / {discovery.CoreProfile.ToolsListWireResult.O200kTokens:N0} o200k ({discovery.CoreProfile.ToolCount} tools, -{discovery.CoreVsFullCl100kReductionPct:F1}% cl100k)");
    Console.WriteLine($"Workflows ({workflows.CombinedSession.TotalCallCount} calls): core {workflows.CombinedSession.CoreCumulativeIncludingUpfront.Cl100kTokens:N0} / full {workflows.CombinedSession.FullCumulativeIncludingUpfront.Cl100kTokens:N0} vs naive {workflows.CombinedSession.NaiveBaselineTotal.Cl100kTokens:N0} cl100k ({workflows.CombinedSession.CoreNetIncludingUpfrontCl100kSavingsPct:F1}% / {workflows.CombinedSession.FullNetIncludingUpfrontCl100kSavingsPct:F1}% net savings)");
    Console.WriteLine($"Recommendation:  default='{recommendation.RecommendedDefaultProfile}' — {recommendation.Headline}");
    return 0;
}

static async Task<int> RunCheckAsync(CliOptions options, TokenCounter counter, CancellationToken cancellationToken)
{
    var serverDllPath = CorpusLocator.ResolveServerDllPath();
    var baselinePath = options.BaselinePath ?? CorpusLocator.TryFindDefaultBaselinePath();
    var baseline = options.BaselinePath is not null
        ? FootprintBudgetEvaluator.LoadBaseline(options.BaselinePath)
        : baselinePath is not null
            ? FootprintBudgetEvaluator.TryLoadBaseline(baselinePath)
            : null;

    var snapshot = await new DiscoveryFootprintMeasurer(counter)
        .MeasureUpfrontAsync(serverDllPath, cancellationToken)
        .ConfigureAwait(false);

    var result = FootprintBudgetEvaluator.Evaluate(snapshot, FootprintBudget.Default, baseline, baselinePath);
    Console.Write(FootprintBudgetEvaluator.FormatReport(result));

    if (!result.Passed)
    {
        Console.Error.WriteLine();
        Console.Error.WriteLine(FootprintBudgetEvaluator.FormatFailureMessage(result));
        return 1;
    }

    return 0;
}

static CliOptions ParseOptions(string[] args)
{
    string? outputDir = null;
    string? jsonPath = null;
    string? markdownPath = null;
    string? benchmarksDir = null;
    string? nupkgPath = null;
    string? baselinePath = null;
    string? preserveArchitectureFrom = null;
    var startupRuns = 5;
    var deterministic = false;
    var check = false;

    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--out" when i + 1 < args.Length:
                outputDir = args[++i];
                break;
            case "--json" when i + 1 < args.Length:
                jsonPath = args[++i];
                break;
            case "--markdown" when i + 1 < args.Length:
                markdownPath = args[++i];
                break;
            case "--benchmarks-dir" when i + 1 < args.Length:
                benchmarksDir = args[++i];
                break;
            case "--nupkg" when i + 1 < args.Length:
                nupkgPath = args[++i];
                break;
            case "--baseline" when i + 1 < args.Length:
                baselinePath = args[++i];
                break;
            case "--preserve-architecture" when i + 1 < args.Length:
                preserveArchitectureFrom = args[++i];
                break;
            case "--startup-runs" when i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedRuns):
                startupRuns = Math.Max(1, parsedRuns);
                i++;
                break;
            case "--deterministic":
                deterministic = true;
                break;
            case "--check":
                check = true;
                break;
            default:
                throw new ArgumentException($"Unknown or incomplete option '{args[i]}'. Pass --help for usage.");
        }
    }

    if (baselinePath is not null && !check)
        throw new ArgumentException("--baseline can only be used together with --check. Pass --help for usage.");

    if (preserveArchitectureFrom is not null && check)
        throw new ArgumentException("--preserve-architecture cannot be used together with --check. Pass --help for usage.");

    return new CliOptions(
        outputDir,
        jsonPath,
        markdownPath,
        benchmarksDir,
        nupkgPath,
        baselinePath,
        preserveArchitectureFrom,
        startupRuns,
        deterministic,
        check);
}

static ArchitectureBaselineReport MergePreservedArchitecture(
    ArchitectureBaselineReport measured,
    string existingReportPath)
{
    if (!File.Exists(existingReportPath))
        throw new FileNotFoundException($"Architecture baseline report not found at '{existingReportPath}'.", existingReportPath);

    using var doc = JsonDocument.Parse(File.ReadAllText(existingReportPath));
    if (!doc.RootElement.TryGetProperty("architecture", out var archEl))
        return measured;

    var existing = archEl.Deserialize<ArchitectureBaselineReport>(ReportWriter.JsonOptions);
    if (existing is null)
        return measured;

    var binary = measured.BinaryFootprint;
    if (binary.NupkgBytes is null && existing.BinaryFootprint?.NupkgBytes is not null)
    {
        binary = binary with
        {
            NupkgBytes = existing.BinaryFootprint.NupkgBytes,
            NupkgFileName = existing.BinaryFootprint.NupkgFileName
        };
    }

    var benchmarks = measured.Benchmarks.Count > 0
        ? measured.Benchmarks
        : existing.Benchmarks ?? [];
    return measured with { BinaryFootprint = binary, Benchmarks = benchmarks };
}

static void PrintHelp()
{
    Console.WriteLine("""
        Sherlock MCP Context-Footprint & Payload-Efficiency Harness

        Usage:
          dotnet run -c Release --project src/footprint -f net10.0 -- [options]

        Options:
          --check                         Verify upfront context-footprint budgets and diff tokens vs baseline (exits 1 on violation)
          --baseline <path>               Baseline footprint JSON for --check (default: src/docs/context-footprint.json if present)
          --out <dir>                     Output directory for footprint-report.json and .md (default: artifacts/footprint)
          --json <path>                   Explicit path for JSON report
          --markdown <path>               Explicit path for Markdown report
          --benchmarks-dir <dir>          BenchmarkDotNet results directory to import (default: BenchmarkDotNet.Artifacts/results)
          --nupkg <path>                  Path to Sherlock.MCP.Server.*.nupkg (default: auto-detected under artifacts/)
          --preserve-architecture <path>  Reuse BenchmarkDotNet rows and .nupkg size from an existing report when not supplied
          --startup-runs <n>              Number of server startup timing runs per profile (default: 5)
          --deterministic                 Omit wall-clock timestamp from JSON/Markdown output
          -h, --help                      Show this help text
        """);
}

file sealed record CliOptions(
    string? OutputDir,
    string? JsonPath,
    string? MarkdownPath,
    string? BenchmarksDir,
    string? NupkgPath,
    string? BaselinePath,
    string? PreserveArchitectureFrom,
    int StartupRuns,
    bool Deterministic,
    bool Check);

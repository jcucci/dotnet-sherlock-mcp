using System.Reflection;
using Sherlock.MCP.Eval.Analysis;
using Sherlock.MCP.Eval.Corpus;
using Sherlock.MCP.Eval.Drivers;
using Sherlock.MCP.Eval.Models;
using Sherlock.MCP.Footprint;

return await RunAsync(args).ConfigureAwait(false);

static async Task<int> RunAsync(string[] args)
{
    if (args.Contains("--help", StringComparer.OrdinalIgnoreCase) || args.Contains("-h", StringComparer.OrdinalIgnoreCase))
    {
        PrintHelp();
        return 0;
    }

    if (args.Contains("--list-tasks", StringComparer.OrdinalIgnoreCase))
    {
        PrintTaskCatalog();
        return 0;
    }

    var cli = ParseOptions(args);
    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(60));
    using var fixtures = new EvalCorpusFixtures();

    var tasks = EvalTaskCatalog.Filter(cli.TaskFilters);
    var arms = cli.Arms;
    var driver = ResolveDriver(cli.DriverName);
    var repetitions = cli.Runs ?? (driver.IsLiveLlm ? 3 : 1);
    var model = cli.Model ?? (cli.DriverName.ToLowerInvariant() switch
    {
        "agy" or "antigravity" => "gemini-4-neon-high",
        "claude" or "anthropic" => "claude-sonnet-4-6",
        "openai" => "gpt-4.1",
        "gemini" => "gemini-3.5-flash",
        _ => "offline-deterministic-verify"
    });

    var footprint = BreakEvenAnalyzer.LoadFootprintReference(cli.BaselineFootprintPath);
    if (Path.IsPathRooted(footprint.SourcePath)
        && Path.GetFullPath(footprint.SourcePath).StartsWith(Path.GetFullPath(fixtures.RepoRoot), StringComparison.Ordinal))
    {
        footprint = footprint with
        {
            SourcePath = Path.GetRelativePath(fixtures.RepoRoot, footprint.SourcePath).Replace('\\', '/')
        };
    }
    var counter = new TokenCounter();
    var driverOptions = new EvalDriverOptions(
        ServerDllPath: fixtures.ServerDllPath,
        Model: model,
        Pricing: ModelPricing.Resolve(model),
        Footprint: footprint,
        TokenCounter: counter,
        ApiBaseUrl: cli.BaseUrl,
        MaxTurns: cli.MaxTurns,
        RawLogsDirectory: cli.RawLogsDir);

    var plan = new List<(int Index, EvalTaskDefinition Task, EvalArm Arm, int RunIndex)>(tasks.Count * arms.Count * repetitions);
    var idx = 0;
    foreach (var task in tasks)
    {
        foreach (var arm in arms)
        {
            for (var runIndex = 1; runIndex <= repetitions; runIndex++)
                plan.Add((idx++, task, arm, runIndex));
        }
    }

    var totalPlanned = plan.Count;
    var resultsByIndex = new EvalRunResult[totalPlanned];
    var completed = 0;
    var consoleLock = new object();

    Console.WriteLine($"Running Sherlock MCP Agent Evaluation Suite: driver={driver.Name}, model={model}, tasks={tasks.Count}, arms={arms.Count}, runs/arm={repetitions}, parallel={cli.Parallel} ({totalPlanned} total runs)");
    Console.WriteLine();

    using var gate = new SemaphoreSlim(cli.Parallel, cli.Parallel);
    var runningTasks = plan.Select(async item =>
    {
        await gate.WaitAsync(cts.Token).ConfigureAwait(false);
        try
        {
            using var workspace = EvalWorkspace.Materialize(item.Task.Id, fixtures);
            var result = await driver.RunAsync(item.Task, workspace, item.Arm, item.RunIndex, driverOptions, cts.Token).ConfigureAwait(false);
            resultsByIndex[item.Index] = result;

            var done = Interlocked.Increment(ref completed);
            var status = result.CompletedSuccessfully
                ? (result.Grading.Passed ? "PASS" : $"PARTIAL ({result.Grading.Score * 100:F0}%)")
                : $"ERR ({result.ExecutionError})";

            lock (consoleLock)
            {
                Console.WriteLine($"[{done}/{totalPlanned}] {item.Task.Id} | {item.Arm.ToWireName()} | run {item.RunIndex}/{repetitions} ... {status} | turns={result.Turns} | tools={result.ToolCallCount} | payload={result.Tokens.ToolPayloadCl100kTokens:N0} tok | {result.WallClockMs:N0} ms");
            }
        }
        finally
        {
            gate.Release();
        }
    }).ToArray();

    await Task.WhenAll(runningTasks).ConfigureAwait(false);
    var rawRuns = resultsByIndex.ToList();

    var serverAssembly = typeof(Sherlock.MCP.Server.Shared.ToolProfile).Assembly;
    var serverVersion = serverAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? serverAssembly.GetName().Version?.ToString()
        ?? "unknown";

    var report = EvalAggregator.Aggregate(
        serverVersion: serverVersion,
        driver: driver.Name,
        model: model,
        isLiveLlmEvaluation: driver.IsLiveLlm,
        repetitionsPerArm: repetitions,
        deterministic: cli.Deterministic,
        baselineToolsetNote: driver.BaselineToolsetNote,
        footprint: footprint,
        tasks: tasks,
        rawRuns: rawRuns);

    var outputDir = cli.OutputDir ?? Path.Combine(fixtures.RepoRoot, "artifacts", "eval");
    var jsonPath = cli.JsonPath ?? Path.Combine(outputDir, "eval-report.json");
    var mdPath = cli.MarkdownPath ?? Path.Combine(outputDir, "eval-report.md");

    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(jsonPath))!);
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(mdPath))!);

    await File.WriteAllTextAsync(jsonPath, EvalReportWriter.ToJson(report), cts.Token).ConfigureAwait(false);
    await File.WriteAllTextAsync(mdPath, EvalReportWriter.ToMarkdown(report), cts.Token).ConfigureAwait(false);

    Console.WriteLine();
    Console.WriteLine($"JSON report:     {jsonPath}");
    Console.WriteLine($"Markdown report: {mdPath}");
    Console.WriteLine();

    foreach (var armAgg in report.ArmAggregates)
    {
        Console.WriteLine(
            $"  {armAgg.Arm.ToDisplayName(),-22} | acc={armAgg.AccuracyMeanPct,5:F1}% | pass={armAgg.PassRatePct,5:F1}% | halluc={armAgg.HallucinationRatePct,5:F1}% | upfront={armAgg.UpfrontSchemaCl100kTokens,6:N0} | payload={armAgg.ToolPayloadCl100kTokens.Mean,6:N0} | turns={armAgg.Turns.Mean,4:F2} | {armAgg.WallClockMs.Mean,6:N0} ms");
    }

    if (!driver.IsLiveLlm)
    {
        var sherlockFailures = rawRuns
            .Where(r => r.Arm != EvalArm.Baseline && (!r.CompletedSuccessfully || !r.Grading.Passed))
            .ToArray();

        if (sherlockFailures.Length > 0)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine($"Verification failed on {sherlockFailures.Length} Sherlock run(s):");
            foreach (var failure in sherlockFailures)
            {
                var failedDetails = string.Join("; ", failure.Grading.Outcomes.Where(o => !o.Passed).Select(o => $"{o.AssertionId}: {o.Detail}"));
                Console.Error.WriteLine($"  - {failure.TaskId} [{failure.Arm.ToWireName()}]: {failure.ExecutionError ?? failedDetails}");
            }

            return 1;
        }
    }

    return 0;
}

static IAgentDriver ResolveDriver(string name) => name.Trim().ToLowerInvariant() switch
{
    "verify" or "offline" => new OfflineVerifyDriver(),
    "agy" or "antigravity" => new AntigravityCliAgentDriver(),
    "claude" => new ClaudeCliAgentDriver(),
    "anthropic" => new AnthropicApiAgentDriver(),
    "openai" => new OpenAiApiAgentDriver(),
    "gemini" => new GeminiApiAgentDriver(),
    _ => throw new ArgumentException($"Unknown driver '{name}'. Expected 'verify', 'agy', 'claude', 'anthropic', 'openai', or 'gemini'.")
};

static CliOptions ParseOptions(string[] args)
{
    var driver = "verify";
    string? model = null;
    string? baseUrl = null;
    string? outputDir = null;
    string? jsonPath = null;
    string? markdownPath = null;
    string? rawLogsDir = null;
    string? baselineFootprintPath = null;
    int? runs = null;
    var maxTurns = 20;
    var parallel = 1;
    var deterministic = false;
    IReadOnlyList<EvalArm> arms = [EvalArm.Baseline, EvalArm.SherlockCore, EvalArm.SherlockFull];
    List<string>? taskFilters = null;

    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--driver" when i + 1 < args.Length:
                driver = args[++i];
                break;
            case "--model" when i + 1 < args.Length:
                model = args[++i];
                break;
            case "--base-url" when i + 1 < args.Length:
                baseUrl = args[++i];
                break;
            case "--arms" when i + 1 < args.Length:
                arms = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(EvalArmExtensions.Parse)
                    .Distinct()
                    .ToArray();
                break;
            case "--tasks" when i + 1 < args.Length:
                taskFilters = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                break;
            case "--runs" when i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedRuns):
                runs = Math.Max(1, parsedRuns);
                i++;
                break;
            case "--max-turns" when i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedMaxTurns):
                maxTurns = Math.Max(1, parsedMaxTurns);
                i++;
                break;
            case "--parallel" when i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedParallel):
                parallel = Math.Clamp(parsedParallel, 1, 16);
                i++;
                break;
            case "--out" when i + 1 < args.Length:
                outputDir = args[++i];
                break;
            case "--json" when i + 1 < args.Length:
                jsonPath = args[++i];
                break;
            case "--markdown" when i + 1 < args.Length:
                markdownPath = args[++i];
                break;
            case "--raw-dir" when i + 1 < args.Length:
                rawLogsDir = args[++i];
                break;
            case "--footprint-baseline" when i + 1 < args.Length:
                baselineFootprintPath = args[++i];
                break;
            case "--deterministic":
                deterministic = true;
                break;
            default:
                throw new ArgumentException($"Unknown or incomplete option '{args[i]}'. Pass --help for usage.");
        }
    }

    return new CliOptions(driver, model, baseUrl, outputDir, jsonPath, markdownPath, rawLogsDir, baselineFootprintPath, runs, maxTurns, parallel, deterministic, arms, taskFilters);
}

static void PrintTaskCatalog()
{
    Console.WriteLine("Sherlock MCP Agent Evaluation Corpus (12 tasks):");
    Console.WriteLine();
    foreach (var task in EvalTaskCatalog.All)
    {
        var group = task.RequiredOnDemandGroup is null ? "core" : $"group:{task.RequiredOnDemandGroup}";
        var src = task.HasSourceOnDisk ? "source-on-disk" : "zero-source";
        Console.WriteLine($"  [{task.Category.ToCode()}] {task.Id,-38} ({src,-14}, {group,-16}) — {task.Title}");
    }
}

static void PrintHelp()
{
    Console.WriteLine("""
        Sherlock MCP End-to-End Agent Evaluation Suite

        Usage:
          dotnet run -c Release --project src/eval -f net10.0 -- [options]

        Options:
          --driver <name>              Execution driver: verify (default, offline), agy, claude, anthropic, openai, gemini
          --model <id>                 Model identifier (e.g. gemini-4-neon-high, claude-sonnet-4-6, gemini-3.5-flash, gpt-4.1)
          --base-url <url>             Optional API base URL for openai/anthropic drivers
          --arms <csv>                 Arms to run: baseline,sherlock-core,sherlock-full (default: all)
          --tasks <csv>                Filter by task ID, prefix (e.g. A1,B1,C3), or category (A,B,C,D)
          --runs <n>                   Repetitions per task per arm (default: 1 for verify, 3 for live LLM)
          --max-turns <n>              Maximum agent turns per task for API drivers (default: 20)
          --parallel <n>               Max concurrent runs (1-16, default: 1)
          --out <dir>                  Output directory for eval-report.json and .md (default: artifacts/eval)
          --json <path>                Explicit JSON report path
          --markdown <path>            Explicit Markdown report path
          --raw-dir <dir>              Directory to save raw stream-json transcripts (agy / claude drivers)
          --footprint-baseline <path>  Path to context-footprint.json (default: src/docs/context-footprint.json)
          --deterministic              Omit wall-clock timestamp from generated reports
          --list-tasks                 Print all 12 tasks in the evaluation corpus and exit
          -h, --help                   Show this help text
        """);
}

file sealed record CliOptions(
    string DriverName,
    string? Model,
    string? BaseUrl,
    string? OutputDir,
    string? JsonPath,
    string? MarkdownPath,
    string? RawLogsDir,
    string? BaselineFootprintPath,
    int? Runs,
    int MaxTurns,
    int Parallel,
    bool Deterministic,
    IReadOnlyList<EvalArm> Arms,
    IReadOnlyList<string>? TaskFilters);

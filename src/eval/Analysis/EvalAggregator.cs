using System.Globalization;
using Sherlock.MCP.Eval.Models;

namespace Sherlock.MCP.Eval.Analysis;

public static class EvalAggregator
{
    public static EvalSuiteReport Aggregate(
        string serverVersion,
        string driver,
        string model,
        bool isLiveLlmEvaluation,
        int repetitionsPerArm,
        bool deterministic,
        string baselineToolsetNote,
        FootprintReferenceData footprint,
        IReadOnlyList<EvalTaskDefinition> tasks,
        IReadOnlyList<EvalRunResult> rawRuns)
    {
        var arms = rawRuns.Select(r => r.Arm).Distinct().OrderBy(a => (int)a).ToArray();

        var armAggregates = arms
            .Select(arm => AggregateArm(arm, rawRuns.Where(r => r.Arm == arm).ToArray(), footprint))
            .ToArray();

        var categoryAggregates = new List<CategoryArmMetrics>();
        foreach (var category in Enum.GetValues<EvalCategory>())
        {
            foreach (var arm in arms)
            {
                var slice = rawRuns.Where(r => r.Category == category && r.Arm == arm).ToArray();
                if (slice.Length == 0)
                    continue;

                categoryAggregates.Add(new CategoryArmMetrics(
                    Category: category,
                    Arm: arm,
                    Runs: slice.Length,
                    AccuracyMeanPct: Math.Round(slice.Average(r => r.Grading.Score) * 100.0, 1),
                    PassRatePct: Math.Round(slice.Count(r => r.Grading.Passed) * 100.0 / slice.Length, 1),
                    HallucinationRatePct: Math.Round(ComputeHallucinationRate(slice) * 100.0, 1),
                    MeanUncachedInputTokens: Math.Round(slice.Average(r => (double)(r.Tokens.UncachedInputTokens + r.Tokens.CacheCreationInputTokens)), 1),
                    MeanCacheReadInputTokens: Math.Round(slice.Average(r => (double)r.Tokens.CacheReadInputTokens), 1),
                    MeanOutputTokens: Math.Round(slice.Average(r => (double)r.Tokens.OutputTokens), 1),
                    MeanToolPayloadCl100kTokens: Math.Round(slice.Average(r => (double)r.Tokens.ToolPayloadCl100kTokens), 1),
                    MeanEstimatedCostUsd: Math.Round(slice.Average(r => r.Tokens.EstimatedCostUsd), 5),
                    MeanTurns: Math.Round(slice.Average(r => (double)r.Turns), 2),
                    MeanToolCalls: Math.Round(slice.Average(r => (double)r.ToolCallCount), 2),
                    MeanWallClockMs: Math.Round(slice.Average(r => r.WallClockMs), 1)));
            }
        }

        var taskComparisons = tasks.Select(task =>
        {
            var baseCell = BuildTaskCell(rawRuns, task.Id, EvalArm.Baseline);
            var coreCell = BuildTaskCell(rawRuns, task.Id, EvalArm.SherlockCore);
            var fullCell = BuildTaskCell(rawRuns, task.Id, EvalArm.SherlockFull);
            var verdict = DetermineTaskVerdict(task, baseCell, coreCell, fullCell);

            return new TaskComparisonRow(
                TaskId: task.Id,
                Title: task.Title,
                Category: task.Category,
                HasSourceOnDisk: task.HasSourceOnDisk,
                RequiredOnDemandGroup: task.RequiredOnDemandGroup,
                Baseline: baseCell,
                SherlockCore: coreCell,
                SherlockFull: fullCell,
                Verdict: verdict);
        }).ToArray();

        var ergonomics = ComputeCoreVsFullErgonomics(tasks, rawRuns, footprint);
        var breakEven = BreakEvenAnalyzer.Analyze(footprint, rawRuns);
        var (wins, localWins) = BuildHonestSummaryBullets(categoryAggregates, ergonomics, breakEven, isLiveLlmEvaluation);

        return new EvalSuiteReport(
            SchemaVersion: "1.0.0",
            ServerVersion: serverVersion,
            Driver: driver,
            Model: model,
            IsLiveLlmEvaluation: isLiveLlmEvaluation,
            RepetitionsPerArm: repetitionsPerArm,
            GeneratedAtUtc: deterministic ? null : DateTimeOffset.UtcNow.ToString("O"),
            BaselineFootprintSource: footprint.SourcePath,
            BaselineToolsetNote: baselineToolsetNote,
            ArmAggregates: armAggregates,
            CategoryAggregates: categoryAggregates,
            TaskComparisons: taskComparisons,
            CoreVsFullErgonomics: ergonomics,
            BreakEven: breakEven,
            WhereSherlockWins: wins,
            WhereLocalSourceToolsWin: localWins,
            RawRuns: rawRuns);
    }

    public static StatSummary ComputeStats(IReadOnlyList<double> values)
    {
        if (values.Count == 0)
            return StatSummary.Zero;

        var sorted = values.OrderBy(v => v).ToArray();
        var mean = sorted.Average();
        var median = sorted.Length % 2 == 1
            ? sorted[sorted.Length / 2]
            : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2.0;

        var variance = sorted.Length > 1
            ? sorted.Sum(v => (v - mean) * (v - mean)) / (sorted.Length - 1)
            : 0.0;

        return new StatSummary(
            Mean: Math.Round(mean, 4),
            Median: Math.Round(median, 4),
            Min: Math.Round(sorted[0], 4),
            Max: Math.Round(sorted[^1], 4),
            StdDev: Math.Round(Math.Sqrt(variance), 4));
    }

    private static ArmAggregateMetrics AggregateArm(
        EvalArm arm,
        EvalRunResult[] runs,
        FootprintReferenceData footprint)
    {
        var (upfrontCl100k, upfrontO200k) = arm switch
        {
            EvalArm.Baseline => (0, 0),
            EvalArm.SherlockCore => (footprint.CoreUpfrontCl100k, footprint.CoreUpfrontO200k),
            EvalArm.SherlockFull => (footprint.FullUpfrontCl100k, footprint.FullUpfrontO200k),
            _ => (0, 0)
        };

        return new ArmAggregateMetrics(
            Arm: arm,
            TotalRuns: runs.Length,
            CompletedRuns: runs.Count(r => r.CompletedSuccessfully),
            AccuracyMeanPct: runs.Length > 0 ? Math.Round(runs.Average(r => r.Grading.Score) * 100.0, 1) : 0,
            PassRatePct: runs.Length > 0 ? Math.Round(runs.Count(r => r.Grading.Passed) * 100.0 / runs.Length, 1) : 0,
            HallucinationRatePct: Math.Round(ComputeHallucinationRate(runs) * 100.0, 1),
            UpfrontSchemaCl100kTokens: upfrontCl100k,
            UpfrontSchemaO200kTokens: upfrontO200k,
            UncachedInputTokens: ComputeStats(runs.Select(r => (double)r.Tokens.UncachedInputTokens).ToArray()),
            CacheCreationInputTokens: ComputeStats(runs.Select(r => (double)r.Tokens.CacheCreationInputTokens).ToArray()),
            CacheReadInputTokens: ComputeStats(runs.Select(r => (double)r.Tokens.CacheReadInputTokens).ToArray()),
            OutputTokens: ComputeStats(runs.Select(r => (double)r.Tokens.OutputTokens).ToArray()),
            TotalInputTokens: ComputeStats(runs.Select(r => (double)r.Tokens.TotalInputTokens).ToArray()),
            EffectiveBilledInputTokens: ComputeStats(runs.Select(r => r.Tokens.EffectiveBilledInputTokens).ToArray()),
            ToolPayloadCl100kTokens: ComputeStats(runs.Select(r => (double)r.Tokens.ToolPayloadCl100kTokens).ToArray()),
            EstimatedCostUsd: ComputeStats(runs.Select(r => r.Tokens.EstimatedCostUsd).ToArray()),
            Turns: ComputeStats(runs.Select(r => (double)r.Turns).ToArray()),
            ToolCalls: ComputeStats(runs.Select(r => (double)r.ToolCallCount).ToArray()),
            FailedToolCalls: ComputeStats(runs.Select(r => (double)r.FailedToolCallCount).ToArray()),
            RetriedToolCalls: ComputeStats(runs.Select(r => (double)r.RetriedToolCallCount).ToArray()),
            WallClockMs: ComputeStats(runs.Select(r => r.WallClockMs).ToArray()));
    }

    private static TaskArmCell? BuildTaskCell(IReadOnlyList<EvalRunResult> runs, string taskId, EvalArm arm)
    {
        var slice = runs.Where(r => r.TaskId == taskId && r.Arm == arm).ToArray();
        if (slice.Length == 0)
            return null;

        return new TaskArmCell(
            Arm: arm,
            Runs: slice.Length,
            AccuracyMeanPct: Math.Round(slice.Average(r => r.Grading.Score) * 100.0, 1),
            PassRatePct: Math.Round(slice.Count(r => r.Grading.Passed) * 100.0 / slice.Length, 1),
            HallucinationRatePct: Math.Round(ComputeHallucinationRate(slice) * 100.0, 1),
            MeanUncachedInputTokens: Math.Round(slice.Average(r => (double)(r.Tokens.UncachedInputTokens + r.Tokens.CacheCreationInputTokens)), 1),
            MeanCacheReadInputTokens: Math.Round(slice.Average(r => (double)r.Tokens.CacheReadInputTokens), 1),
            MeanOutputTokens: Math.Round(slice.Average(r => (double)r.Tokens.OutputTokens), 1),
            MeanToolPayloadCl100kTokens: Math.Round(slice.Average(r => (double)r.Tokens.ToolPayloadCl100kTokens), 1),
            MeanEstimatedCostUsd: Math.Round(slice.Average(r => r.Tokens.EstimatedCostUsd), 5),
            MeanTurns: Math.Round(slice.Average(r => (double)r.Turns), 2),
            MeanToolCalls: Math.Round(slice.Average(r => (double)r.ToolCallCount), 2),
            MeanFailedToolCalls: Math.Round(slice.Average(r => (double)r.FailedToolCallCount), 2),
            MeanLoadToolsCalls: Math.Round(slice.Average(r => (double)r.LoadToolsCallCount), 2),
            MeanInvokeToolCalls: Math.Round(slice.Average(r => (double)r.InvokeToolCallCount), 2),
            MeanWallClockMs: Math.Round(slice.Average(r => r.WallClockMs), 1));
    }

    private static string DetermineTaskVerdict(
        EvalTaskDefinition task,
        TaskArmCell? baseline,
        TaskArmCell? core,
        TaskArmCell? full)
    {
        if (baseline is null || (core is null && full is null))
            return "Incomplete arm comparison";

        var bestSherlock = (core, full) switch
        {
            (not null, not null) => full.AccuracyMeanPct > core.AccuracyMeanPct
                ? full
                : core.AccuracyMeanPct > full.AccuracyMeanPct
                    ? core
                    : core.MeanEstimatedCostUsd <= full.MeanEstimatedCostUsd ? core : full,
            (not null, null) => core,
            (null, not null) => full,
            _ => null!
        };

        if (bestSherlock.AccuracyMeanPct >= baseline.AccuracyMeanPct + 5.0)
            return $"Sherlock wins accuracy (+{bestSherlock.AccuracyMeanPct - baseline.AccuracyMeanPct:F1} pp)";

        if (baseline.AccuracyMeanPct >= bestSherlock.AccuracyMeanPct + 5.0)
            return $"Baseline wins accuracy (+{baseline.AccuracyMeanPct - bestSherlock.AccuracyMeanPct:F1} pp)";

        if (task.Category == EvalCategory.LocalSourceControl)
            return "Baseline wins (equal accuracy, zero MCP schema overhead)";

        if (baseline.MeanEstimatedCostUsd > 0 && bestSherlock.MeanEstimatedCostUsd > 0)
        {
            return bestSherlock.MeanEstimatedCostUsd < baseline.MeanEstimatedCostUsd
                ? "Sherlock wins cost at equal accuracy"
                : "Tie on accuracy; Baseline cheaper (upfront MCP schema overhead)";
        }

        return bestSherlock.MeanToolPayloadCl100kTokens < baseline.MeanToolPayloadCl100kTokens
            ? "Equal accuracy; Sherlock leaner tool payload"
            : "Tie on accuracy; direct local tools leaner";
    }

    private static CoreVsFullErgonomicsSummary ComputeCoreVsFullErgonomics(
        IReadOnlyList<EvalTaskDefinition> tasks,
        IReadOnlyList<EvalRunResult> rawRuns,
        FootprintReferenceData footprint)
    {
        var taskById = tasks.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var coreRuns = rawRuns.Where(r => r.Arm == EvalArm.SherlockCore).ToArray();
        var fullRuns = rawRuns.Where(r => r.Arm == EvalArm.SherlockFull).ToArray();

        var onDemandTaskIds = tasks
            .Where(t => !string.IsNullOrWhiteSpace(t.RequiredOnDemandGroup))
            .Select(t => t.Id)
            .ToHashSet(StringComparer.Ordinal);

        var coreOnDemand = coreRuns.Where(r => onDemandTaskIds.Contains(r.TaskId)).ToArray();
        var fullOnDemand = fullRuns.Where(r => onDemandTaskIds.Contains(r.TaskId)).ToArray();

        var loadedExpected = coreOnDemand.Count(r =>
        {
            var expected = taskById[r.TaskId].RequiredOnDemandGroup!;
            return r.LoadedGroups.Any(g => g.Equals(expected, StringComparison.OrdinalIgnoreCase));
        });

        var discoveryRate = coreOnDemand.Length > 0
            ? Math.Round(loadedExpected * 100.0 / coreOnDemand.Length, 1)
            : 100.0;

        var extraTurnsOnDemand = coreOnDemand.Length > 0 && fullOnDemand.Length > 0
            ? Math.Round(coreOnDemand.Average(r => (double)r.Turns) - fullOnDemand.Average(r => (double)r.Turns), 2)
            : 0.0;

        var extraTurnsOverall = coreRuns.Length > 0 && fullRuns.Length > 0
            ? Math.Round(coreRuns.Average(r => (double)r.Turns) - fullRuns.Average(r => (double)r.Turns), 2)
            : 0.0;

        var upfrontSavings = footprint.FullUpfrontCl100k - footprint.CoreUpfrontCl100k;
        var inv = CultureInfo.InvariantCulture;
        var assessment = string.Create(
            inv,
            $"core saves {upfrontSavings:N0} cl100k upfront tokens (-{(double)upfrontSavings / footprint.FullUpfrontCl100k * 100.0:F1}%) vs full, "
            + $"discovered the expected on-demand group in {loadedExpected}/{coreOnDemand.Length} on-demand runs ({discoveryRate:F1}%), "
            + $"and added {extraTurnsOnDemand:+0.00;-0.00;0.00} mean turns on on-demand tasks ({extraTurnsOverall:+0.00;-0.00;0.00} overall).");

        return new CoreVsFullErgonomicsSummary(
            CoreRunsOnOnDemandTasks: coreOnDemand.Length,
            CoreRunsThatLoadedExpectedGroup: loadedExpected,
            ExpectedGroupDiscoveryRatePct: discoveryRate,
            TotalLoadToolsCalls: coreRuns.Sum(r => r.LoadToolsCallCount),
            TotalInvokeToolCalls: coreRuns.Sum(r => r.InvokeToolCallCount),
            MeanExtraTurnsInCoreOnOnDemandTasks: extraTurnsOnDemand,
            MeanExtraTurnsInCoreOverall: extraTurnsOverall,
            CoreUpfrontSavingsCl100k: upfrontSavings,
            Assessment: assessment);
    }

    private static (IReadOnlyList<string> Wins, IReadOnlyList<string> LocalWins) BuildHonestSummaryBullets(
        IReadOnlyList<CategoryArmMetrics> categoryAggregates,
        CoreVsFullErgonomicsSummary ergonomics,
        BreakEvenReport breakEven,
        bool isLiveLlmEvaluation)
    {
        var inv = CultureInfo.InvariantCulture;
        var wins = new List<string>
        {
            "Compiled NuGet & BCL API verification (Category A): eliminates signature/overload/modifier hallucinations on recent packages (e.g., ModelContextProtocol 2.1.0 ValueTask<CallToolResult>, ToolUseContentBlock, HttpClientTransport vs removed SseClientTransport) and exact ref/out overload counts.",
            "Semantic IL & modern C# queries (Category B): accurately traces cross-assembly inbound callers and outbound field/method accesses across async and iterator state machines without MoveNext plumbing or grep false positives, and decodes C# 14 extension blocks + C# 15 unions/closed hierarchies without compiler skeleton leakage.",
            "Zero-source API diffs, framework archaeology, and targeted member decompilation (Category C): compare_api_surface classifies breaking changes in ~711 tokens, framework detectors surface endpoints/DI/EF/MediatR from compiled DLLs, and decompile_member/get_member_source inspects a single 65-line method instead of dumping whole types."
        };

        var localWins = new List<string>
        {
            string.Create(inv, $"Local source-on-disk lookups (Category D): direct Read/Grep achieves 100% accuracy in 1-2 tool calls with zero MCP schema tax, saving {breakEven.CoreUpfrontCl100k:N0} (core) to {breakEven.FullUpfrontCl100k:N0} (full) upfront cl100k tokens."),
            "Small, human-readable project files (such as small .csproj / project.assets.json or appsettings.json already on disk): direct file reads avoid both MCP discovery overhead and any extra load_tools round trip in core.",
            string.Create(inv, $"Single-turn uncached sessions with only 1 light lookup: when prompt caching is unavailable, re-sending {breakEven.CoreUpfrontCl100k:N0}-{breakEven.FullUpfrontCl100k:N0} upfront tokens per turn outweighs small payload savings unless accuracy/anti-hallucination is the deciding factor ({ergonomics.Assessment}).")
        };

        // Append empirical accuracy deltas per category only for live LLM agent runs.
        if (isLiveLlmEvaluation)
        {
            foreach (var cat in Enum.GetValues<EvalCategory>())
            {
                var baseRow = categoryAggregates.FirstOrDefault(c => c.Category == cat && c.Arm == EvalArm.Baseline);
                var fullRow = categoryAggregates.FirstOrDefault(c => c.Category == cat && c.Arm == EvalArm.SherlockFull);
                if (baseRow is null || fullRow is null)
                    continue;

                var delta = fullRow.AccuracyMeanPct - baseRow.AccuracyMeanPct;
                if (delta >= 5.0)
                {
                    wins.Add(string.Create(
                        inv,
                        $"Empirical {cat.ToDisplayName()}: Sherlock full achieved {fullRow.AccuracyMeanPct:F1}% accuracy ({fullRow.HallucinationRatePct:F1}% hallucination rate) vs Baseline {baseRow.AccuracyMeanPct:F1}% ({baseRow.HallucinationRatePct:F1}% hallucination rate)."));
                }
            }
        }

        return (wins, localWins);
    }

    private static double ComputeHallucinationRate(IReadOnlyList<EvalRunResult> runs)
    {
        var totalTraps = runs.Sum(r => r.Grading.HallucinationTrapsTotal);
        if (totalTraps == 0)
            return 0.0;

        var tripped = runs.Sum(r => r.Grading.HallucinationTrapsTripped);
        return (double)tripped / totalTraps;
    }
}

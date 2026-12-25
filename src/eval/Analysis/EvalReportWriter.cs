using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sherlock.MCP.Eval.Models;

namespace Sherlock.MCP.Eval.Analysis;

public static class EvalReportWriter
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static string ToJson(EvalSuiteReport report)
    {
        var json = JsonSerializer.Serialize(report, JsonOptions) + Environment.NewLine;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var normalizedHome = home.TrimEnd('/', '\\');
            json = json.Replace(normalizedHome, "~", StringComparison.Ordinal);
            var escapedHome = normalizedHome.Replace("\\", "\\\\", StringComparison.Ordinal);
            if (!string.Equals(escapedHome, normalizedHome, StringComparison.Ordinal))
                json = json.Replace(escapedHome, "~", StringComparison.Ordinal);
        }

        return json;
    }

    public static string ToMarkdown(EvalSuiteReport report)
    {
        var sb = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;

        sb.AppendLine("# Sherlock MCP — End-to-End Agent Evaluation Report");
        sb.AppendLine();
        sb.AppendLine(inv, $"- **Server version**: `{report.ServerVersion}`");
        sb.AppendLine(inv, $"- **Execution driver**: `{report.Driver}` ({(report.IsLiveLlmEvaluation ? "live LLM agent runs" : "offline deterministic tool-verification runs — no LLM API calls")})");
        sb.AppendLine(inv, $"- **Model**: `{report.Model}`");
        sb.AppendLine(inv, $"- **Repetitions per task per arm**: `{report.RepetitionsPerArm}`");
        sb.AppendLine(inv, $"- **Upfront schema footprint source**: `{report.BaselineFootprintSource}`");
        sb.AppendLine(inv, $"- **Baseline toolset**: {report.BaselineToolsetNote}");
        if (report.GeneratedAtUtc is not null)
            sb.AppendLine(inv, $"- **Generated (UTC)**: `{report.GeneratedAtUtc}`");
        sb.AppendLine();

        if (!report.IsLiveLlmEvaluation)
        {
            sb.AppendLine("> **Note (`verify` mode)**: This report was produced by the offline deterministic verification driver (`--driver verify`), which executes the real `Sherlock.MCP.Server` (`core` and `full`) and real local workspace commands without calling an external LLM API. Accuracy and tool-payload token numbers reflect real tool execution against the 12-task corpus; run with `--driver claude`, `--driver anthropic`, or `--driver openai` to measure live LLM hallucination rates, prompt-cached vs uncached billing, and agent turn variance.");
            sb.AppendLine();
        }

        // 1. Overall Arm Summary
        sb.AppendLine("## 1. Aggregated Arm Comparison");
        sb.AppendLine();
        sb.AppendLine("| Arm | Runs | Accuracy | Pass Rate | Hallucination Rate | Upfront Schema (`cl100k` / `o200k`) | Mean Uncached In | Mean Cache Write | Mean Cache Read | Mean Out | Mean Tool Payload (`cl100k`) | Mean Cost ($) | Mean Turns | Mean Tool Calls | Mean Latency (ms) |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");

        foreach (var arm in report.ArmAggregates)
        {
            sb.AppendLine(inv,
                $"| {arm.Arm.ToDisplayName()} | {arm.CompletedRuns}/{arm.TotalRuns} | {arm.AccuracyMeanPct:F1}% | {arm.PassRatePct:F1}% | {arm.HallucinationRatePct:F1}% | {arm.UpfrontSchemaCl100kTokens:N0} / {arm.UpfrontSchemaO200kTokens:N0} | {arm.UncachedInputTokens.Mean:N0} | {arm.CacheCreationInputTokens.Mean:N0} | {arm.CacheReadInputTokens.Mean:N0} | {arm.OutputTokens.Mean:N0} | {arm.ToolPayloadCl100kTokens.Mean:N0} | ${arm.EstimatedCostUsd.Mean:F4} | {arm.Turns.Mean:F2} | {arm.ToolCalls.Mean:F2} | {arm.WallClockMs.Mean:N0} |");
        }

        sb.AppendLine();

        // 2. Category Breakdown
        sb.AppendLine("## 2. Results by Task Category");
        sb.AppendLine();
        sb.AppendLine("| Category | Arm | Runs | Accuracy | Pass Rate | Hallucination Rate | Mean Uncached In | Mean Cache Read | Mean Tool Payload (`cl100k`) | Mean Cost ($) | Mean Turns | Mean Latency (ms) |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");

        foreach (var cat in report.CategoryAggregates)
        {
            sb.AppendLine(inv,
                $"| {cat.Category.ToDisplayName()} | `{cat.Arm.ToWireName()}` | {cat.Runs} | {cat.AccuracyMeanPct:F1}% | {cat.PassRatePct:F1}% | {cat.HallucinationRatePct:F1}% | {cat.MeanUncachedInputTokens:N0} | {cat.MeanCacheReadInputTokens:N0} | {cat.MeanToolPayloadCl100kTokens:N0} | ${cat.MeanEstimatedCostUsd:F4} | {cat.MeanTurns:F2} | {cat.MeanWallClockMs:N0} |");
        }

        sb.AppendLine();

        // 3. Per-Task Comparison Table
        sb.AppendLine("## 3. Per-Task A/B/C Comparison (12 Tasks)");
        sb.AppendLine();
        sb.AppendLine("| Task | Cat | Source? | Group | Baseline Acc / Turns / Payload | Core Acc / Turns / Payload / `load_tools` | Full Acc / Turns / Payload | Verdict |");
        sb.AppendLine("|---|---|---:|---|---|---|---|---|");

        foreach (var row in report.TaskComparisons)
        {
            var baseText = FormatCell(row.Baseline, includeLoadTools: false);
            var coreText = FormatCell(row.SherlockCore, includeLoadTools: true);
            var fullText = FormatCell(row.SherlockFull, includeLoadTools: false);
            var groupText = row.RequiredOnDemandGroup is null ? "—" : $"`{row.RequiredOnDemandGroup}`";
            sb.AppendLine(inv, $"| `{row.TaskId}` | {row.Category.ToCode()} | {(row.HasSourceOnDisk ? "yes" : "no")} | {groupText} | {baseText} | {coreText} | {fullText} | {row.Verdict} |");
        }

        sb.AppendLine();

        // 4. Core vs Full Ergonomics
        var erg = report.CoreVsFullErgonomics;
        sb.AppendLine("## 4. `core` vs `full` Profile Ergonomics");
        sb.AppendLine();
        sb.AppendLine(inv, $"- **Upfront schema savings (`core` vs `full`)**: `{erg.CoreUpfrontSavingsCl100k:N0}` `cl100k` tokens");
        sb.AppendLine(inv, $"- **Expected on-demand group discovery rate**: `{erg.CoreRunsThatLoadedExpectedGroup}/{erg.CoreRunsOnOnDemandTasks}` ({erg.ExpectedGroupDiscoveryRatePct:F1}%)");
        sb.AppendLine(inv, $"- **Total `load_tools` / `invoke_tool` calls across `core` runs**: `{erg.TotalLoadToolsCalls}` / `{erg.TotalInvokeToolCalls}`");
        sb.AppendLine(inv, $"- **Mean extra turns in `core` vs `full`**: `{erg.MeanExtraTurnsInCoreOnOnDemandTasks:+0.00;-0.00;0.00}` on on-demand tasks (`{erg.MeanExtraTurnsInCoreOverall:+0.00;-0.00;0.00}` overall)");
        sb.AppendLine(inv, $"- **Assessment**: {erg.Assessment}");
        sb.AppendLine();

        // 5. Break-Even Analysis
        var be = report.BreakEven;
        sb.AppendLine("## 5. Break-Even Analysis (Upfront Schema Tax vs Per-Lookup Savings)");
        sb.AppendLine();
        sb.AppendLine(be.Summary);
        sb.AppendLine();

        sb.AppendLine("### 5.1 Lookups Required to Pay Back Upfront Schema Tax");
        sb.AppendLine();
        sb.AppendLine("| Lookup Scenario | Per-Lookup Savings (`cl100k` / `o200k`) | `core` Uncached (amortized) | `full` Uncached (amortized) | `core` Cached (Anthropic 90% read) | `full` Cached (Anthropic 90% read) | `core` Cached (OpenAI 50% read) | `full` Cached (OpenAI 50% read) |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|");

        foreach (var s in be.Scenarios)
        {
            sb.AppendLine(inv,
                $"| {s.Scenario} | {s.PerLookupSavingsCl100k:N0} / {s.PerLookupSavingsO200k:N0} | {FmtLookups(s.CoreBreakEvenLookupsUncachedCl100k)} | {FmtLookups(s.FullBreakEvenLookupsUncachedCl100k)} | {FmtLookups(s.CoreBreakEvenLookupsCachedAnthropicCl100k)} | {FmtLookups(s.FullBreakEvenLookupsCachedAnthropicCl100k)} | {FmtLookups(s.CoreBreakEvenLookupsCachedOpenAiCl100k)} | {FmtLookups(s.FullBreakEvenLookupsCachedOpenAiCl100k)} |");
        }

        sb.AppendLine();
        sb.AppendLine("### 5.2 Multi-Turn Upfront Schema Tax Accumulation (`cl100k_base` Effective Input Tokens)");
        sb.AppendLine();
        sb.AppendLine("| Turns | `core` Uncached | `full` Uncached | `core` Anthropic Cached (1.25× write / 0.10× read) | `full` Anthropic Cached | `core` OpenAI Cached (1.0× write / 0.50× read) | `full` OpenAI Cached | `full − core` (Cached Anthropic) |");
        sb.AppendLine("|---:|---:|---:|---:|---:|---:|---:|---:|");

        foreach (var row in be.MultiTurnUpfrontTax)
        {
            sb.AppendLine(inv,
                $"| {row.Turns} | {row.CoreUncachedTotalCl100k:N0} | {row.FullUncachedTotalCl100k:N0} | {row.CoreAnthropicCachedEffectiveCl100k:N0} | {row.FullAnthropicCachedEffectiveCl100k:N0} | {row.CoreOpenAiCachedEffectiveCl100k:N0} | {row.FullOpenAiCachedEffectiveCl100k:N0} | +{row.FullVsCoreDeltaAnthropicCachedCl100k:N0} |");
        }

        sb.AppendLine();
        sb.AppendLine("### 5.3 `core` On-Demand Group Loading Crossover vs `full`");
        sb.AppendLine();
        sb.AppendLine("| Loaded Groups | Groups | Added Tools | `load_tools` Response (`cl100k`) | `tools/list` Delta (`cl100k`) | Effective `core` (`cl100k`) | `full` (`cl100k`) | Remaining `core` Advantage |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|");

        foreach (var row in be.CoreGroupCrossovers)
        {
            var adv = row.RemainingCoreAdvantageCl100k >= 0
                ? $"+{row.RemainingCoreAdvantageCl100k:N0}"
                : $"{row.RemainingCoreAdvantageCl100k:N0}";
            sb.AppendLine(inv,
                $"| {row.LoadedGroupsDescription} | {row.GroupsLoaded} | {row.AddedToolsCount} | {row.LoadToolsResponseCl100k:N0} | +{row.ToolsListDeltaCl100k:N0} | {row.EffectiveCoreUpfrontCl100k:N0} | {row.FullUpfrontCl100k:N0} | {adv} |");
        }

        sb.AppendLine();

        // 6. Honest Summary
        sb.AppendLine("## 6. Honest Summary: Where Sherlock Wins vs. Where Direct Local-Source Tools Win");
        sb.AppendLine();
        sb.AppendLine("### Where Sherlock MCP Wins");
        sb.AppendLine();
        foreach (var item in report.WhereSherlockWins)
            sb.AppendLine(inv, $"- {item}");

        sb.AppendLine();
        sb.AppendLine("### Where Direct Local-Source Tools Win (When NOT to Use Sherlock)");
        sb.AppendLine();
        foreach (var item in report.WhereLocalSourceToolsWin)
            sb.AppendLine(inv, $"- {item}");

        return sb.ToString();
    }

    private static string FormatCell(TaskArmCell? cell, bool includeLoadTools)
    {
        if (cell is null)
            return "—";

        var inv = CultureInfo.InvariantCulture;
        var coreSuffix = includeLoadTools ? string.Create(inv, $" / {cell.MeanLoadToolsCalls:F1} lt") : string.Empty;
        return string.Create(
            inv,
            $"{cell.AccuracyMeanPct:F0}% / {cell.MeanTurns:F1}t / {cell.MeanToolPayloadCl100kTokens:N0} tok{coreSuffix}");
    }

    private static string FmtLookups(int lookups) =>
        lookups == int.MaxValue ? "never" : lookups.ToString(CultureInfo.InvariantCulture);
}

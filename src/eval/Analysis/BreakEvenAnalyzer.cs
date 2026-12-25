using System.Globalization;
using System.Text.Json;
using Sherlock.MCP.Eval.Models;
using Sherlock.MCP.Footprint;
using Sherlock.MCP.Footprint.Models;

namespace Sherlock.MCP.Eval.Analysis;

public sealed record FootprintReferenceData(
    string SourcePath,
    int CoreUpfrontCl100k,
    int CoreUpfrontO200k,
    int FullUpfrontCl100k,
    int FullUpfrontO200k,
    IReadOnlyList<DiscoveryFootprintReport.GroupLoadDelta> OnDemandGroups,
    IReadOnlyList<(string Scenario, int SavingsCl100k, int SavingsO200k)> PayloadSavings);

public static class BreakEvenAnalyzer
{
    public const double AnthropicCacheWriteMultiplier = 1.25;
    public const double AnthropicCacheReadMultiplier = 0.10;
    public const double OpenAiCacheReadMultiplier = 0.50;

    public static FootprintReferenceData LoadFootprintReference(string? explicitBaselinePath = null)
    {
        var path = explicitBaselinePath ?? CorpusLocator.TryFindDefaultBaselinePath();
        if (path is not null && File.Exists(path))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.TryGetProperty("discovery", out var discovery))
            {
                var coreUpfront = ReadTokenMetrics(discovery.GetProperty("coreProfile").GetProperty("totalUpfrontWireResult"));
                var fullUpfront = ReadTokenMetrics(discovery.GetProperty("fullProfile").GetProperty("totalUpfrontWireResult"));

                var groups = new List<DiscoveryFootprintReport.GroupLoadDelta>();
                if (discovery.TryGetProperty("onDemandGroups", out var groupsProp) && groupsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var g in groupsProp.EnumerateArray())
                    {
                        var toolNames = g.TryGetProperty("toolNames", out var tn) && tn.ValueKind == JsonValueKind.Array
                            ? tn.EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToArray()
                            : [];
                        var loadWire = g.TryGetProperty("loadToolsWireResult", out var lw)
                            ? ReadTokenMetrics(lw)
                            : ReadTokenMetrics(g.GetProperty("loadToolsResponseText"));

                        groups.Add(new DiscoveryFootprintReport.GroupLoadDelta(
                            Group: g.GetProperty("group").GetString() ?? string.Empty,
                            Summary: g.TryGetProperty("summary", out var sm) ? sm.GetString() ?? string.Empty : string.Empty,
                            AddedToolCount: g.GetProperty("addedToolCount").GetInt32(),
                            ToolNames: toolNames,
                            LoadToolsResponseText: ReadTokenMetrics(g.GetProperty("loadToolsResponseText")),
                            LoadToolsWireResult: loadWire,
                            ToolsListAfterLoad: ReadTokenMetrics(g.GetProperty("toolsListAfterLoad")),
                            ToolsListDelta: ReadTokenMetrics(g.GetProperty("toolsListDelta")),
                            ListChangedNotificationReceived: g.GetProperty("listChangedNotificationReceived").GetBoolean()));
                    }
                }

                var savings = new List<(string Scenario, int SavingsCl100k, int SavingsO200k)>();
                if (root.TryGetProperty("payloadEfficiency", out var pe))
                {
                    ExtractRepresentativeSavings(pe, savings);
                }

                return new FootprintReferenceData(
                    SourcePath: path,
                    CoreUpfrontCl100k: coreUpfront.Cl100kTokens,
                    CoreUpfrontO200k: coreUpfront.O200kTokens,
                    FullUpfrontCl100k: fullUpfront.Cl100kTokens,
                    FullUpfrontO200k: fullUpfront.O200kTokens,
                    OnDemandGroups: groups,
                    PayloadSavings: savings);
            }
        }

        // Deterministic fallback matching checked-in v4.0.1 context-footprint.json
        return new FootprintReferenceData(
            SourcePath: "embedded-v4.0.1-defaults",
            CoreUpfrontCl100k: 12_036,
            CoreUpfrontO200k: 12_665,
            FullUpfrontCl100k: 15_869,
            FullUpfrontO200k: 16_637,
            OnDemandGroups:
            [
                new("frameworks", "", 4, ["find_endpoints", "find_service_registrations", "find_ef_entities", "find_handlers"],
                    M(1_307, 1_361), M(1_307, 1_361), M(12_246, 12_907), M(1_370, 1_426), true),
                new("project", "", 5, ["analyze_solution", "analyze_project", "resolve_package_references", "get_package_graph", "find_deps_json_dependencies"],
                    M(789, 819), M(789, 819), M(11_769, 12_400), M(893, 919), true),
                new("metadata", "", 6, ["analyze_assembly", "get_generic_type_info", "get_nested_types", "get_type_attributes", "get_member_attributes", "get_parameter_attributes"],
                    M(955, 1_005), M(955, 1_005), M(11_960, 12_613), M(1_084, 1_132), true),
                new("decompile", "", 1, ["decompile_type"],
                    M(281, 290), M(281, 290), M(11_126, 11_738), M(250, 257), true),
                new("config", "", 2, ["get_runtime_options", "update_runtime_options"],
                    M(581, 589), M(581, 589), M(11_458, 12_071), M(582, 590), true)
            ],
            PayloadSavings:
            [
                ("XML doc lookup vs raw NuGet .xml (ModelContextProtocol.Core)", 210_434, 211_912),
                ("decompile_member vs decompile_type (CSharpDecompiler)", 36_679, 36_810),
                ("get_member_source vs whole .cs file (MemberAnalysisService)", 7_468, 7_693),
                ("get_type_members summary vs full (JsonSerializer)", 14_610, 15_275),
                ("compare_api_surface summary vs raw both-sides dump (Acme.Platform)", 5_031, 5_294)
            ]);
    }

    public static BreakEvenReport Analyze(
        FootprintReferenceData footprint,
        IReadOnlyList<EvalRunResult>? empiricalRuns = null)
    {
        var scenarios = new List<BreakEvenScenario>();

        foreach (var (name, cl100k, o200k) in footprint.PayloadSavings)
        {
            if (cl100k <= 0)
                continue;

            scenarios.Add(BuildScenario(name, "context-footprint.json", cl100k, o200k, footprint));
        }

        // Also include empirical mean per-task payload savings if we have paired runs with positive savings.
        if (empiricalRuns is { Count: > 0 })
        {
            var nonControlBaseline = empiricalRuns
                .Where(r => r.Arm == EvalArm.Baseline && r.Category != EvalCategory.LocalSourceControl && r.CompletedSuccessfully)
                .ToArray();
            var nonControlCore = empiricalRuns
                .Where(r => r.Arm == EvalArm.SherlockCore && r.Category != EvalCategory.LocalSourceControl && r.CompletedSuccessfully)
                .ToArray();

            if (nonControlBaseline.Length > 0 && nonControlCore.Length > 0)
            {
                var baselinePayload = nonControlBaseline.Average(r => r.Tokens.ToolPayloadCl100kTokens);
                var corePayload = nonControlCore.Average(r => r.Tokens.ToolPayloadCl100kTokens);
                var delta = (int)Math.Round(baselinePayload - corePayload);
                if (delta > 0)
                {
                    scenarios.Add(BuildScenario(
                        "Empirical non-control task mean tool-payload saving (Baseline vs Sherlock core)",
                        "eval-suite-runs",
                        delta,
                        delta,
                        footprint));
                }
            }
        }

        int[] turnHorizons = [1, 3, 5, 10, 20];
        var multiTurn = turnHorizons.Select(turns =>
        {
            var coreUncached = (long)footprint.CoreUpfrontCl100k * turns;
            var fullUncached = (long)footprint.FullUpfrontCl100k * turns;

            var coreAnthropic = EffectiveCachedUpfront(footprint.CoreUpfrontCl100k, turns, AnthropicCacheWriteMultiplier, AnthropicCacheReadMultiplier);
            var fullAnthropic = EffectiveCachedUpfront(footprint.FullUpfrontCl100k, turns, AnthropicCacheWriteMultiplier, AnthropicCacheReadMultiplier);

            var coreOpenAi = EffectiveCachedUpfront(footprint.CoreUpfrontCl100k, turns, writeMultiplier: 1.0, readMultiplier: OpenAiCacheReadMultiplier);
            var fullOpenAi = EffectiveCachedUpfront(footprint.FullUpfrontCl100k, turns, writeMultiplier: 1.0, readMultiplier: OpenAiCacheReadMultiplier);

            return new MultiTurnSessionCostRow(
                Turns: turns,
                CoreUncachedTotalCl100k: coreUncached,
                FullUncachedTotalCl100k: fullUncached,
                CoreAnthropicCachedEffectiveCl100k: Math.Round(coreAnthropic, 1),
                FullAnthropicCachedEffectiveCl100k: Math.Round(fullAnthropic, 1),
                CoreOpenAiCachedEffectiveCl100k: Math.Round(coreOpenAi, 1),
                FullOpenAiCachedEffectiveCl100k: Math.Round(fullOpenAi, 1),
                FullVsCoreDeltaUncachedCl100k: (int)(fullUncached - coreUncached),
                FullVsCoreDeltaAnthropicCachedCl100k: Math.Round(fullAnthropic - coreAnthropic, 1));
        }).ToArray();

        var crossovers = BuildGroupCrossovers(footprint);
        var inv = CultureInfo.InvariantCulture;
        var summary = string.Create(
            inv,
            $"Upfront schema tax is {footprint.CoreUpfrontCl100k:N0} cl100k tokens (core) vs {footprint.FullUpfrontCl100k:N0} cl100k tokens (full; delta {footprint.FullUpfrontCl100k - footprint.CoreUpfrontCl100k:N0}). For heavy compiled-binary lookups (XML docs, single-method decompilation vs whole-type dumps), Sherlock pays back its upfront schema tax in 1 lookup even without prompt caching. For lighter lookups (~5k-7.5k token savings per call, e.g. API surface diffs or single-method source slicing), break-even is 2-3 lookups amortized once (or 3-4 turns with Anthropic 90% prompt-cache reads). Without prompt caching across multi-turn sessions, re-sending 12k-16k schema tokens every turn accumulates rapidly—so local-source-only tasks never break even and should skip Sherlock.");

        return new BreakEvenReport(
            CoreUpfrontCl100k: footprint.CoreUpfrontCl100k,
            CoreUpfrontO200k: footprint.CoreUpfrontO200k,
            FullUpfrontCl100k: footprint.FullUpfrontCl100k,
            FullUpfrontO200k: footprint.FullUpfrontO200k,
            FullMinusCoreUpfrontCl100k: footprint.FullUpfrontCl100k - footprint.CoreUpfrontCl100k,
            AnthropicCacheWriteMultiplier: AnthropicCacheWriteMultiplier,
            AnthropicCacheReadMultiplier: AnthropicCacheReadMultiplier,
            OpenAiCacheReadMultiplier: OpenAiCacheReadMultiplier,
            Scenarios: scenarios,
            MultiTurnUpfrontTax: multiTurn,
            CoreGroupCrossovers: crossovers,
            Summary: summary);
    }

    public static double EffectiveCachedUpfront(int upfrontTokens, int turns, double writeMultiplier, double readMultiplier)
    {
        if (turns <= 0)
            return 0;

        return upfrontTokens * writeMultiplier + upfrontTokens * readMultiplier * (turns - 1);
    }

    private static BreakEvenScenario BuildScenario(
        string name,
        string source,
        int savingsCl100k,
        int savingsO200k,
        FootprintReferenceData footprint)
    {
        // Amortized-once uncached break-even: ceil(upfront / perLookupSavings).
        var coreUncached = CeilingDiv(footprint.CoreUpfrontCl100k, savingsCl100k);
        var fullUncached = CeilingDiv(footprint.FullUpfrontCl100k, savingsCl100k);

        // Prompt-cached multi-turn break-even (1 lookup per turn):
        // find smallest n >= 1 such that n * savings >= upfront * writeMult + upfront * readMult * (n - 1).
        var coreAnthropic = BreakEvenWithCache(footprint.CoreUpfrontCl100k, savingsCl100k, AnthropicCacheWriteMultiplier, AnthropicCacheReadMultiplier);
        var fullAnthropic = BreakEvenWithCache(footprint.FullUpfrontCl100k, savingsCl100k, AnthropicCacheWriteMultiplier, AnthropicCacheReadMultiplier);

        var coreOpenAi = BreakEvenWithCache(footprint.CoreUpfrontCl100k, savingsCl100k, writeMultiplier: 1.0, readMultiplier: OpenAiCacheReadMultiplier);
        var fullOpenAi = BreakEvenWithCache(footprint.FullUpfrontCl100k, savingsCl100k, writeMultiplier: 1.0, readMultiplier: OpenAiCacheReadMultiplier);

        return new BreakEvenScenario(
            Scenario: name,
            Source: source,
            PerLookupSavingsCl100k: savingsCl100k,
            PerLookupSavingsO200k: savingsO200k,
            CoreBreakEvenLookupsUncachedCl100k: coreUncached,
            FullBreakEvenLookupsUncachedCl100k: fullUncached,
            CoreBreakEvenLookupsCachedAnthropicCl100k: coreAnthropic,
            FullBreakEvenLookupsCachedAnthropicCl100k: fullAnthropic,
            CoreBreakEvenLookupsCachedOpenAiCl100k: coreOpenAi,
            FullBreakEvenLookupsCachedOpenAiCl100k: fullOpenAi);
    }

    internal static int BreakEvenWithCache(int upfrontTokens, int perLookupSavings, double writeMultiplier, double readMultiplier)
    {
        if (perLookupSavings <= 0)
            return int.MaxValue;

        // Solve n * savings >= U * writeMult + U * readMult * (n - 1)
        // => n * (savings - U * readMult) >= U * (writeMult - readMult)
        var netPerTurnSaving = perLookupSavings - upfrontTokens * readMultiplier;
        if (netPerTurnSaving <= 0)
            return int.MaxValue;

        var numerator = upfrontTokens * (writeMultiplier - readMultiplier);
        return Math.Max(1, (int)Math.Ceiling(numerator / netPerTurnSaving));
    }

    private static int CeilingDiv(int numerator, int denominator) =>
        denominator <= 0 ? int.MaxValue : Math.Max(1, (int)Math.Ceiling((double)numerator / denominator));

    private static List<CoreGroupCrossoverRow> BuildGroupCrossovers(FootprintReferenceData footprint)
    {
        var ordered = footprint.OnDemandGroups
            .OrderByDescending(g => g.ToolsListDelta.Cl100kTokens + g.LoadToolsResponseText.Cl100kTokens)
            .ToArray();

        var rows = new List<CoreGroupCrossoverRow>
        {
            new(
                LoadedGroupsDescription: "(none — core only)",
                GroupsLoaded: 0,
                AddedToolsCount: 0,
                LoadToolsResponseCl100k: 0,
                ToolsListDeltaCl100k: 0,
                EffectiveCoreUpfrontCl100k: footprint.CoreUpfrontCl100k,
                FullUpfrontCl100k: footprint.FullUpfrontCl100k,
                RemainingCoreAdvantageCl100k: footprint.FullUpfrontCl100k - footprint.CoreUpfrontCl100k,
                CoreStillCheaperThanFull: footprint.CoreUpfrontCl100k < footprint.FullUpfrontCl100k)
        };

        var cumTools = 0;
        var cumLoadResp = 0;
        var cumListDelta = 0;
        var names = new List<string>();

        foreach (var group in ordered)
        {
            names.Add(group.Group);
            cumTools += group.AddedToolCount;
            cumLoadResp += group.LoadToolsResponseText.Cl100kTokens;
            cumListDelta += group.ToolsListDelta.Cl100kTokens;
            var effective = footprint.CoreUpfrontCl100k + cumLoadResp + cumListDelta;
            var advantage = footprint.FullUpfrontCl100k - effective;

            rows.Add(new CoreGroupCrossoverRow(
                LoadedGroupsDescription: string.Join(" + ", names),
                GroupsLoaded: names.Count,
                AddedToolsCount: cumTools,
                LoadToolsResponseCl100k: cumLoadResp,
                ToolsListDeltaCl100k: cumListDelta,
                EffectiveCoreUpfrontCl100k: effective,
                FullUpfrontCl100k: footprint.FullUpfrontCl100k,
                RemainingCoreAdvantageCl100k: advantage,
                CoreStillCheaperThanFull: advantage > 0));
        }

        return rows;
    }

    private static void ExtractRepresentativeSavings(
        JsonElement payloadEfficiency,
        List<(string Scenario, int SavingsCl100k, int SavingsO200k)> target)
    {
        void AddFirstMatching(string arrayProp, string label, Func<JsonElement, bool> predicate)
        {
            if (!payloadEfficiency.TryGetProperty(arrayProp, out var arr) || arr.ValueKind != JsonValueKind.Array)
                return;

            foreach (var item in arr.EnumerateArray())
            {
                if (!predicate(item))
                    continue;

                var opt = ReadTokenMetrics(item.GetProperty("optimized"));
                var bas = ReadTokenMetrics(item.GetProperty("baseline"));
                target.Add((label, bas.Cl100kTokens - opt.Cl100kTokens, bas.O200kTokens - opt.O200kTokens));
                return;
            }
        }

        AddFirstMatching("xmlDocComparisons", "XML doc lookup vs raw NuGet .xml (ModelContextProtocol.Core)",
            e => e.GetProperty("target").GetString()?.Contains("McpClient", StringComparison.Ordinal) == true);

        AddFirstMatching("sourceAndDecompilationComparisons", "decompile_member vs decompile_type (CSharpDecompiler)",
            e => e.GetProperty("target").GetString()?.Contains("CSharpDecompiler", StringComparison.Ordinal) == true);

        AddFirstMatching("sourceAndDecompilationComparisons", "get_member_source vs whole .cs file (MemberAnalysisService)",
            e => e.GetProperty("target").GetString()?.Contains("MemberAnalysisService", StringComparison.Ordinal) == true);

        AddFirstMatching("projectionComparisons", "get_type_members summary vs full (JsonSerializer)",
            e => e.GetProperty("target").GetString()?.Contains("JsonSerializer", StringComparison.Ordinal) == true);

        if (payloadEfficiency.TryGetProperty("apiDiff", out var apiDiff))
        {
            var summary = ReadTokenMetrics(apiDiff.GetProperty("compareSummary"));
            var rawBoth = ReadTokenMetrics(apiDiff.GetProperty("rawApiDumpBothSides"));
            target.Add((
                "compare_api_surface summary vs raw both-sides dump (Acme.Platform)",
                rawBoth.Cl100kTokens - summary.Cl100kTokens,
                rawBoth.O200kTokens - summary.O200kTokens));
        }
    }

    private static TokenMetrics ReadTokenMetrics(JsonElement element) => new(
        Utf8Bytes: element.GetProperty("utf8Bytes").GetInt32(),
        Chars: element.GetProperty("chars").GetInt32(),
        Lines: element.GetProperty("lines").GetInt32(),
        Cl100kTokens: element.GetProperty("cl100kTokens").GetInt32(),
        O200kTokens: element.GetProperty("o200kTokens").GetInt32());

    private static TokenMetrics M(int cl100k, int o200k) =>
        new(Utf8Bytes: cl100k * 4, Chars: cl100k * 4, Lines: 1, Cl100kTokens: cl100k, O200kTokens: o200k);
}

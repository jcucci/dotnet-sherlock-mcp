using System.Text.Json;
using Sherlock.MCP.Footprint.Models;

namespace Sherlock.MCP.Footprint;

public sealed class ProfileRecommendationAnalyzer(TokenCounter counter)
{
    internal const int FullUpfrontBudgetCl100k = 18_000;
    internal const double MinCoreReductionPct = 25.0;
    internal const int MinCoreSavingsCl100k = 3_000;

    private const double VerboseRepeatedParamAvgCl100k = 10.0;
    private const int VerboseServerInstructionsCl100k = 500;

    public ProfileRecommendationReport Analyze(
        DiscoveryFootprintReport discovery,
        string fullToolsListRawJson)
    {
        var fullTools = discovery.FullProfile;
        var coreTools = discovery.CoreProfile;

        var savedCl100k = discovery.CoreVsFullSavings.Cl100kTokens;
        var savedO200k = discovery.CoreVsFullSavings.O200kTokens;
        var savedCl100kPct = discovery.CoreVsFullCl100kReductionPct;
        var savedO200kPct = discovery.CoreVsFullO200kReductionPct;

        var upfrontSavedCl100kPct = fullTools.TotalUpfrontWireResult.Cl100kTokens > 0
            ? Math.Round(savedCl100k * 100.0 / fullTools.TotalUpfrontWireResult.Cl100kTokens, 1)
            : 0.0;

        var totalOnDemandGroupsCl100k = discovery.OnDemandGroups.Sum(g => g.ToolsListDelta.Cl100kTokens);
        var avgGroupDeltaCl100k = discovery.OnDemandGroups.Count > 0
            ? Math.Round(discovery.OnDemandGroups.Average(g => g.ToolsListDelta.Cl100kTokens), 0)
            : 0;
        var avgGroupResponseCl100k = discovery.OnDemandGroups.Count > 0
            ? Math.Round(discovery.OnDemandGroups.Average(g => g.LoadToolsResponseText.Cl100kTokens), 0)
            : 0;

        var loaderTools = coreTools.Tools
            .Where(t => t.Name is "load_tools" or "invoke_tool")
            .ToArray();
        var loaderCl100k = loaderTools.Sum(t => t.TotalJson.Cl100kTokens);
        var loaderOutputCl100k = loaderTools.Sum(t => t.OutputSchemaField.Cl100kTokens);
        var hiddenToolCount = fullTools.ToolCount - (coreTools.ToolCount - loaderTools.Length);

        var opportunities = IdentifyTrimOpportunities(discovery, fullToolsListRawJson);
        var lowRiskTrimCl100k = opportunities
            .Where(o => !string.Equals(o.RiskLevel, "High", StringComparison.OrdinalIgnoreCase))
            .Sum(o => o.EstimatedCl100kTokenSavings);

        // Data-driven decision rule:
        // Switching default to `core` hides non-core tools out of the box, downgrades tools/list
        // cacheScope from public to private, and adds load_tools/invoke_tool round trips for clients
        // without dynamic notifications/tools/list_changed refresh. Switch default to `core` only
        // when `full` exceeds the upfront context budget (>= 18,000 cl100k total upfront tokens) AND
        // `core` delivers substantial upfront savings (>= 25% of tools/list AND >= 3,000 cl100k tokens).
        var fullExceedsBudget = fullTools.TotalUpfrontWireResult.Cl100kTokens >= FullUpfrontBudgetCl100k;
        var coreSavesSubstantially = savedCl100kPct >= MinCoreReductionPct && savedCl100k >= MinCoreSavingsCl100k;
        var recommendCoreDefault = fullExceedsBudget && coreSavesSubstantially;
        var recommendedProfile = recommendCoreDefault ? "core" : "full";

        string headline;
        if (recommendCoreDefault)
        {
            var trimClause = lowRiskTrimCl100k > 0
                ? $" while also trimming remaining low-risk schema verbosity (~{lowRiskTrimCl100k:N0} additional cl100k tokens)"
                : string.Empty;
            headline = $"Switch the default profile to 'core' (saves {savedCl100k:N0} cl100k / {savedO200k:N0} o200k tokens upfront, {savedCl100kPct:F1}% of tools/list){trimClause}.";
        }
        else if (!fullExceedsBudget)
        {
            headline = $"Keep 'full' as the default: upfront discovery is already compact ({fullTools.TotalUpfrontWireResult.Cl100kTokens:N0} cl100k / {fullTools.TotalUpfrontWireResult.O200kTokens:N0} o200k tokens, ~{discovery.Equivalence.FullUpfrontEquivalentCSharpLinesCl100k:N0} lines of C#), so saving {savedCl100k:N0} cl100k tokens ({savedCl100kPct:F1}% of tools/list, {upfrontSavedCl100kPct:F1}% of total upfront) with 'core' does not justify hiding {hiddenToolCount} tools or adding load_tools/invoke_tool friction on clients without tools/list_changed refresh. Keep 'core' opt-in (--profile core / SHERLOCK_TOOL_PROFILE=core) and as the Claude Code plugin default.";
        }
        else
        {
            headline = $"Keep 'full' as the default for now and trim outputSchema/description overhead first: 'core' currently saves only {savedCl100k:N0} cl100k tokens ({savedCl100kPct:F1}% of tools/list) while {coreTools.FieldTotals.ToolsWithOutputSchema} core tools carry outputSchema ({coreTools.FieldTotals.OutputSchema.Cl100kTokens:N0} cl100k tokens, {coreTools.FieldTotals.OutputSchemaShareOfToolsListCl100kPct:F1}% of core tools/list).";
        }

        var budgetComparison = fullExceedsBudget
            ? $"at or above the {FullUpfrontBudgetCl100k:N0} cl100k budget threshold"
            : $"under the {FullUpfrontBudgetCl100k:N0} cl100k budget threshold";

        var rationale = new List<string>
        {
            $"Full profile ({fullTools.ToolCount} tools) costs {fullTools.TotalUpfrontWireResult.Cl100kTokens:N0} cl100k ({fullTools.TotalUpfrontWireResult.O200kTokens:N0} o200k) upfront wire tokens across initialize + tools/list + prompts/list + resources/templates/list (~{discovery.Equivalence.FullUpfrontEquivalentCSharpLinesCl100k:N0} lines of C#), {budgetComparison}.",
            $"Core profile ({coreTools.ToolCount} tools, including load_tools and invoke_tool) costs {coreTools.TotalUpfrontWireResult.Cl100kTokens:N0} cl100k ({coreTools.TotalUpfrontWireResult.O200kTokens:N0} o200k) upfront wire tokens (~{discovery.Equivalence.CoreUpfrontEquivalentCSharpLinesCl100k:N0} lines of C#), saving {savedCl100k:N0} cl100k ({savedCl100kPct:F1}% of tools/list, {upfrontSavedCl100kPct:F1}% of total upfront) and {savedO200k:N0} o200k ({savedO200kPct:F1}% of tools/list).",
            $"outputSchema across the {coreTools.FieldTotals.ToolsWithOutputSchema} structured core tools consumes {coreTools.FieldTotals.OutputSchema.Cl100kTokens:N0} cl100k tokens ({coreTools.FieldTotals.OutputSchemaShareOfToolsListCl100kPct:F1}% of core tools/list, {fullTools.FieldTotals.OutputSchemaShareOfToolsListCl100kPct:F1}% of full tools/list); load_tools + invoke_tool add {loaderCl100k:N0} cl100k tokens ({loaderOutputCl100k:N0} outputSchema tokens) in core."
        };

        if (discovery.OnDemandGroups.Count > 0)
        {
            var avgCombinedGroupCost = avgGroupDeltaCl100k + avgGroupResponseCl100k;
            var breakEvenClause = FormatGroupBreakEvenClause(savedCl100k, avgCombinedGroupCost);
            rationale.Add($"Loading an on-demand group in core adds ~{avgGroupDeltaCl100k:N0} cl100k tokens to tools/list plus ~{avgGroupResponseCl100k:N0} cl100k tokens in the load_tools response (all {discovery.OnDemandGroups.Count} groups combined add {totalOnDemandGroupsCl100k:N0} cl100k to tools/list){breakEvenClause}.");
        }

        if (lowRiskTrimCl100k > 0)
        {
            rationale.Add($"Remaining low/medium-risk schema trimming opportunities total ~{lowRiskTrimCl100k:N0} cl100k tokens in both profiles without hiding any tools.");
        }

        var tradeoffs = new List<string>
        {
            "Real-world MCP client support for dynamic notifications/tools/list_changed refresh is uneven (and under MCP 2026-07-28 requires client opt-in via subscriptions/listen); Sherlock's invoke_tool fallback avoids hard failure but adds an extra round trip and untyped JSON arguments.",
            "Under 'core', tools/list must advertise cacheScope='private' rather than 'public' because the tool list grows per session when groups are loaded.",
            "Modern MCP hosts with tight tool-list budgets (such as Claude Code Tool Search and lazy-loading clients) increasingly defer schemas client-side, while users who want a smaller surface upfront can opt in with --profile core / SHERLOCK_TOOL_PROFILE=core (already the default in the Claude Code plugin).",
            "Keeping 'full' as the zero-config default avoids a breaking change for existing sherlock-mcp installations and prompts that expect all 40 tools without calling load_tools first."
        };

        return new ProfileRecommendationReport(
            RecommendedDefaultProfile: recommendedProfile,
            Headline: headline,
            Rationale: rationale,
            SchemaTrimOpportunities: opportunities,
            OpenTradeoffs: tradeoffs);
    }

    private List<ProfileRecommendationReport.SchemaTrimOpportunity> IdentifyTrimOpportunities(
        DiscoveryFootprintReport discovery,
        string fullToolsListRawJson)
    {
        var opportunities = new List<ProfileRecommendationReport.SchemaTrimOpportunity>();

        using var doc = JsonDocument.Parse(fullToolsListRawJson);
        var hasToolsArray = doc.RootElement.TryGetProperty("tools", out var toolsArray)
            && toolsArray.ValueKind == JsonValueKind.Array;

        // 1. outputSchema on core tools (detect whether OutputSchemaCompactor stripped nested `required` boilerplate).
        var outputCl100k = discovery.CoreProfile.FieldTotals.OutputSchema.Cl100kTokens;
        var outputO200k = discovery.CoreProfile.FieldTotals.OutputSchema.O200kTokens;
        var top3Output = discovery.TopOutputSchemaOutliers.Take(3).Select(o => $"{o.ToolName} ({o.Metrics.Cl100kTokens:N0})");
        var hasCompactedOutputSchemas = hasToolsArray && HasCompactedOutputSchemas(toolsArray);
        if (hasCompactedOutputSchemas)
        {
            opportunities.Add(new ProfileRecommendationReport.SchemaTrimOpportunity(
                Area: $"outputSchema footprint ({discovery.CoreProfile.FieldTotals.ToolsWithOutputSchema} core tools, post-compaction)",
                Finding: $"Compacted outputSchema (#172) consumes {outputCl100k:N0} cl100k / {outputO200k:N0} o200k tokens ({discovery.CoreProfile.FieldTotals.OutputSchemaShareOfToolsListCl100kPct:F1}% of core tools/list, {discovery.FullProfile.FieldTotals.OutputSchemaShareOfToolsListCl100kPct:F1}% of full). Top 3: {string.Join(", ", top3Output)}.",
                EstimatedCl100kTokenSavings: (int)Math.Round(outputCl100k * 0.25),
                EstimatedO200kTokenSavings: (int)Math.Round(outputO200k * 0.25),
                RiskLevel: "High",
                SuggestedAction: "Boilerplate stripping and $defs/$ref hoisting are already applied; further reduction would require omitting outputSchema on lower-value tools or dropping optional projection='full' fields (trades away structured-output schema fidelity)."));
        }
        else
        {
            opportunities.Add(new ProfileRecommendationReport.SchemaTrimOpportunity(
                Area: $"outputSchema verbosity ({discovery.CoreProfile.FieldTotals.ToolsWithOutputSchema} core tools)",
                Finding: $"outputSchema consumes {outputCl100k:N0} cl100k / {outputO200k:N0} o200k tokens ({discovery.CoreProfile.FieldTotals.OutputSchemaShareOfToolsListCl100kPct:F1}% of core tools/list). Top 3: {string.Join(", ", top3Output)}.",
                EstimatedCl100kTokenSavings: (int)Math.Round(outputCl100k * 0.35),
                EstimatedO200kTokenSavings: (int)Math.Round(outputO200k * 0.35),
                RiskLevel: "Medium",
                SuggestedAction: "Deduplicate shared sub-schemas (ToolHintItem, PaginationInfo, member records) via $defs/$ref or emit concise schemas without repeating full envelope/nullable boilerplate on every core tool."));
        }

        // 2. Repeated shared parameter descriptions across inputSchemas.
        if (hasToolsArray)
        {
            var (repeatedParamCl100k, repeatedParamO200k, avgCl100kPerOccurrence, repeatedSummary) =
                MeasureRepeatedParameterDescriptions(toolsArray);
            if (repeatedParamCl100k > 100 && avgCl100kPerOccurrence >= VerboseRepeatedParamAvgCl100k)
            {
                opportunities.Add(new ProfileRecommendationReport.SchemaTrimOpportunity(
                    Area: "Repeated parameter descriptions across inputSchema",
                    Finding: repeatedSummary,
                    EstimatedCl100kTokenSavings: (int)Math.Round(repeatedParamCl100k * 0.50),
                    EstimatedO200kTokenSavings: (int)Math.Round(repeatedParamO200k * 0.50),
                    RiskLevel: "Low",
                    SuggestedAction: "Tighten boilerplate descriptions on universal parameters (assemblyPath, assemblyHandle, additionalAssemblies, noCache, caseSensitive, continuationToken, maxItems) to 3-6 words; ServerInstructions already explains handle/paging/caching semantics once."));
            }
        }

        // 3. Outlier tool descriptions (>= 65 cl100k tokens).
        var verboseDescriptions = discovery.TopDescriptionOutliers.Where(o => o.Metrics.Cl100kTokens >= 65).ToArray();
        if (verboseDescriptions.Length > 0)
        {
            var excessCl100k = verboseDescriptions.Sum(o => o.Metrics.Cl100kTokens - 45);
            var excessO200k = verboseDescriptions.Sum(o => Math.Max(0, o.Metrics.O200kTokens - 45));
            var names = string.Join(", ", verboseDescriptions.Take(4).Select(o => $"{o.ToolName} ({o.Metrics.Cl100kTokens})"));
            opportunities.Add(new ProfileRecommendationReport.SchemaTrimOpportunity(
                Area: "Long outlier tool descriptions",
                Finding: $"{verboseDescriptions.Length} tool descriptions exceed 65 cl100k tokens (top: {names}).",
                EstimatedCl100kTokenSavings: excessCl100k,
                EstimatedO200kTokenSavings: excessO200k,
                RiskLevel: "Low",
                SuggestedAction: "Trim redundant clauses that restate parameter descriptions or ServerInstructions while keeping key differentiators and 'prefer X over Y' guidance."));
        }

        // 4. ServerInstructions conciseness check.
        if (discovery.Initialize.Instructions.Cl100kTokens > VerboseServerInstructionsCl100k)
        {
            var instCl100k = discovery.Initialize.Instructions.Cl100kTokens;
            var instO200k = discovery.Initialize.Instructions.O200kTokens;
            opportunities.Add(new ProfileRecommendationReport.SchemaTrimOpportunity(
                Area: "initialize ServerInstructions",
                Finding: $"ServerInstructions is {instCl100k:N0} cl100k / {instO200k:N0} o200k tokens ({discovery.Initialize.Instructions.Utf8Bytes:N0} UTF-8 bytes).",
                EstimatedCl100kTokenSavings: (int)Math.Round(instCl100k * 0.20),
                EstimatedO200kTokenSavings: (int)Math.Round(instO200k * 0.20),
                RiskLevel: "Low",
                SuggestedAction: "Keep instructions tight and avoid repeating tool-group prose that already appears in load_tools's description."));
        }

        return opportunities;
    }

    private static string FormatGroupBreakEvenClause(int savedCl100k, double avgCombinedGroupCost)
    {
        if (savedCl100k <= 0 || avgCombinedGroupCost <= 0)
            return string.Empty;

        var ratio = savedCl100k / avgCombinedGroupCost;
        var low = Math.Max(1, (int)Math.Floor(ratio));
        var high = Math.Max(1, (int)Math.Ceiling(ratio));
        var groupsText = low == high
            ? $"{high} {(high == 1 ? "group" : "groups")}"
            : $"{low}-{high} groups";
        return $", so loading {groupsText} erases the upfront savings of core";
    }

    private static bool HasCompactedOutputSchemas(JsonElement toolsArray)
    {
        var inspectedDataSchemas = 0;
        foreach (var tool in toolsArray.EnumerateArray())
        {
            if (!tool.TryGetProperty("outputSchema", out var schema)
                || schema.ValueKind != JsonValueKind.Object
                || !schema.TryGetProperty("properties", out var props)
                || props.ValueKind != JsonValueKind.Object
                || !props.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("properties", out _))
            {
                continue;
            }

            inspectedDataSchemas++;
            if (data.TryGetProperty("required", out _))
                return false;
        }

        return inspectedDataSchemas > 0;
    }

    private (int Cl100k, int O200k, double AvgCl100kPerOccurrence, string Summary) MeasureRepeatedParameterDescriptions(JsonElement toolsArray)
    {
        var trackedParams = new HashSet<string>(StringComparer.Ordinal)
        {
            "assemblyPath",
            "assemblyHandle",
            "additionalAssemblies",
            "noCache",
            "caseSensitive",
            "includeNonPublic",
            "maxItems",
            "continuationToken",
            "projection"
        };

        var counts = new Dictionary<string, (int Occurrences, int Cl100k, int O200k)>(StringComparer.Ordinal);
        foreach (var tool in toolsArray.EnumerateArray())
        {
            if (!tool.TryGetProperty("inputSchema", out var schema)
                || !schema.TryGetProperty("properties", out var props)
                || props.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (var prop in props.EnumerateObject())
            {
                if (!trackedParams.Contains(prop.Name))
                    continue;
                if (!prop.Value.TryGetProperty("description", out var desc) || desc.ValueKind != JsonValueKind.String)
                    continue;

                var metrics = counter.Measure(desc.GetRawText());
                var current = counts.GetValueOrDefault(prop.Name);
                counts[prop.Name] = (current.Occurrences + 1, current.Cl100k + metrics.Cl100kTokens, current.O200k + metrics.O200kTokens);
            }
        }

        var totalOccurrences = counts.Values.Sum(v => v.Occurrences);
        var totalCl100k = counts.Values.Sum(v => v.Cl100k);
        var totalO200k = counts.Values.Sum(v => v.O200k);
        var avgCl100k = totalOccurrences > 0 ? (double)totalCl100k / totalOccurrences : 0.0;
        var topParams = counts
            .OrderByDescending(kv => kv.Value.Cl100k)
            .Take(4)
            .Select(kv => $"{kv.Key} ×{kv.Value.Occurrences} ({kv.Value.Cl100k:N0} cl100k)");

        var summary = $"Common parameters repeat across tools totaling {totalCl100k:N0} cl100k / {totalO200k:N0} o200k tokens ({avgCl100k:F1} cl100k/occurrence) in description text alone ({string.Join(", ", topParams)}).";
        return (totalCl100k, totalO200k, avgCl100k, summary);
    }
}

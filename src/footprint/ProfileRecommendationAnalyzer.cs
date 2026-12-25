using System.Text.Json;
using Sherlock.MCP.Footprint.Models;

namespace Sherlock.MCP.Footprint;

public sealed class ProfileRecommendationAnalyzer(TokenCounter counter)
{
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

        var totalOnDemandGroupsCl100k = discovery.OnDemandGroups.Sum(g => g.ToolsListDelta.Cl100kTokens);
        var avgGroupDeltaCl100k = discovery.OnDemandGroups.Count > 0
            ? Math.Round(discovery.OnDemandGroups.Average(g => g.ToolsListDelta.Cl100kTokens), 0)
            : 0;

        var opportunities = IdentifyTrimOpportunities(discovery, fullToolsListRawJson);
        var totalTrimCl100k = opportunities.Sum(o => o.EstimatedCl100kTokenSavings);

        // Data-driven decision rule:
        // Switching default to `core` breaks zero-config ergonomics for clients that don't handle
        // notifications/tools/list_changed well, so `core` should become the default when it delivers
        // substantial upfront savings (>= 25% of tools/list AND >= 3,000 cl100k tokens) OR once
        // outputSchema verbosity is trimmed. Otherwise keep `full` as default (or flip only after trimming).
        var recommendCoreDefault = savedCl100kPct >= 25.0 && savedCl100k >= 3_000;
        var recommendedProfile = recommendCoreDefault ? "core" : "full";

        var headline = recommendCoreDefault
            ? $"Switch the default profile to 'core' (saves {savedCl100k:N0} cl100k / {savedO200k:N0} o200k tokens upfront, {savedCl100kPct:F1}% of tools/list) while also trimming high-leverage schema verbosity (~{totalTrimCl100k:N0} additional cl100k tokens)."
            : $"Keep 'full' as the default for now and trim outputSchema/description overhead first: 'core' currently saves only {savedCl100k:N0} cl100k tokens ({savedCl100kPct:F1}% of tools/list) because all {coreTools.FieldTotals.ToolsWithOutputSchema} core tools carry outputSchema ({coreTools.FieldTotals.OutputSchema.Cl100kTokens:N0} cl100k tokens, {coreTools.FieldTotals.OutputSchemaShareOfToolsListCl100kPct:F1}% of core tools/list).";

        var rationale = new List<string>
        {
            $"Full profile ({fullTools.ToolCount} tools) costs {fullTools.TotalUpfrontWireResult.Cl100kTokens:N0} cl100k ({fullTools.TotalUpfrontWireResult.O200kTokens:N0} o200k) upfront wire tokens across initialize + tools/list + prompts/list + resources/templates/list (~{discovery.Equivalence.FullUpfrontEquivalentCSharpLinesCl100k:N0} lines of C#).",
            $"Core profile ({coreTools.ToolCount} tools, including load_tools and invoke_tool) costs {coreTools.TotalUpfrontWireResult.Cl100kTokens:N0} cl100k ({coreTools.TotalUpfrontWireResult.O200kTokens:N0} o200k) upfront wire tokens (~{discovery.Equivalence.CoreUpfrontEquivalentCSharpLinesCl100k:N0} lines of C#), saving {savedCl100k:N0} cl100k ({savedCl100kPct:F1}%) and {savedO200k:N0} o200k ({savedO200kPct:F1}%) on tools/list.",
            $"outputSchema is the single largest token driver in core: across {coreTools.FieldTotals.ToolsWithOutputSchema} core tools it consumes {coreTools.FieldTotals.OutputSchema.Cl100kTokens:N0} cl100k tokens ({coreTools.FieldTotals.OutputSchemaShareOfToolsListCl100kPct:F1}% of core tools/list, vs {fullTools.FieldTotals.OutputSchema.Cl100kTokens:N0} cl100k / {fullTools.FieldTotals.OutputSchemaShareOfToolsListCl100kPct:F1}% in full, where load_tools and invoke_tool are omitted).",
            $"Loading an on-demand group in core adds ~{avgGroupDeltaCl100k:N0} cl100k tokens on average to tools/list (all 5 groups combined add {totalOnDemandGroupsCl100k:N0} cl100k tokens) plus a one-time load_tools call response.",
            $"Targeted schema trimming across outputSchema, repeated parameter descriptions, and verbose tool descriptions can recover an estimated ~{totalTrimCl100k:N0} cl100k tokens in both profiles without removing any tools."
        };

        var tradeoffs = new List<string>
        {
            "Not all MCP clients automatically refresh tools/list on notifications/tools/list_changed; Sherlock mitigates this via invoke_tool, but that still adds one extra round trip when a non-core tool is needed.",
            "In 'core', load_tools + invoke_tool themselves add upfront schema overhead (both carry outputSchema and detailed descriptions), partially offsetting the removal of 18 non-core tools.",
            "If outputSchema is kept on all 24 core tools, compacting nullable/union JSON Schema boilerplate or moving verbose schema definitions to concise descriptions yields bigger savings than hiding non-core tools alone."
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

        // 1. outputSchema verbosity on core tools.
        var outputCl100k = discovery.CoreProfile.FieldTotals.OutputSchema.Cl100kTokens;
        var outputO200k = discovery.CoreProfile.FieldTotals.OutputSchema.O200kTokens;
        var top3Output = discovery.TopOutputSchemaOutliers.Take(3).Select(o => $"{o.ToolName} ({o.Metrics.Cl100kTokens:N0})");
        opportunities.Add(new ProfileRecommendationReport.SchemaTrimOpportunity(
            Area: $"outputSchema verbosity ({discovery.CoreProfile.FieldTotals.ToolsWithOutputSchema} core tools)",
            Finding: $"outputSchema consumes {outputCl100k:N0} cl100k / {outputO200k:N0} o200k tokens ({discovery.CoreProfile.FieldTotals.OutputSchemaShareOfToolsListCl100kPct:F1}% of core tools/list). Top 3: {string.Join(", ", top3Output)}.",
            EstimatedCl100kTokenSavings: (int)Math.Round(outputCl100k * 0.35),
            EstimatedO200kTokenSavings: (int)Math.Round(outputO200k * 0.35),
            RiskLevel: "Medium",
            SuggestedAction: "Deduplicate shared sub-schemas (ToolHintItem, PaginationInfo, member records) via $defs/$ref or emit concise schemas without repeating full envelope/nullable boilerplate on every core tool."));

        // 2. Repeated shared parameter descriptions across inputSchemas.
        var (repeatedParamCl100k, repeatedParamO200k, repeatedSummary) = MeasureRepeatedParameterDescriptions(fullToolsListRawJson);
        if (repeatedParamCl100k > 100)
        {
            opportunities.Add(new ProfileRecommendationReport.SchemaTrimOpportunity(
                Area: "Repeated parameter descriptions across inputSchema",
                Finding: repeatedSummary,
                EstimatedCl100kTokenSavings: (int)Math.Round(repeatedParamCl100k * 0.50),
                EstimatedO200kTokenSavings: (int)Math.Round(repeatedParamO200k * 0.50),
                RiskLevel: "Low",
                SuggestedAction: "Tighten boilerplate descriptions on universal parameters (assemblyPath, assemblyHandle, additionalAssemblies, noCache, caseSensitive, continuationToken, maxItems) to 3-6 words; ServerInstructions already explains handle/paging/caching semantics once."));
        }

        // 3. Outlier tool descriptions (> 65 cl100k tokens).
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
        if (discovery.Initialize.Instructions.Cl100kTokens > 400)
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

    private (int Cl100k, int O200k, string Summary) MeasureRepeatedParameterDescriptions(string toolsListRawJson)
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
        using var doc = JsonDocument.Parse(toolsListRawJson);
        foreach (var tool in doc.RootElement.GetProperty("tools").EnumerateArray())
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

        var totalCl100k = counts.Values.Sum(v => v.Cl100k);
        var totalO200k = counts.Values.Sum(v => v.O200k);
        var topParams = counts
            .OrderByDescending(kv => kv.Value.Cl100k)
            .Take(4)
            .Select(kv => $"{kv.Key} ×{kv.Value.Occurrences} ({kv.Value.Cl100k:N0} cl100k)");

        var summary = $"Common parameters repeat across tools totaling {totalCl100k:N0} cl100k / {totalO200k:N0} o200k tokens in description text alone ({string.Join(", ", topParams)}).";
        return (totalCl100k, totalO200k, summary);
    }
}

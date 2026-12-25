using System.Text;
using System.Text.Json;
using Sherlock.MCP.Footprint.Models;
using Sherlock.MCP.Server.Shared;

namespace Sherlock.MCP.Footprint;

public sealed class DiscoveryFootprintMeasurer(TokenCounter counter)
{
    private static readonly HashSet<string> CoreTools = new(ToolProfile.CoreToolNames, StringComparer.Ordinal);

    public async Task<UpfrontFootprintSnapshot> MeasureUpfrontAsync(
        string serverDllPath,
        CancellationToken cancellationToken = default)
    {
        DiscoveryFootprintReport.InitializeBreakdown initBreakdown;
        DiscoveryFootprintReport.ProfileDiscoveryMetrics fullProfile;
        TokenMetrics baseUpfrontWire;

        await using (var fullSession = await StdioMcpSession.StartAsync(serverDllPath, ["--profile", "full"], cancellationToken).ConfigureAwait(false))
        {
            initBreakdown = ParseInitialize(fullSession.InitializeRawResultJson);
            var promptsRaw = await fullSession.ListPromptsRawAsync(cancellationToken).ConfigureAwait(false);
            var templatesRaw = await fullSession.ListResourceTemplatesRawAsync(cancellationToken).ConfigureAwait(false);
            baseUpfrontWire = initBreakdown.TotalWireResult + counter.Measure(promptsRaw) + counter.Measure(templatesRaw);

            var fullToolsRaw = await fullSession.ListToolsRawAsync(cancellationToken).ConfigureAwait(false);
            fullProfile = AnalyzeToolsList(
                profile: "full",
                toolsListRawJson: fullToolsRaw,
                baseUpfrontWire: baseUpfrontWire);
        }

        DiscoveryFootprintReport.ProfileDiscoveryMetrics coreProfile;
        await using (var coreSession = await StdioMcpSession.StartAsync(serverDllPath, ["--profile", "core"], cancellationToken).ConfigureAwait(false))
        {
            var coreToolsRaw = await coreSession.ListToolsRawAsync(cancellationToken).ConfigureAwait(false);
            coreProfile = AnalyzeToolsList(
                profile: "core",
                toolsListRawJson: coreToolsRaw,
                baseUpfrontWire: baseUpfrontWire);
        }

        return UpfrontFootprintSnapshot.FromProfiles(initBreakdown, fullProfile, coreProfile);
    }

    public async Task<DiscoveryFootprintReport> MeasureAsync(
        CorpusLocator corpus,
        CancellationToken cancellationToken = default)
    {
        DiscoveryFootprintReport.InitializeBreakdown initBreakdown;
        TokenMetrics promptsListMetrics;
        int promptCount;
        TokenMetrics resourceTemplatesMetrics;
        int resourceTemplateCount;
        DiscoveryFootprintReport.ProfileDiscoveryMetrics fullProfile;
        string decompiledReferenceSource;

        await using (var fullSession = await StdioMcpSession.StartAsync(corpus.ServerDllPath, ["--profile", "full"], cancellationToken).ConfigureAwait(false))
        {
            initBreakdown = ParseInitialize(fullSession.InitializeRawResultJson);

            var promptsRaw = await fullSession.ListPromptsRawAsync(cancellationToken).ConfigureAwait(false);
            promptsListMetrics = counter.Measure(promptsRaw);
            promptCount = CountArrayProperty(promptsRaw, "prompts");

            var templatesRaw = await fullSession.ListResourceTemplatesRawAsync(cancellationToken).ConfigureAwait(false);
            resourceTemplatesMetrics = counter.Measure(templatesRaw);
            resourceTemplateCount = CountArrayProperty(templatesRaw, "resourceTemplates");

            var fullToolsRaw = await fullSession.ListToolsRawAsync(cancellationToken).ConfigureAwait(false);
            fullProfile = AnalyzeToolsList(
                profile: "full",
                toolsListRawJson: fullToolsRaw,
                baseUpfrontWire: initBreakdown.TotalWireResult + promptsListMetrics + resourceTemplatesMetrics);

            decompiledReferenceSource = await ReadFullDecompiledTypeAsync(
                fullSession,
                corpus.SherlockRuntimeDll,
                "Sherlock.MCP.Runtime.MemberAnalysisService",
                cancellationToken).ConfigureAwait(false);
        }

        DiscoveryFootprintReport.ProfileDiscoveryMetrics coreProfile;
        await using (var coreSession = await StdioMcpSession.StartAsync(corpus.ServerDllPath, ["--profile", "core"], cancellationToken).ConfigureAwait(false))
        {
            var coreToolsRaw = await coreSession.ListToolsRawAsync(cancellationToken).ConfigureAwait(false);
            coreProfile = AnalyzeToolsList(
                profile: "core",
                toolsListRawJson: coreToolsRaw,
                baseUpfrontWire: initBreakdown.TotalWireResult + promptsListMetrics + resourceTemplatesMetrics);
        }

        var groupDeltas = new List<DiscoveryFootprintReport.GroupLoadDelta>(ToolGroups.All.Length);
        foreach (var group in ToolGroups.All)
        {
            await using var groupSession = await StdioMcpSession.StartAsync(corpus.ServerDllPath, ["--profile", "core"], cancellationToken).ConfigureAwait(false);
            var beforeRaw = await groupSession.ListToolsRawAsync(cancellationToken).ConfigureAwait(false);
            var beforeMetrics = counter.Measure(beforeRaw);

            var loadResult = await groupSession.CallToolAsync(
                "load_tools",
                new Dictionary<string, object?> { ["groups"] = new[] { group.Name } },
                cancellationToken).ConfigureAwait(false);

            if (loadResult.IsError)
                throw new InvalidOperationException($"load_tools failed for group '{group.Name}': {loadResult.TextContent}");

            var afterRaw = await groupSession.ListToolsRawAsync(cancellationToken).ConfigureAwait(false);
            var afterMetrics = counter.Measure(afterRaw);

            groupDeltas.Add(new DiscoveryFootprintReport.GroupLoadDelta(
                Group: group.Name,
                Summary: group.Summary,
                AddedToolCount: group.Tools.Length,
                ToolNames: group.Tools,
                LoadToolsResponseText: counter.Measure(loadResult.TextContent),
                LoadToolsWireResult: counter.Measure(loadResult.RawResultJson),
                ToolsListAfterLoad: afterMetrics,
                ToolsListDelta: afterMetrics - beforeMetrics,
                ListChangedNotificationReceived: loadResult.NotificationsDuringCall.Contains("notifications/tools/list_changed", StringComparer.Ordinal)));
        }

        var coreVsFullSavings = fullProfile.ToolsListWireResult - coreProfile.ToolsListWireResult;
        var cl100kReduction = PercentageDelta(fullProfile.ToolsListWireResult.Cl100kTokens, coreProfile.ToolsListWireResult.Cl100kTokens);
        var o200kReduction = PercentageDelta(fullProfile.ToolsListWireResult.O200kTokens, coreProfile.ToolsListWireResult.O200kTokens);

        // Union of all 42 distinct tools (40 full + load_tools + invoke_tool) for outlier ranking.
        var allDistinctTools = fullProfile.Tools
            .Concat(coreProfile.Tools)
            .GroupBy(t => t.Name, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToArray();

        var totalDescCl100k = allDistinctTools.Sum(t => t.DescriptionField.Cl100kTokens);
        var totalInputCl100k = allDistinctTools.Sum(t => t.InputSchemaField.Cl100kTokens);
        var totalOutputCl100k = allDistinctTools.Sum(t => t.OutputSchemaField.Cl100kTokens);

        var descOutliers = RankOutliers(allDistinctTools, t => t.DescriptionField, totalDescCl100k, top: 8);
        var inputOutliers = RankOutliers(allDistinctTools, t => t.InputSchemaField, totalInputCl100k, top: 8);
        var outputOutliers = RankOutliers(allDistinctTools.Where(t => t.HasOutputSchema), t => t.OutputSchemaField, totalOutputCl100k, top: 8);

        var equivalence = ComputeEquivalence(
            corpus.MemberAnalysisSourcePath,
            decompiledReferenceSource,
            fullProfile.TotalUpfrontWireResult,
            coreProfile.TotalUpfrontWireResult);

        return new DiscoveryFootprintReport(
            Initialize: initBreakdown,
            PromptsList: promptsListMetrics,
            PromptCount: promptCount,
            ResourceTemplatesList: resourceTemplatesMetrics,
            ResourceTemplateCount: resourceTemplateCount,
            FullProfile: fullProfile,
            CoreProfile: coreProfile,
            CoreVsFullSavings: coreVsFullSavings,
            CoreVsFullCl100kReductionPct: cl100kReduction,
            CoreVsFullO200kReductionPct: o200kReduction,
            OnDemandGroups: groupDeltas,
            TopDescriptionOutliers: descOutliers,
            TopInputSchemaOutliers: inputOutliers,
            TopOutputSchemaOutliers: outputOutliers,
            Equivalence: equivalence);
    }

    internal DiscoveryFootprintReport.ProfileDiscoveryMetrics AnalyzeToolsList(
        string profile,
        string toolsListRawJson,
        TokenMetrics baseUpfrontWire)
    {
        var totalWire = counter.Measure(toolsListRawJson);
        using var doc = JsonDocument.Parse(toolsListRawJson);
        var toolsArray = doc.RootElement.GetProperty("tools");

        var entries = new List<DiscoveryFootprintReport.ToolEntryMetrics>();
        var sumName = TokenMetrics.Zero;
        var sumDescription = TokenMetrics.Zero;
        var sumInputSchema = TokenMetrics.Zero;
        var sumOutputSchema = TokenMetrics.Zero;
        var sumAnnotations = TokenMetrics.Zero;
        var sumTitleAndMeta = TokenMetrics.Zero;
        var outputSchemaCount = 0;

        foreach (var tool in toolsArray.EnumerateArray())
        {
            var nameValue = tool.GetProperty("name").GetString() ?? string.Empty;
            var totalTool = counter.Measure(tool.GetRawText());
            var nameField = MeasureProperty(tool, "name");
            var descField = MeasureProperty(tool, "description");
            var inputField = MeasureProperty(tool, "inputSchema");
            var outputField = MeasureProperty(tool, "outputSchema");
            var annotationsField = MeasureProperty(tool, "annotations");

            var titleAndMeta = TokenMetrics.Zero;
            foreach (var prop in tool.EnumerateObject())
            {
                if (prop.Name is "name" or "description" or "inputSchema" or "outputSchema" or "annotations")
                    continue;

                titleAndMeta += counter.Measure(prop.Value.GetRawText());
            }

            var hasOutputSchema = tool.TryGetProperty("outputSchema", out var outEl) && outEl.ValueKind != JsonValueKind.Null;
            if (hasOutputSchema)
                outputSchemaCount++;

            sumName += nameField;
            sumDescription += descField;
            sumInputSchema += inputField;
            sumOutputSchema += outputField;
            sumAnnotations += annotationsField;
            sumTitleAndMeta += titleAndMeta;

            entries.Add(new DiscoveryFootprintReport.ToolEntryMetrics(
                Name: nameValue,
                Group: ToolGroups.GroupOf(nameValue)?.Name,
                IsCore: CoreTools.Contains(nameValue),
                HasOutputSchema: hasOutputSchema,
                TotalJson: totalTool,
                NameField: nameField,
                DescriptionField: descField,
                InputSchemaField: inputField,
                OutputSchemaField: outputField,
                AnnotationsField: annotationsField,
                TitleAndMetaField: titleAndMeta));
        }

        var sumAllFields = sumName + sumDescription + sumInputSchema + sumOutputSchema + sumAnnotations + sumTitleAndMeta;
        var structuralOverhead = totalWire - sumAllFields;

        var fieldTotals = new DiscoveryFootprintReport.ToolFieldTotals(
            Name: sumName,
            Description: sumDescription,
            InputSchema: sumInputSchema,
            OutputSchema: sumOutputSchema,
            Annotations: sumAnnotations,
            TitleAndMeta: sumTitleAndMeta,
            StructuralJsonOverhead: structuralOverhead,
            ToolsWithOutputSchema: outputSchemaCount,
            OutputSchemaShareOfToolsListCl100kPct: SharePct(sumOutputSchema.Cl100kTokens, totalWire.Cl100kTokens),
            OutputSchemaShareOfToolsListO200kPct: SharePct(sumOutputSchema.O200kTokens, totalWire.O200kTokens));

        return new DiscoveryFootprintReport.ProfileDiscoveryMetrics(
            Profile: profile,
            ToolCount: entries.Count,
            ToolsListWireResult: totalWire,
            TotalUpfrontWireResult: baseUpfrontWire + totalWire,
            FieldTotals: fieldTotals,
            Tools: entries);
    }

    private DiscoveryFootprintReport.InitializeBreakdown ParseInitialize(string initRawJson)
    {
        var total = counter.Measure(initRawJson);
        using var doc = JsonDocument.Parse(initRawJson);
        var root = doc.RootElement;

        var instructionsText = root.TryGetProperty("instructions", out var instProp) ? instProp.GetString() ?? string.Empty : string.Empty;
        var serverInfoJson = root.TryGetProperty("serverInfo", out var infoProp) ? infoProp.GetRawText() : "{}";
        var capabilitiesJson = root.TryGetProperty("capabilities", out var capProp) ? capProp.GetRawText() : "{}";
        var protocolVersion = root.TryGetProperty("protocolVersion", out var protoProp) ? protoProp.GetString() ?? string.Empty : string.Empty;
        var serverName = root.TryGetProperty("serverInfo", out var sInfo) && sInfo.TryGetProperty("name", out var sName) ? sName.GetString() ?? string.Empty : string.Empty;
        var serverVersion = root.TryGetProperty("serverInfo", out var sInfo2) && sInfo2.TryGetProperty("version", out var sVer) ? sVer.GetString() ?? string.Empty : string.Empty;

        return new DiscoveryFootprintReport.InitializeBreakdown(
            TotalWireResult: total,
            Instructions: counter.Measure(instructionsText),
            ServerInfo: counter.Measure(serverInfoJson),
            Capabilities: counter.Measure(capabilitiesJson),
            ProtocolVersion: protocolVersion,
            ServerName: serverName,
            ServerVersion: serverVersion);
    }

    private DiscoveryFootprintReport.RelatableEquivalence ComputeEquivalence(
        string sourceReferencePath,
        string decompiledReferenceSource,
        TokenMetrics fullUpfront,
        TokenMetrics coreUpfront)
    {
        var sourceText = File.ReadAllText(sourceReferencePath);
        var sourceMetrics = counter.Measure(sourceText);
        var tokensPerLineCl100k = sourceMetrics.Lines > 0 ? (double)sourceMetrics.Cl100kTokens / sourceMetrics.Lines : 1.0;
        var tokensPerLineO200k = sourceMetrics.Lines > 0 ? (double)sourceMetrics.O200kTokens / sourceMetrics.Lines : 1.0;

        var decompiledMetrics = counter.Measure(decompiledReferenceSource);

        return new DiscoveryFootprintReport.RelatableEquivalence(
            SourceReferenceFile: "src/runtime/MemberAnalysisService.cs",
            ReferenceSourceLines: sourceMetrics.Lines,
            ReferenceSourceMetrics: sourceMetrics,
            TokensPerCSharpLineCl100k: Math.Round(tokensPerLineCl100k, 2),
            TokensPerCSharpLineO200k: Math.Round(tokensPerLineO200k, 2),
            FullUpfrontEquivalentCSharpLinesCl100k: (int)Math.Round(fullUpfront.Cl100kTokens / tokensPerLineCl100k),
            CoreUpfrontEquivalentCSharpLinesCl100k: (int)Math.Round(coreUpfront.Cl100kTokens / tokensPerLineCl100k),
            FullUpfrontEquivalentCSharpLinesO200k: (int)Math.Round(fullUpfront.O200kTokens / tokensPerLineO200k),
            CoreUpfrontEquivalentCSharpLinesO200k: (int)Math.Round(coreUpfront.O200kTokens / tokensPerLineO200k),
            DecompiledReferenceType: "Sherlock.MCP.Runtime.MemberAnalysisService",
            DecompiledReferenceLines: decompiledMetrics.Lines,
            DecompiledReferenceMetrics: decompiledMetrics,
            FullUpfrontDecompiledClassMultipleCl100k: decompiledMetrics.Cl100kTokens > 0
                ? Math.Round((double)fullUpfront.Cl100kTokens / decompiledMetrics.Cl100kTokens, 2)
                : 0,
            CoreUpfrontDecompiledClassMultipleCl100k: decompiledMetrics.Cl100kTokens > 0
                ? Math.Round((double)coreUpfront.Cl100kTokens / decompiledMetrics.Cl100kTokens, 2)
                : 0);
    }

    private static async Task<string> ReadFullDecompiledTypeAsync(
        StdioMcpSession session,
        string assemblyPath,
        string typeName,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        string? token = null;

        while (true)
        {
            var args = new Dictionary<string, object?>
            {
                ["assemblyPath"] = assemblyPath,
                ["typeName"] = typeName,
                ["maxLines"] = 5000
            };
            if (token is not null)
                args["continuationToken"] = token;

            var call = await session.CallToolAsync("decompile_type", args, cancellationToken).ConfigureAwait(false);
            if (call.IsError)
                throw new InvalidOperationException($"decompile_type failed for '{typeName}': {call.TextContent}");

            using var doc = JsonDocument.Parse(call.TextContent);
            var data = doc.RootElement.GetProperty("data");
            if (sb.Length > 0)
                sb.Append('\n');
            sb.Append(data.GetProperty("source").GetString());

            var truncated = data.TryGetProperty("truncated", out var tr) && tr.GetBoolean();
            token = truncated && data.TryGetProperty("continuationToken", out var next) && next.ValueKind == JsonValueKind.String
                ? next.GetString()
                : null;

            if (!truncated || token is null)
                break;
        }

        return sb.ToString();
    }

    private TokenMetrics MeasureProperty(JsonElement parent, string propertyName) =>
        parent.TryGetProperty(propertyName, out var prop) && prop.ValueKind != JsonValueKind.Null
            ? counter.Measure(prop.GetRawText())
            : TokenMetrics.Zero;

    private static int CountArrayProperty(string json, string propertyName)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.Array
            ? prop.GetArrayLength()
            : 0;
    }

    private static DiscoveryFootprintReport.FieldOutlier[] RankOutliers(
        IEnumerable<DiscoveryFootprintReport.ToolEntryMetrics> tools,
        Func<DiscoveryFootprintReport.ToolEntryMetrics, TokenMetrics> selector,
        int totalCl100k,
        int top) =>
        tools
            .OrderByDescending(t => selector(t).Cl100kTokens)
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .Take(top)
            .Select(t =>
            {
                var metrics = selector(t);
                return new DiscoveryFootprintReport.FieldOutlier(
                    ToolName: t.Name,
                    IsCore: t.IsCore,
                    Group: t.Group,
                    Metrics: metrics,
                    ShareOfFieldTotalCl100kPct: SharePct(metrics.Cl100kTokens, totalCl100k));
            })
            .ToArray();

    private static double SharePct(int part, int total) =>
        total > 0 ? Math.Round(part * 100.0 / total, 1) : 0.0;

    private static double PercentageDelta(int baseline, int reduced) =>
        baseline > 0 ? Math.Round((baseline - reduced) * 100.0 / baseline, 1) : 0.0;
}

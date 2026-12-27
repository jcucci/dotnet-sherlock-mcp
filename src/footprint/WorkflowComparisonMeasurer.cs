using System.Globalization;
using System.Text;
using System.Text.Json;
using Sherlock.MCP.Footprint.Models;

namespace Sherlock.MCP.Footprint;

public sealed class WorkflowComparisonMeasurer(TokenCounter counter)
{
    internal const string CanonicalHandle = "asm_0123456789ab";

    internal const string CanonicalApiDiffLeftPath = "/corpus/Acme.Platform.v1.dll";

    internal const string CanonicalApiDiffRightPath = "/corpus/Acme.Platform.v2.dll";

    internal const string CanonicalSystemTextJsonDll = "/nuget/system.text.json/System.Text.Json.dll";

    internal const string CanonicalSherlockRuntimeDll = "/workspace/src/runtime/bin/Release/net10.0/Sherlock.MCP.Runtime.dll";

    internal const string CanonicalRepoRoot = "/workspace";

    private static readonly JsonSerializerOptions CompactJsonOptions = new();

    public async Task<WorkflowComparisonReport> MeasureAsync(
        CorpusLocator corpus,
        DiscoveryFootprintReport discovery,
        PayloadEfficiencyReport? payloadEfficiency = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(corpus);
        ArgumentNullException.ThrowIfNull(discovery);

        var baseReplacements = BuildBaseReplacements(corpus);

        await using var coreSession = await StdioMcpSession.StartAsync(
            corpus.ServerDllPath,
            ["--profile", "core"],
            cancellationToken).ConfigureAwait(false);

        await using var fullSession = await StdioMcpSession.StartAsync(
            corpus.ServerDllPath,
            ["--profile", "full"],
            cancellationToken).ConfigureAwait(false);

        var workflow1 = await MeasureBreakingUpgradeWorkflowAsync(
            coreSession,
            fullSession,
            corpus,
            discovery,
            payloadEfficiency,
            baseReplacements,
            cancellationToken).ConfigureAwait(false);

        var workflow2 = await MeasureUnfamiliarNuGetTypeWorkflowAsync(
            coreSession,
            fullSession,
            corpus,
            discovery,
            payloadEfficiency,
            baseReplacements,
            cancellationToken).ConfigureAwait(false);

        var workflow3 = await MeasureTraceCallersAndSourceWorkflowAsync(
            coreSession,
            fullSession,
            corpus,
            discovery,
            baseReplacements,
            cancellationToken).ConfigureAwait(false);

        WorkflowComparisonReport.WorkflowComparison[] workflows = [workflow1, workflow2, workflow3];
        var combined = BuildCombinedSessionSummary(discovery, workflows);
        var breakEven = ComputeBreakEven(discovery, workflows, combined, payloadEfficiency);

        return new WorkflowComparisonReport(
            UpfrontToolsListCore: discovery.CoreProfile.ToolsListWireResult,
            UpfrontToolsListFull: discovery.FullProfile.ToolsListWireResult,
            UpfrontDiscoveryCore: discovery.CoreProfile.TotalUpfrontWireResult,
            UpfrontDiscoveryFull: discovery.FullProfile.TotalUpfrontWireResult,
            Workflows: workflows,
            CombinedSession: combined,
            BreakEven: breakEven);
    }

    internal static WorkflowComparisonReport.WorkflowBreakEvenSummary ComputeBreakEven(
        DiscoveryFootprintReport discovery,
        IReadOnlyList<WorkflowComparisonReport.WorkflowComparison> workflows,
        WorkflowComparisonReport.CombinedWorkflowSessionSummary combined,
        PayloadEfficiencyReport? payloadEfficiency = null)
    {
        var toolsListCore = discovery.CoreProfile.ToolsListWireResult;
        var toolsListFull = discovery.FullProfile.ToolsListWireResult;
        var upfrontCore = discovery.CoreProfile.TotalUpfrontWireResult;
        var upfrontFull = discovery.FullProfile.TotalUpfrontWireResult;

        var rows = new List<WorkflowComparisonReport.BreakEvenRow>();

        foreach (var wf in workflows)
        {
            rows.Add(BuildBreakEvenRow(
                name: $"Workflow: {wf.Title}",
                kind: "workflow",
                coreCallsPerUnit: wf.Core.CallCount,
                fullCallsPerUnit: wf.Full.CallCount,
                coreUnitPayloadSavings: wf.Core.CallsOnlySavingsVsBaseline,
                fullUnitPayloadSavings: wf.Full.CallsOnlySavingsVsBaseline,
                toolsListCore: toolsListCore,
                toolsListFull: toolsListFull,
                upfrontCore: upfrontCore,
                upfrontFull: upfrontFull,
                includeWorkflowRuns: true));
        }

        var combinedCoreSavings = combined.NaiveBaselineTotal - combined.CoreCallsTotal;
        var combinedFullSavings = combined.NaiveBaselineTotal - combined.FullCallsTotal;
        var fullTotalCalls = workflows.Sum(w => w.Full.CallCount);
        if (fullTotalCalls <= 0)
            fullTotalCalls = combined.TotalCallCount;

        rows.Add(BuildBreakEvenRow(
            name: $"Combined {combined.WorkflowCount}-workflow agent session",
            kind: "combined-session",
            coreCallsPerUnit: combined.TotalCallCount,
            fullCallsPerUnit: fullTotalCalls,
            coreUnitPayloadSavings: combinedCoreSavings,
            fullUnitPayloadSavings: combinedFullSavings,
            toolsListCore: toolsListCore,
            toolsListFull: toolsListFull,
            upfrontCore: upfrontCore,
            upfrontFull: upfrontFull,
            includeWorkflowRuns: true));

        if (payloadEfficiency is not null)
        {
            AddSingleCallBreakEvenRows(rows, payloadEfficiency, toolsListCore, toolsListFull, upfrontCore, upfrontFull);
        }

        var combinedRow = rows.First(r => r.Kind == "combined-session");
        var summary = string.Create(
            CultureInfo.InvariantCulture,
            $"Across the {combined.WorkflowCount} scripted workflows ({combined.TotalCallCount} total Sherlock tool calls), mean payload savings are {combinedRow.MeanSavingsPerCallCl100k:N1} cl100k ({combinedRow.MeanSavingsPerCallO200k:N1} o200k) tokens/call—paying back the entire tools/list tax ({toolsListCore.Cl100kTokens:N0} core / {toolsListFull.Cl100kTokens:N0} full cl100k) in {FormatBreakEvenCalls(combinedRow.CoreBreakEvenCallsToolsListCl100k)} (core) / {FormatBreakEvenCalls(combinedRow.FullBreakEvenCallsToolsListCl100k)} (full), and full upfront discovery ({upfrontCore.Cl100kTokens:N0} core / {upfrontFull.Cl100kTokens:N0} full) in {FormatBreakEvenCalls(combinedRow.CoreBreakEvenCallsUpfrontCl100k)} / {FormatBreakEvenCalls(combinedRow.FullBreakEvenCallsUpfrontCl100k)}.");

        return new WorkflowComparisonReport.WorkflowBreakEvenSummary(rows, summary);
    }

    internal static string NormalizeCanonicalText(string text, IReadOnlyList<(string Actual, string Canonical)> replacements)
    {
        if (string.IsNullOrEmpty(text) || replacements.Count == 0)
            return text;

        var normalized = text;
        foreach (var (actual, canonical) in replacements)
        {
            if (string.IsNullOrEmpty(actual))
                continue;

            var actualOnce = JsonEncoded(actual);
            var actualTwice = JsonEncoded(actualOnce);
            var canonicalOnce = JsonEncoded(canonical);
            var canonicalTwice = JsonEncoded(canonicalOnce);

            normalized = normalized
                .Replace(actualTwice, canonicalTwice, StringComparison.Ordinal)
                .Replace(actualOnce, canonicalOnce, StringComparison.Ordinal)
                .Replace(actual, canonical, StringComparison.Ordinal);
        }

        return normalized;
    }

    private async Task<WorkflowComparisonReport.WorkflowComparison> MeasureBreakingUpgradeWorkflowAsync(
        StdioMcpSession coreSession,
        StdioMcpSession fullSession,
        CorpusLocator corpus,
        DiscoveryFootprintReport discovery,
        PayloadEfficiencyReport? payloadEfficiency,
        IReadOnlyList<(string Actual, string Canonical)> baseReplacements,
        CancellationToken cancellationToken)
    {
        async Task<WorkflowComparisonReport.ProfileWorkflowRun> RunProfileAsync(
            StdioMcpSession session,
            DiscoveryFootprintReport.ProfileDiscoveryMetrics profileMetrics,
            WorkflowComparisonReport.NaiveBaselineSummary baseline)
        {
            var steps = new List<(string ToolName, string Summary, TokenMetrics Args, TokenMetrics Response)>();

            var compareArgs = new Dictionary<string, object?>
            {
                ["left"] = corpus.ApiDiffPair.LeftPath,
                ["right"] = corpus.ApiDiffPair.RightPath,
                ["projection"] = "summary",
                ["maxItems"] = 500
            };
            var compareCall = await CallRequiredAsync(session, "compare_api_surface", compareArgs, cancellationToken).ConfigureAwait(false);
            using (var doc = JsonDocument.Parse(compareCall.TextContent))
            {
                var breaking = doc.RootElement.GetProperty("data").GetProperty("counts").GetProperty("breaking").GetInt32();
                if (breaking <= 0)
                    throw new InvalidOperationException("Expected breaking changes from compare_api_surface in workflow 1.");
            }

            steps.Add((
                "compare_api_surface",
                "Diff Acme.Platform v1 -> v2 (projection='summary')",
                MeasureNormalizedArguments(compareArgs, baseReplacements),
                MeasureNormalizedText(compareCall.TextContent, baseReplacements)));

            var decompileArgs = new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.ApiDiffPair.RightPath,
                ["typeName"] = "Acme.Platform.OrderProcessor",
                ["memberName"] = "SubmitAsync"
            };
            var decompileCall = await CallRequiredAsync(session, "decompile_member", decompileArgs, cancellationToken).ConfigureAwait(false);
            if (!decompileCall.TextContent.Contains("SubmitAsync", StringComparison.Ordinal))
                throw new InvalidOperationException("Expected SubmitAsync decompilation in workflow 1.");

            steps.Add((
                "decompile_member",
                "Decompile broken OrderProcessor.SubmitAsync in v2",
                MeasureNormalizedArguments(decompileArgs, baseReplacements),
                MeasureNormalizedText(decompileCall.TextContent, baseReplacements)));

            return BuildProfileRun(profileMetrics, steps, baseline);
        }

        // Naive baseline: raw public API surface dumps of both v1 and v2 + full decompiled source of the 4 breaking-affected types across v1/v2.
        TokenMetrics dumpsMetrics;
        if (payloadEfficiency?.ApiDiff.RawApiDumpBothSides is { Cl100kTokens: > 0 } cachedDumps)
        {
            dumpsMetrics = cachedDumps;
        }
        else
        {
            var leftDump = await BuildRawApiSurfaceDumpAsync(fullSession, corpus.ApiDiffPair.LeftPath, cancellationToken).ConfigureAwait(false);
            var rightDump = await BuildRawApiSurfaceDumpAsync(fullSession, corpus.ApiDiffPair.RightPath, cancellationToken).ConfigureAwait(false);
            var bothDumps = $"// === LEFT (v1) ===\n{leftDump}\n// === RIGHT (v2) ===\n{rightDump}";
            dumpsMetrics = counter.Measure(bothDumps);
        }

        (string Path, string VersionLabel, string TypeName)[] changedTypes =
        [
            (corpus.ApiDiffPair.LeftPath, "v1", "Acme.Platform.LegacyClient"),
            (corpus.ApiDiffPair.LeftPath, "v1", "Acme.Platform.PipelineHook"),
            (corpus.ApiDiffPair.RightPath, "v2", "Acme.Platform.PipelineHook"),
            (corpus.ApiDiffPair.LeftPath, "v1", "Acme.Platform.IOrderRepository"),
            (corpus.ApiDiffPair.RightPath, "v2", "Acme.Platform.IOrderRepository"),
            (corpus.ApiDiffPair.LeftPath, "v1", "Acme.Platform.OrderProcessor"),
            (corpus.ApiDiffPair.RightPath, "v2", "Acme.Platform.OrderProcessor")
        ];

        var decompiledChangedTypesMetrics = TokenMetrics.Zero;
        foreach (var (assemblyPath, _, typeName) in changedTypes)
        {
            var typeMetrics = await CollectAllDecompileTypeTextAsync(
                fullSession,
                assemblyPath,
                typeName,
                baseReplacements,
                cancellationToken).ConfigureAwait(false);
            decompiledChangedTypesMetrics += typeMetrics;
        }

        var baseline = new WorkflowComparisonReport.NaiveBaselineSummary(
            Description: "Read raw public API surface dumps of both v1 & v2 plus full decompiled source of the 4 breaking-affected types (7 type dumps across v1/v2).",
            Components:
            [
                new("Raw API dumps (v1 + v2)", "Acme.Platform.v1.dll + Acme.Platform.v2.dll", dumpsMetrics),
                new("Full decompiled breaking-affected types (7 dumps)", "LegacyClient (v1), PipelineHook (v1/v2), IOrderRepository (v1/v2), OrderProcessor (v1/v2)", decompiledChangedTypesMetrics)
            ],
            Total: dumpsMetrics + decompiledChangedTypesMetrics);

        var coreRun = await RunProfileAsync(coreSession, discovery.CoreProfile, baseline).ConfigureAwait(false);
        var fullRun = await RunProfileAsync(fullSession, discovery.FullProfile, baseline).ConfigureAwait(false);

        return new WorkflowComparisonReport.WorkflowComparison(
            Id: "breaking-upgrade",
            Title: "Diagnose a NuGet / library breaking upgrade",
            Target: "Acme.Platform.v1.dll -> Acme.Platform.v2.dll (OrderProcessor.SubmitAsync)",
            Description: "Identify breaking API changes between two assembly versions with compare_api_surface(summary) and inspect one broken method with decompile_member, vs reading both versions' API dumps and full changed types.",
            Core: coreRun,
            Full: fullRun,
            NaiveBaseline: baseline);
    }

    private async Task<WorkflowComparisonReport.WorkflowComparison> MeasureUnfamiliarNuGetTypeWorkflowAsync(
        StdioMcpSession coreSession,
        StdioMcpSession fullSession,
        CorpusLocator corpus,
        DiscoveryFootprintReport discovery,
        PayloadEfficiencyReport? payloadEfficiency,
        IReadOnlyList<(string Actual, string Canonical)> baseReplacements,
        CancellationToken cancellationToken)
    {
        async Task<WorkflowComparisonReport.ProfileWorkflowRun> RunProfileAsync(
            StdioMcpSession session,
            DiscoveryFootprintReport.ProfileDiscoveryMetrics profileMetrics,
            WorkflowComparisonReport.NaiveBaselineSummary baseline)
        {
            var steps = new List<(string ToolName, string Summary, TokenMetrics Args, TokenMetrics Response)>();

            var openArgs = new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.SystemTextJsonDll
            };
            var openCall = await CallRequiredAsync(session, "open_assembly", openArgs, cancellationToken).ConfigureAwait(false);
            var handle = ReadJsonString(openCall.TextContent, "data", "handle");
            if (!handle.StartsWith("asm_", StringComparison.Ordinal))
                throw new InvalidOperationException($"Expected asm_ handle from open_assembly, got '{handle}'.");

            var replacements = WithHandleReplacement(baseReplacements, handle);

            steps.Add((
                "open_assembly",
                "Open System.Text.Json.dll and cache handle",
                MeasureNormalizedArguments(openArgs, replacements),
                MeasureNormalizedText(openCall.TextContent, replacements)));

            var typeInfoArgs = new Dictionary<string, object?>
            {
                ["assemblyHandle"] = handle,
                ["typeName"] = "System.Text.Json.JsonSerializer"
            };
            var typeInfoCall = await CallRequiredAsync(session, "get_type_info", typeInfoArgs, cancellationToken).ConfigureAwait(false);
            steps.Add((
                "get_type_info",
                "Inspect System.Text.Json.JsonSerializer metadata",
                MeasureNormalizedArguments(typeInfoArgs, replacements),
                MeasureNormalizedText(typeInfoCall.TextContent, replacements)));

            var membersArgs = new Dictionary<string, object?>
            {
                ["assemblyHandle"] = handle,
                ["typeName"] = "System.Text.Json.JsonSerializer",
                ["projection"] = "summary",
                ["maxItems"] = 50
            };
            var membersCall = await CallRequiredAsync(session, "get_type_members", membersArgs, cancellationToken).ConfigureAwait(false);
            steps.Add((
                "get_type_members",
                "List JsonSerializer members (projection='summary', maxItems=50)",
                MeasureNormalizedArguments(membersArgs, replacements),
                MeasureNormalizedText(membersCall.TextContent, replacements)));

            var xmlArgs = new Dictionary<string, object?>
            {
                ["assemblyHandle"] = handle,
                ["typeName"] = "System.Text.Json.JsonSerializer",
                ["memberName"] = "Serialize"
            };
            var xmlCall = await CallRequiredAsync(session, "get_xml_docs_for_member", xmlArgs, cancellationToken).ConfigureAwait(false);
            steps.Add((
                "get_xml_docs_for_member",
                "Fetch XML docs for JsonSerializer.Serialize",
                MeasureNormalizedArguments(xmlArgs, replacements),
                MeasureNormalizedText(xmlCall.TextContent, replacements)));

            var decompileArgs = new Dictionary<string, object?>
            {
                ["assemblyHandle"] = handle,
                ["typeName"] = "System.Text.Json.JsonSerializer",
                ["memberName"] = "Serialize",
                ["parameterTypes"] = "object,System.Type,System.Text.Json.JsonSerializerOptions"
            };
            var decompileCall = await CallRequiredAsync(session, "decompile_member", decompileArgs, cancellationToken).ConfigureAwait(false);
            steps.Add((
                "decompile_member",
                "Decompile single JsonSerializer.Serialize overload",
                MeasureNormalizedArguments(decompileArgs, replacements),
                MeasureNormalizedText(decompileCall.TextContent, replacements)));

            return BuildProfileRun(profileMetrics, steps, baseline);
        }

        var cachedXmlMetrics = payloadEfficiency?.XmlDocComparisons
            .FirstOrDefault(r => r.Target.Contains("JsonSerializer", StringComparison.Ordinal))
            ?.Baseline;
        var rawXmlMetrics = cachedXmlMetrics is { Cl100kTokens: > 0 }
            ? cachedXmlMetrics
            : counter.Measure(await File.ReadAllTextAsync(corpus.SystemTextJsonXml, cancellationToken).ConfigureAwait(false));

        var cachedDecompileMetrics = payloadEfficiency?.SourceAndDecompilationComparisons
            .FirstOrDefault(r => r.Category == "decompilation" && r.Target.Contains("JsonSerializer", StringComparison.Ordinal))
            ?.Baseline;
        var fullDecompileMetrics = cachedDecompileMetrics is { Cl100kTokens: > 0 }
            ? cachedDecompileMetrics
            : await CollectAllDecompileTypeTextAsync(
                fullSession,
                corpus.SystemTextJsonDll,
                "System.Text.Json.JsonSerializer",
                baseReplacements,
                cancellationToken).ConfigureAwait(false);

        var baseline = new WorkflowComparisonReport.NaiveBaselineSummary(
            Description: "Read the raw System.Text.Json.xml NuGet documentation file plus the full decompiled System.Text.Json.JsonSerializer class.",
            Components:
            [
                new("Raw NuGet XML doc file", "System.Text.Json.xml", rawXmlMetrics),
                new("Full decompile_type dump", "System.Text.Json.JsonSerializer", fullDecompileMetrics)
            ],
            Total: rawXmlMetrics + fullDecompileMetrics);

        var coreRun = await RunProfileAsync(coreSession, discovery.CoreProfile, baseline).ConfigureAwait(false);
        var fullRun = await RunProfileAsync(fullSession, discovery.FullProfile, baseline).ConfigureAwait(false);

        return new WorkflowComparisonReport.WorkflowComparison(
            Id: "unfamiliar-nuget-type",
            Title: "Understand an unfamiliar NuGet type & method",
            Target: "System.Text.Json.JsonSerializer.Serialize(object, Type, JsonSerializerOptions)",
            Description: "Explore a compiled NuGet type and one target overload via open_assembly + get_type_info + get_type_members(summary) + get_xml_docs_for_member + decompile_member, vs reading raw System.Text.Json.xml + decompile_type.",
            Core: coreRun,
            Full: fullRun,
            NaiveBaseline: baseline);
    }

    private async Task<WorkflowComparisonReport.WorkflowComparison> MeasureTraceCallersAndSourceWorkflowAsync(
        StdioMcpSession coreSession,
        StdioMcpSession fullSession,
        CorpusLocator corpus,
        DiscoveryFootprintReport discovery,
        IReadOnlyList<(string Actual, string Canonical)> baseReplacements,
        CancellationToken cancellationToken)
    {
        async Task<WorkflowComparisonReport.ProfileWorkflowRun> RunProfileAsync(
            StdioMcpSession session,
            DiscoveryFootprintReport.ProfileDiscoveryMetrics profileMetrics,
            WorkflowComparisonReport.NaiveBaselineSummary baseline)
        {
            var steps = new List<(string ToolName, string Summary, TokenMetrics Args, TokenMetrics Response)>();

            var openArgs = new Dictionary<string, object?>
            {
                ["assemblyPath"] = corpus.SherlockRuntimeDll
            };
            var openCall = await CallRequiredAsync(session, "open_assembly", openArgs, cancellationToken).ConfigureAwait(false);
            var handle = ReadJsonString(openCall.TextContent, "data", "handle");
            if (!handle.StartsWith("asm_", StringComparison.Ordinal))
                throw new InvalidOperationException($"Expected asm_ handle from open_assembly, got '{handle}'.");

            var replacements = WithHandleReplacement(baseReplacements, handle);

            steps.Add((
                "open_assembly",
                "Open Sherlock.MCP.Runtime.dll and cache handle",
                MeasureNormalizedArguments(openArgs, replacements),
                MeasureNormalizedText(openCall.TextContent, replacements)));

            var refsArgs = new Dictionary<string, object?>
            {
                ["assemblyHandle"] = handle,
                ["typeName"] = "Sherlock.MCP.Runtime.RuntimeOptions",
                ["analysisDepth"] = "il",
                ["includeNonPublic"] = true,
                ["projection"] = "summary",
                ["maxItems"] = 100
            };
            var refsCall = await CallRequiredAsync(session, "find_references_to", refsArgs, cancellationToken).ConfigureAwait(false);
            if (!refsCall.TextContent.Contains("EvictOverflow", StringComparison.Ordinal))
                throw new InvalidOperationException("Expected EvictOverflow inbound IL caller in workflow 3 find_references_to output.");

            steps.Add((
                "find_references_to",
                "Trace signature + IL inbound callers of RuntimeOptions (analysisDepth='il')",
                MeasureNormalizedArguments(refsArgs, replacements),
                MeasureNormalizedText(refsCall.TextContent, replacements)));

            var sourceArgs = new Dictionary<string, object?>
            {
                ["assemblyHandle"] = handle,
                ["typeName"] = "Sherlock.MCP.Runtime.Inspection.SharedInspectionContextProvider",
                ["memberName"] = "EvictOverflow"
            };
            var sourceCall = await CallRequiredAsync(session, "get_member_source", sourceArgs, cancellationToken).ConfigureAwait(false);
            var origin = ReadJsonString(sourceCall.TextContent, "data", "origin");
            if (!string.Equals(origin, "local", StringComparison.Ordinal))
                throw new InvalidOperationException($"Expected origin='local' from get_member_source in workflow 3, got '{origin}'.");

            steps.Add((
                "get_member_source",
                "Slice SharedInspectionContextProvider.EvictOverflow from local PDB source",
                MeasureNormalizedArguments(sourceArgs, replacements),
                MeasureNormalizedText(sourceCall.TextContent, replacements)));

            return BuildProfileRun(profileMetrics, steps, baseline);
        }

        // Naive baseline: grep src/runtime/**/*.cs for "RuntimeOptions" + read every referencing .cs file (excluding RuntimeOptions.cs).
        var runtimeSourceRoot = Path.Combine(corpus.RepoRoot, "src", "runtime");
        var (grepOutput, referencingFiles, allFilesMetrics) = await BuildGrepAndReadReferencingFilesBaselineAsync(
            corpus.RepoRoot,
            runtimeSourceRoot,
            symbolName: "RuntimeOptions",
            excludedFileName: "RuntimeOptions.cs",
            cancellationToken).ConfigureAwait(false);

        var grepMetrics = counter.Measure(grepOutput);
        var baseline = new WorkflowComparisonReport.NaiveBaselineSummary(
            Description: $"Grep src/runtime/**/*.cs for 'RuntimeOptions' and read all {referencingFiles.Count} referencing .cs files (excluding RuntimeOptions.cs).",
            Components:
            [
                new("Grep matches ('RuntimeOptions')", $"src/runtime/**/*.cs ({grepMetrics.Lines} matching lines)", grepMetrics),
                new($"Read every referencing .cs file ({referencingFiles.Count} files)", string.Join(", ", referencingFiles.Take(4)) + (referencingFiles.Count > 4 ? $", +{referencingFiles.Count - 4} more" : string.Empty), allFilesMetrics)
            ],
            Total: grepMetrics + allFilesMetrics);

        var coreRun = await RunProfileAsync(coreSession, discovery.CoreProfile, baseline).ConfigureAwait(false);
        var fullRun = await RunProfileAsync(fullSession, discovery.FullProfile, baseline).ConfigureAwait(false);

        return new WorkflowComparisonReport.WorkflowComparison(
            Id: "trace-callers-and-source",
            Title: "Trace callers & read one implementation",
            Target: "Sherlock.MCP.Runtime.RuntimeOptions -> SharedInspectionContextProvider.EvictOverflow",
            Description: "Trace signature and inbound IL callers with open_assembly + find_references_to(analysisDepth='il') and slice one target caller with get_member_source, vs grepping and reading every referencing .cs file in src/runtime/.",
            Core: coreRun,
            Full: fullRun,
            NaiveBaseline: baseline);
    }

    private static WorkflowComparisonReport.ProfileWorkflowRun BuildProfileRun(
        DiscoveryFootprintReport.ProfileDiscoveryMetrics profileMetrics,
        List<(string ToolName, string Summary, TokenMetrics Args, TokenMetrics Response)> rawSteps,
        WorkflowComparisonReport.NaiveBaselineSummary baseline)
    {
        var upfrontToolsList = profileMetrics.ToolsListWireResult;
        var upfrontDiscovery = profileMetrics.TotalUpfrontWireResult;

        var totalArgs = TokenMetrics.Zero;
        var totalResponses = TokenMetrics.Zero;
        var runningCallsTotal = TokenMetrics.Zero;
        var steps = new List<WorkflowComparisonReport.WorkflowStepMetrics>(rawSteps.Count);

        for (var i = 0; i < rawSteps.Count; i++)
        {
            var (toolName, summary, argsMetrics, responseMetrics) = rawSteps[i];
            var stepTotal = argsMetrics + responseMetrics;
            totalArgs += argsMetrics;
            totalResponses += responseMetrics;
            runningCallsTotal += stepTotal;

            steps.Add(new WorkflowComparisonReport.WorkflowStepMetrics(
                StepNumber: i + 1,
                ToolName: toolName,
                Summary: summary,
                Arguments: argsMetrics,
                Response: responseMetrics,
                StepTotal: stepTotal,
                CumulativeCallsTotal: runningCallsTotal,
                CumulativeIncludingUpfront: upfrontDiscovery + runningCallsTotal));
        }

        var callsTotal = totalArgs + totalResponses;
        var cumulativeToolsList = upfrontToolsList + callsTotal;
        var cumulativeUpfront = upfrontDiscovery + callsTotal;
        var callsOnlySavings = baseline.Total - callsTotal;
        var netToolsList = baseline.Total - cumulativeToolsList;
        var netUpfront = baseline.Total - cumulativeUpfront;

        return new WorkflowComparisonReport.ProfileWorkflowRun(
            Profile: profileMetrics.Profile,
            CallCount: steps.Count,
            UpfrontToolsList: upfrontToolsList,
            UpfrontDiscovery: upfrontDiscovery,
            CallsArguments: totalArgs,
            CallsResponses: totalResponses,
            CallsTotal: callsTotal,
            CumulativeIncludingToolsList: cumulativeToolsList,
            CumulativeIncludingUpfront: cumulativeUpfront,
            CallsOnlySavingsVsBaseline: callsOnlySavings,
            NetSavingsIncludingToolsList: netToolsList,
            NetSavingsIncludingUpfront: netUpfront,
            CallsOnlyCl100kSavingsPct: SavingsPct(baseline.Total.Cl100kTokens, callsTotal.Cl100kTokens),
            CallsOnlyO200kSavingsPct: SavingsPct(baseline.Total.O200kTokens, callsTotal.O200kTokens),
            NetIncludingToolsListCl100kSavingsPct: SavingsPct(baseline.Total.Cl100kTokens, cumulativeToolsList.Cl100kTokens),
            NetIncludingToolsListO200kSavingsPct: SavingsPct(baseline.Total.O200kTokens, cumulativeToolsList.O200kTokens),
            NetIncludingUpfrontCl100kSavingsPct: SavingsPct(baseline.Total.Cl100kTokens, cumulativeUpfront.Cl100kTokens),
            NetIncludingUpfrontO200kSavingsPct: SavingsPct(baseline.Total.O200kTokens, cumulativeUpfront.O200kTokens),
            BreaksEvenVsToolsListInSingleRunCl100k: netToolsList.Cl100kTokens >= 0,
            BreaksEvenVsUpfrontInSingleRunCl100k: netUpfront.Cl100kTokens >= 0,
            BreaksEvenVsToolsListInSingleRunO200k: netToolsList.O200kTokens >= 0,
            BreaksEvenVsUpfrontInSingleRunO200k: netUpfront.O200kTokens >= 0,
            Steps: steps);
    }

    private static WorkflowComparisonReport.CombinedWorkflowSessionSummary BuildCombinedSessionSummary(
        DiscoveryFootprintReport discovery,
        WorkflowComparisonReport.WorkflowComparison[] workflows)
    {
        var naiveTotal = TokenMetrics.Zero;
        var coreCallsTotal = TokenMetrics.Zero;
        var fullCallsTotal = TokenMetrics.Zero;
        var totalCalls = 0;

        int? coreBreakEvenWorkflow = null;
        int? fullBreakEvenWorkflow = null;

        for (var i = 0; i < workflows.Length; i++)
        {
            var wf = workflows[i];
            naiveTotal += wf.NaiveBaseline.Total;
            coreCallsTotal += wf.Core.CallsTotal;
            fullCallsTotal += wf.Full.CallsTotal;
            totalCalls += wf.Core.CallCount;

            if (coreBreakEvenWorkflow is null
                && (discovery.CoreProfile.TotalUpfrontWireResult.Cl100kTokens + coreCallsTotal.Cl100kTokens) <= naiveTotal.Cl100kTokens)
            {
                coreBreakEvenWorkflow = i + 1;
            }

            if (fullBreakEvenWorkflow is null
                && (discovery.FullProfile.TotalUpfrontWireResult.Cl100kTokens + fullCallsTotal.Cl100kTokens) <= naiveTotal.Cl100kTokens)
            {
                fullBreakEvenWorkflow = i + 1;
            }
        }

        var coreCumToolsList = discovery.CoreProfile.ToolsListWireResult + coreCallsTotal;
        var fullCumToolsList = discovery.FullProfile.ToolsListWireResult + fullCallsTotal;
        var coreCumUpfront = discovery.CoreProfile.TotalUpfrontWireResult + coreCallsTotal;
        var fullCumUpfront = discovery.FullProfile.TotalUpfrontWireResult + fullCallsTotal;

        return new WorkflowComparisonReport.CombinedWorkflowSessionSummary(
            WorkflowCount: workflows.Length,
            TotalCallCount: totalCalls,
            NaiveBaselineTotal: naiveTotal,
            CoreCallsTotal: coreCallsTotal,
            FullCallsTotal: fullCallsTotal,
            CoreCumulativeIncludingToolsList: coreCumToolsList,
            FullCumulativeIncludingToolsList: fullCumToolsList,
            CoreCumulativeIncludingUpfront: coreCumUpfront,
            FullCumulativeIncludingUpfront: fullCumUpfront,
            CoreNetIncludingToolsListCl100kSavingsPct: SavingsPct(naiveTotal.Cl100kTokens, coreCumToolsList.Cl100kTokens),
            FullNetIncludingToolsListCl100kSavingsPct: SavingsPct(naiveTotal.Cl100kTokens, fullCumToolsList.Cl100kTokens),
            CoreNetIncludingUpfrontCl100kSavingsPct: SavingsPct(naiveTotal.Cl100kTokens, coreCumUpfront.Cl100kTokens),
            FullNetIncludingUpfrontCl100kSavingsPct: SavingsPct(naiveTotal.Cl100kTokens, fullCumUpfront.Cl100kTokens),
            CoreNetIncludingUpfrontO200kSavingsPct: SavingsPct(naiveTotal.O200kTokens, coreCumUpfront.O200kTokens),
            FullNetIncludingUpfrontO200kSavingsPct: SavingsPct(naiveTotal.O200kTokens, fullCumUpfront.O200kTokens),
            CoreBreakEvenWorkflowNumberCl100k: coreBreakEvenWorkflow,
            FullBreakEvenWorkflowNumberCl100k: fullBreakEvenWorkflow);
    }

    private static void AddSingleCallBreakEvenRows(
        List<WorkflowComparisonReport.BreakEvenRow> rows,
        PayloadEfficiencyReport payloadEfficiency,
        TokenMetrics toolsListCore,
        TokenMetrics toolsListFull,
        TokenMetrics upfrontCore,
        TokenMetrics upfrontFull)
    {
        void TryAdd(string label, IReadOnlyList<PayloadEfficiencyReport.ComparisonRow> source, Func<PayloadEfficiencyReport.ComparisonRow, bool> predicate)
        {
            var match = source.FirstOrDefault(predicate);
            if (match is null)
                return;

            var savings = match.Baseline - match.Optimized;
            rows.Add(BuildBreakEvenRow(
                name: label,
                kind: "single-call",
                coreCallsPerUnit: 1,
                fullCallsPerUnit: 1,
                coreUnitPayloadSavings: savings,
                fullUnitPayloadSavings: savings,
                toolsListCore: toolsListCore,
                toolsListFull: toolsListFull,
                upfrontCore: upfrontCore,
                upfrontFull: upfrontFull,
                includeWorkflowRuns: false));
        }

        TryAdd(
            "Single call: get_xml_docs_for_type vs raw NuGet .xml (McpClient)",
            payloadEfficiency.XmlDocComparisons,
            r => r.Target.Contains("McpClient", StringComparison.Ordinal));

        TryAdd(
            "Single call: decompile_member vs decompile_type (CSharpDecompiler)",
            payloadEfficiency.SourceAndDecompilationComparisons,
            r => r.Target.Contains("CSharpDecompiler", StringComparison.Ordinal));

        TryAdd(
            "Single call: get_type_members summary vs full (JsonSerializer)",
            payloadEfficiency.ProjectionComparisons,
            r => r.Scenario.Contains("get_type_members", StringComparison.Ordinal) && r.Target.Contains("JsonSerializer", StringComparison.Ordinal));

        TryAdd(
            "Single call: get_member_source vs whole .cs file (MemberAnalysisService)",
            payloadEfficiency.SourceAndDecompilationComparisons,
            r => r.Target.Contains("MemberAnalysisService", StringComparison.Ordinal));

        var apiDiffSavings = payloadEfficiency.ApiDiff.RawApiDumpBothSides - payloadEfficiency.ApiDiff.CompareSummary;
        rows.Add(BuildBreakEvenRow(
            name: "Single call: compare_api_surface summary vs raw both-sides dump",
            kind: "single-call",
            coreCallsPerUnit: 1,
            fullCallsPerUnit: 1,
            coreUnitPayloadSavings: apiDiffSavings,
            fullUnitPayloadSavings: apiDiffSavings,
            toolsListCore: toolsListCore,
            toolsListFull: toolsListFull,
            upfrontCore: upfrontCore,
            upfrontFull: upfrontFull,
            includeWorkflowRuns: false));
    }

    private static WorkflowComparisonReport.BreakEvenRow BuildBreakEvenRow(
        string name,
        string kind,
        int coreCallsPerUnit,
        int fullCallsPerUnit,
        TokenMetrics coreUnitPayloadSavings,
        TokenMetrics fullUnitPayloadSavings,
        TokenMetrics toolsListCore,
        TokenMetrics toolsListFull,
        TokenMetrics upfrontCore,
        TokenMetrics upfrontFull,
        bool includeWorkflowRuns)
    {
        var corePerCallCl100k = coreCallsPerUnit > 0 ? (double)coreUnitPayloadSavings.Cl100kTokens / coreCallsPerUnit : 0.0;
        var corePerCallO200k = coreCallsPerUnit > 0 ? (double)coreUnitPayloadSavings.O200kTokens / coreCallsPerUnit : 0.0;
        var fullPerCallCl100k = fullCallsPerUnit > 0 ? (double)fullUnitPayloadSavings.Cl100kTokens / fullCallsPerUnit : 0.0;
        var fullPerCallO200k = fullCallsPerUnit > 0 ? (double)fullUnitPayloadSavings.O200kTokens / fullCallsPerUnit : 0.0;

        return new WorkflowComparisonReport.BreakEvenRow(
            Name: name,
            Kind: kind,
            CallsPerUnit: coreCallsPerUnit,
            UnitPayloadSavings: coreUnitPayloadSavings,
            MeanSavingsPerCallCl100k: Math.Round(corePerCallCl100k, 1),
            MeanSavingsPerCallO200k: Math.Round(corePerCallO200k, 1),
            CoreBreakEvenCallsToolsListCl100k: BreakEvenUnits(toolsListCore.Cl100kTokens, corePerCallCl100k),
            FullBreakEvenCallsToolsListCl100k: BreakEvenUnits(toolsListFull.Cl100kTokens, fullPerCallCl100k),
            CoreBreakEvenCallsToolsListO200k: BreakEvenUnits(toolsListCore.O200kTokens, corePerCallO200k),
            FullBreakEvenCallsToolsListO200k: BreakEvenUnits(toolsListFull.O200kTokens, fullPerCallO200k),
            CoreBreakEvenCallsUpfrontCl100k: BreakEvenUnits(upfrontCore.Cl100kTokens, corePerCallCl100k),
            FullBreakEvenCallsUpfrontCl100k: BreakEvenUnits(upfrontFull.Cl100kTokens, fullPerCallCl100k),
            CoreBreakEvenCallsUpfrontO200k: BreakEvenUnits(upfrontCore.O200kTokens, corePerCallO200k),
            FullBreakEvenCallsUpfrontO200k: BreakEvenUnits(upfrontFull.O200kTokens, fullPerCallO200k),
            CoreBreakEvenWorkflowRunsCl100k: includeWorkflowRuns ? BreakEvenUnits(upfrontCore.Cl100kTokens, coreUnitPayloadSavings.Cl100kTokens) : null,
            FullBreakEvenWorkflowRunsCl100k: includeWorkflowRuns ? BreakEvenUnits(upfrontFull.Cl100kTokens, fullUnitPayloadSavings.Cl100kTokens) : null);
    }

    private async Task<(string GrepOutput, IReadOnlyList<string> ReferencingFiles, TokenMetrics AllFilesMetrics)> BuildGrepAndReadReferencingFilesBaselineAsync(
        string repoRoot,
        string runtimeSourceRoot,
        string symbolName,
        string excludedFileName,
        CancellationToken cancellationToken)
    {
        var csFiles = Directory.EnumerateFiles(runtimeSourceRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !IsBuildArtifactPath(path, runtimeSourceRoot))
            .OrderBy(path => NormalizeRepoRelativePath(repoRoot, path), StringComparer.Ordinal)
            .ToArray();

        var grepBuilder = new StringBuilder();
        var referencingFiles = new List<string>();
        var filesMetrics = TokenMetrics.Zero;

        foreach (var filePath in csFiles)
        {
            var content = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
            if (!content.Contains(symbolName, StringComparison.Ordinal))
                continue;

            var relPath = NormalizeRepoRelativePath(repoRoot, filePath);
            var lines = content.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd('\r');
                if (line.Contains(symbolName, StringComparison.Ordinal))
                    grepBuilder.AppendLine(CultureInfo.InvariantCulture, $"{relPath}:{i + 1}:{line}");
            }

            if (string.Equals(Path.GetFileName(filePath), excludedFileName, StringComparison.OrdinalIgnoreCase))
                continue;

            referencingFiles.Add(relPath);
            filesMetrics += counter.Measure(content);
        }

        if (referencingFiles.Count == 0)
            throw new InvalidOperationException($"Expected referencing .cs files for '{symbolName}' under '{runtimeSourceRoot}'.");

        return (grepBuilder.ToString(), referencingFiles, filesMetrics);
    }

    private static bool IsBuildArtifactPath(string filePath, string rootDir)
    {
        var rel = Path.GetRelativePath(rootDir, filePath).Replace('\\', '/');
        var segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(s =>
            string.Equals(s, "bin", StringComparison.OrdinalIgnoreCase)
            || string.Equals(s, "obj", StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeRepoRelativePath(string repoRoot, string filePath) =>
        Path.GetRelativePath(repoRoot, filePath).Replace('\\', '/');

    private async Task<TokenMetrics> CollectAllDecompileTypeTextAsync(
        StdioMcpSession session,
        string assemblyPath,
        string typeName,
        IReadOnlyList<(string Actual, string Canonical)> replacements,
        CancellationToken cancellationToken)
    {
        var total = TokenMetrics.Zero;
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

            var call = await CallRequiredAsync(session, "decompile_type", args, cancellationToken).ConfigureAwait(false);
            total += MeasureNormalizedText(call.TextContent, replacements);

            using var doc = JsonDocument.Parse(call.TextContent);
            var data = doc.RootElement.GetProperty("data");
            var truncated = data.TryGetProperty("truncated", out var tr) && tr.GetBoolean();
            token = truncated && data.TryGetProperty("continuationToken", out var next) && next.ValueKind == JsonValueKind.String
                ? next.GetString()
                : null;

            if (!truncated || token is null)
                break;
        }

        return total;
    }

    private static async Task<string> BuildRawApiSurfaceDumpAsync(
        StdioMcpSession session,
        string assemblyPath,
        CancellationToken cancellationToken)
    {
        var typesCall = await CallRequiredAsync(session, "get_types_from_assembly", new Dictionary<string, object?>
        {
            ["assemblyPath"] = assemblyPath,
            ["projection"] = "full",
            ["maxItems"] = 500
        }, cancellationToken).ConfigureAwait(false);

        using var typesDoc = JsonDocument.Parse(typesCall.TextContent);
        var types = typesDoc.RootElement
            .GetProperty("data")
            .GetProperty("types")
            .EnumerateArray()
            .Select(t => t.GetProperty("fullName").GetString()!)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        var sb = new StringBuilder();
        foreach (var typeName in types)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"type {typeName}");
            var membersCall = await CallRequiredAsync(session, "get_type_members", new Dictionary<string, object?>
            {
                ["assemblyPath"] = assemblyPath,
                ["typeName"] = typeName,
                ["projection"] = "summary",
                ["includeNonPublic"] = false,
                ["maxItems"] = 500
            }, cancellationToken).ConfigureAwait(false);

            using var membersDoc = JsonDocument.Parse(membersCall.TextContent);
            foreach (var member in membersDoc.RootElement.GetProperty("data").GetProperty("members").EnumerateArray())
            {
                var kind = member.GetProperty("kind").GetString();
                var sig = member.GetProperty("signature").GetString();
                sb.AppendLine(CultureInfo.InvariantCulture, $"  [{kind}] {sig}");
            }
        }

        return sb.ToString();
    }

    private TokenMetrics MeasureNormalizedArguments(
        IReadOnlyDictionary<string, object?> arguments,
        IReadOnlyList<(string Actual, string Canonical)> replacements)
    {
        var json = JsonSerializer.Serialize(arguments, CompactJsonOptions);
        return counter.Measure(NormalizeCanonicalText(json, replacements));
    }

    private TokenMetrics MeasureNormalizedText(
        string text,
        IReadOnlyList<(string Actual, string Canonical)> replacements) =>
        counter.Measure(NormalizeCanonicalText(text, replacements));

    private static List<(string Actual, string Canonical)> BuildBaseReplacements(CorpusLocator corpus)
    {
        var entries = new List<(string Actual, string Canonical)>
        {
            (corpus.ApiDiffPair.LeftPath, CanonicalApiDiffLeftPath),
            (corpus.ApiDiffPair.RightPath, CanonicalApiDiffRightPath),
            (corpus.SystemTextJsonDll, CanonicalSystemTextJsonDll),
            (corpus.SherlockRuntimeDll, CanonicalSherlockRuntimeDll),
            (corpus.RepoRoot, CanonicalRepoRoot)
        };

        var slashRoot = corpus.RepoRoot.Replace('\\', '/');
        if (!string.Equals(slashRoot, corpus.RepoRoot, StringComparison.Ordinal))
            entries.Add((slashRoot, CanonicalRepoRoot));

        return entries
            .OrderByDescending(e => e.Actual.Length)
            .ToList();
    }

    private static List<(string Actual, string Canonical)> WithHandleReplacement(
        IReadOnlyList<(string Actual, string Canonical)> baseReplacements,
        string handle)
    {
        var list = new List<(string Actual, string Canonical)>(baseReplacements.Count + 1);
        list.AddRange(baseReplacements);
        list.Add((handle, CanonicalHandle));
        return list.OrderByDescending(e => e.Actual.Length).ToList();
    }

    private static async Task<StdioMcpSession.RawToolCallResult> CallRequiredAsync(
        StdioMcpSession session,
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken)
    {
        var result = await session.CallToolAsync(toolName, arguments, cancellationToken).ConfigureAwait(false);
        if (result.IsError)
            throw new InvalidOperationException($"Tool '{toolName}' returned error: {result.TextContent}");

        return result;
    }

    private static string ReadJsonString(string json, string prop1, string prop2)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty(prop1).GetProperty(prop2).GetString() ?? string.Empty;
    }

    private static string JsonEncoded(string value)
    {
        var quoted = JsonSerializer.Serialize(value);
        return quoted[1..^1];
    }

    private static int? BreakEvenUnits(int upfrontTaxTokens, double savingsPerUnit) =>
        savingsPerUnit > 0
            ? Math.Max(1, (int)Math.Ceiling(upfrontTaxTokens / savingsPerUnit))
            : null;

    private static double SavingsPct(int baseline, int actual) =>
        baseline > 0 ? Math.Round((baseline - actual) * 100.0 / baseline, 1) : 0.0;

    private static string FormatBreakEvenCalls(int? count) => count switch
    {
        null => "never",
        1 => "1 call",
        var n => string.Create(CultureInfo.InvariantCulture, $"{n:N0} calls")
    };
}

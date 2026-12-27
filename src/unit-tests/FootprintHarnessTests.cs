using System.Text.Json;
using Sherlock.MCP.Footprint;
using Sherlock.MCP.Footprint.Models;

namespace Sherlock.MCP.Tests;

public class FootprintHarnessTests
{
    private static readonly TokenCounter Counter = new();

    [Fact]
    public void TokenCounter_Measure_IsDeterministicAcrossCallsAndEncodings()
    {
        const string sample = """
            {"kind":"member.members","version":"2.0.0","data":{"typeName":"System.String","members":[{"kind":"method","name":"Split","signature":"string[] Split(char separator)"}]}}
            """;

        var first = Counter.Measure(sample);
        var second = Counter.Measure(sample);

        Assert.Equal(first, second);
        Assert.Equal(TokenMetrics.Zero, Counter.Measure(string.Empty));
        Assert.True(first.Utf8Bytes > 0);
        Assert.True(first.Cl100kTokens > 0);
        Assert.True(first.O200kTokens > 0);
        Assert.Equal(1, first.Lines);
    }

    [Fact]
    public void DiscoveryMeasurer_AnalyzeToolsList_ReconcilesFieldTotalsAndOutputSchemas()
    {
        const string toolsListJson = """
            {
              "tools": [
                {
                  "name": "get_type_info",
                  "title": "Get Type Info",
                  "description": "Gets detailed metadata for a single type.",
                  "inputSchema": {"type":"object","properties":{"typeName":{"type":"string"}},"required":["typeName"]},
                  "outputSchema": {"type":"object","properties":{"kind":{"type":"string"},"data":{"type":"object"}},"required":["kind","data"]},
                  "annotations": {"readOnlyHint":true,"destructiveHint":false,"openWorldHint":false}
                },
                {
                  "name": "find_endpoints",
                  "title": "Find Endpoints",
                  "description": "Finds ASP.NET Core endpoints.",
                  "inputSchema": {"type":"object","properties":{"assemblyPath":{"type":"string"}}},
                  "annotations": {"readOnlyHint":true,"destructiveHint":false,"openWorldHint":false}
                }
              ]
            }
            """;

        var measurer = new DiscoveryFootprintMeasurer(Counter);
        var metrics = measurer.AnalyzeToolsList("test", toolsListJson, TokenMetrics.Zero);

        Assert.Equal(2, metrics.ToolCount);
        Assert.Equal(1, metrics.FieldTotals.ToolsWithOutputSchema);
        Assert.True(metrics.FieldTotals.OutputSchema.Cl100kTokens > 0);
        Assert.True(metrics.FieldTotals.OutputSchemaShareOfToolsListCl100kPct > 0);

        var fieldSum = metrics.FieldTotals.Name
            + metrics.FieldTotals.Description
            + metrics.FieldTotals.InputSchema
            + metrics.FieldTotals.OutputSchema
            + metrics.FieldTotals.Annotations
            + metrics.FieldTotals.TitleAndMeta
            + metrics.FieldTotals.StructuralJsonOverhead;

        Assert.Equal(metrics.ToolsListWireResult, fieldSum);

        var coreTool = Assert.Single(metrics.Tools, t => t.Name == "get_type_info");
        Assert.True(coreTool.IsCore);
        Assert.True(coreTool.HasOutputSchema);
        Assert.Null(coreTool.Group);

        var frameworkTool = Assert.Single(metrics.Tools, t => t.Name == "find_endpoints");
        Assert.False(frameworkTool.IsCore);
        Assert.False(frameworkTool.HasOutputSchema);
        Assert.Equal("frameworks", frameworkTool.Group);
    }

    [Fact]
    public void PayloadMeasurer_ComputeHandleSavings_CalculatesBreakEvenAndHorizons()
    {
        var measurer = new PayloadEfficiencyMeasurer(Counter);
        var openResponse = Counter.Measure("""{"kind":"assembly.handle","version":"2.0.0","data":{"handle":"asm_1234567890ab"}}""");

        var report = measurer.ComputeHandleSavings("asm_1234567890ab", openResponse);

        Assert.True(report.PerCallRawPathArguments.Cl100kTokens > report.PerCallHandleArguments.Cl100kTokens);
        Assert.InRange(report.BreakEvenCallsCl100k, 1, 5);
        Assert.Equal([5, 10, 20], report.Horizons.Select(h => h.CallCount).ToArray());

        for (var i = 1; i < report.Horizons.Count; i++)
        {
            Assert.True(
                report.Horizons[i].NetIncludingOpenCl100kSavingsPct > report.Horizons[i - 1].NetIncludingOpenCl100kSavingsPct,
                "Net handle savings percentage should increase with call count.");
        }
    }

    [Fact]
    public void ArchitectureMeasurer_VerifyMetadataLoadContextIsolation_DoesNotLoadIntoAppDomain()
    {
        using var pair = ApiDiffCorpus.EmitDeterministicPair();

        var check = ArchitectureBaselineMeasurer.VerifyMetadataLoadContextIsolation(pair.LeftPath);

        Assert.True(check.Isolated);
        Assert.False(check.LoadedIntoAppDomainBefore);
        Assert.False(check.LoadedIntoAppDomainAfter);
        Assert.True(check.InspectedTypeCount >= 20);
    }

    [Fact]
    public void ArchitectureMeasurer_LoadBenchmarkDotNetResults_ParsesBriefJson()
    {
        var dir = Directory.CreateTempSubdirectory("sherlock-bdn-test-");
        try
        {
            var sampleJson = """
                {
                  "Title": "Sherlock.MCP.Benchmarks.SourceSlicerBenchmarks-20261224",
                  "Benchmarks": [
                    {
                      "Type": "SourceSlicerBenchmarks",
                      "Method": "ParseAndSlice",
                      "Parameters": "FileSize=large",
                      "Statistics": {
                        "Mean": 45123.45,
                        "Median": 44800.12,
                        "StandardDeviation": 512.34
                      },
                      "Memory": {
                        "BytesAllocatedPerOperation": 16384
                      }
                    }
                  ]
                }
                """;
            File.WriteAllText(Path.Combine(dir.FullName, "SourceSlicerBenchmarks-report-brief.json"), sampleJson);

            var rows = ArchitectureBaselineMeasurer.LoadBenchmarkDotNetResults(dir.FullName);

            var row = Assert.Single(rows);
            Assert.Equal("SourceSlicerBenchmarks", row.TypeName);
            Assert.Equal("ParseAndSlice", row.Method);
            Assert.Equal("FileSize=large", row.Parameters);
            Assert.Equal(45123.45, row.MeanNanoseconds);
            Assert.Equal(44800.12, row.MedianNanoseconds);
            Assert.Equal(512.34, row.StdDevNanoseconds);
            Assert.Equal(16384, row.AllocatedBytes);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LiveStdioDiscovery_IsDeterministicAcrossSessions_AndWritesValidJsonAndMarkdown()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var corpus = new CorpusLocator();

        string fullRaw1;
        string fullRaw2;
        await using (var s1 = await StdioMcpSession.StartAsync(corpus.ServerDllPath, ["--profile", "full"], cts.Token))
            fullRaw1 = await s1.ListToolsRawAsync(cts.Token);
        await using (var s2 = await StdioMcpSession.StartAsync(corpus.ServerDllPath, ["--profile", "full"], cts.Token))
            fullRaw2 = await s2.ListToolsRawAsync(cts.Token);

        Assert.Equal(fullRaw1, fullRaw2);

        var discovery = await new DiscoveryFootprintMeasurer(Counter).MeasureAsync(corpus, cts.Token);
        Assert.Equal(40, discovery.FullProfile.ToolCount);
        Assert.Equal(24, discovery.CoreProfile.ToolCount);
        Assert.Equal(22, discovery.CoreProfile.FieldTotals.ToolsWithOutputSchema);
        Assert.Equal(22, discovery.FullProfile.FieldTotals.ToolsWithOutputSchema);
        Assert.Equal(5, discovery.OnDemandGroups.Count);
        Assert.All(discovery.OnDemandGroups, g => Assert.True(g.ToolsListDelta.Cl100kTokens > 0));

        Assert.NotNull(discovery.Protocol20260728);
        var p26 = discovery.Protocol20260728!;
        Assert.Equal(StdioMcpSession.StatelessProtocolVersion, p26.ProtocolVersion);
        Assert.Contains(StdioMcpSession.StatelessProtocolVersion, p26.Discover.SupportedVersions);
        Assert.Equal("complete", p26.Discover.ResultType);
        Assert.Equal("public", p26.ToolsListFull.CacheScope);
        Assert.Equal("private", p26.ToolsListCore.CacheScope);
        Assert.Equal("public", p26.PromptsList.CacheScope);
        Assert.Equal("public", p26.ResourceTemplatesList.CacheScope);
        Assert.Equal("private", p26.ResourceReadSample.CacheScope);
        Assert.True(p26.ToolsListFull.TtlMs > 0);
        Assert.True(p26.ToolsListCore.TtlMs > 0);
        Assert.True(p26.ResourceReadSample.TtlMs > 0);
        Assert.True(p26.ToolsListFull.OverheadDelta.Utf8Bytes > 0);
        Assert.True(p26.TotalUpfrontFullDeltaVs20251125.Cl100kTokens > 0);
        Assert.True(p26.PerRequestClientMetaOverhead.Utf8Bytes > 0);

        var recommendation = new ProfileRecommendationAnalyzer(Counter).Analyze(discovery, fullRaw1);
        Assert.Equal("full", recommendation.RecommendedDefaultProfile);
        Assert.NotEmpty(recommendation.SchemaTrimOpportunities);

        var payload = await new PayloadEfficiencyMeasurer(Counter).MeasureAsync(corpus, cts.Token);
        Assert.NotNull(payload.WireDuplicationAudit);
        var wireAudit = payload.WireDuplicationAudit!;
        Assert.True(wireAudit.TotalMeasuredCalls > 20);
        Assert.True(wireAudit.StructuredCallsWithoutResourceLinks > 0);
        Assert.True(wireAudit.StructuredCallsWithResourceLinks > 0);
        Assert.Equal(3, wireAudit.UnstructuredCalls);
        Assert.True(wireAudit.StructuredNoLinksMedianBytesRatio >= 2.0);
        Assert.True(wireAudit.StructuredWithLinksMaxCl100kRatio > wireAudit.StructuredNoLinksMedianCl100kRatio);
        Assert.True(wireAudit.UnstructuredMaxBytesRatio < 1.5);
        Assert.Equal(4, wireAudit.ClientAudit.Count);
        Assert.All(wireAudit.Calls, call =>
        {
            var b = call.Breakdown;
            Assert.Equal(b.FullWireResult, b.ContentText + b.StructuredContent + b.ResourceLinks + b.EscapingAndWrapperOverhead);
        });

        var arch = await ArchitectureBaselineMeasurer.MeasureAsync(corpus, startupRuns: 1, nupkgPath: null, benchmarksDirectory: null, cts.Token);
        Assert.True(arch.MetadataIsolation.Isolated);

        var workflows = await new WorkflowComparisonMeasurer(Counter).MeasureAsync(corpus, discovery, payload, cts.Token);
        Assert.Equal(3, workflows.Workflows.Count);
        Assert.Equal(10, workflows.CombinedSession.TotalCallCount);

        var report = new FootprintReport(
            SchemaVersion: "1.0.0",
            ServerVersion: discovery.Initialize.ServerVersion,
            TargetFramework: "net10.0",
            RuntimeVersion: ".NET",
            OsPlatform: "TestOS",
            GeneratedAtUtc: null,
            Discovery: discovery,
            PayloadEfficiency: payload,
            Architecture: arch,
            Recommendation: recommendation,
            Workflows: workflows);

        var json1 = ReportWriter.ToJson(report);
        var json2 = ReportWriter.ToJson(report);
        Assert.Equal(json1, json2);

        using var parsed = JsonDocument.Parse(json1);
        Assert.Equal("1.0.0", parsed.RootElement.GetProperty("schemaVersion").GetString());
        Assert.Equal(3, parsed.RootElement.GetProperty("workflows").GetProperty("workflows").GetArrayLength());

        var markdown = ReportWriter.ToMarkdown(report);
        Assert.Contains("## Executive Summary", markdown);
        Assert.Contains("### MCP `2026-07-28` (`server/discover` & Caching Hints) vs `2025-11-25` (`initialize`)", markdown);
        Assert.Contains("### Per-Field Token Breakdown of `tools/list`", markdown);
        Assert.Contains("### On-Demand Tool Groups", markdown);
        Assert.Contains("### Assembly Handles", markdown);
        Assert.Contains("### API Surface Diff", markdown);
        Assert.Contains("### Wire vs Context Payload Breakdown", markdown);
        Assert.Contains("### Major MCP Client Ingestion Audit", markdown);
        Assert.Contains("## 4. Default Profile Recommendation", markdown);
        Assert.Contains("## 5. Multi-Step Agent Workflow Comparisons & Break-Even Analysis", markdown);
        Assert.Contains("### End-to-End Workflow Cumulative Token Comparison", markdown);
        Assert.Contains("### Per-Workflow Step-by-Step Breakdown", markdown);
        Assert.Contains("### Exact Break-Even Analysis (Calls to Pay Back Upfront Discovery Tax)", markdown);
    }

    [Fact]
    public async Task StdioMcpSession_Stateless20260728_NegotiatesDiscoverAndReturnsCachingHints()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var serverDllPath = CorpusLocator.ResolveServerDllPath();

        await using var fullSession = await StdioMcpSession.StartStateless20260728Async(
            serverDllPath, ["--profile", "full"], cts.Token);

        Assert.Equal("server/discover", fullSession.HandshakeMethod);
        Assert.Equal(StdioMcpSession.StatelessProtocolVersion, fullSession.NegotiatedProtocolVersion);

        using (var discoverDoc = JsonDocument.Parse(fullSession.InitializeRawResultJson))
        {
            var root = discoverDoc.RootElement;
            Assert.Equal("complete", root.GetProperty("resultType").GetString());
            Assert.Contains(
                StdioMcpSession.StatelessProtocolVersion,
                root.GetProperty("supportedVersions").EnumerateArray().Select(e => e.GetString()));
        }

        var fullToolsRaw = await fullSession.ListToolsRawAsync(cts.Token);
        using (var toolsDoc = JsonDocument.Parse(fullToolsRaw))
        {
            Assert.Equal("public", toolsDoc.RootElement.GetProperty("cacheScope").GetString());
            Assert.True(toolsDoc.RootElement.GetProperty("ttlMs").GetInt64() > 0);
            Assert.Equal(40, toolsDoc.RootElement.GetProperty("tools").GetArrayLength());
        }

        await using var coreSession = await StdioMcpSession.StartStateless20260728Async(
            serverDllPath, ["--profile", "core"], cts.Token);

        var coreToolsRaw = await coreSession.ListToolsRawAsync(cts.Token);
        using (var coreToolsDoc = JsonDocument.Parse(coreToolsRaw))
        {
            Assert.Equal("private", coreToolsDoc.RootElement.GetProperty("cacheScope").GetString());
            Assert.True(coreToolsDoc.RootElement.GetProperty("ttlMs").GetInt64() > 0);
            Assert.Equal(24, coreToolsDoc.RootElement.GetProperty("tools").GetArrayLength());
        }
    }

    [Fact]
    public void PayloadMeasurer_MeasureWireBreakdown_ReconcilesStructuredAndResourceLinkComponents()
    {
        var measurer = new PayloadEfficiencyMeasurer(Counter);
        const string text = """{"kind":"type.list","version":"2.0.0","data":{"types":["A"]}}""";
        const string link = """{"type":"resource_link","uri":"sherlock://assembly/%2Flib.dll/type/A","name":"A"}""";
        var wire = JsonSerializer.Serialize(new
        {
            content = new object[]
            {
                new { type = "text", text },
                JsonElement.Parse(link)
            },
            structuredContent = JsonElement.Parse(text)
        });

        var breakdown = measurer.MeasureWireBreakdown(text, text, link, 1, wire);

        Assert.True(breakdown.HasStructuredContent);
        Assert.Equal(1, breakdown.ResourceLinkCount);
        Assert.Equal(breakdown.ContentText, breakdown.StructuredContent);
        Assert.Equal(Counter.Measure(link), breakdown.ResourceLinks);
        Assert.True(breakdown.WireToContentTextBytesRatio > 2.5);
        Assert.Equal(
            breakdown.FullWireResult,
            breakdown.ContentText + breakdown.StructuredContent + breakdown.ResourceLinks + breakdown.EscapingAndWrapperOverhead);
    }

    [Theory]
    [InlineData(14_709, 10_876, 15_869, 12_036, "full")] // Compact full (< 18k upfront): keep full despite >= 25% core reduction
    [InlineData(22_099, 17_266, 23_619, 18_786, "full")] // Heavy full (>= 18k) but < 25% reduction: keep full and trim first
    [InlineData(20_000, 14_000, 21_200, 15_200, "core")] // Heavy full (>= 18k) and >= 25% & >= 3k reduction: switch to core
    public void ProfileRecommendationAnalyzer_AppliesUpfrontBudgetAndSavingsRule(
        int fullToolsCl100k,
        int coreToolsCl100k,
        int fullUpfrontCl100k,
        int coreUpfrontCl100k,
        string expectedProfile)
    {
        var discovery = CreateSyntheticDiscovery(fullToolsCl100k, coreToolsCl100k, fullUpfrontCl100k, coreUpfrontCl100k);
        const string compactedToolsJson = """
            {"tools":[{"name":"get_type_info","inputSchema":{"type":"object","properties":{"assemblyPath":{"type":"string","description":"Assembly file path"}}},"outputSchema":{"type":"object","properties":{"kind":{"type":"string"},"version":{"type":"string"},"data":{"type":"object","properties":{"fullName":{"type":"string"}}}},"required":["kind","version","data"]}}]}
            """;

        var recommendation = new ProfileRecommendationAnalyzer(Counter).Analyze(discovery, compactedToolsJson);

        Assert.Equal(expectedProfile, recommendation.RecommendedDefaultProfile);
        Assert.DoesNotContain("~0 additional", recommendation.Headline);
        Assert.Contains(recommendation.SchemaTrimOpportunities, o => o.RiskLevel == "High" && o.Area.Contains("post-compaction", StringComparison.Ordinal));
        Assert.NotEmpty(recommendation.Rationale);
        Assert.NotEmpty(recommendation.OpenTradeoffs);
    }

    [Fact]
    public void ProfileRecommendationAnalyzer_DetectsUncompactedOutputSchemaEvenWhenDefsPresent()
    {
        var discovery = CreateSyntheticDiscovery(22_099, 17_266, 23_619, 18_786);
        const string uncompactedWithDefsJson = """
            {"tools":[{"name":"get_type_info","inputSchema":{"type":"object","properties":{}},"outputSchema":{"type":"object","$defs":{"TypeRef":{"type":"object"}},"properties":{"kind":{"type":"string"},"version":{"type":"string"},"data":{"type":"object","properties":{"fullName":{"type":"string"}},"required":["fullName"]}},"required":["kind","version","data"]}}]}
            """;

        var recommendation = new ProfileRecommendationAnalyzer(Counter).Analyze(discovery, uncompactedWithDefsJson);

        Assert.Contains(recommendation.SchemaTrimOpportunities, o => o.RiskLevel == "Medium" && o.Area.Contains("outputSchema verbosity", StringComparison.Ordinal));
    }

    [Fact]
    public void WorkflowMeasurer_NormalizeCanonicalText_ReplacesPlainAndJsonEscapedPathsAndHandles()
    {
        const string tempLeft = @"C:\temp\guid-123\Acme.Platform.v1.dll";
        const string handle = "asm_deadbeefcafe";
        var payload = JsonSerializer.Serialize(new
        {
            left = tempLeft,
            handle,
            nested = JsonSerializer.Serialize(new { path = tempLeft })
        });

        var normalized = WorkflowComparisonMeasurer.NormalizeCanonicalText(
            payload,
            [
                (tempLeft, WorkflowComparisonMeasurer.CanonicalApiDiffLeftPath),
                (handle, WorkflowComparisonMeasurer.CanonicalHandle)
            ]);

        Assert.DoesNotContain("guid-123", normalized, StringComparison.Ordinal);
        Assert.DoesNotContain(handle, normalized, StringComparison.Ordinal);
        Assert.Contains(WorkflowComparisonMeasurer.CanonicalApiDiffLeftPath, normalized, StringComparison.Ordinal);
        Assert.Contains(WorkflowComparisonMeasurer.CanonicalHandle, normalized, StringComparison.Ordinal);
    }

    [Fact]
    public void WorkflowMeasurer_ComputeBreakEven_CalculatesExactToolsListAndUpfrontBreakEvenCalls()
    {
        static TokenMetrics M(int cl100k, int o200k) => new(cl100k * 4, cl100k * 4, 1, cl100k, o200k);

        var discovery = CreateSyntheticDiscovery(
            fullToolsCl100k: 14_709,
            coreToolsCl100k: 10_876,
            fullUpfrontCl100k: 15_869,
            coreUpfrontCl100k: 12_036);

        var wf1Baseline = new WorkflowComparisonReport.NaiveBaselineSummary("Baseline 1", [], M(7_000, 7_400));
        var wf1CoreCalls = M(1_000, 1_000); // savings = 6,000 cl100k / 2 calls = 3,000/call -> core: toolsList ceil(10876/3000)=4, upfront ceil(12036/3000)=5
        var wf1FullCalls = M(500, 500);     // savings = 6,500 cl100k / 1 call = 6,500/call -> full: toolsList ceil(14709/6500)=3, upfront ceil(15869/6500)=3
        var wf1Core = CreateSyntheticProfileRun("core", 2, discovery.CoreProfile, wf1CoreCalls, wf1Baseline);
        var wf1Full = CreateSyntheticProfileRun("full", 1, discovery.FullProfile, wf1FullCalls, wf1Baseline);
        var wf1 = new WorkflowComparisonReport.WorkflowComparison("wf-1", "Small Upgrade", "T1", "D1", wf1Core, wf1Full, wf1Baseline);

        var wf2Baseline = new WorkflowComparisonReport.NaiveBaselineSummary("Baseline 2", [], M(500, 500));
        var wf2CoreCalls = M(800, 800); // negative savings -> break-even is null ("never")
        var wf2Core = CreateSyntheticProfileRun("core", 1, discovery.CoreProfile, wf2CoreCalls, wf2Baseline);
        var wf2Full = CreateSyntheticProfileRun("full", 1, discovery.FullProfile, wf2CoreCalls, wf2Baseline);
        var wf2 = new WorkflowComparisonReport.WorkflowComparison("wf-2", "Negative Control", "T2", "D2", wf2Core, wf2Full, wf2Baseline);

        var combined = new WorkflowComparisonReport.CombinedWorkflowSessionSummary(
            WorkflowCount: 2,
            TotalCallCount: 3,
            NaiveBaselineTotal: wf1Baseline.Total + wf2Baseline.Total,
            CoreCallsTotal: wf1CoreCalls + wf2CoreCalls,
            FullCallsTotal: wf1FullCalls + wf2CoreCalls,
            CoreCumulativeIncludingToolsList: discovery.CoreProfile.ToolsListWireResult + wf1CoreCalls + wf2CoreCalls,
            FullCumulativeIncludingToolsList: discovery.FullProfile.ToolsListWireResult + wf1FullCalls + wf2CoreCalls,
            CoreCumulativeIncludingUpfront: discovery.CoreProfile.TotalUpfrontWireResult + wf1CoreCalls + wf2CoreCalls,
            FullCumulativeIncludingUpfront: discovery.FullProfile.TotalUpfrontWireResult + wf1FullCalls + wf2CoreCalls,
            CoreNetIncludingToolsListCl100kSavingsPct: -69.0,
            FullNetIncludingToolsListCl100kSavingsPct: -120.1,
            CoreNetIncludingUpfrontCl100kSavingsPct: -84.5,
            FullNetIncludingUpfrontCl100kSavingsPct: -135.6,
            CoreNetIncludingUpfrontO200kSavingsPct: -75.1,
            FullNetIncludingUpfrontO200kSavingsPct: -123.7,
            CoreBreakEvenWorkflowNumberCl100k: null,
            FullBreakEvenWorkflowNumberCl100k: null);

        var summary = WorkflowComparisonMeasurer.ComputeBreakEven(discovery, [wf1, wf2], combined);

        var row1 = Assert.Single(summary.Scenarios, r => r.Name.Contains("Small Upgrade", StringComparison.Ordinal));
        Assert.Equal(3_000.0, row1.MeanSavingsPerCallCl100k);
        Assert.Equal(3_200.0, row1.MeanSavingsPerCallO200k);
        Assert.Equal(4, row1.CoreBreakEvenCallsToolsListCl100k);
        Assert.Equal(3, row1.FullBreakEvenCallsToolsListCl100k);
        Assert.Equal(5, row1.CoreBreakEvenCallsUpfrontCl100k);
        Assert.Equal(3, row1.FullBreakEvenCallsUpfrontCl100k);
        Assert.Equal(3, row1.CoreBreakEvenWorkflowRunsCl100k);
        Assert.Equal(3, row1.FullBreakEvenWorkflowRunsCl100k);

        var row2 = Assert.Single(summary.Scenarios, r => r.Name.Contains("Negative Control", StringComparison.Ordinal));
        Assert.Null(row2.CoreBreakEvenCallsToolsListCl100k);
        Assert.Null(row2.FullBreakEvenCallsToolsListCl100k);
        Assert.Null(row2.CoreBreakEvenCallsUpfrontCl100k);
        Assert.Null(row2.FullBreakEvenCallsUpfrontCl100k);
        Assert.Null(row2.CoreBreakEvenWorkflowRunsCl100k);
        Assert.Null(row2.FullBreakEvenWorkflowRunsCl100k);

        var combinedRow = Assert.Single(summary.Scenarios, r => r.Kind == "combined-session");
        Assert.Equal(3, combinedRow.CallsPerUnit);
        Assert.Equal(5_700, combinedRow.UnitPayloadSavings.Cl100kTokens);
        Assert.Equal(1_900.0, combinedRow.MeanSavingsPerCallCl100k);
        Assert.Equal(6, combinedRow.CoreBreakEvenCallsToolsListCl100k);
        Assert.Equal(5, combinedRow.FullBreakEvenCallsToolsListCl100k); // full: 6,200 / 2 calls = 3,100/call -> ceil(14709/3100) = 5
    }

    [Fact]
    public async Task WorkflowMeasurer_MeasureAsync_ExecutesAllThreeWorkflowsDeterministicallyAcrossCoreAndFull()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var corpus1 = new CorpusLocator();
        using var corpus2 = new CorpusLocator();

        var discovery = await new DiscoveryFootprintMeasurer(Counter).MeasureAsync(corpus1, cts.Token);
        var payload = await new PayloadEfficiencyMeasurer(Counter).MeasureAsync(corpus1, cts.Token);

        var measurer = new WorkflowComparisonMeasurer(Counter);
        var run1 = await measurer.MeasureAsync(corpus1, discovery, payload, cts.Token);
        var run2 = await measurer.MeasureAsync(corpus2, discovery, payload, cts.Token);

        var json1 = JsonSerializer.Serialize(run1, ReportWriter.JsonOptions);
        var json2 = JsonSerializer.Serialize(run2, ReportWriter.JsonOptions);
        Assert.Equal(json1, json2);

        Assert.Equal(
            ["breaking-upgrade", "unfamiliar-nuget-type", "trace-callers-and-source"],
            run1.Workflows.Select(w => w.Id).ToArray());

        Assert.Equal(["compare_api_surface", "decompile_member"], run1.Workflows[0].Core.Steps.Select(s => s.ToolName).ToArray());
        Assert.Equal(
            ["open_assembly", "get_type_info", "get_type_members", "get_xml_docs_for_member", "decompile_member"],
            run1.Workflows[1].Core.Steps.Select(s => s.ToolName).ToArray());
        Assert.Equal(
            ["open_assembly", "find_references_to", "get_member_source"],
            run1.Workflows[2].Core.Steps.Select(s => s.ToolName).ToArray());

        foreach (var wf in run1.Workflows)
        {
            Assert.NotEmpty(wf.NaiveBaseline.Components);
            Assert.True(wf.NaiveBaseline.Total.Cl100kTokens > 0);
            Assert.True(wf.NaiveBaseline.Total.O200kTokens > 0);

            foreach (var profileRun in new[] { wf.Core, wf.Full })
            {
                Assert.Equal(profileRun.Steps.Count, profileRun.CallCount);
                Assert.Equal(profileRun.CallsTotal, profileRun.CallsArguments + profileRun.CallsResponses);
                Assert.Equal(profileRun.CumulativeIncludingToolsList, profileRun.UpfrontToolsList + profileRun.CallsTotal);
                Assert.Equal(profileRun.CumulativeIncludingUpfront, profileRun.UpfrontDiscovery + profileRun.CallsTotal);
                Assert.Equal(profileRun.CallsOnlySavingsVsBaseline, wf.NaiveBaseline.Total - profileRun.CallsTotal);
                Assert.Equal(profileRun.NetSavingsIncludingToolsList, wf.NaiveBaseline.Total - profileRun.CumulativeIncludingToolsList);
                Assert.Equal(profileRun.NetSavingsIncludingUpfront, wf.NaiveBaseline.Total - profileRun.CumulativeIncludingUpfront);
                Assert.True(profileRun.CallsOnlyCl100kSavingsPct > 80.0);
                Assert.Equal(profileRun.CallsTotal, profileRun.Steps[^1].CumulativeCallsTotal);
                Assert.Equal(profileRun.CumulativeIncludingUpfront, profileRun.Steps[^1].CumulativeIncludingUpfront);

                for (var i = 0; i < profileRun.Steps.Count; i++)
                {
                    var step = profileRun.Steps[i];
                    Assert.Equal(i + 1, step.StepNumber);
                    Assert.Equal(step.StepTotal, step.Arguments + step.Response);
                    Assert.True(step.Arguments.Cl100kTokens > 0);
                    Assert.True(step.Response.Cl100kTokens > 0);
                }
            }

            Assert.True(wf.Core.CumulativeIncludingUpfront.Cl100kTokens < wf.Full.CumulativeIncludingUpfront.Cl100kTokens);
            Assert.True(wf.Core.CumulativeIncludingUpfront.O200kTokens < wf.Full.CumulativeIncludingUpfront.O200kTokens);
        }

        // Workflows 2 and 3 pay back the entire upfront discovery tax in a single run for both profiles.
        Assert.True(run1.Workflows[1].Core.BreaksEvenVsUpfrontInSingleRunCl100k);
        Assert.True(run1.Workflows[1].Full.BreaksEvenVsUpfrontInSingleRunCl100k);
        Assert.True(run1.Workflows[2].Core.BreaksEvenVsUpfrontInSingleRunCl100k);
        Assert.True(run1.Workflows[2].Full.BreaksEvenVsUpfrontInSingleRunCl100k);

        // Combined 3-workflow session (10 calls) achieves strong net ROI even including full upfront discovery.
        Assert.Equal(3, run1.CombinedSession.WorkflowCount);
        Assert.Equal(10, run1.CombinedSession.TotalCallCount);
        Assert.True(run1.CombinedSession.CoreNetIncludingUpfrontCl100kSavingsPct > 85.0);
        Assert.True(run1.CombinedSession.FullNetIncludingUpfrontCl100kSavingsPct > 85.0);
        Assert.Equal(2, run1.CombinedSession.CoreBreakEvenWorkflowNumberCl100k);
        Assert.Equal(2, run1.CombinedSession.FullBreakEvenWorkflowNumberCl100k);

        // Break-even table covers all 3 workflows + combined session + 5 representative single-call rows.
        Assert.Equal(9, run1.BreakEven.Scenarios.Count);
        Assert.All(run1.BreakEven.Scenarios, row =>
        {
            Assert.True(row.CoreBreakEvenCallsToolsListCl100k >= 1);
            Assert.True(row.FullBreakEvenCallsToolsListCl100k >= row.CoreBreakEvenCallsToolsListCl100k);
            Assert.True(row.CoreBreakEvenCallsUpfrontCl100k >= row.CoreBreakEvenCallsToolsListCl100k);
            Assert.True(row.FullBreakEvenCallsUpfrontCl100k >= row.CoreBreakEvenCallsUpfrontCl100k);
        });
    }

    private static WorkflowComparisonReport.ProfileWorkflowRun CreateSyntheticProfileRun(
        string profile,
        int callCount,
        DiscoveryFootprintReport.ProfileDiscoveryMetrics profileMetrics,
        TokenMetrics callsTotal,
        WorkflowComparisonReport.NaiveBaselineSummary baseline)
    {
        var cumTools = profileMetrics.ToolsListWireResult + callsTotal;
        var cumUpfront = profileMetrics.TotalUpfrontWireResult + callsTotal;
        var callsSavings = baseline.Total - callsTotal;
        var netTools = baseline.Total - cumTools;
        var netUpfront = baseline.Total - cumUpfront;
        return new WorkflowComparisonReport.ProfileWorkflowRun(
            Profile: profile,
            CallCount: callCount,
            UpfrontToolsList: profileMetrics.ToolsListWireResult,
            UpfrontDiscovery: profileMetrics.TotalUpfrontWireResult,
            CallsArguments: TokenMetrics.Zero,
            CallsResponses: callsTotal,
            CallsTotal: callsTotal,
            CumulativeIncludingToolsList: cumTools,
            CumulativeIncludingUpfront: cumUpfront,
            CallsOnlySavingsVsBaseline: callsSavings,
            NetSavingsIncludingToolsList: netTools,
            NetSavingsIncludingUpfront: netUpfront,
            CallsOnlyCl100kSavingsPct: 0,
            CallsOnlyO200kSavingsPct: 0,
            NetIncludingToolsListCl100kSavingsPct: 0,
            NetIncludingToolsListO200kSavingsPct: 0,
            NetIncludingUpfrontCl100kSavingsPct: 0,
            NetIncludingUpfrontO200kSavingsPct: 0,
            BreaksEvenVsToolsListInSingleRunCl100k: netTools.Cl100kTokens >= 0,
            BreaksEvenVsUpfrontInSingleRunCl100k: netUpfront.Cl100kTokens >= 0,
            BreaksEvenVsToolsListInSingleRunO200k: netTools.O200kTokens >= 0,
            BreaksEvenVsUpfrontInSingleRunO200k: netUpfront.O200kTokens >= 0,
            Steps: []);
    }

    private static DiscoveryFootprintReport CreateSyntheticDiscovery(
        int fullToolsCl100k,
        int coreToolsCl100k,
        int fullUpfrontCl100k,
        int coreUpfrontCl100k)
    {
        static TokenMetrics M(int cl100k) => new(cl100k * 4, cl100k * 4, 1, cl100k, cl100k);

        var outputMetrics = M(4_600);
        var fullFieldTotals = new DiscoveryFootprintReport.ToolFieldTotals(
            M(200), M(1_600), M(6_500), outputMetrics, M(900), M(200), M(400),
            ToolsWithOutputSchema: 22,
            OutputSchemaShareOfToolsListCl100kPct: Math.Round(outputMetrics.Cl100kTokens * 100.0 / fullToolsCl100k, 1),
            OutputSchemaShareOfToolsListO200kPct: Math.Round(outputMetrics.O200kTokens * 100.0 / fullToolsCl100k, 1));
        var coreFieldTotals = new DiscoveryFootprintReport.ToolFieldTotals(
            M(130), M(1_100), M(3_900), outputMetrics, M(580), M(130), M(260),
            ToolsWithOutputSchema: 22,
            OutputSchemaShareOfToolsListCl100kPct: Math.Round(outputMetrics.Cl100kTokens * 100.0 / coreToolsCl100k, 1),
            OutputSchemaShareOfToolsListO200kPct: Math.Round(outputMetrics.O200kTokens * 100.0 / coreToolsCl100k, 1));

        var loaderTools = new[]
        {
            new DiscoveryFootprintReport.ToolEntryMetrics("load_tools", null, true, false, M(196), M(4), M(106), M(44), TokenMetrics.Zero, M(24), M(4)),
            new DiscoveryFootprintReport.ToolEntryMetrics("invoke_tool", null, true, false, M(150), M(4), M(37), M(79), TokenMetrics.Zero, M(24), M(4))
        };

        var fullProfile = new DiscoveryFootprintReport.ProfileDiscoveryMetrics("full", 40, M(fullToolsCl100k), M(fullUpfrontCl100k), fullFieldTotals, []);
        var coreProfile = new DiscoveryFootprintReport.ProfileDiscoveryMetrics("core", 24, M(coreToolsCl100k), M(coreUpfrontCl100k), coreFieldTotals, loaderTools);
        var savings = M(fullToolsCl100k - coreToolsCl100k);
        var reductionPct = Math.Round((fullToolsCl100k - coreToolsCl100k) * 100.0 / fullToolsCl100k, 1);

        return new DiscoveryFootprintReport(
            Initialize: new DiscoveryFootprintReport.InitializeBreakdown(M(560), M(440), M(20), M(30), "2026-07-28", "Sherlock", "4.0.1"),
            PromptsList: M(340),
            PromptCount: 3,
            ResourceTemplatesList: M(260),
            ResourceTemplateCount: 3,
            FullProfile: fullProfile,
            CoreProfile: coreProfile,
            CoreVsFullSavings: savings,
            CoreVsFullCl100kReductionPct: reductionPct,
            CoreVsFullO200kReductionPct: reductionPct,
            OnDemandGroups: [new DiscoveryFootprintReport.GroupLoadDelta("frameworks", "Framework patterns", 4, ["find_endpoints"], M(1_300), M(1_350), M(coreToolsCl100k + 1_370), M(1_370), true)],
            TopDescriptionOutliers: [],
            TopInputSchemaOutliers: [],
            TopOutputSchemaOutliers: [new DiscoveryFootprintReport.FieldOutlier("get_type_members", true, null, M(535), 11.6)],
            Equivalence: new DiscoveryFootprintReport.RelatableEquivalence("src/runtime/MemberAnalysisService.cs", 844, M(7_784), 9.22, 9.51, fullUpfrontCl100k / 9, coreUpfrontCl100k / 9, fullUpfrontCl100k / 9, coreUpfrontCl100k / 9, "MemberAnalysisService", 1_131, M(9_196), 1.7, 1.3));
    }
}

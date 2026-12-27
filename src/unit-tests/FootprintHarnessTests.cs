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
            Recommendation: recommendation);

        var json1 = ReportWriter.ToJson(report);
        var json2 = ReportWriter.ToJson(report);
        Assert.Equal(json1, json2);

        using var parsed = JsonDocument.Parse(json1);
        Assert.Equal("1.0.0", parsed.RootElement.GetProperty("schemaVersion").GetString());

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

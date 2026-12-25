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

        var recommendation = new ProfileRecommendationAnalyzer(Counter).Analyze(discovery, fullRaw1);
        Assert.Contains(recommendation.RecommendedDefaultProfile, new[] { "full", "core" });
        Assert.NotEmpty(recommendation.SchemaTrimOpportunities);

        var payload = await new PayloadEfficiencyMeasurer(Counter).MeasureAsync(corpus, cts.Token);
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
        Assert.Contains("### Per-Field Token Breakdown of `tools/list`", markdown);
        Assert.Contains("### On-Demand Tool Groups", markdown);
        Assert.Contains("### Assembly Handles", markdown);
        Assert.Contains("### API Surface Diff", markdown);
        Assert.Contains("## 4. Default Profile Recommendation", markdown);
    }
}

using Sherlock.MCP.Footprint;
using Sherlock.MCP.Footprint.Models;

namespace Sherlock.MCP.Tests;

public class FootprintBudgetTests
{
    private static readonly TokenCounter Counter = new();

    [Fact]
    public async Task UpfrontFootprint_StaysWithinDocumentedBudgets()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var serverDllPath = CorpusLocator.ResolveServerDllPath();
        var baselinePath = CorpusLocator.TryFindDefaultBaselinePath();
        var baseline = baselinePath is not null
            ? FootprintBudgetEvaluator.LoadBaseline(baselinePath)
            : null;

        var snapshot = await new DiscoveryFootprintMeasurer(Counter)
            .MeasureUpfrontAsync(serverDllPath, cts.Token);

        var result = FootprintBudgetEvaluator.Evaluate(
            snapshot,
            FootprintBudget.Default,
            baseline,
            baselinePath);

        Assert.Equal(5, result.Checks.Count);
        Assert.True(result.Passed, FootprintBudgetEvaluator.FormatFailureMessage(result));
    }

    [Fact]
    public void CheckedInBaseline_LoadsAndPassesDefaultBudget()
    {
        var baselinePath = CorpusLocator.TryFindDefaultBaselinePath();
        Assert.NotNull(baselinePath);

        var baseline = FootprintBudgetEvaluator.LoadBaseline(baselinePath);

        Assert.Equal(40, baseline.FullProfile.ToolCount);
        Assert.Equal(24, baseline.CoreProfile.ToolCount);
        Assert.Equal(42, baseline.AllDistinctTools.Count);

        var result = FootprintBudgetEvaluator.Evaluate(baseline, FootprintBudget.Default, baseline, baselinePath);
        Assert.True(result.Passed, FootprintBudgetEvaluator.FormatFailureMessage(result));
        Assert.Empty(result.ToolDeltas);

        var report = FootprintBudgetEvaluator.FormatReport(result);
        Assert.Contains("Result: PASS", report);
        Assert.Contains("no token or byte changes across all tools", report);
    }

    [Fact]
    public void Evaluate_ExceedingFullAndCoreToolsList_ReportsExactSurfacesDeltasAndGrowingTools()
    {
        var baselineTool = CreateTool("get_type_members", isCore: true, descCl100k: 80, inputCl100k: 380, outputCl100k: 520);
        var baseline = CreateSnapshot(
            fullToolsWire: M(14_709, 15_453, 68_334),
            coreToolsWire: M(10_876, 11_481, 49_969),
            instructions: M(439, 443, 2_067),
            fullTools: [baselineTool],
            coreTools: [baselineTool]);

        var grownTool = CreateTool("get_type_members", isCore: true, descCl100k: 85, inputCl100k: 490, outputCl100k: 550);
        var addedTool = CreateTool("inspect_custom_thing", isCore: false, descCl100k: 45, inputCl100k: 210, outputCl100k: 0);
        var actual = CreateSnapshot(
            fullToolsWire: M(16_350, 17_120, 76_000),
            coreToolsWire: M(12_080, 12_750, 55_900),
            instructions: M(439, 443, 2_067),
            fullTools: [grownTool, addedTool],
            coreTools: [grownTool]);

        var result = FootprintBudgetEvaluator.Evaluate(actual, FootprintBudget.Default, baseline, "src/docs/context-footprint.json");

        Assert.False(result.Passed);
        Assert.Contains(result.Violations, v =>
            v.Target == "tools/list (full)" && v.Field == "wireResult" && v.Metric == "cl100k_base"
            && v.OverCeilingDelta == 150 && v.BaselineDelta == 1_641);
        Assert.Contains(result.Violations, v =>
            v.Target == "tools/list (full)" && v.Field == "wireResult" && v.Metric == "o200k_base"
            && v.OverCeilingDelta == 120 && v.BaselineDelta == 1_667);
        Assert.Contains(result.Violations, v =>
            v.Target == "tools/list (full)" && v.Field == "wireResult" && v.Metric == "utf8Bytes"
            && v.OverCeilingDelta == 500 && v.BaselineDelta == 7_666);
        Assert.Contains(result.Violations, v =>
            v.Target == "tools/list (core)" && v.Field == "wireResult" && v.Metric == "cl100k_base"
            && v.OverCeilingDelta == 80 && v.BaselineDelta == 1_204);
        Assert.Contains(result.Violations, v =>
            v.Target == "tools/list (core)" && v.Field == "wireResult" && v.Metric == "o200k_base"
            && v.OverCeilingDelta == 50 && v.BaselineDelta == 1_269);

        var message = FootprintBudgetEvaluator.FormatFailureMessage(result);
        Assert.Contains("tools/list (full) [wireResult] cl100k_base: 16,350 > ceiling 16,200 (+150 over ceiling; baseline 14,709, +1,641 vs baseline)", message);
        Assert.Contains("tools/list (core) [wireResult] cl100k_base: 12,080 > ceiling 12,000 (+80 over ceiling; baseline 10,876, +1,204 vs baseline)", message);
        Assert.Contains("Tools that grew vs checked-in baseline:", message);
        Assert.Contains("inspect_custom_thing (added)", message);
        Assert.Contains("get_type_members (changed)", message);
        Assert.Contains("inputSchema +110/+110 tok", message);
    }

    [Fact]
    public void Evaluate_ExceedingServerInstructions_ReportsInstructionsFieldAndTokenDelta()
    {
        var tool = CreateTool("get_type_info", isCore: true, descCl100k: 40, inputCl100k: 120, outputCl100k: 280);
        var baseline = CreateSnapshot(
            fullToolsWire: M(14_709, 15_453, 68_334),
            coreToolsWire: M(10_876, 11_481, 49_969),
            instructions: M(439, 443, 2_067),
            fullTools: [tool],
            coreTools: [tool]);

        var actual = CreateSnapshot(
            fullToolsWire: M(14_709, 15_453, 68_334),
            coreToolsWire: M(10_876, 11_481, 49_969),
            instructions: M(525, 530, 2_510),
            fullTools: [tool],
            coreTools: [tool]);

        var result = FootprintBudgetEvaluator.Evaluate(actual, FootprintBudget.Default, baseline);

        Assert.False(result.Passed);
        Assert.Equal(3, result.Violations.Count);
        Assert.Contains(result.Violations, v =>
            v.Target == "initialize.instructions" && v.Field == "instructions" && v.Metric == "cl100k_base"
            && v.OverCeilingDelta == 25 && v.BaselineDelta == 86);

        var message = FootprintBudgetEvaluator.FormatFailureMessage(result);
        Assert.Contains("initialize.instructions [instructions] cl100k_base: 525 > ceiling 500 (+25 over ceiling; baseline 439, +86 vs baseline)", message);
        Assert.Contains("initialize.instructions [instructions] o200k_base: 530 > ceiling 510 (+20 over ceiling; baseline 443, +87 vs baseline)", message);
        Assert.Contains("initialize.instructions [instructions] utf8Bytes: 2,510 > ceiling 2,400 (+110 over ceiling; baseline 2,067, +443 vs baseline)", message);
    }

    [Fact]
    public void Evaluate_ExceedingSingleToolDescriptionAndOutputSchema_ReportsExactOffendingToolsAndFields()
    {
        var baseLoadTools = CreateTool("load_tools", isCore: true, descCl100k: 106, inputCl100k: 44, outputCl100k: 0);
        var baseMembers = CreateTool("get_type_members", isCore: true, descCl100k: 81, inputCl100k: 389, outputCl100k: 535);
        var baseline = CreateSnapshot(
            fullToolsWire: M(14_709, 15_453, 68_334),
            coreToolsWire: M(10_876, 11_481, 49_969),
            instructions: M(439, 443, 2_067),
            fullTools: [baseMembers],
            coreTools: [baseLoadTools, baseMembers]);

        var bloatedLoadTools = new DiscoveryFootprintReport.ToolEntryMetrics(
            Name: "load_tools",
            Group: null,
            IsCore: true,
            HasOutputSchema: false,
            TotalJson: M(240, 245, 1_000),
            NameField: M(4, 4, 12),
            DescriptionField: M(135, 140, 440),
            InputSchemaField: M(44, 44, 200),
            OutputSchemaField: TokenMetrics.Zero,
            AnnotationsField: M(24, 24, 90),
            TitleAndMetaField: M(4, 4, 12));

        var bloatedMembers = new DiscoveryFootprintReport.ToolEntryMetrics(
            Name: "get_type_members",
            Group: null,
            IsCore: true,
            HasOutputSchema: true,
            TotalJson: M(1_250, 1_310, 5_600),
            NameField: M(4, 4, 18),
            DescriptionField: M(95, 96, 490), // breaches utf8Bytes ceiling (460) while under token ceilings
            InputSchemaField: M(389, 409, 1_875),
            OutputSchemaField: M(640, 680, 2_820), // breaches cl100k (600), o200k (660), and bytes (2,700)
            AnnotationsField: M(24, 24, 94),
            TitleAndMetaField: M(4, 4, 18));

        var actual = CreateSnapshot(
            fullToolsWire: M(14_900, 15_650, 69_000),
            coreToolsWire: M(11_100, 11_700, 51_000),
            instructions: M(439, 443, 2_067),
            fullTools: [bloatedMembers],
            coreTools: [bloatedLoadTools, bloatedMembers]);

        var result = FootprintBudgetEvaluator.Evaluate(actual, FootprintBudget.Default, baseline);

        Assert.False(result.Passed);
        Assert.Contains(result.Violations, v =>
            v.Target == "tool 'load_tools'" && v.Field == "description" && v.Metric == "cl100k_base"
            && v.OverCeilingDelta == 15 && v.BaselineDelta == 29);
        Assert.Contains(result.Violations, v =>
            v.Target == "tool 'get_type_members'" && v.Field == "description" && v.Metric == "utf8Bytes"
            && v.OverCeilingDelta == 30);
        Assert.Contains(result.Violations, v =>
            v.Target == "tool 'get_type_members'" && v.Field == "outputSchema" && v.Metric == "cl100k_base"
            && v.OverCeilingDelta == 40 && v.BaselineDelta == 105);
        Assert.Contains(result.Violations, v =>
            v.Target == "tool 'get_type_members'" && v.Field == "outputSchema" && v.Metric == "o200k_base"
            && v.OverCeilingDelta == 20 && v.BaselineDelta == 145);

        var message = FootprintBudgetEvaluator.FormatFailureMessage(result);
        Assert.Contains("tool 'load_tools' [description] cl100k_base: 135 > ceiling 120 (+15 over ceiling; baseline 106, +29 vs baseline)", message);
        Assert.Contains("tool 'get_type_members' [description] utf8Bytes: 490 > ceiling 460 (+30 over ceiling", message);
        Assert.Contains("tool 'get_type_members' [outputSchema] cl100k_base: 640 > ceiling 600 (+40 over ceiling; baseline 535, +105 vs baseline)", message);
    }

    [Fact]
    public void Evaluate_ByteOnlyDescriptionBreach_SelectsOffendingToolInSummaryRow()
    {
        var loadTools = new DiscoveryFootprintReport.ToolEntryMetrics(
            Name: "load_tools",
            Group: null,
            IsCore: true,
            HasOutputSchema: false,
            TotalJson: M(196, 198, 700),
            NameField: M(4, 4, 12),
            DescriptionField: M(106, 107, 351),
            InputSchemaField: M(44, 44, 200),
            OutputSchemaField: TokenMetrics.Zero,
            AnnotationsField: M(24, 24, 90),
            TitleAndMetaField: M(4, 4, 12));

        var byteBreachingTool = new DiscoveryFootprintReport.ToolEntryMetrics(
            Name: "get_type_members",
            Group: null,
            IsCore: true,
            HasOutputSchema: false,
            TotalJson: M(500, 510, 2_100),
            NameField: M(4, 4, 18),
            DescriptionField: M(95, 96, 480), // under token ceilings, exceeds 460 B ceiling
            InputSchemaField: M(350, 360, 1_400),
            OutputSchemaField: TokenMetrics.Zero,
            AnnotationsField: M(24, 24, 94),
            TitleAndMetaField: M(4, 4, 18));

        var actual = CreateSnapshot(
            fullToolsWire: M(14_709, 15_453, 68_334),
            coreToolsWire: M(10_876, 11_481, 49_969),
            instructions: M(439, 443, 2_067),
            fullTools: [byteBreachingTool],
            coreTools: [loadTools, byteBreachingTool]);

        var result = FootprintBudgetEvaluator.Evaluate(actual, FootprintBudget.Default);

        Assert.False(result.Passed);
        var descCheck = Assert.Single(result.Checks, c => c.Surface == "max tool description");
        Assert.False(descCheck.Passed);
        Assert.Equal("get_type_members", descCheck.SubjectName);
        Assert.Equal(480, descCheck.Actual.Utf8Bytes);
    }

    [Fact]
    public void Evaluate_PromotingToolToCore_SurfacesCoreProfileDeltaAndFailureCause()
    {
        var promotedTool = CreateTool("find_endpoints", isCore: false, descCl100k: 30, inputCl100k: 260, outputCl100k: 0);
        var coreTool = CreateTool("open_assembly", isCore: true, descCl100k: 30, inputCl100k: 80, outputCl100k: 90);

        var baseline = CreateSnapshot(
            fullToolsWire: M(14_709, 15_453, 68_334),
            coreToolsWire: M(10_876, 11_481, 49_969),
            instructions: M(439, 443, 2_067),
            fullTools: [coreTool, promotedTool],
            coreTools: [coreTool]);

        var promotedInActual = promotedTool with { IsCore = true, Group = null };
        var actual = CreateSnapshot(
            fullToolsWire: M(14_709, 15_453, 68_334),
            coreToolsWire: M(12_150, 12_800, 56_000),
            instructions: M(439, 443, 2_067),
            fullTools: [coreTool, promotedInActual],
            coreTools: [coreTool, promotedInActual]);

        var result = FootprintBudgetEvaluator.Evaluate(actual, FootprintBudget.Default, baseline);

        Assert.False(result.Passed);
        var delta = Assert.Single(result.ToolDeltas, d => d.ToolName == "find_endpoints");
        Assert.Equal("promoted to core", delta.ProfileChange);
        Assert.Equal(promotedTool.TotalJson.Cl100kTokens, delta.CoreProfileDelta.Cl100kTokens);

        var failure = FootprintBudgetEvaluator.FormatFailureMessage(result);
        Assert.Contains("Tools that grew vs checked-in baseline:", failure);
        Assert.Contains("find_endpoints (promoted to core): core +", failure);

        var report = FootprintBudgetEvaluator.FormatReport(result);
        Assert.Contains("Per-tool diff vs baseline (1 changed tool(s)):", report);
        Assert.Contains("find_endpoints (promoted to core)", report);
    }

    [Fact]
    public void Evaluate_ByteOnlyFieldDelta_FormatsByteDeltaWithoutZeroTokens()
    {
        var before = CreateTool("open_assembly", isCore: true, descCl100k: 30, inputCl100k: 80, outputCl100k: 90);
        var after = before with
        {
            TotalJson = before.TotalJson with { Utf8Bytes = before.TotalJson.Utf8Bytes + 5 },
            DescriptionField = before.DescriptionField with { Utf8Bytes = before.DescriptionField.Utf8Bytes + 5 }
        };

        var baseline = CreateSnapshot(
            fullToolsWire: M(14_000, 14_500, 65_000),
            coreToolsWire: M(10_000, 10_500, 46_000),
            instructions: M(430, 435, 2_000),
            fullTools: [before],
            coreTools: [before]);

        var actual = CreateSnapshot(
            fullToolsWire: M(14_000, 14_500, 65_005),
            coreToolsWire: M(10_000, 10_500, 46_005),
            instructions: M(430, 435, 2_000),
            fullTools: [after],
            coreTools: [after]);

        var result = FootprintBudgetEvaluator.Evaluate(actual, FootprintBudget.Default, baseline);

        var report = FootprintBudgetEvaluator.FormatReport(result);
        Assert.Contains("[description +5 B]", report);
        Assert.DoesNotContain("0/0 tok", report);
    }

    [Fact]
    public void FormatReport_WithoutBaselineSnapshot_OmitsPerToolDiffEvenIfPathPassed()
    {
        var tool = CreateTool("open_assembly", isCore: true, descCl100k: 30, inputCl100k: 80, outputCl100k: 90);
        var actual = CreateSnapshot(
            fullToolsWire: M(14_000, 14_500, 65_000),
            coreToolsWire: M(10_000, 10_500, 46_000),
            instructions: M(430, 435, 2_000),
            fullTools: [tool],
            coreTools: [tool]);

        var result = FootprintBudgetEvaluator.Evaluate(actual, FootprintBudget.Default, baseline: null, baselinePath: "unused.json");

        Assert.False(result.HasBaseline);
        var report = FootprintBudgetEvaluator.FormatReport(result);
        Assert.DoesNotContain("Per-tool diff vs baseline", report);
    }

    [Fact]
    public void LoadBaseline_IncompleteDiscoveryJson_ThrowsInvalidDataException()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"sherlock-bad-baseline-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempFile, """{"discovery":{}}""");
            Assert.Throws<InvalidDataException>(() => FootprintBudgetEvaluator.LoadBaseline(tempFile));
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void Evaluate_DetectsAddedRemovedAndChangedToolsAgainstBaseline()
    {
        var unchanged = CreateTool("open_assembly", isCore: true, descCl100k: 30, inputCl100k: 80, outputCl100k: 90);
        var removed = CreateTool("old_tool", isCore: false, descCl100k: 25, inputCl100k: 60, outputCl100k: 0);
        var modifiedBefore = CreateTool("search_members", isCore: true, descCl100k: 45, inputCl100k: 150, outputCl100k: 180);

        var modifiedAfter = CreateTool("search_members", isCore: true, descCl100k: 52, inputCl100k: 150, outputCl100k: 180);
        var added = CreateTool("new_tool", isCore: false, descCl100k: 32, inputCl100k: 70, outputCl100k: 0);

        var baseline = CreateSnapshot(
            fullToolsWire: M(14_000, 14_500, 65_000),
            coreToolsWire: M(10_000, 10_500, 46_000),
            instructions: M(430, 435, 2_000),
            fullTools: [unchanged, removed, modifiedBefore],
            coreTools: [unchanged, modifiedBefore]);

        var actual = CreateSnapshot(
            fullToolsWire: M(14_020, 14_520, 65_100),
            coreToolsWire: M(10_007, 10_507, 46_030),
            instructions: M(430, 435, 2_000),
            fullTools: [unchanged, modifiedAfter, added],
            coreTools: [unchanged, modifiedAfter]);

        var result = FootprintBudgetEvaluator.Evaluate(actual, FootprintBudget.Default, baseline, "baseline.json");

        Assert.True(result.Passed);
        Assert.DoesNotContain(result.ToolDeltas, d => d.ToolName == "open_assembly");
        Assert.Contains(result.ToolDeltas, d => d.ToolName == "new_tool" && d.Status == "added" && d.DescriptionDelta.Cl100kTokens == 32);
        Assert.Contains(result.ToolDeltas, d => d.ToolName == "old_tool" && d.Status == "removed" && d.DescriptionDelta.Cl100kTokens == -25);
        Assert.Contains(result.ToolDeltas, d => d.ToolName == "search_members" && d.Status == "changed" && d.DescriptionDelta.Cl100kTokens == 7);

        var report = FootprintBudgetEvaluator.FormatReport(result);
        Assert.Contains("new_tool (added)", report);
        Assert.Contains("search_members (changed)", report);
        Assert.Contains("old_tool (removed)", report);
    }

    private static TokenMetrics M(int cl100k, int o200k, int bytes) =>
        new(Utf8Bytes: bytes, Chars: bytes, Lines: 1, Cl100kTokens: cl100k, O200kTokens: o200k);

    private static DiscoveryFootprintReport.ToolEntryMetrics CreateTool(
        string name,
        bool isCore,
        int descCl100k,
        int inputCl100k,
        int outputCl100k)
    {
        var nameMetrics = M(5, 5, name.Length + 2);
        var descMetrics = M(descCl100k, descCl100k, descCl100k * 4);
        var inputMetrics = M(inputCl100k, inputCl100k, inputCl100k * 4);
        var outputMetrics = outputCl100k > 0 ? M(outputCl100k, outputCl100k, outputCl100k * 4) : TokenMetrics.Zero;
        var annotMetrics = M(24, 24, 94);
        var metaMetrics = M(5, 5, name.Length + 2);
        var total = nameMetrics + descMetrics + inputMetrics + outputMetrics + annotMetrics + metaMetrics;

        return new DiscoveryFootprintReport.ToolEntryMetrics(
            Name: name,
            Group: isCore ? null : "metadata",
            IsCore: isCore,
            HasOutputSchema: outputCl100k > 0,
            TotalJson: total,
            NameField: nameMetrics,
            DescriptionField: descMetrics,
            InputSchemaField: inputMetrics,
            OutputSchemaField: outputMetrics,
            AnnotationsField: annotMetrics,
            TitleAndMetaField: metaMetrics);
    }

    private static UpfrontFootprintSnapshot CreateSnapshot(
        TokenMetrics fullToolsWire,
        TokenMetrics coreToolsWire,
        TokenMetrics instructions,
        IReadOnlyList<DiscoveryFootprintReport.ToolEntryMetrics> fullTools,
        IReadOnlyList<DiscoveryFootprintReport.ToolEntryMetrics> coreTools)
    {
        var init = new DiscoveryFootprintReport.InitializeBreakdown(
            TotalWireResult: instructions + M(120, 120, 340),
            Instructions: instructions,
            ServerInfo: M(19, 19, 50),
            Capabilities: M(33, 33, 124),
            ProtocolVersion: StdioMcpSession.ProtocolVersion,
            ServerName: "Sherlock.MCP.Server",
            ServerVersion: "4.0.1.0");

        static DiscoveryFootprintReport.ToolFieldTotals EmptyTotals() => new(
            TokenMetrics.Zero,
            TokenMetrics.Zero,
            TokenMetrics.Zero,
            TokenMetrics.Zero,
            TokenMetrics.Zero,
            TokenMetrics.Zero,
            TokenMetrics.Zero,
            ToolsWithOutputSchema: 0,
            OutputSchemaShareOfToolsListCl100kPct: 0,
            OutputSchemaShareOfToolsListO200kPct: 0);

        var fullProfile = new DiscoveryFootprintReport.ProfileDiscoveryMetrics(
            Profile: "full",
            ToolCount: fullTools.Count,
            ToolsListWireResult: fullToolsWire,
            TotalUpfrontWireResult: init.TotalWireResult + fullToolsWire,
            FieldTotals: EmptyTotals(),
            Tools: fullTools);

        var coreProfile = new DiscoveryFootprintReport.ProfileDiscoveryMetrics(
            Profile: "core",
            ToolCount: coreTools.Count,
            ToolsListWireResult: coreToolsWire,
            TotalUpfrontWireResult: init.TotalWireResult + coreToolsWire,
            FieldTotals: EmptyTotals(),
            Tools: coreTools);

        return UpfrontFootprintSnapshot.FromProfiles(init, fullProfile, coreProfile);
    }
}

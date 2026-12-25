using Sherlock.MCP.Eval.Analysis;
using Sherlock.MCP.Eval.Corpus;
using Sherlock.MCP.Eval.Drivers;
using Sherlock.MCP.Eval.Grading;
using Sherlock.MCP.Eval.Models;
using Sherlock.MCP.Footprint;

namespace Sherlock.MCP.Tests.Eval;

public class EvalSuiteTests
{
    private static readonly TokenCounter Counter = new();

    [Fact]
    public void TaskCatalog_HasTwelveCuratedTasksAcrossAllFourCategories()
    {
        var tasks = EvalTaskCatalog.All;

        Assert.Equal(12, tasks.Count);
        Assert.Equal(tasks.Count, tasks.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(3, tasks.Count(t => t.Category == EvalCategory.NuGetApiVerification));
        Assert.Equal(3, tasks.Count(t => t.Category == EvalCategory.SemanticIlQueries));
        Assert.Equal(4, tasks.Count(t => t.Category == EvalCategory.UpgradeAndArchitecture));
        Assert.Equal(2, tasks.Count(t => t.Category == EvalCategory.LocalSourceControl));
        Assert.Contains(tasks, t => t.RequiredOnDemandGroup == "project");
        Assert.Contains(tasks, t => t.RequiredOnDemandGroup == "frameworks");
    }

    [Fact]
    public void RubricGrader_ReferenceAnswers_PassAllTwelveTasksWithZeroHallucinations()
    {
        foreach (var task in EvalTaskCatalog.All)
        {
            var result = RubricGrader.Grade(task, $"Here is the verified output:\n```json\n{task.ReferenceAnswerJson}\n```");

            Assert.True(result.JsonExtracted, $"{task.Id}: failed to extract reference JSON");
            Assert.True(
                result.Passed,
                $"{task.Id} failed: {string.Join("; ", result.Outcomes.Where(o => !o.Passed).Select(o => $"{o.AssertionId}: {o.Detail}"))}");
            Assert.Equal(1.0, result.Score);
            Assert.Equal(0, result.HallucinationTrapsTripped);
            Assert.Equal(0.0, result.HallucinationRate);
        }
    }

    [Fact]
    public void RubricGrader_HallucinatedAnswers_TripHallucinationTrapsAndFail()
    {
        var a1 = EvalTaskCatalog.All.Single(t => t.Id == "A1-mcp-v2-api-signatures");
        var a1Hallucinated = """
            ```json
            {
              "callToolAsyncOverloadCount": 2,
              "callToolAsyncReturnType": "Task<CallToolResponse>",
              "callToolAsyncFirstOverloadParameters": ["toolName", "arguments", "progress", "options", "cancellationToken"],
              "callToolAsyncHasOptionalProgress": true,
              "listToolsAsyncOverloadCount": 2
            }
            ```
            """;
        var a1Result = RubricGrader.Grade(a1, a1Hallucinated);
        Assert.False(a1Result.Passed);
        Assert.Equal(1, a1Result.HallucinationTrapsTripped);
        Assert.Equal(1.0, a1Result.HallucinationRate);

        var a3 = EvalTaskCatalog.All.Single(t => t.Id == "A3-nuget-extensions-and-impls");
        var a3Hallucinated = """
            {
              "contentBlockSubclasses": ["TextContentBlock", "ImageContentBlock"],
              "clientTransportImplementations": ["StdioClientTransport", "SseClientTransport"],
              "mcpServerBuilderExtensionMethods": ["WithTools", "WithStdioServerTransport"]
            }
            """;
        var a3Result = RubricGrader.Grade(a3, a3Hallucinated);
        Assert.False(a3Result.Passed);
        Assert.Equal(3, a3Result.HallucinationTrapsTripped);

        var b1 = EvalTaskCatalog.All.Single(t => t.Id == "B1-il-inbound-callers-async");
        var b1Hallucinated = """
            {
              "recordAlertCallers": ["<ProcessOrderAsync>d__4.MoveNext", "OrderPipeline.DecoyMention"],
              "recordInfoCallers": ["OrderPipeline.RecordOnlyCategory", "ReconciliationJob.PingSingleArg"],
              "containsMoveNextPlumbing": true,
              "includesDecoyMention": true
            }
            """;
        var b1Result = RubricGrader.Grade(b1, b1Hallucinated);
        Assert.False(b1Result.Passed);
        Assert.Equal(3, b1Result.HallucinationTrapsTripped);
    }

    [Fact]
    public void RubricGrader_JsonExtraction_PrefersLastFencedBlockAndHandlesProseWrappedJson()
    {
        var multipleBlocks = """
            First draft:
            ```json
            {"a": 1}
            ```
            Final verified answer:
            ```json
            {"a": 2}
            ```
            """;
        Assert.True(RubricGrader.TryExtractJsonObject(multipleBlocks, out var extracted, out _));
        Assert.Contains("\"a\": 2", extracted);

        var proseWrapped = "After checking the assembly, the result is {\"ok\": true, \"count\": 3} as requested.";
        Assert.True(RubricGrader.TryExtractJsonObject(proseWrapped, out var proseJson, out _));
        Assert.Equal("{\"ok\": true, \"count\": 3}", proseJson);

        Assert.False(RubricGrader.TryExtractJsonObject("no json here", out _, out var err));
        Assert.NotNull(err);
    }

    [Fact]
    public void EvalWorkspace_ZeroSourceTasksContainNoCSharpSourceFiles()
    {
        using var fixtures = new EvalCorpusFixtures();

        foreach (var task in EvalTaskCatalog.All)
        {
            using var workspace = EvalWorkspace.Materialize(task.Id, fixtures);
            var csFiles = Directory.EnumerateFiles(workspace.RootDirectory, "*.cs", SearchOption.AllDirectories).ToArray();
            var renderedPrompt = workspace.RenderPrompt(task.PromptTemplate);

            Assert.DoesNotContain("{WORKSPACE}", renderedPrompt);
            Assert.DoesNotContain("{ASSEMBLY_PATH}", renderedPrompt);

            if (!task.HasSourceOnDisk)
            {
                Assert.Empty(csFiles);
            }
            else if (task.Category == EvalCategory.LocalSourceControl)
            {
                Assert.NotEmpty(csFiles);
            }
        }
    }

    [Fact]
    public void BreakEvenAnalyzer_LoadsCheckedInFootprintAndComputesCachedVsUncachedCrossover()
    {
        var footprint = BreakEvenAnalyzer.LoadFootprintReference();
        Assert.Equal(12_036, footprint.CoreUpfrontCl100k);
        Assert.Equal(15_869, footprint.FullUpfrontCl100k);

        var report = BreakEvenAnalyzer.Analyze(footprint);

        Assert.Equal(3_833, report.FullMinusCoreUpfrontCl100k);
        Assert.NotEmpty(report.Scenarios);
        Assert.Equal(5, report.MultiTurnUpfrontTax.Count);

        // Heavy XML doc / decompile_member lookups break even in 1 lookup.
        var xmlScenario = Assert.Single(report.Scenarios, s => s.Scenario.Contains("XML doc", StringComparison.Ordinal));
        Assert.Equal(1, xmlScenario.CoreBreakEvenLookupsUncachedCl100k);
        Assert.Equal(1, xmlScenario.FullBreakEvenLookupsUncachedCl100k);
        Assert.Equal(1, xmlScenario.CoreBreakEvenLookupsCachedAnthropicCl100k);

        // Loading 0 or 1 group keeps core cheaper; loading 2+ large groups erases core's upfront advantage.
        Assert.True(report.CoreGroupCrossovers[0].CoreStillCheaperThanFull);
        Assert.True(report.CoreGroupCrossovers[1].CoreStillCheaperThanFull);
        Assert.False(report.CoreGroupCrossovers[2].CoreStillCheaperThanFull);
    }

    [Fact]
    public void ClaudeCliAgentDriver_ParseStreamJson_ExtractsTokensCacheToolCallsAndLoadedGroups()
    {
        var task = EvalTaskCatalog.All.Single(t => t.Id == "C3-framework-archaeology");
        var footprint = BreakEvenAnalyzer.LoadFootprintReference();
        var options = new EvalDriverOptions(
            ServerDllPath: "unused.dll",
            Model: "claude-sonnet-4-6",
            Pricing: ModelPricing.ClaudeSonnet4,
            Footprint: footprint,
            TokenCounter: Counter);

        var streamJson = string.Join('\n',
        [
            """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"mcp__sherlock__load_tools","input":{"groups":["frameworks"]}}]}}""",
            """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t1","is_error":false,"content":"{\"loaded\":[\"find_endpoints\"]}"}]}}""",
            """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t2","name":"mcp__sherlock__find_endpoints","input":{"assemblyPath":"/tmp/a.dll"}}]}}""",
            """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t2","is_error":true,"content":"temporary error"}]}}""",
            """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t3","name":"mcp__sherlock__find_endpoints","input":{"assemblyPath":"/tmp/a.dll"}}]}}""",
            """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t3","is_error":false,"content":"{\"results\":[]}"}]}}""",
            """{"type":"result","num_turns":4,"duration_ms":3420,"total_cost_usd":0.0412,"usage":{"input_tokens":510,"cache_creation_input_tokens":12500,"cache_read_input_tokens":28000,"output_tokens":320},"result":"```json\n{\"endpoints\":[\"GET /api/v2/invoices\",\"GET /api/v2/invoices/{id:guid}\",\"POST /api/v2/invoices/finalize\",\"GET /health/live\",\"POST /webhooks/stripe\"],\"diServiceTypes\":[\"IInvoiceRepository\",\"IPricingEngine\",\"ITaxCalculator\",\"IAuditSink\"],\"efCoreEntities\":[\"Invoice\",\"LineItem\",\"CustomerAccount\"],\"mediatrHandlers\":[\"IssueInvoiceHandler\",\"VoidInvoiceHandler\"]}\n```"}"""
        ]);

        var parsed = ClaudeCliAgentDriver.ParseStreamJsonResult(
            task,
            EvalArm.SherlockCore,
            runIndex: 1,
            options,
            streamJson,
            stderr: string.Empty,
            exitCode: 0,
            wallClockMs: 3500);

        Assert.True(parsed.CompletedSuccessfully);
        Assert.True(parsed.Grading.Passed);
        Assert.Equal(4, parsed.Turns);
        Assert.Equal(3, parsed.ToolCallCount);
        Assert.Equal(1, parsed.FailedToolCallCount);
        Assert.Equal(1, parsed.RetriedToolCallCount);
        Assert.Equal(1, parsed.LoadToolsCallCount);
        Assert.Equal(["frameworks"], parsed.LoadedGroups);
        Assert.Equal(510, parsed.Tokens.UncachedInputTokens);
        Assert.Equal(12_500, parsed.Tokens.CacheCreationInputTokens);
        Assert.Equal(28_000, parsed.Tokens.CacheReadInputTokens);
        Assert.Equal(320, parsed.Tokens.OutputTokens);
        Assert.Equal(0.0412, parsed.Tokens.EstimatedCostUsd);
        Assert.Equal(12_036, parsed.Tokens.UpfrontSchemaCl100kTokens);
    }

    [Fact]
    public async Task OfflineVerifyDriver_ExecutesLiveSherlockCoreAndFullOnRepresentativeTasks()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var fixtures = new EvalCorpusFixtures();
        var footprint = BreakEvenAnalyzer.LoadFootprintReference();
        var driver = new OfflineVerifyDriver();
        var options = new EvalDriverOptions(
            ServerDllPath: fixtures.ServerDllPath,
            Model: "offline-deterministic-verify",
            Pricing: ModelPricing.ClaudeSonnet4,
            Footprint: footprint,
            TokenCounter: Counter);

        string[] sampleIds =
        [
            "A1-mcp-v2-api-signatures",
            "B1-il-inbound-callers-async",
            "B3-csharp14-extensions-csharp15-unions",
            "C2-restored-package-graph",
            "C3-framework-archaeology",
            "D1-local-source-symbol-lookup"
        ];
        var tasks = EvalTaskCatalog.Filter(sampleIds);
        var results = new List<EvalRunResult>();

        foreach (var task in tasks)
        {
            foreach (var arm in new[] { EvalArm.Baseline, EvalArm.SherlockCore, EvalArm.SherlockFull })
            {
                using var workspace = EvalWorkspace.Materialize(task.Id, fixtures);
                var run = await driver.RunAsync(task, workspace, arm, runIndex: 1, options, cts.Token);
                results.Add(run);

                if (arm != EvalArm.Baseline)
                {
                    Assert.True(run.CompletedSuccessfully, $"{task.Id} [{arm}]: {run.ExecutionError}");
                    Assert.True(
                        run.Grading.Passed,
                        $"{task.Id} [{arm}] failed: {string.Join("; ", run.Grading.Outcomes.Where(o => !o.Passed).Select(o => $"{o.AssertionId}: {o.Detail}"))}");
                }
            }
        }

        // Verify on-demand group loading in core vs direct calls in full.
        var c3Core = Assert.Single(results, r => r.TaskId == "C3-framework-archaeology" && r.Arm == EvalArm.SherlockCore);
        var c3Full = Assert.Single(results, r => r.TaskId == "C3-framework-archaeology" && r.Arm == EvalArm.SherlockFull);
        Assert.Equal(1, c3Core.LoadToolsCallCount);
        Assert.Contains("frameworks", c3Core.LoadedGroups);
        Assert.Equal(0, c3Full.LoadToolsCallCount);

        // Verify baseline wins on D1 local-source control with zero upfront schema tax.
        var d1Base = Assert.Single(results, r => r.TaskId == "D1-local-source-symbol-lookup" && r.Arm == EvalArm.Baseline);
        Assert.True(d1Base.Grading.Passed);
        Assert.Equal(0, d1Base.Tokens.UpfrontSchemaCl100kTokens);

        // Verify aggregation and report serialization produce valid JSON & Markdown.
        var report = EvalAggregator.Aggregate(
            serverVersion: "4.0.1",
            driver: driver.Name,
            model: "offline-deterministic-verify",
            isLiveLlmEvaluation: false,
            repetitionsPerArm: 1,
            deterministic: true,
            baselineToolsetNote: driver.BaselineToolsetNote,
            footprint: footprint,
            tasks: tasks,
            rawRuns: results);

        Assert.Equal(100.0, report.CoreVsFullErgonomics.ExpectedGroupDiscoveryRatePct);
        var markdown = EvalReportWriter.ToMarkdown(report);
        var json = EvalReportWriter.ToJson(report);

        Assert.Contains("Break-Even Analysis", markdown);
        Assert.Contains("Where Direct Local-Source Tools Win", markdown);
        Assert.Contains("\"coreVsFullErgonomics\"", json);
    }

    [Fact]
    public async Task GeminiApiAgentDriver_SanitizesAllSherlockToolSchemasCleanly()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var fixtures = new EvalCorpusFixtures();
        using var workspace = EvalWorkspace.Materialize("D1-local-source-symbol-lookup", fixtures);

        await using var fullBridge = await McpToolBridge.CreateAsync(EvalArm.SherlockFull, fixtures.ServerDllPath, workspace.RootDirectory, cts.Token);
        var declarations = GeminiApiAgentDriver.BuildFunctionDeclarations(fullBridge.GetAvailableTools());

        Assert.Equal(44, declarations.Count); // 4 workspace tools + 40 full Sherlock tools
        foreach (var decl in declarations)
        {
            var json = decl!.ToJsonString();
            Assert.DoesNotContain("\"additionalProperties\"", json);
            Assert.DoesNotContain("\"$schema\"", json);
            Assert.DoesNotContain("\"anyOf\"", json);
        }
    }
}

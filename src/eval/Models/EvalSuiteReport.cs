namespace Sherlock.MCP.Eval.Models;

public sealed record StatSummary(
    double Mean,
    double Median,
    double Min,
    double Max,
    double StdDev)
{
    public static StatSummary Zero => new(0, 0, 0, 0, 0);
}

public sealed record ArmAggregateMetrics(
    EvalArm Arm,
    int TotalRuns,
    int CompletedRuns,
    double AccuracyMeanPct,
    double PassRatePct,
    double HallucinationRatePct,
    int UpfrontSchemaCl100kTokens,
    int UpfrontSchemaO200kTokens,
    StatSummary UncachedInputTokens,
    StatSummary CacheCreationInputTokens,
    StatSummary CacheReadInputTokens,
    StatSummary OutputTokens,
    StatSummary TotalInputTokens,
    StatSummary EffectiveBilledInputTokens,
    StatSummary ToolPayloadCl100kTokens,
    StatSummary EstimatedCostUsd,
    StatSummary Turns,
    StatSummary ToolCalls,
    StatSummary FailedToolCalls,
    StatSummary RetriedToolCalls,
    StatSummary WallClockMs);

public sealed record CategoryArmMetrics(
    EvalCategory Category,
    EvalArm Arm,
    int Runs,
    double AccuracyMeanPct,
    double PassRatePct,
    double HallucinationRatePct,
    double MeanUncachedInputTokens,
    double MeanCacheReadInputTokens,
    double MeanOutputTokens,
    double MeanToolPayloadCl100kTokens,
    double MeanEstimatedCostUsd,
    double MeanTurns,
    double MeanToolCalls,
    double MeanWallClockMs);

public sealed record TaskArmCell(
    EvalArm Arm,
    int Runs,
    double AccuracyMeanPct,
    double PassRatePct,
    double HallucinationRatePct,
    double MeanUncachedInputTokens,
    double MeanCacheReadInputTokens,
    double MeanOutputTokens,
    double MeanToolPayloadCl100kTokens,
    double MeanEstimatedCostUsd,
    double MeanTurns,
    double MeanToolCalls,
    double MeanFailedToolCalls,
    double MeanLoadToolsCalls,
    double MeanInvokeToolCalls,
    double MeanWallClockMs);

public sealed record TaskComparisonRow(
    string TaskId,
    string Title,
    EvalCategory Category,
    bool HasSourceOnDisk,
    string? RequiredOnDemandGroup,
    TaskArmCell? Baseline,
    TaskArmCell? SherlockCore,
    TaskArmCell? SherlockFull,
    string Verdict);

public sealed record CoreVsFullErgonomicsSummary(
    int CoreRunsOnOnDemandTasks,
    int CoreRunsThatLoadedExpectedGroup,
    double ExpectedGroupDiscoveryRatePct,
    int TotalLoadToolsCalls,
    int TotalInvokeToolCalls,
    double MeanExtraTurnsInCoreOnOnDemandTasks,
    double MeanExtraTurnsInCoreOverall,
    double CoreUpfrontSavingsCl100k,
    string Assessment);

public sealed record EvalSuiteReport(
    string SchemaVersion,
    string ServerVersion,
    string Driver,
    string Model,
    bool IsLiveLlmEvaluation,
    int RepetitionsPerArm,
    string? GeneratedAtUtc,
    string BaselineFootprintSource,
    string BaselineToolsetNote,
    IReadOnlyList<ArmAggregateMetrics> ArmAggregates,
    IReadOnlyList<CategoryArmMetrics> CategoryAggregates,
    IReadOnlyList<TaskComparisonRow> TaskComparisons,
    CoreVsFullErgonomicsSummary CoreVsFullErgonomics,
    BreakEvenReport BreakEven,
    IReadOnlyList<string> WhereSherlockWins,
    IReadOnlyList<string> WhereLocalSourceToolsWin,
    IReadOnlyList<EvalRunResult> RawRuns);

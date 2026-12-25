namespace Sherlock.MCP.Eval.Models;

public sealed record AssertionOutcome(
    string AssertionId,
    string JsonField,
    bool Passed,
    bool IsHallucinationTrap,
    double Weight,
    string Detail);

public sealed record GradingResult(
    bool JsonExtracted,
    bool Passed,
    double Score,
    int AssertionsPassed,
    int AssertionsTotal,
    int HallucinationTrapsTripped,
    int HallucinationTrapsTotal,
    double HallucinationRate,
    IReadOnlyList<AssertionOutcome> Outcomes,
    string? ExtractionError = null);

public sealed record TokenUsageBreakdown(
    long UncachedInputTokens,
    long CacheCreationInputTokens,
    long CacheReadInputTokens,
    long OutputTokens,
    int UpfrontSchemaCl100kTokens,
    int UpfrontSchemaO200kTokens,
    double EffectiveBilledInputTokens,
    double EstimatedCostUsd,
    bool UsageIsMeasuredFromLlm,
    long ToolPayloadCl100kTokens = 0,
    long ToolPayloadO200kTokens = 0)
{
    public long TotalInputTokens => UncachedInputTokens + CacheCreationInputTokens + CacheReadInputTokens;

    public long TotalTokens => TotalInputTokens + OutputTokens;
}

public sealed record EvalRunResult(
    string TaskId,
    EvalCategory Category,
    EvalArm Arm,
    int RunIndex,
    string Driver,
    string Model,
    bool CompletedSuccessfully,
    string? ExecutionError,
    GradingResult Grading,
    TokenUsageBreakdown Tokens,
    int Turns,
    int ToolCallCount,
    int FailedToolCallCount,
    int RetriedToolCallCount,
    int LoadToolsCallCount,
    int InvokeToolCallCount,
    IReadOnlyList<string> LoadedGroups,
    double WallClockMs,
    IReadOnlyList<ToolCallRecord> ToolCalls,
    string RawFinalAnswer);

namespace Sherlock.MCP.Footprint.Models;

public sealed record FootprintBudgetResult(
    IReadOnlyList<FootprintBudgetResult.BudgetCheckSummary> Checks,
    IReadOnlyList<FootprintBudgetResult.BudgetViolation> Violations,
    IReadOnlyList<FootprintBudgetResult.ToolBaselineDelta> ToolDeltas,
    bool HasBaseline,
    string? BaselinePath)
{
    public bool Passed => Violations.Count == 0;

    public sealed record BudgetCheckSummary(
        string Surface,
        string? SubjectName,
        TokenMetrics Actual,
        TokenMetrics? Baseline,
        FootprintBudget.MetricCeiling Ceiling,
        bool Passed);

    public sealed record BudgetViolation(
        string Target,
        string Field,
        string Metric,
        int Actual,
        int Ceiling,
        int OverCeilingDelta,
        int? Baseline,
        int? BaselineDelta);

    public sealed record ToolBaselineDelta(
        string ToolName,
        string Status,
        string? ProfileChange,
        TokenMetrics TotalDelta,
        TokenMetrics CoreProfileDelta,
        TokenMetrics DescriptionDelta,
        TokenMetrics InputSchemaDelta,
        TokenMetrics OutputSchemaDelta,
        TokenMetrics AnnotationsDelta,
        TokenMetrics OtherDelta);
}

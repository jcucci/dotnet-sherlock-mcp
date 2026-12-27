namespace Sherlock.MCP.Footprint.Models;

public sealed record WorkflowComparisonReport(
    TokenMetrics UpfrontToolsListCore,
    TokenMetrics UpfrontToolsListFull,
    TokenMetrics UpfrontDiscoveryCore,
    TokenMetrics UpfrontDiscoveryFull,
    IReadOnlyList<WorkflowComparisonReport.WorkflowComparison> Workflows,
    WorkflowComparisonReport.CombinedWorkflowSessionSummary CombinedSession,
    WorkflowComparisonReport.WorkflowBreakEvenSummary BreakEven)
{
    public sealed record WorkflowComparison(
        string Id,
        string Title,
        string Target,
        string Description,
        ProfileWorkflowRun Core,
        ProfileWorkflowRun Full,
        NaiveBaselineSummary NaiveBaseline);

    public sealed record ProfileWorkflowRun(
        string Profile,
        int CallCount,
        TokenMetrics UpfrontToolsList,
        TokenMetrics UpfrontDiscovery,
        TokenMetrics CallsArguments,
        TokenMetrics CallsResponses,
        TokenMetrics CallsTotal,
        TokenMetrics CumulativeIncludingToolsList,
        TokenMetrics CumulativeIncludingUpfront,
        TokenMetrics CallsOnlySavingsVsBaseline,
        TokenMetrics NetSavingsIncludingToolsList,
        TokenMetrics NetSavingsIncludingUpfront,
        double CallsOnlyCl100kSavingsPct,
        double CallsOnlyO200kSavingsPct,
        double NetIncludingToolsListCl100kSavingsPct,
        double NetIncludingToolsListO200kSavingsPct,
        double NetIncludingUpfrontCl100kSavingsPct,
        double NetIncludingUpfrontO200kSavingsPct,
        bool BreaksEvenVsToolsListInSingleRunCl100k,
        bool BreaksEvenVsUpfrontInSingleRunCl100k,
        bool BreaksEvenVsToolsListInSingleRunO200k,
        bool BreaksEvenVsUpfrontInSingleRunO200k,
        IReadOnlyList<WorkflowStepMetrics> Steps);

    public sealed record WorkflowStepMetrics(
        int StepNumber,
        string ToolName,
        string Summary,
        TokenMetrics Arguments,
        TokenMetrics Response,
        TokenMetrics StepTotal,
        TokenMetrics CumulativeCallsTotal,
        TokenMetrics CumulativeIncludingUpfront);

    public sealed record NaiveBaselineSummary(
        string Description,
        IReadOnlyList<BaselineComponentMetrics> Components,
        TokenMetrics Total);

    public sealed record BaselineComponentMetrics(
        string Label,
        string Source,
        TokenMetrics Metrics);

    public sealed record CombinedWorkflowSessionSummary(
        int WorkflowCount,
        int TotalCallCount,
        TokenMetrics NaiveBaselineTotal,
        TokenMetrics CoreCallsTotal,
        TokenMetrics FullCallsTotal,
        TokenMetrics CoreCumulativeIncludingToolsList,
        TokenMetrics FullCumulativeIncludingToolsList,
        TokenMetrics CoreCumulativeIncludingUpfront,
        TokenMetrics FullCumulativeIncludingUpfront,
        double CoreNetIncludingToolsListCl100kSavingsPct,
        double FullNetIncludingToolsListCl100kSavingsPct,
        double CoreNetIncludingUpfrontCl100kSavingsPct,
        double FullNetIncludingUpfrontCl100kSavingsPct,
        double CoreNetIncludingUpfrontO200kSavingsPct,
        double FullNetIncludingUpfrontO200kSavingsPct,
        int? CoreBreakEvenWorkflowNumberCl100k,
        int? FullBreakEvenWorkflowNumberCl100k);

    public sealed record WorkflowBreakEvenSummary(
        IReadOnlyList<BreakEvenRow> Scenarios,
        string Summary);

    public sealed record BreakEvenRow(
        string Name,
        string Kind,
        int CallsPerUnit,
        TokenMetrics UnitPayloadSavings,
        double MeanSavingsPerCallCl100k,
        double MeanSavingsPerCallO200k,
        int? CoreBreakEvenCallsToolsListCl100k,
        int? FullBreakEvenCallsToolsListCl100k,
        int? CoreBreakEvenCallsToolsListO200k,
        int? FullBreakEvenCallsToolsListO200k,
        int? CoreBreakEvenCallsUpfrontCl100k,
        int? FullBreakEvenCallsUpfrontCl100k,
        int? CoreBreakEvenCallsUpfrontO200k,
        int? FullBreakEvenCallsUpfrontO200k,
        int? CoreBreakEvenWorkflowRunsCl100k = null,
        int? FullBreakEvenWorkflowRunsCl100k = null);
}

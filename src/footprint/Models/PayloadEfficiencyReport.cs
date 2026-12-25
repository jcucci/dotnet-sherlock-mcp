namespace Sherlock.MCP.Footprint.Models;

public sealed record PayloadEfficiencyReport(
    IReadOnlyList<PayloadEfficiencyReport.CorpusEntry> Corpus,
    IReadOnlyList<PayloadEfficiencyReport.ComparisonRow> ProjectionComparisons,
    IReadOnlyList<PayloadEfficiencyReport.ComparisonRow> SourceAndDecompilationComparisons,
    IReadOnlyList<PayloadEfficiencyReport.ComparisonRow> XmlDocComparisons,
    PayloadEfficiencyReport.HandleSavingsReport HandleSavings,
    PayloadEfficiencyReport.ApiDiffComparisonReport ApiDiff,
    IReadOnlyList<PayloadEfficiencyReport.ComparisonRow> PaginationComparisons)
{
    public sealed record CorpusEntry(
        string Id,
        string AssemblyName,
        long AssemblyBytes,
        long? XmlDocBytes,
        string Source);

    public sealed record ComparisonRow(
        string Category,
        string Scenario,
        string Target,
        string OptimizedLabel,
        TokenMetrics Optimized,
        TokenMetrics? OptimizedWireResult,
        string BaselineLabel,
        TokenMetrics Baseline,
        TokenMetrics? BaselineWireResult,
        double Cl100kSavingsPct,
        double O200kSavingsPct,
        double Cl100kCompressionRatio,
        double O200kCompressionRatio,
        string? Notes = null);

    public sealed record HandleSavingsReport(
        string SampleHandle,
        string SampleAssemblyPath,
        int AdditionalAssemblyCount,
        TokenMetrics OpenAssemblyCallArguments,
        TokenMetrics OpenAssemblyResponseText,
        TokenMetrics PerCallRawPathArguments,
        TokenMetrics PerCallHandleArguments,
        int BreakEvenCallsCl100k,
        int BreakEvenCallsO200k,
        IReadOnlyList<HandleSavingsHorizon> Horizons);

    public sealed record HandleSavingsHorizon(
        int CallCount,
        TokenMetrics RawPathCumulativeArguments,
        TokenMetrics HandleCumulativeArgumentsOnly,
        TokenMetrics HandleCumulativeIncludingOpenResponse,
        double ArgumentOnlyCl100kSavingsPct,
        double ArgumentOnlyO200kSavingsPct,
        double NetIncludingOpenCl100kSavingsPct,
        double NetIncludingOpenO200kSavingsPct);

    public sealed record ApiDiffComparisonReport(
        string LeftAssembly,
        string RightAssembly,
        int TypesAdded,
        int TypesRemoved,
        int TypesChanged,
        int MembersAdded,
        int MembersRemoved,
        int MembersChanged,
        int BreakingCount,
        TokenMetrics CompareSummary,
        TokenMetrics CompareFull,
        TokenMetrics RawApiDumpBothSides,
        TokenMetrics RawApiUnifiedDiff,
        double SummaryVsFullCl100kSavingsPct,
        double SummaryVsRawDumpCl100kSavingsPct,
        double FullVsRawDumpCl100kSavingsPct,
        double SummaryVsRawDiffCl100kSavingsPct);
}

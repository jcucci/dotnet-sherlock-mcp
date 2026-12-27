namespace Sherlock.MCP.Footprint.Models;

public sealed record PayloadEfficiencyReport(
    IReadOnlyList<PayloadEfficiencyReport.CorpusEntry> Corpus,
    IReadOnlyList<PayloadEfficiencyReport.ComparisonRow> ProjectionComparisons,
    IReadOnlyList<PayloadEfficiencyReport.ComparisonRow> SourceAndDecompilationComparisons,
    IReadOnlyList<PayloadEfficiencyReport.ComparisonRow> XmlDocComparisons,
    PayloadEfficiencyReport.HandleSavingsReport HandleSavings,
    PayloadEfficiencyReport.ApiDiffComparisonReport ApiDiff,
    IReadOnlyList<PayloadEfficiencyReport.ComparisonRow> PaginationComparisons,
    PayloadEfficiencyReport.WireDuplicationAuditSummary? WireDuplicationAudit = null)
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
        string? Notes = null,
        WirePayloadBreakdown? OptimizedWireBreakdown = null,
        WirePayloadBreakdown? BaselineWireBreakdown = null,
        string? OptimizedToolName = null,
        string? BaselineToolName = null,
        string? BaselineTarget = null);

    public sealed record WirePayloadBreakdown(
        TokenMetrics ContentText,
        TokenMetrics StructuredContent,
        TokenMetrics ResourceLinks,
        int ResourceLinkCount,
        bool HasStructuredContent,
        TokenMetrics EscapingAndWrapperOverhead,
        TokenMetrics FullWireResult,
        double WireToContentTextBytesRatio,
        double WireToContentTextCl100kRatio);

    public sealed record WireCallSummaryRow(
        string ToolName,
        string Scenario,
        string Target,
        string Variant,
        WirePayloadBreakdown Breakdown);

    public sealed record ClientIngestionAuditEntry(
        string Client,
        string IngestedByModel,
        string StructuredContentRole,
        string EmptyContentRisk,
        string Notes);

    public sealed record WireDuplicationAuditSummary(
        int TotalMeasuredCalls,
        int StructuredCallsWithoutResourceLinks,
        int StructuredCallsWithResourceLinks,
        int UnstructuredCalls,
        double StructuredNoLinksMinBytesRatio,
        double StructuredNoLinksMaxBytesRatio,
        double StructuredNoLinksMedianBytesRatio,
        double StructuredNoLinksMinCl100kRatio,
        double StructuredNoLinksMaxCl100kRatio,
        double StructuredNoLinksMedianCl100kRatio,
        double StructuredWithLinksMinBytesRatio,
        double StructuredWithLinksMaxBytesRatio,
        double StructuredWithLinksMedianBytesRatio,
        double StructuredWithLinksMinCl100kRatio,
        double StructuredWithLinksMaxCl100kRatio,
        double StructuredWithLinksMedianCl100kRatio,
        double UnstructuredMaxBytesRatio,
        double UnstructuredMaxCl100kRatio,
        string ServerSideRecommendation,
        IReadOnlyList<string> ServerSideRationale,
        IReadOnlyList<ClientIngestionAuditEntry> ClientAudit,
        IReadOnlyList<WireCallSummaryRow> Calls);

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
        IReadOnlyList<HandleSavingsHorizon> Horizons,
        WirePayloadBreakdown? OpenAssemblyWireBreakdown = null);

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
        double SummaryVsRawDiffCl100kSavingsPct,
        WirePayloadBreakdown? CompareSummaryWireBreakdown = null,
        WirePayloadBreakdown? CompareFullWireBreakdown = null);
}

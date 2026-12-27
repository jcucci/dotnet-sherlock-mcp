namespace Sherlock.MCP.Footprint.Models;

public sealed record DiscoveryFootprintReport(
    DiscoveryFootprintReport.InitializeBreakdown Initialize,
    TokenMetrics PromptsList,
    int PromptCount,
    TokenMetrics ResourceTemplatesList,
    int ResourceTemplateCount,
    DiscoveryFootprintReport.ProfileDiscoveryMetrics FullProfile,
    DiscoveryFootprintReport.ProfileDiscoveryMetrics CoreProfile,
    TokenMetrics CoreVsFullSavings,
    double CoreVsFullCl100kReductionPct,
    double CoreVsFullO200kReductionPct,
    IReadOnlyList<DiscoveryFootprintReport.GroupLoadDelta> OnDemandGroups,
    IReadOnlyList<DiscoveryFootprintReport.FieldOutlier> TopDescriptionOutliers,
    IReadOnlyList<DiscoveryFootprintReport.FieldOutlier> TopInputSchemaOutliers,
    IReadOnlyList<DiscoveryFootprintReport.FieldOutlier> TopOutputSchemaOutliers,
    DiscoveryFootprintReport.RelatableEquivalence Equivalence,
    DiscoveryFootprintReport.Protocol20260728Discovery? Protocol20260728 = null)
{
    public sealed record InitializeBreakdown(
        TokenMetrics TotalWireResult,
        TokenMetrics Instructions,
        TokenMetrics ServerInfo,
        TokenMetrics Capabilities,
        string ProtocolVersion,
        string ServerName,
        string ServerVersion);

    public sealed record ProfileDiscoveryMetrics(
        string Profile,
        int ToolCount,
        TokenMetrics ToolsListWireResult,
        TokenMetrics TotalUpfrontWireResult,
        ToolFieldTotals FieldTotals,
        IReadOnlyList<ToolEntryMetrics> Tools);

    public sealed record ToolFieldTotals(
        TokenMetrics Name,
        TokenMetrics Description,
        TokenMetrics InputSchema,
        TokenMetrics OutputSchema,
        TokenMetrics Annotations,
        TokenMetrics TitleAndMeta,
        TokenMetrics StructuralJsonOverhead,
        int ToolsWithOutputSchema,
        double OutputSchemaShareOfToolsListCl100kPct,
        double OutputSchemaShareOfToolsListO200kPct);

    public sealed record ToolEntryMetrics(
        string Name,
        string? Group,
        bool IsCore,
        bool HasOutputSchema,
        TokenMetrics TotalJson,
        TokenMetrics NameField,
        TokenMetrics DescriptionField,
        TokenMetrics InputSchemaField,
        TokenMetrics OutputSchemaField,
        TokenMetrics AnnotationsField,
        TokenMetrics TitleAndMetaField);

    public sealed record GroupLoadDelta(
        string Group,
        string Summary,
        int AddedToolCount,
        IReadOnlyList<string> ToolNames,
        TokenMetrics LoadToolsResponseText,
        TokenMetrics LoadToolsWireResult,
        TokenMetrics ToolsListAfterLoad,
        TokenMetrics ToolsListDelta,
        bool ListChangedNotificationReceived);

    public sealed record FieldOutlier(
        string ToolName,
        bool IsCore,
        string? Group,
        TokenMetrics Metrics,
        double ShareOfFieldTotalCl100kPct);

    public sealed record RelatableEquivalence(
        string SourceReferenceFile,
        int ReferenceSourceLines,
        TokenMetrics ReferenceSourceMetrics,
        double TokensPerCSharpLineCl100k,
        double TokensPerCSharpLineO200k,
        int FullUpfrontEquivalentCSharpLinesCl100k,
        int CoreUpfrontEquivalentCSharpLinesCl100k,
        int FullUpfrontEquivalentCSharpLinesO200k,
        int CoreUpfrontEquivalentCSharpLinesO200k,
        string DecompiledReferenceType,
        int DecompiledReferenceLines,
        TokenMetrics DecompiledReferenceMetrics,
        double FullUpfrontDecompiledClassMultipleCl100k,
        double CoreUpfrontDecompiledClassMultipleCl100k);

    public sealed record Protocol20260728Discovery(
        string ProtocolVersion,
        DiscoverBreakdown Discover,
        SurfaceCachingOverhead PromptsList,
        SurfaceCachingOverhead ResourceTemplatesList,
        SurfaceCachingOverhead ToolsListFull,
        SurfaceCachingOverhead ToolsListCore,
        SurfaceCachingOverhead ResourceReadSample,
        string ResourceReadSampleTarget,
        TokenMetrics TotalUpfrontFullWireResult,
        TokenMetrics TotalUpfrontFullDeltaVs20251125,
        TokenMetrics TotalUpfrontCoreWireResult,
        TokenMetrics TotalUpfrontCoreDeltaVs20251125,
        TokenMetrics PerRequestClientMetaOverhead);

    public sealed record DiscoverBreakdown(
        TokenMetrics TotalWireResult,
        TokenMetrics DeltaVsInitialize20251125,
        TokenMetrics Instructions,
        TokenMetrics ServerInfoMeta,
        TokenMetrics Capabilities,
        TokenMetrics SupportedVersionsField,
        IReadOnlyList<string> SupportedVersions,
        long? TtlMs,
        string? CacheScope,
        string? ResultType);

    public sealed record SurfaceCachingOverhead(
        TokenMetrics Protocol20251125WireResult,
        TokenMetrics Protocol20260728WireResult,
        TokenMetrics OverheadDelta,
        long? TtlMs,
        string? CacheScope,
        string? ResultType);
}

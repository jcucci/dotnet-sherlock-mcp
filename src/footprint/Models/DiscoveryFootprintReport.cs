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
    DiscoveryFootprintReport.RelatableEquivalence Equivalence)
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
}

namespace Sherlock.MCP.Footprint.Models;

public sealed record FootprintReport(
    string SchemaVersion,
    string ServerVersion,
    string TargetFramework,
    string RuntimeVersion,
    string OsPlatform,
    string? GeneratedAtUtc,
    DiscoveryFootprintReport Discovery,
    PayloadEfficiencyReport PayloadEfficiency,
    ArchitectureBaselineReport Architecture,
    ProfileRecommendationReport Recommendation,
    WorkflowComparisonReport? Workflows = null);

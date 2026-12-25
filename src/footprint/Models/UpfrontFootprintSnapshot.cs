namespace Sherlock.MCP.Footprint.Models;

public sealed record UpfrontFootprintSnapshot(
    DiscoveryFootprintReport.InitializeBreakdown Initialize,
    DiscoveryFootprintReport.ProfileDiscoveryMetrics FullProfile,
    DiscoveryFootprintReport.ProfileDiscoveryMetrics CoreProfile,
    IReadOnlyList<DiscoveryFootprintReport.ToolEntryMetrics> AllDistinctTools)
{
    public static UpfrontFootprintSnapshot FromProfiles(
        DiscoveryFootprintReport.InitializeBreakdown initialize,
        DiscoveryFootprintReport.ProfileDiscoveryMetrics fullProfile,
        DiscoveryFootprintReport.ProfileDiscoveryMetrics coreProfile)
    {
        var distinctTools = fullProfile.Tools
            .Concat(coreProfile.Tools)
            .GroupBy(t => t.Name, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToArray();

        return new UpfrontFootprintSnapshot(initialize, fullProfile, coreProfile, distinctTools);
    }

    public static UpfrontFootprintSnapshot FromDiscoveryReport(DiscoveryFootprintReport report) =>
        FromProfiles(report.Initialize, report.FullProfile, report.CoreProfile);
}

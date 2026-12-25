namespace Sherlock.MCP.Footprint.Models;

public sealed record ProfileRecommendationReport(
    string RecommendedDefaultProfile,
    string Headline,
    IReadOnlyList<string> Rationale,
    IReadOnlyList<ProfileRecommendationReport.SchemaTrimOpportunity> SchemaTrimOpportunities,
    IReadOnlyList<string> OpenTradeoffs)
{
    public sealed record SchemaTrimOpportunity(
        string Area,
        string Finding,
        int EstimatedCl100kTokenSavings,
        int EstimatedO200kTokenSavings,
        string RiskLevel,
        string SuggestedAction);
}

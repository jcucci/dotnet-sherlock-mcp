namespace Sherlock.MCP.Footprint.Models;

public sealed record FootprintBudget(
    FootprintBudget.MetricCeiling FullToolsList,
    FootprintBudget.MetricCeiling CoreToolsList,
    FootprintBudget.MetricCeiling ServerInstructions,
    FootprintBudget.MetricCeiling MaxToolDescription,
    FootprintBudget.MetricCeiling MaxToolOutputSchema)
{
    /// <summary>
    /// Documented upfront context-footprint ceilings based on the post-trimming baseline in
    /// <c>src/docs/context-footprint.json</c> (~10-15% headroom). Update intentionally alongside
    /// schema or tool additions and regenerate <c>src/docs/context-footprint.{json,md}</c>.
    /// </summary>
    public static FootprintBudget Default { get; } = new(
        // Baseline (40 tools): 14,709 cl100k / 15,453 o200k / 68,334 UTF-8 B.
        // Keeps full total upfront well under the 18,000 cl100k default-profile threshold.
        FullToolsList: new MetricCeiling(MaxCl100kTokens: 16_200, MaxO200kTokens: 17_000, MaxUtf8Bytes: 75_500),

        // Baseline (24 tools): 10,876 cl100k / 11,481 o200k / 49,969 UTF-8 B.
        CoreToolsList: new MetricCeiling(MaxCl100kTokens: 12_000, MaxO200kTokens: 12_700, MaxUtf8Bytes: 55_500),

        // Baseline: 439 cl100k / 443 o200k / 2,067 UTF-8 B.
        ServerInstructions: new MetricCeiling(MaxCl100kTokens: 500, MaxO200kTokens: 510, MaxUtf8Bytes: 2_400),

        // Baseline max: load_tools (106 cl100k / 107 o200k / 351 B), get_type_members (81 / 81 / 395 B).
        MaxToolDescription: new MetricCeiling(MaxCl100kTokens: 120, MaxO200kTokens: 125, MaxUtf8Bytes: 460),

        // Baseline max: get_type_members (535 cl100k / 585 o200k / 2,343 B).
        MaxToolOutputSchema: new MetricCeiling(MaxCl100kTokens: 600, MaxO200kTokens: 660, MaxUtf8Bytes: 2_700));

    public sealed record MetricCeiling(
        int MaxCl100kTokens,
        int MaxO200kTokens,
        int MaxUtf8Bytes);
}

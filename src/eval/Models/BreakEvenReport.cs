namespace Sherlock.MCP.Eval.Models;

public sealed record BreakEvenScenario(
    string Scenario,
    string Source,
    int PerLookupSavingsCl100k,
    int PerLookupSavingsO200k,
    int CoreBreakEvenLookupsUncachedCl100k,
    int FullBreakEvenLookupsUncachedCl100k,
    int CoreBreakEvenLookupsCachedAnthropicCl100k,
    int FullBreakEvenLookupsCachedAnthropicCl100k,
    int CoreBreakEvenLookupsCachedOpenAiCl100k,
    int FullBreakEvenLookupsCachedOpenAiCl100k);

public sealed record MultiTurnSessionCostRow(
    int Turns,
    long CoreUncachedTotalCl100k,
    long FullUncachedTotalCl100k,
    double CoreAnthropicCachedEffectiveCl100k,
    double FullAnthropicCachedEffectiveCl100k,
    double CoreOpenAiCachedEffectiveCl100k,
    double FullOpenAiCachedEffectiveCl100k,
    int FullVsCoreDeltaUncachedCl100k,
    double FullVsCoreDeltaAnthropicCachedCl100k);

public sealed record CoreGroupCrossoverRow(
    string LoadedGroupsDescription,
    int GroupsLoaded,
    int AddedToolsCount,
    int LoadToolsResponseCl100k,
    int ToolsListDeltaCl100k,
    int EffectiveCoreUpfrontCl100k,
    int FullUpfrontCl100k,
    int RemainingCoreAdvantageCl100k,
    bool CoreStillCheaperThanFull);

public sealed record BreakEvenReport(
    int CoreUpfrontCl100k,
    int CoreUpfrontO200k,
    int FullUpfrontCl100k,
    int FullUpfrontO200k,
    int FullMinusCoreUpfrontCl100k,
    double AnthropicCacheWriteMultiplier,
    double AnthropicCacheReadMultiplier,
    double OpenAiCacheReadMultiplier,
    IReadOnlyList<BreakEvenScenario> Scenarios,
    IReadOnlyList<MultiTurnSessionCostRow> MultiTurnUpfrontTax,
    IReadOnlyList<CoreGroupCrossoverRow> CoreGroupCrossovers,
    string Summary);

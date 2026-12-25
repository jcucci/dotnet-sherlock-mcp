namespace Sherlock.MCP.Eval.Models;

public enum AssertionKind
{
    ExactString,
    ExactInt,
    ExactBool,
    StringSetExact,
    StringSetContainsAll,
    StringSetExcludesAll,
    ContainsSubstring,
    ExcludesSubstring
}

public sealed record GradingAssertion(
    string Id,
    string JsonField,
    AssertionKind Kind,
    string Description,
    string? ExpectedString = null,
    int? ExpectedInt = null,
    bool? ExpectedBool = null,
    IReadOnlyList<string>? ExpectedItems = null,
    bool CaseSensitive = false,
    double Weight = 1.0,
    bool IsHallucinationTrap = false);

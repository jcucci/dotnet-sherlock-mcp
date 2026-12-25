namespace Sherlock.MCP.Eval.Models;

public enum EvalCategory
{
    NuGetApiVerification,
    SemanticIlQueries,
    UpgradeAndArchitecture,
    LocalSourceControl
}

public static class EvalCategoryExtensions
{
    public static string ToCode(this EvalCategory category) => category switch
    {
        EvalCategory.NuGetApiVerification => "A",
        EvalCategory.SemanticIlQueries => "B",
        EvalCategory.UpgradeAndArchitecture => "C",
        EvalCategory.LocalSourceControl => "D",
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, null)
    };

    public static string ToDisplayName(this EvalCategory category) => category switch
    {
        EvalCategory.NuGetApiVerification => "A. Compiled NuGet API Verification",
        EvalCategory.SemanticIlQueries => "B. Semantic IL & Modern C# Queries",
        EvalCategory.UpgradeAndArchitecture => "C. Upgrade, Dependency & Architecture",
        EvalCategory.LocalSourceControl => "D. Local-Source Control (Negative Cases)",
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, null)
    };
}

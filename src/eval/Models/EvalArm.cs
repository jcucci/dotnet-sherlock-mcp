namespace Sherlock.MCP.Eval.Models;

public enum EvalArm
{
    Baseline,
    SherlockCore,
    SherlockFull
}

public static class EvalArmExtensions
{
    public static string ToWireName(this EvalArm arm) => arm switch
    {
        EvalArm.Baseline => "baseline",
        EvalArm.SherlockCore => "sherlock-core",
        EvalArm.SherlockFull => "sherlock-full",
        _ => throw new ArgumentOutOfRangeException(nameof(arm), arm, null)
    };

    public static string ToDisplayName(this EvalArm arm) => arm switch
    {
        EvalArm.Baseline => "Baseline (No Sherlock)",
        EvalArm.SherlockCore => "Sherlock (core)",
        EvalArm.SherlockFull => "Sherlock (full)",
        _ => throw new ArgumentOutOfRangeException(nameof(arm), arm, null)
    };

    public static EvalArm Parse(string value) => value.Trim().ToLowerInvariant() switch
    {
        "baseline" or "none" or "no-sherlock" => EvalArm.Baseline,
        "core" or "sherlock-core" => EvalArm.SherlockCore,
        "full" or "sherlock-full" => EvalArm.SherlockFull,
        _ => throw new ArgumentException($"Unknown arm '{value}'. Expected 'baseline', 'sherlock-core', or 'sherlock-full'.", nameof(value))
    };
}

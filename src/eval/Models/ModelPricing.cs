namespace Sherlock.MCP.Eval.Models;

public sealed record ModelPricing(
    string ModelId,
    double InputUsdPerMillion,
    double CacheWriteUsdPerMillion,
    double CacheReadUsdPerMillion,
    double OutputUsdPerMillion)
{
    public static ModelPricing Resolve(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
            return ClaudeSonnet4;

        var normalized = model.Trim().ToLowerInvariant();
        if (normalized.Contains("opus", StringComparison.Ordinal))
            return ClaudeOpus4;
        if (normalized.Contains("haiku", StringComparison.Ordinal))
            return ClaudeHaiku4;
        if (normalized.Contains("sonnet", StringComparison.Ordinal) || normalized.Contains("claude", StringComparison.Ordinal))
            return ClaudeSonnet4;
        if (normalized.Contains("gpt-4.1-mini", StringComparison.Ordinal) || normalized.Contains("gpt-4o-mini", StringComparison.Ordinal))
            return Gpt41Mini;
        if (normalized.Contains("gpt-4.1", StringComparison.Ordinal) || normalized.Contains("gpt-4o", StringComparison.Ordinal))
            return Gpt41;
        if ((normalized.Contains("gemini", StringComparison.Ordinal) && normalized.Contains("flash", StringComparison.Ordinal))
            || normalized.Contains("helium", StringComparison.Ordinal)
            || normalized.Contains("hydrogen", StringComparison.Ordinal))
            return Gemini25Flash;
        if (normalized.Contains("gemini", StringComparison.Ordinal)
            || normalized.Contains("neon", StringComparison.Ordinal)
            || normalized.Contains("carbon", StringComparison.Ordinal))
            return Gemini25Pro;

        return ClaudeSonnet4;
    }

    public static ModelPricing ClaudeSonnet4 => new(
        ModelId: "claude-sonnet-4-6",
        InputUsdPerMillion: 3.00,
        CacheWriteUsdPerMillion: 3.75,
        CacheReadUsdPerMillion: 0.30,
        OutputUsdPerMillion: 15.00);

    public static ModelPricing ClaudeOpus4 => new(
        ModelId: "claude-opus-4-6",
        InputUsdPerMillion: 15.00,
        CacheWriteUsdPerMillion: 18.75,
        CacheReadUsdPerMillion: 1.50,
        OutputUsdPerMillion: 75.00);

    public static ModelPricing ClaudeHaiku4 => new(
        ModelId: "claude-haiku-4-5",
        InputUsdPerMillion: 0.80,
        CacheWriteUsdPerMillion: 1.00,
        CacheReadUsdPerMillion: 0.08,
        OutputUsdPerMillion: 4.00);

    public static ModelPricing Gpt41 => new(
        ModelId: "gpt-4.1",
        InputUsdPerMillion: 2.00,
        CacheWriteUsdPerMillion: 2.00,
        CacheReadUsdPerMillion: 0.50,
        OutputUsdPerMillion: 8.00);

    public static ModelPricing Gpt41Mini => new(
        ModelId: "gpt-4.1-mini",
        InputUsdPerMillion: 0.40,
        CacheWriteUsdPerMillion: 0.40,
        CacheReadUsdPerMillion: 0.10,
        OutputUsdPerMillion: 1.60);

    public static ModelPricing Gemini25Flash => new(
        ModelId: "gemini-2.5-flash",
        InputUsdPerMillion: 0.15,
        CacheWriteUsdPerMillion: 0.15,
        CacheReadUsdPerMillion: 0.0375,
        OutputUsdPerMillion: 0.60);

    public static ModelPricing Gemini25Pro => new(
        ModelId: "gemini-2.5-pro",
        InputUsdPerMillion: 1.25,
        CacheWriteUsdPerMillion: 1.25,
        CacheReadUsdPerMillion: 0.3125,
        OutputUsdPerMillion: 10.00);

    public double EstimateCostUsd(
        long uncachedInputTokens,
        long cacheWriteTokens,
        long cacheReadTokens,
        long outputTokens) =>
        (uncachedInputTokens * InputUsdPerMillion
            + cacheWriteTokens * CacheWriteUsdPerMillion
            + cacheReadTokens * CacheReadUsdPerMillion
            + outputTokens * OutputUsdPerMillion) / 1_000_000.0;

    public double EffectiveBilledInputTokens(
        long uncachedInputTokens,
        long cacheWriteTokens,
        long cacheReadTokens)
    {
        if (InputUsdPerMillion <= 0)
            return uncachedInputTokens + cacheWriteTokens + cacheReadTokens;

        return uncachedInputTokens
            + cacheWriteTokens * (CacheWriteUsdPerMillion / InputUsdPerMillion)
            + cacheReadTokens * (CacheReadUsdPerMillion / InputUsdPerMillion);
    }
}

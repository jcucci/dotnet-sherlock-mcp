using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sherlock.MCP.Eval.Models;

namespace Sherlock.MCP.Eval.Grading;

public static partial class RubricGrader
{
    [GeneratedRegex(@"```(?:json)?\s*(\{[\s\S]*?\})\s*```", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FencedJsonRegex();

    public static GradingResult Grade(EvalTaskDefinition task, string rawResponse)
    {
        ArgumentNullException.ThrowIfNull(task);
        var totalWeight = task.Assertions.Sum(a => a.Weight);
        var hallucinationTrapsTotal = task.Assertions.Count(a => a.IsHallucinationTrap);

        if (!TryExtractJsonObject(rawResponse, out var jsonText, out var error))
        {
            var failedOutcomes = task.Assertions
                .Select(a => new AssertionOutcome(
                    a.Id,
                    a.JsonField,
                    Passed: false,
                    a.IsHallucinationTrap,
                    a.Weight,
                    $"JSON extraction failed: {error}"))
                .ToArray();

            return new GradingResult(
                JsonExtracted: false,
                Passed: false,
                Score: 0.0,
                AssertionsPassed: 0,
                AssertionsTotal: task.Assertions.Count,
                HallucinationTrapsTripped: hallucinationTrapsTotal,
                HallucinationTrapsTotal: hallucinationTrapsTotal,
                HallucinationRate: hallucinationTrapsTotal > 0 ? 1.0 : 0.0,
                Outcomes: failedOutcomes,
                ExtractionError: error);
        }

        using var document = JsonDocument.Parse(jsonText);
        var root = document.RootElement;
        var outcomes = new List<AssertionOutcome>(task.Assertions.Count);

        foreach (var assertion in task.Assertions)
            outcomes.Add(EvaluateAssertion(root, assertion));

        var passedWeight = outcomes.Where(o => o.Passed).Sum(o => o.Weight);
        var score = totalWeight > 0 ? Math.Round(passedWeight / totalWeight, 4) : 1.0;
        var assertionsPassed = outcomes.Count(o => o.Passed);
        var trapsTripped = outcomes.Count(o => o.IsHallucinationTrap && !o.Passed);
        var hallucinationRate = hallucinationTrapsTotal > 0
            ? Math.Round((double)trapsTripped / hallucinationTrapsTotal, 4)
            : 0.0;

        return new GradingResult(
            JsonExtracted: true,
            Passed: assertionsPassed == task.Assertions.Count,
            Score: score,
            AssertionsPassed: assertionsPassed,
            AssertionsTotal: task.Assertions.Count,
            HallucinationTrapsTripped: trapsTripped,
            HallucinationTrapsTotal: hallucinationTrapsTotal,
            HallucinationRate: hallucinationRate,
            Outcomes: outcomes);
    }

    public static bool TryExtractJsonObject(string? rawResponse, out string jsonText, out string? error)
    {
        jsonText = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(rawResponse))
        {
            error = "Response was empty.";
            return false;
        }

        var trimmed = rawResponse.Trim();

        // 1. Prefer the last fenced ```json { ... } ``` block (agents sometimes show intermediate snippets).
        var matches = FencedJsonRegex().Matches(trimmed);
        for (var i = matches.Count - 1; i >= 0; i--)
        {
            var candidate = matches[i].Groups[1].Value.Trim();
            if (IsValidJsonObject(candidate))
            {
                jsonText = candidate;
                return true;
            }
        }

        // 2. Direct JSON object.
        if (trimmed.StartsWith('{') && trimmed.EndsWith('}') && IsValidJsonObject(trimmed))
        {
            jsonText = trimmed;
            return true;
        }

        // 3. Fallback: scan balanced brace spans from right to left for the last valid JSON object.
        var spans = FindBalancedObjectSpans(trimmed);
        for (var i = spans.Count - 1; i >= 0; i--)
        {
            var candidate = spans[i];
            if (IsValidJsonObject(candidate))
            {
                jsonText = candidate;
                return true;
            }
        }

        error = "No valid JSON object found in agent response.";
        return false;
    }

    private static AssertionOutcome EvaluateAssertion(JsonElement root, GradingAssertion assertion)
    {
        if (!TryGetPropertyCaseInsensitive(root, assertion.JsonField, out var prop))
        {
            return new AssertionOutcome(
                assertion.Id,
                assertion.JsonField,
                Passed: false,
                assertion.IsHallucinationTrap,
                assertion.Weight,
                $"Missing JSON field '{assertion.JsonField}'.");
        }

        return assertion.Kind switch
        {
            AssertionKind.ExactString => EvalExactString(prop, assertion),
            AssertionKind.ExactInt => EvalExactInt(prop, assertion),
            AssertionKind.ExactBool => EvalExactBool(prop, assertion),
            AssertionKind.StringSetExact => EvalStringSetExact(prop, assertion),
            AssertionKind.StringSetContainsAll => EvalStringSetContainsAll(prop, assertion),
            AssertionKind.StringSetExcludesAll => EvalStringSetExcludesAll(prop, assertion),
            AssertionKind.ContainsSubstring => EvalSubstring(prop, assertion, shouldContain: true),
            AssertionKind.ExcludesSubstring => EvalSubstring(prop, assertion, shouldContain: false),
            _ => throw new ArgumentOutOfRangeException(nameof(assertion), assertion.Kind, null)
        };
    }

    private static AssertionOutcome EvalExactString(JsonElement prop, GradingAssertion assertion)
    {
        var actual = prop.ValueKind == JsonValueKind.String ? prop.GetString()?.Trim() : prop.GetRawText();
        var expected = assertion.ExpectedString ?? string.Empty;
        var comparison = assertion.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var passed = string.Equals(NormalizeSpaces(actual), NormalizeSpaces(expected), comparison);
        return new AssertionOutcome(
            assertion.Id,
            assertion.JsonField,
            passed,
            assertion.IsHallucinationTrap,
            assertion.Weight,
            passed ? $"Matched '{expected}'" : $"Expected '{expected}', got '{actual ?? "<null>"}'");
    }

    private static AssertionOutcome EvalExactInt(JsonElement prop, GradingAssertion assertion)
    {
        var expected = assertion.ExpectedInt ?? 0;
        var parsed = prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var actual)
            ? (int?)actual
            : prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), CultureInfo.InvariantCulture, out var parsedStr)
                ? parsedStr
                : null;

        var passed = parsed == expected;
        return new AssertionOutcome(
            assertion.Id,
            assertion.JsonField,
            passed,
            assertion.IsHallucinationTrap,
            assertion.Weight,
            passed ? $"Matched {expected}" : $"Expected {expected}, got '{prop.GetRawText()}'");
    }

    private static AssertionOutcome EvalExactBool(JsonElement prop, GradingAssertion assertion)
    {
        var expected = assertion.ExpectedBool ?? false;
        bool? parsed = prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(prop.GetString(), out var b) => b,
            _ => null
        };

        var passed = parsed == expected;
        return new AssertionOutcome(
            assertion.Id,
            assertion.JsonField,
            passed,
            assertion.IsHallucinationTrap,
            assertion.Weight,
            passed ? $"Matched {expected}" : $"Expected {expected}, got '{prop.GetRawText()}'");
    }

    private static AssertionOutcome EvalStringSetExact(JsonElement prop, GradingAssertion assertion)
    {
        if (!TryReadStringArray(prop, out var actualItems))
        {
            return new AssertionOutcome(
                assertion.Id,
                assertion.JsonField,
                Passed: false,
                assertion.IsHallucinationTrap,
                assertion.Weight,
                $"Expected JSON array of strings, got {prop.ValueKind}.");
        }

        var comparer = assertion.CaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var expectedSet = new HashSet<string>((assertion.ExpectedItems ?? []).Select(NormalizeSetItem), comparer);
        var actualSet = new HashSet<string>(actualItems.Select(NormalizeSetItem), comparer);

        var missing = expectedSet.Except(actualSet, comparer).OrderBy(s => s, comparer).ToArray();
        var extra = actualSet.Except(expectedSet, comparer).OrderBy(s => s, comparer).ToArray();
        var passed = missing.Length == 0 && extra.Length == 0;

        var detail = passed
            ? $"Exact match ({expectedSet.Count} item(s))"
            : $"Mismatch — missing: [{string.Join(", ", missing)}]; extra: [{string.Join(", ", extra)}]";

        return new AssertionOutcome(assertion.Id, assertion.JsonField, passed, assertion.IsHallucinationTrap, assertion.Weight, detail);
    }

    private static AssertionOutcome EvalStringSetContainsAll(JsonElement prop, GradingAssertion assertion)
    {
        if (!TryReadStringArray(prop, out var actualItems))
        {
            return new AssertionOutcome(
                assertion.Id,
                assertion.JsonField,
                Passed: false,
                assertion.IsHallucinationTrap,
                assertion.Weight,
                $"Expected JSON array of strings, got {prop.ValueKind}.");
        }

        var comparer = assertion.CaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var actualSet = new HashSet<string>(actualItems.Select(NormalizeSetItem), comparer);
        var required = (assertion.ExpectedItems ?? []).Select(NormalizeSetItem).ToArray();
        var missing = required.Where(item => !actualSet.Contains(item)).ToArray();
        var passed = missing.Length == 0;

        return new AssertionOutcome(
            assertion.Id,
            assertion.JsonField,
            passed,
            assertion.IsHallucinationTrap,
            assertion.Weight,
            passed ? $"Contained all {required.Length} required item(s)" : $"Missing required item(s): [{string.Join(", ", missing)}]");
    }

    private static AssertionOutcome EvalStringSetExcludesAll(JsonElement prop, GradingAssertion assertion)
    {
        if (!TryReadStringArray(prop, out var actualItems))
        {
            return new AssertionOutcome(
                assertion.Id,
                assertion.JsonField,
                Passed: false,
                assertion.IsHallucinationTrap,
                assertion.Weight,
                $"Expected JSON array of strings, got {prop.ValueKind}.");
        }

        var comparison = assertion.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var forbidden = assertion.ExpectedItems ?? [];
        var found = new List<string>();
        foreach (var item in actualItems)
        {
            var normalized = NormalizeSetItem(item);
            foreach (var bad in forbidden)
            {
                if (normalized.Contains(bad, comparison))
                    found.Add(item);
            }
        }

        var passed = found.Count == 0;
        return new AssertionOutcome(
            assertion.Id,
            assertion.JsonField,
            passed,
            assertion.IsHallucinationTrap,
            assertion.Weight,
            passed ? "Excluded all forbidden/hallucinated items" : $"Contained forbidden item(s): [{string.Join(", ", found.Distinct())}]");
    }

    private static AssertionOutcome EvalSubstring(JsonElement prop, GradingAssertion assertion, bool shouldContain)
    {
        var actual = prop.ValueKind == JsonValueKind.String ? prop.GetString() ?? string.Empty : prop.GetRawText();
        var needle = assertion.ExpectedString ?? string.Empty;
        var comparison = assertion.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var contains = actual.Contains(needle, comparison);
        var passed = shouldContain ? contains : !contains;

        return new AssertionOutcome(
            assertion.Id,
            assertion.JsonField,
            passed,
            assertion.IsHallucinationTrap,
            assertion.Weight,
            passed
                ? (shouldContain ? $"Contained '{needle}'" : $"Excluded '{needle}'")
                : (shouldContain ? $"Did not contain '{needle}' in '{actual}'" : $"Unexpectedly contained '{needle}' in '{actual}'"));
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(name, out value))
                return true;

            foreach (var prop in element.EnumerateObject())
            {
                if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static bool TryReadStringArray(JsonElement prop, out List<string> items)
    {
        items = [];
        if (prop.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var item in prop.EnumerateArray())
        {
            items.Add(item.ValueKind == JsonValueKind.String ? item.GetString() ?? string.Empty : item.GetRawText());
        }

        return true;
    }

    private static string NormalizeSetItem(string value)
    {
        var normalized = NormalizeSpaces(value);
        // Normalize leading slash spacing in HTTP routes like "GET api/v2/invoices" -> "GET /api/v2/invoices".
        var spaceIdx = normalized.IndexOf(' ');
        if (spaceIdx > 0 && spaceIdx < normalized.Length - 1)
        {
            var verb = normalized[..spaceIdx];
            if (verb is "GET" or "POST" or "PUT" or "DELETE" or "PATCH" or "HEAD" or "OPTIONS")
            {
                var route = normalized[(spaceIdx + 1)..].Trim();
                if (!route.StartsWith('/'))
                    route = "/" + route;
                return $"{verb} {route}";
            }
        }

        return normalized;
    }

    private static string NormalizeSpaces(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        return string.Join(' ', value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static bool IsValidJsonObject(string candidate)
    {
        try
        {
            using var doc = JsonDocument.Parse(candidate);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static List<string> FindBalancedObjectSpans(string text)
    {
        var spans = new List<string>();
        var depth = 0;
        var start = -1;
        var inString = false;
        var escaped = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (c == '"')
            {
                inString = true;
            }
            else if (c == '{')
            {
                if (depth == 0)
                    start = i;
                depth++;
            }
            else if (c == '}' && depth > 0)
            {
                depth--;
                if (depth == 0 && start >= 0)
                {
                    spans.Add(text[start..(i + 1)]);
                    start = -1;
                }
            }
        }

        return spans;
    }
}

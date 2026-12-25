using System.Globalization;
using System.Text;
using System.Text.Json;
using Sherlock.MCP.Footprint.Models;

namespace Sherlock.MCP.Footprint;

public static class FootprintBudgetEvaluator
{
    private const string FullToolsSurface = "tools/list (full)";
    private const string CoreToolsSurface = "tools/list (core)";
    private const string InstructionsSurface = "initialize.instructions";
    private const string MaxDescriptionSurface = "max tool description";
    private const string MaxOutputSchemaSurface = "max tool outputSchema";

    public static UpfrontFootprintSnapshot LoadBaseline(string baselineJsonPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baselineJsonPath);

        if (!File.Exists(baselineJsonPath))
            throw new FileNotFoundException($"Baseline footprint report not found at '{baselineJsonPath}'.", baselineJsonPath);

        using var stream = File.OpenRead(baselineJsonPath);
        using var document = JsonDocument.Parse(stream);

        if (!document.RootElement.TryGetProperty("discovery", out var discoveryElement))
            throw new InvalidDataException($"Baseline footprint report '{baselineJsonPath}' is missing a 'discovery' object.");

        var discovery = discoveryElement.Deserialize<DiscoveryFootprintReport>(ReportWriter.JsonOptions)
            ?? throw new InvalidDataException($"Could not deserialize 'discovery' section of '{baselineJsonPath}'.");

        if (discovery.Initialize is null
            || discovery.Initialize.Instructions is null
            || discovery.FullProfile is null
            || discovery.FullProfile.ToolsListWireResult is null
            || discovery.FullProfile.Tools is null
            || discovery.CoreProfile is null
            || discovery.CoreProfile.ToolsListWireResult is null
            || discovery.CoreProfile.Tools is null)
        {
            throw new InvalidDataException($"Baseline footprint report '{baselineJsonPath}' has an incomplete 'discovery' section.");
        }

        return UpfrontFootprintSnapshot.FromDiscoveryReport(discovery);
    }

    public static UpfrontFootprintSnapshot? TryLoadBaseline(string baselineJsonPath) =>
        File.Exists(baselineJsonPath) ? LoadBaseline(baselineJsonPath) : null;

    public static FootprintBudgetResult Evaluate(
        UpfrontFootprintSnapshot actual,
        FootprintBudget budget,
        UpfrontFootprintSnapshot? baseline = null,
        string? baselinePath = null)
    {
        ArgumentNullException.ThrowIfNull(actual);
        ArgumentNullException.ThrowIfNull(budget);

        var violations = new List<FootprintBudgetResult.BudgetViolation>();
        var baselineToolsByName = baseline?.AllDistinctTools.ToDictionary(t => t.Name, StringComparer.Ordinal);

        var fullViolations = CheckSurface(
            target: FullToolsSurface,
            field: "wireResult",
            actual: actual.FullProfile.ToolsListWireResult,
            ceiling: budget.FullToolsList,
            baseline: baseline?.FullProfile.ToolsListWireResult);
        violations.AddRange(fullViolations);

        var coreViolations = CheckSurface(
            target: CoreToolsSurface,
            field: "wireResult",
            actual: actual.CoreProfile.ToolsListWireResult,
            ceiling: budget.CoreToolsList,
            baseline: baseline?.CoreProfile.ToolsListWireResult);
        violations.AddRange(coreViolations);

        var instructionsViolations = CheckSurface(
            target: InstructionsSurface,
            field: "instructions",
            actual: actual.Initialize.Instructions,
            ceiling: budget.ServerInstructions,
            baseline: baseline?.Initialize.Instructions);
        violations.AddRange(instructionsViolations);

        var descriptionViolations = CheckPerToolField(
            tools: actual.AllDistinctTools,
            fieldName: "description",
            selector: static t => t.DescriptionField,
            ceiling: budget.MaxToolDescription,
            baselineToolsByName: baselineToolsByName);
        violations.AddRange(descriptionViolations);

        var outputSchemaViolations = CheckPerToolField(
            tools: actual.AllDistinctTools.Where(static t => t.HasOutputSchema || t.OutputSchemaField.Utf8Bytes > 0),
            fieldName: "outputSchema",
            selector: static t => t.OutputSchemaField,
            ceiling: budget.MaxToolOutputSchema,
            baselineToolsByName: baselineToolsByName);
        violations.AddRange(outputSchemaViolations);

        var maxDescTool = SelectMaxTool(actual.AllDistinctTools, static t => t.DescriptionField, budget.MaxToolDescription);
        var maxDescBaseline = baseline is not null
            ? SelectMaxTool(baseline.AllDistinctTools, static t => t.DescriptionField, budget.MaxToolDescription)?.DescriptionField
            : null;

        var maxOutTool = SelectMaxTool(
            actual.AllDistinctTools.Where(static t => t.HasOutputSchema || t.OutputSchemaField.Utf8Bytes > 0),
            static t => t.OutputSchemaField,
            budget.MaxToolOutputSchema);
        var maxOutBaseline = baseline is not null
            ? SelectMaxTool(
                baseline.AllDistinctTools.Where(static t => t.HasOutputSchema || t.OutputSchemaField.Utf8Bytes > 0),
                static t => t.OutputSchemaField,
                budget.MaxToolOutputSchema)?.OutputSchemaField
            : null;

        var checks = new FootprintBudgetResult.BudgetCheckSummary[]
        {
            new(
                Surface: FullToolsSurface,
                SubjectName: $"{actual.FullProfile.ToolCount} tools",
                Actual: actual.FullProfile.ToolsListWireResult,
                Baseline: baseline?.FullProfile.ToolsListWireResult,
                Ceiling: budget.FullToolsList,
                Passed: fullViolations.Count == 0),
            new(
                Surface: CoreToolsSurface,
                SubjectName: $"{actual.CoreProfile.ToolCount} tools",
                Actual: actual.CoreProfile.ToolsListWireResult,
                Baseline: baseline?.CoreProfile.ToolsListWireResult,
                Ceiling: budget.CoreToolsList,
                Passed: coreViolations.Count == 0),
            new(
                Surface: InstructionsSurface,
                SubjectName: null,
                Actual: actual.Initialize.Instructions,
                Baseline: baseline?.Initialize.Instructions,
                Ceiling: budget.ServerInstructions,
                Passed: instructionsViolations.Count == 0),
            new(
                Surface: MaxDescriptionSurface,
                SubjectName: maxDescTool?.Name,
                Actual: maxDescTool?.DescriptionField ?? TokenMetrics.Zero,
                Baseline: maxDescBaseline,
                Ceiling: budget.MaxToolDescription,
                Passed: descriptionViolations.Count == 0),
            new(
                Surface: MaxOutputSchemaSurface,
                SubjectName: maxOutTool?.Name,
                Actual: maxOutTool?.OutputSchemaField ?? TokenMetrics.Zero,
                Baseline: maxOutBaseline,
                Ceiling: budget.MaxToolOutputSchema,
                Passed: outputSchemaViolations.Count == 0)
        };

        var toolDeltas = baseline is not null
            ? ComputeToolDeltas(actual, baseline, baselineToolsByName!)
            : [];

        return new FootprintBudgetResult(checks, violations, toolDeltas, HasBaseline: baseline is not null, baselinePath);
    }

    public static string FormatReport(FootprintBudgetResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();

        sb.AppendLine("Context Footprint Budget Check");
        if (!string.IsNullOrWhiteSpace(result.BaselinePath))
            sb.AppendLine(inv, $"Baseline: {result.BaselinePath}");
        sb.AppendLine();

        foreach (var check in result.Checks)
        {
            var status = check.Passed ? "PASS" : "FAIL";
            var subject = string.IsNullOrWhiteSpace(check.SubjectName) ? string.Empty : $" [{check.SubjectName}]";
            var cl100kHeadroom = check.Ceiling.MaxCl100kTokens - check.Actual.Cl100kTokens;
            var o200kHeadroom = check.Ceiling.MaxO200kTokens - check.Actual.O200kTokens;

            sb.Append(inv, $"  [{status}] {check.Surface}{subject}: ");
            sb.Append(inv, $"{check.Actual.Cl100kTokens:N0}/{check.Ceiling.MaxCl100kTokens:N0} cl100k (headroom {cl100kHeadroom:+#,0;-#,0;0}), ");
            sb.Append(inv, $"{check.Actual.O200kTokens:N0}/{check.Ceiling.MaxO200kTokens:N0} o200k (headroom {o200kHeadroom:+#,0;-#,0;0}), ");
            sb.Append(inv, $"{check.Actual.Utf8Bytes:N0}/{check.Ceiling.MaxUtf8Bytes:N0} B");

            if (check.Baseline is { } b)
            {
                var dCl100k = check.Actual.Cl100kTokens - b.Cl100kTokens;
                var dO200k = check.Actual.O200kTokens - b.O200kTokens;
                var dBytes = check.Actual.Utf8Bytes - b.Utf8Bytes;
                sb.Append(inv, $" | vs baseline: {dCl100k:+#,0;-#,0;0} cl100k, {dO200k:+#,0;-#,0;0} o200k, {dBytes:+#,0;-#,0;0} B");
            }

            sb.AppendLine();
        }

        if (result.HasBaseline)
        {
            sb.AppendLine();
            if (result.ToolDeltas.Count == 0)
            {
                sb.AppendLine("Per-tool diff vs baseline: no token or byte changes across all tools.");
            }
            else
            {
                sb.AppendLine(inv, $"Per-tool diff vs baseline ({result.ToolDeltas.Count} changed tool(s)):");
                foreach (var delta in result.ToolDeltas.Take(12))
                    sb.AppendLine(FormatToolDeltaLine(delta, inv));

                if (result.ToolDeltas.Count > 12)
                    sb.AppendLine(inv, $"  ... and {result.ToolDeltas.Count - 12} more changed tool(s).");
            }
        }

        sb.AppendLine();
        sb.AppendLine(result.Passed
            ? "Result: PASS (all context-footprint budgets within ceilings)."
            : string.Format(inv, "Result: FAIL ({0} budget violation(s)).", result.Violations.Count));

        return sb.ToString();
    }

    public static string FormatFailureMessage(FootprintBudgetResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.Passed)
            return "All context-footprint budgets passed.";

        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine(inv, $"Context-footprint budget regression detected ({result.Violations.Count} violation(s)):");

        foreach (var v in result.Violations)
        {
            var baselineClause = v.Baseline is { } b && v.BaselineDelta is { } bd
                ? string.Format(inv, "; baseline {0:N0}, {1:+#,0;-#,0;0} vs baseline", b, bd)
                : string.Empty;

            sb.AppendLine(inv, $"  - {v.Target} [{v.Field}] {v.Metric}: {v.Actual:N0} > ceiling {v.Ceiling:N0} (+{v.OverCeilingDelta:N0} over ceiling{baselineClause})");
        }

        var hasFullViolation = result.Violations.Any(static v => v.Target == FullToolsSurface);
        var hasCoreViolation = result.Violations.Any(static v => v.Target == CoreToolsSurface);
        if ((hasFullViolation || hasCoreViolation) && result.ToolDeltas.Count > 0)
        {
            var growingTools = result.ToolDeltas
                .Where(d => IsPositiveDelta(d.TotalDelta) || (hasCoreViolation && IsPositiveDelta(d.CoreProfileDelta)))
                .Take(10)
                .ToArray();

            if (growingTools.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Tools that grew vs checked-in baseline:");
                foreach (var delta in growingTools)
                    sb.AppendLine(FormatToolDeltaLine(delta, inv));
            }
        }

        sb.AppendLine();
        sb.Append("Trim tool descriptions/schemas to stay within budget, or if this growth is intentional, update FootprintBudget.Default in src/footprint/Models/FootprintBudget.cs and regenerate src/docs/context-footprint.{json,md}.");
        return sb.ToString();
    }

    private static List<FootprintBudgetResult.BudgetViolation> CheckSurface(
        string target,
        string field,
        TokenMetrics actual,
        FootprintBudget.MetricCeiling ceiling,
        TokenMetrics? baseline)
    {
        var list = new List<FootprintBudgetResult.BudgetViolation>();

        if (actual.Cl100kTokens > ceiling.MaxCl100kTokens)
        {
            list.Add(CreateViolation(
                target,
                field,
                metric: "cl100k_base",
                actual: actual.Cl100kTokens,
                ceiling: ceiling.MaxCl100kTokens,
                baseline: baseline?.Cl100kTokens));
        }

        if (actual.O200kTokens > ceiling.MaxO200kTokens)
        {
            list.Add(CreateViolation(
                target,
                field,
                metric: "o200k_base",
                actual: actual.O200kTokens,
                ceiling: ceiling.MaxO200kTokens,
                baseline: baseline?.O200kTokens));
        }

        if (actual.Utf8Bytes > ceiling.MaxUtf8Bytes)
        {
            list.Add(CreateViolation(
                target,
                field,
                metric: "utf8Bytes",
                actual: actual.Utf8Bytes,
                ceiling: ceiling.MaxUtf8Bytes,
                baseline: baseline?.Utf8Bytes));
        }

        return list;
    }

    private static List<FootprintBudgetResult.BudgetViolation> CheckPerToolField(
        IEnumerable<DiscoveryFootprintReport.ToolEntryMetrics> tools,
        string fieldName,
        Func<DiscoveryFootprintReport.ToolEntryMetrics, TokenMetrics> selector,
        FootprintBudget.MetricCeiling ceiling,
        Dictionary<string, DiscoveryFootprintReport.ToolEntryMetrics>? baselineToolsByName)
    {
        var list = new List<FootprintBudgetResult.BudgetViolation>();

        foreach (var tool in tools
            .OrderByDescending(t => CeilingUtilization(selector(t), ceiling))
            .ThenByDescending(t => selector(t).Cl100kTokens)
            .ThenByDescending(t => selector(t).O200kTokens)
            .ThenByDescending(t => selector(t).Utf8Bytes)
            .ThenBy(t => t.Name, StringComparer.Ordinal))
        {
            var actualMetrics = selector(tool);
            TokenMetrics? baselineMetrics = null;
            if (baselineToolsByName is not null)
            {
                baselineMetrics = baselineToolsByName.TryGetValue(tool.Name, out var baselineTool)
                    ? selector(baselineTool)
                    : TokenMetrics.Zero;
            }

            list.AddRange(CheckSurface(
                target: $"tool '{tool.Name}'",
                field: fieldName,
                actual: actualMetrics,
                ceiling: ceiling,
                baseline: baselineMetrics));
        }

        return list;
    }

    private static FootprintBudgetResult.BudgetViolation CreateViolation(
        string target,
        string field,
        string metric,
        int actual,
        int ceiling,
        int? baseline) =>
        new(
            Target: target,
            Field: field,
            Metric: metric,
            Actual: actual,
            Ceiling: ceiling,
            OverCeilingDelta: actual - ceiling,
            Baseline: baseline,
            BaselineDelta: baseline is { } b ? actual - b : null);

    private static DiscoveryFootprintReport.ToolEntryMetrics? SelectMaxTool(
        IEnumerable<DiscoveryFootprintReport.ToolEntryMetrics> tools,
        Func<DiscoveryFootprintReport.ToolEntryMetrics, TokenMetrics> selector,
        FootprintBudget.MetricCeiling ceiling) =>
        tools
            .OrderByDescending(t => CeilingUtilization(selector(t), ceiling))
            .ThenByDescending(t => selector(t).Cl100kTokens)
            .ThenByDescending(t => selector(t).O200kTokens)
            .ThenByDescending(t => selector(t).Utf8Bytes)
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .FirstOrDefault();

    private static double CeilingUtilization(TokenMetrics metrics, FootprintBudget.MetricCeiling ceiling) =>
        Math.Max(
            ceiling.MaxCl100kTokens > 0 ? (double)metrics.Cl100kTokens / ceiling.MaxCl100kTokens : 0.0,
            Math.Max(
                ceiling.MaxO200kTokens > 0 ? (double)metrics.O200kTokens / ceiling.MaxO200kTokens : 0.0,
                ceiling.MaxUtf8Bytes > 0 ? (double)metrics.Utf8Bytes / ceiling.MaxUtf8Bytes : 0.0));

    private static FootprintBudgetResult.ToolBaselineDelta[] ComputeToolDeltas(
        UpfrontFootprintSnapshot actualSnapshot,
        UpfrontFootprintSnapshot baselineSnapshot,
        Dictionary<string, DiscoveryFootprintReport.ToolEntryMetrics> baselineByName)
    {
        var actualByName = actualSnapshot.AllDistinctTools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var actualCoreNames = actualSnapshot.CoreProfile.Tools.Select(static t => t.Name).ToHashSet(StringComparer.Ordinal);
        var baselineCoreNames = baselineSnapshot.CoreProfile.Tools.Select(static t => t.Name).ToHashSet(StringComparer.Ordinal);
        var allNames = actualByName.Keys.Union(baselineByName.Keys, StringComparer.Ordinal);

        var deltas = new List<FootprintBudgetResult.ToolBaselineDelta>();
        foreach (var name in allNames)
        {
            var hasActual = actualByName.TryGetValue(name, out var actual);
            var hasBaseline = baselineByName.TryGetValue(name, out var baseline);

            var status = (hasActual, hasBaseline) switch
            {
                (true, false) => "added",
                (false, true) => "removed",
                _ => "changed"
            };

            var inActualCore = actualCoreNames.Contains(name);
            var inBaselineCore = baselineCoreNames.Contains(name);
            string? profileChange = status == "changed"
                ? (inActualCore, inBaselineCore) switch
                {
                    (true, false) => "promoted to core",
                    (false, true) => "removed from core",
                    _ => null
                }
                : null;

            var totalDelta = (actual?.TotalJson ?? TokenMetrics.Zero) - (baseline?.TotalJson ?? TokenMetrics.Zero);
            var coreProfileDelta = (inActualCore ? actual?.TotalJson ?? TokenMetrics.Zero : TokenMetrics.Zero)
                - (inBaselineCore ? baseline?.TotalJson ?? TokenMetrics.Zero : TokenMetrics.Zero);
            var descDelta = (actual?.DescriptionField ?? TokenMetrics.Zero) - (baseline?.DescriptionField ?? TokenMetrics.Zero);
            var inputDelta = (actual?.InputSchemaField ?? TokenMetrics.Zero) - (baseline?.InputSchemaField ?? TokenMetrics.Zero);
            var outputDelta = (actual?.OutputSchemaField ?? TokenMetrics.Zero) - (baseline?.OutputSchemaField ?? TokenMetrics.Zero);
            var annotDelta = (actual?.AnnotationsField ?? TokenMetrics.Zero) - (baseline?.AnnotationsField ?? TokenMetrics.Zero);
            var actualOther = (actual?.NameField ?? TokenMetrics.Zero) + (actual?.TitleAndMetaField ?? TokenMetrics.Zero);
            var baselineOther = (baseline?.NameField ?? TokenMetrics.Zero) + (baseline?.TitleAndMetaField ?? TokenMetrics.Zero);
            var otherDelta = actualOther - baselineOther;

            if (status == "changed"
                && profileChange is null
                && IsZeroDelta(totalDelta)
                && IsZeroDelta(coreProfileDelta)
                && IsZeroDelta(descDelta)
                && IsZeroDelta(inputDelta)
                && IsZeroDelta(outputDelta)
                && IsZeroDelta(annotDelta)
                && IsZeroDelta(otherDelta))
            {
                continue;
            }

            deltas.Add(new FootprintBudgetResult.ToolBaselineDelta(
                ToolName: name,
                Status: status,
                ProfileChange: profileChange,
                TotalDelta: totalDelta,
                CoreProfileDelta: coreProfileDelta,
                DescriptionDelta: descDelta,
                InputSchemaDelta: inputDelta,
                OutputSchemaDelta: outputDelta,
                AnnotationsDelta: annotDelta,
                OtherDelta: otherDelta));
        }

        return deltas
            .OrderByDescending(static d => Math.Max(d.TotalDelta.Cl100kTokens, d.CoreProfileDelta.Cl100kTokens))
            .ThenByDescending(static d => Math.Max(d.TotalDelta.O200kTokens, d.CoreProfileDelta.O200kTokens))
            .ThenByDescending(static d => Math.Max(d.TotalDelta.Utf8Bytes, d.CoreProfileDelta.Utf8Bytes))
            .ThenBy(static d => d.ToolName, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsZeroDelta(TokenMetrics delta) =>
        delta.Cl100kTokens == 0 && delta.O200kTokens == 0 && delta.Utf8Bytes == 0;

    private static bool IsPositiveDelta(TokenMetrics delta) =>
        delta.Cl100kTokens > 0 || delta.O200kTokens > 0 || delta.Utf8Bytes > 0;

    private static string FormatToolDeltaLine(FootprintBudgetResult.ToolBaselineDelta delta, CultureInfo inv)
    {
        var label = delta.ProfileChange is not null ? delta.ProfileChange : delta.Status;
        var fieldSummary = FormatFieldDeltas(delta);

        if (delta.ProfileChange is not null && IsZeroDelta(delta.TotalDelta))
        {
            return string.Format(
                inv,
                "  - {0} ({1}): core {2:+#,0;-#,0;0} cl100k / {3:+#,0;-#,0;0} o200k / {4:+#,0;-#,0;0} B",
                delta.ToolName,
                label,
                delta.CoreProfileDelta.Cl100kTokens,
                delta.CoreProfileDelta.O200kTokens,
                delta.CoreProfileDelta.Utf8Bytes);
        }

        var coreClause = delta.ProfileChange is not null
            ? string.Format(inv, "; core {0:+#,0;-#,0;0}/{1:+#,0;-#,0;0} tok", delta.CoreProfileDelta.Cl100kTokens, delta.CoreProfileDelta.O200kTokens)
            : string.Empty;

        return string.Format(
            inv,
            "  - {0} ({1}): {2:+#,0;-#,0;0} cl100k / {3:+#,0;-#,0;0} o200k / {4:+#,0;-#,0;0} B{5}{6}",
            delta.ToolName,
            label,
            delta.TotalDelta.Cl100kTokens,
            delta.TotalDelta.O200kTokens,
            delta.TotalDelta.Utf8Bytes,
            coreClause,
            fieldSummary);
    }

    private static string FormatFieldDeltas(FootprintBudgetResult.ToolBaselineDelta delta)
    {
        var inv = CultureInfo.InvariantCulture;
        var parts = new List<string>(5);

        AppendFieldDelta(parts, inv, "description", delta.DescriptionDelta);
        AppendFieldDelta(parts, inv, "inputSchema", delta.InputSchemaDelta);
        AppendFieldDelta(parts, inv, "outputSchema", delta.OutputSchemaDelta);
        AppendFieldDelta(parts, inv, "annotations", delta.AnnotationsDelta);
        AppendFieldDelta(parts, inv, "other", delta.OtherDelta);

        return parts.Count > 0 ? $" [{string.Join(", ", parts)}]" : string.Empty;
    }

    private static void AppendFieldDelta(
        List<string> parts,
        CultureInfo inv,
        string label,
        TokenMetrics delta)
    {
        if (IsZeroDelta(delta))
            return;

        if (delta.Cl100kTokens == 0 && delta.O200kTokens == 0)
        {
            parts.Add(string.Format(inv, "{0} {1:+#,0;-#,0;0} B", label, delta.Utf8Bytes));
            return;
        }

        parts.Add(string.Format(inv, "{0} {1:+#,0;-#,0;0}/{2:+#,0;-#,0;0} tok", label, delta.Cl100kTokens, delta.O200kTokens));
    }
}

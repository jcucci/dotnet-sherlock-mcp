using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sherlock.MCP.Footprint.Models;

namespace Sherlock.MCP.Footprint;

public static class ReportWriter
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string ToJson(FootprintReport report) =>
        JsonSerializer.Serialize(report, JsonOptions) + Environment.NewLine;

    public static string ToMarkdown(FootprintReport report)
    {
        var sb = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;
        var d = report.Discovery;
        var p = report.PayloadEfficiency;
        var a = report.Architecture;
        var r = report.Recommendation;

        sb.AppendLine("# Sherlock MCP — Context-Footprint & Payload-Efficiency Report");
        sb.AppendLine();
        sb.AppendLine(inv, $"- **Server version**: `{report.ServerVersion}` (`{report.TargetFramework}`, `{report.RuntimeVersion}`, `{report.OsPlatform}`)");
        if (report.GeneratedAtUtc is not null)
            sb.AppendLine(inv, $"- **Generated (UTC)**: `{report.GeneratedAtUtc}`");
        if (d.Protocol20260728 is { } p26Header)
            sb.AppendLine(inv, $"- **MCP protocol revisions**: `{d.Initialize.ProtocolVersion}` (`initialize`) and `{p26Header.ProtocolVersion}` (`server/discover` + caching hints)");
        else
            sb.AppendLine(inv, $"- **MCP protocol revision**: `{d.Initialize.ProtocolVersion}`");
        sb.AppendLine("- **Tokenizers**: `cl100k_base` (GPT-4 / GPT-3.5) and `o200k_base` (GPT-4o / o-series) via `Microsoft.ML.Tokenizers` (offline)");
        sb.AppendLine();

        // Executive summary
        sb.AppendLine("## Executive Summary");
        sb.AppendLine();
        sb.AppendLine("| Metric | `full` profile (40 tools) | `core` profile (24 tools) | Delta |");
        sb.AppendLine("|---|---:|---:|---:|");
        sb.AppendLine(inv, $"| `tools/list` (`cl100k_base`) | {d.FullProfile.ToolsListWireResult.Cl100kTokens:N0} | {d.CoreProfile.ToolsListWireResult.Cl100kTokens:N0} | -{d.CoreVsFullSavings.Cl100kTokens:N0} (-{d.CoreVsFullCl100kReductionPct:F1}%) |");
        sb.AppendLine(inv, $"| `tools/list` (`o200k_base`) | {d.FullProfile.ToolsListWireResult.O200kTokens:N0} | {d.CoreProfile.ToolsListWireResult.O200kTokens:N0} | -{d.CoreVsFullSavings.O200kTokens:N0} (-{d.CoreVsFullO200kReductionPct:F1}%) |");
        sb.AppendLine(inv, $"| Total upfront discovery (`cl100k_base`) | {d.FullProfile.TotalUpfrontWireResult.Cl100kTokens:N0} | {d.CoreProfile.TotalUpfrontWireResult.Cl100kTokens:N0} | -{d.FullProfile.TotalUpfrontWireResult.Cl100kTokens - d.CoreProfile.TotalUpfrontWireResult.Cl100kTokens:N0} |");
        sb.AppendLine(inv, $"| Total upfront discovery (`o200k_base`) | {d.FullProfile.TotalUpfrontWireResult.O200kTokens:N0} | {d.CoreProfile.TotalUpfrontWireResult.O200kTokens:N0} | -{d.FullProfile.TotalUpfrontWireResult.O200kTokens - d.CoreProfile.TotalUpfrontWireResult.O200kTokens:N0} |");
        sb.AppendLine(inv, $"| Equivalent C# lines (`cl100k_base`) | ~{d.Equivalence.FullUpfrontEquivalentCSharpLinesCl100k:N0} lines | ~{d.Equivalence.CoreUpfrontEquivalentCSharpLinesCl100k:N0} lines | - |");
        sb.AppendLine(inv, $"| `outputSchema` share of `tools/list` (`cl100k`) | {d.FullProfile.FieldTotals.OutputSchemaShareOfToolsListCl100kPct:F1}% | {d.CoreProfile.FieldTotals.OutputSchemaShareOfToolsListCl100kPct:F1}% | - |");
        sb.AppendLine();
        sb.AppendLine(inv, $"> **Recommendation (`{r.RecommendedDefaultProfile}`)**: {r.Headline}");
        sb.AppendLine();

        // Section 1: Discovery & Schema Tax
        sb.AppendLine("## 1. Upfront MCP Discovery & Schema Tax");
        sb.AppendLine();
        sb.AppendLine("### Protocol Handshake & Discovery Payloads");
        sb.AppendLine();
        sb.AppendLine("| MCP Surface | Count | UTF-8 Bytes | `cl100k_base` | `o200k_base` |");
        sb.AppendLine("|---|---:|---:|---:|---:|");
        AppendMetricRow(sb, "`initialize` (wire result)", "1", d.Initialize.TotalWireResult);
        AppendMetricRow(sb, "↳ `instructions` (text)", "1", d.Initialize.Instructions);
        AppendMetricRow(sb, "↳ `serverInfo`", "1", d.Initialize.ServerInfo);
        AppendMetricRow(sb, "↳ `capabilities`", "1", d.Initialize.Capabilities);
        AppendMetricRow(sb, "`prompts/list`", d.PromptCount.ToString(inv), d.PromptsList);
        AppendMetricRow(sb, "`resources/templates/list`", d.ResourceTemplateCount.ToString(inv), d.ResourceTemplatesList);
        AppendMetricRow(sb, "`tools/list` (`full` profile)", d.FullProfile.ToolCount.ToString(inv), d.FullProfile.ToolsListWireResult);
        AppendMetricRow(sb, "`tools/list` (`core` profile)", d.CoreProfile.ToolCount.ToString(inv), d.CoreProfile.ToolsListWireResult);
        sb.AppendLine();

        if (d.Protocol20260728 is { } p26)
        {
            sb.AppendLine("### MCP `2026-07-28` (`server/discover` & Caching Hints) vs `2025-11-25` (`initialize`)");
            sb.AppendLine();
            sb.AppendLine("Under MCP `2026-07-28`, clients replace stateful `initialize` + `notifications/initialized` with stateless `server/discover` and per-request `_meta` metadata (`io.modelcontextprotocol/protocolVersion`, `clientCapabilities`, `clientInfo`). In return, list and read responses carry `ttlMs`, `cacheScope`, `resultType`, and `_meta.io.modelcontextprotocol/serverInfo`.");
            sb.AppendLine();
            sb.AppendLine("| MCP Surface | `2025-11-25` (`cl100k` / UTF-8 B) | `2026-07-28` (`cl100k` / UTF-8 B) | Overhead Delta (`cl100k` / `o200k` / UTF-8 B) | `ttlMs` | `cacheScope` | `resultType` |");
            sb.AppendLine("|---|---:|---:|---:|---:|:---:|:---:|");
            AppendProtocolComparisonRow(
                sb,
                "`server/discover` vs `initialize`",
                d.Initialize.TotalWireResult,
                p26.Discover.TotalWireResult,
                p26.Discover.DeltaVsInitialize20251125,
                p26.Discover.TtlMs,
                p26.Discover.CacheScope,
                p26.Discover.ResultType);
            AppendCachingSurfaceRow(sb, "`prompts/list`", p26.PromptsList);
            AppendCachingSurfaceRow(sb, "`resources/templates/list`", p26.ResourceTemplatesList);
            AppendCachingSurfaceRow(sb, "`tools/list` (`full` profile)", p26.ToolsListFull);
            AppendCachingSurfaceRow(sb, "`tools/list` (`core` profile)", p26.ToolsListCore);
            AppendCachingSurfaceRow(sb, "`resources/read` (sample type)", p26.ResourceReadSample);
            AppendProtocolComparisonRow(
                sb,
                "**Total upfront (`full` profile)**",
                d.FullProfile.TotalUpfrontWireResult,
                p26.TotalUpfrontFullWireResult,
                p26.TotalUpfrontFullDeltaVs20251125,
                ttlMs: null,
                cacheScope: null,
                resultType: null);
            AppendProtocolComparisonRow(
                sb,
                "**Total upfront (`core` profile)**",
                d.CoreProfile.TotalUpfrontWireResult,
                p26.TotalUpfrontCoreWireResult,
                p26.TotalUpfrontCoreDeltaVs20251125,
                ttlMs: null,
                cacheScope: null,
                resultType: null);
            sb.AppendLine();
            var fullOverheadPct = d.FullProfile.TotalUpfrontWireResult.Cl100kTokens > 0
                ? Math.Round(p26.TotalUpfrontFullDeltaVs20251125.Cl100kTokens * 100.0 / d.FullProfile.TotalUpfrontWireResult.Cl100kTokens, 2)
                : 0.0;
            var coreOverheadPct = d.CoreProfile.TotalUpfrontWireResult.Cl100kTokens > 0
                ? Math.Round(p26.TotalUpfrontCoreDeltaVs20251125.Cl100kTokens * 100.0 / d.CoreProfile.TotalUpfrontWireResult.Cl100kTokens, 2)
                : 0.0;
            sb.AppendLine(inv, $"- **Caching-hint wire overhead**: `+{p26.TotalUpfrontFullDeltaVs20251125.Utf8Bytes:N0}` UTF-8 bytes (`+{p26.TotalUpfrontFullDeltaVs20251125.Cl100kTokens:N0}` `cl100k` / `+{p26.TotalUpfrontFullDeltaVs20251125.O200kTokens:N0}` `o200k`, **+{fullOverheadPct:F2}%** of `full` upfront) across `server/discover` + `prompts/list` + `resources/templates/list` + `tools/list`, and `+{p26.TotalUpfrontCoreDeltaVs20251125.Utf8Bytes:N0}` UTF-8 bytes (`+{p26.TotalUpfrontCoreDeltaVs20251125.Cl100kTokens:N0}` `cl100k`, **+{coreOverheadPct:F2}%** of `core` upfront) in exchange for 1-hour client-side cacheability (`ttlMs=3600000`).");
            sb.AppendLine(inv, $"- **`cacheScope` split**: `tools/list` advertises `public` under `full` (static tool set) vs `private` under `core` (`load_tools` mutates the session tool set); `resources/read` (`{p26.ResourceReadSampleTarget}`) advertises `private` with `ttlMs={p26.ResourceReadSample.TtlMs}` matching `RuntimeOptions.CacheTtlSeconds`.");
            sb.AppendLine(inv, $"- **Outbound per-request `_meta` overhead**: `{p26.PerRequestClientMetaOverhead.Utf8Bytes:N0}` UTF-8 bytes (`{p26.PerRequestClientMetaOverhead.Cl100kTokens:N0}` `cl100k` / `{p26.PerRequestClientMetaOverhead.O200kTokens:N0}` `o200k`) attached by the client to each stateless `2026-07-28` request.");
            sb.AppendLine();
        }

        // Per-field breakdown
        sb.AppendLine("### Per-Field Token Breakdown of `tools/list`");
        sb.AppendLine();
        sb.AppendLine("| Field | `full` UTF-8 B | `full` `cl100k` | `full` `o200k` | `core` UTF-8 B | `core` `cl100k` | `core` `o200k` |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
        AppendFieldPairRow(sb, "`name`", d.FullProfile.FieldTotals.Name, d.CoreProfile.FieldTotals.Name);
        AppendFieldPairRow(sb, "`description`", d.FullProfile.FieldTotals.Description, d.CoreProfile.FieldTotals.Description);
        AppendFieldPairRow(sb, "`inputSchema`", d.FullProfile.FieldTotals.InputSchema, d.CoreProfile.FieldTotals.InputSchema);
        AppendFieldPairRow(sb, "`outputSchema`", d.FullProfile.FieldTotals.OutputSchema, d.CoreProfile.FieldTotals.OutputSchema);
        AppendFieldPairRow(sb, "`annotations`", d.FullProfile.FieldTotals.Annotations, d.CoreProfile.FieldTotals.Annotations);
        AppendFieldPairRow(sb, "`title` / other metadata", d.FullProfile.FieldTotals.TitleAndMeta, d.CoreProfile.FieldTotals.TitleAndMeta);
        AppendFieldPairRow(sb, "JSON structure & keys", d.FullProfile.FieldTotals.StructuralJsonOverhead, d.CoreProfile.FieldTotals.StructuralJsonOverhead);
        AppendFieldPairRow(sb, "**Total `tools/list` wire result**", d.FullProfile.ToolsListWireResult, d.CoreProfile.ToolsListWireResult);
        sb.AppendLine();
        sb.AppendLine(inv, $"*`outputSchema` is published on {d.CoreProfile.FieldTotals.ToolsWithOutputSchema} tools in `core` ({d.CoreProfile.FieldTotals.OutputSchemaShareOfToolsListCl100kPct:F1}% of `cl100k`, {d.CoreProfile.FieldTotals.OutputSchemaShareOfToolsListO200kPct:F1}% of `o200k`) and {d.FullProfile.FieldTotals.ToolsWithOutputSchema} tools in `full` ({d.FullProfile.FieldTotals.OutputSchemaShareOfToolsListCl100kPct:F1}% of `cl100k`, {d.FullProfile.FieldTotals.OutputSchemaShareOfToolsListO200kPct:F1}% of `o200k`).*");
        sb.AppendLine();

        // On-demand group deltas
        sb.AppendLine("### On-Demand Tool Groups (`core` + `load_tools`)");
        sb.AppendLine();
        sb.AppendLine("| Group | Added Tools | `load_tools` Response (`cl100k` / `o200k`) | `tools/list` Delta (`cl100k` / `o200k`) | `tools/list` After (`cl100k`) | `list_changed` |");
        sb.AppendLine("|---|---:|---:|---:|---:|:---:|");
        foreach (var group in d.OnDemandGroups)
        {
            sb.AppendLine(inv, $"| `{group.Group}` | {group.AddedToolCount} | {group.LoadToolsResponseText.Cl100kTokens:N0} / {group.LoadToolsResponseText.O200kTokens:N0} | +{group.ToolsListDelta.Cl100kTokens:N0} / +{group.ToolsListDelta.O200kTokens:N0} | {group.ToolsListAfterLoad.Cl100kTokens:N0} | {(group.ListChangedNotificationReceived ? "yes" : "no")} |");
        }

        sb.AppendLine();

        // Outliers
        sb.AppendLine("### Schema & Description Outliers (Top 8 across all 42 tools)");
        sb.AppendLine();
        AppendOutlierTable(sb, "Largest `description` fields", d.TopDescriptionOutliers);
        AppendOutlierTable(sb, "Largest `inputSchema` fields", d.TopInputSchemaOutliers);
        AppendOutlierTable(sb, "Largest `outputSchema` fields", d.TopOutputSchemaOutliers);

        // Relatable equivalence
        var eq = d.Equivalence;
        sb.AppendLine("### Relatable Developer Equivalence");
        sb.AppendLine();
        sb.AppendLine(inv, $"Using `{eq.SourceReferenceFile}` ({eq.ReferenceSourceLines:N0} lines, {eq.ReferenceSourceMetrics.Cl100kTokens:N0} `cl100k` / {eq.ReferenceSourceMetrics.O200kTokens:N0} `o200k` tokens → **{eq.TokensPerCSharpLineCl100k:F2} `cl100k` tokens/line**, **{eq.TokensPerCSharpLineO200k:F2} `o200k` tokens/line**):");
        sb.AppendLine();
        sb.AppendLine(inv, $"- **`full` upfront discovery** ≈ **{eq.FullUpfrontEquivalentCSharpLinesCl100k:N0} lines of C#** (`cl100k`) / **{eq.FullUpfrontEquivalentCSharpLinesO200k:N0} lines** (`o200k`), or **{eq.FullUpfrontDecompiledClassMultipleCl100k:F2}×** the decompiled `{eq.DecompiledReferenceType}` class ({eq.DecompiledReferenceLines:N0} lines, {eq.DecompiledReferenceMetrics.Cl100kTokens:N0} `cl100k` tokens).");
        sb.AppendLine(inv, $"- **`core` upfront discovery** ≈ **{eq.CoreUpfrontEquivalentCSharpLinesCl100k:N0} lines of C#** (`cl100k`) / **{eq.CoreUpfrontEquivalentCSharpLinesO200k:N0} lines** (`o200k`), or **{eq.CoreUpfrontDecompiledClassMultipleCl100k:F2}×** the decompiled `{eq.DecompiledReferenceType}` class.");
        sb.AppendLine();

        // Section 2: Per-Call Payload Efficiency
        sb.AppendLine("## 2. Per-Call Payload Efficiency Comparisons");
        sb.AppendLine();
        sb.AppendLine("### Fixed Local Corpus");
        sb.AppendLine();
        sb.AppendLine("| Corpus ID | Assembly | Assembly Size | XML Doc Size | Source |");
        sb.AppendLine("|---|---|---:|---:|---|");
        foreach (var entry in p.Corpus)
        {
            var xmlCol = entry.XmlDocBytes.HasValue ? FormatBytes(entry.XmlDocBytes.Value) : "—";
            sb.AppendLine(inv, $"| `{entry.Id}` | `{entry.AssemblyName}` | {FormatBytes(entry.AssemblyBytes)} | {xmlCol} | {entry.Source} |");
        }

        sb.AppendLine();

        AppendComparisonTable(sb, "Summary vs Full Projections", p.ProjectionComparisons);
        AppendComparisonTable(sb, "Targeted Member Slicing vs Whole-File / Whole-Type Dumps", p.SourceAndDecompilationComparisons);
        AppendComparisonTable(sb, "Targeted XML Docs vs Raw `.xml` Files", p.XmlDocComparisons);

        // Assembly handles
        var h = p.HandleSavings;
        sb.AppendLine("### Assembly Handles (`open_assembly` vs Repeated Paths + `additionalAssemblies`)");
        sb.AppendLine();
        sb.AppendLine(inv, $"Representative target: `{h.SampleAssemblyPath}` + {h.AdditionalAssemblyCount} `additionalAssemblies`. Per-call arguments drop from **{h.PerCallRawPathArguments.Cl100kTokens:N0}** to **{h.PerCallHandleArguments.Cl100kTokens:N0} `cl100k` tokens** (and {h.PerCallRawPathArguments.O200kTokens:N0} → {h.PerCallHandleArguments.O200kTokens:N0} `o200k`). Including the one-time `open_assembly` call ({h.OpenAssemblyCallArguments.Cl100kTokens:N0} args + {h.OpenAssemblyResponseText.Cl100kTokens:N0} response = {h.OpenAssemblyCallArguments.Cl100kTokens + h.OpenAssemblyResponseText.Cl100kTokens:N0} `cl100k` tokens), handles break even at **{h.BreakEvenCallsCl100k} calls** (`cl100k`) / **{h.BreakEvenCallsO200k} calls** (`o200k`).");
        sb.AppendLine();
        sb.AppendLine("| Calls | Raw Path Args (`cl100k` / `o200k`) | Handle Args Only (`cl100k` / `o200k`) | Args Savings (`cl100k`) | Net incl. `open_assembly` (`cl100k` / `o200k`) | Net Savings (`cl100k`) |");
        sb.AppendLine("|---:|---:|---:|---:|---:|---:|");
        foreach (var row in h.Horizons)
        {
            sb.AppendLine(inv, $"| {row.CallCount} | {row.RawPathCumulativeArguments.Cl100kTokens:N0} / {row.RawPathCumulativeArguments.O200kTokens:N0} | {row.HandleCumulativeArgumentsOnly.Cl100kTokens:N0} / {row.HandleCumulativeArgumentsOnly.O200kTokens:N0} | {row.ArgumentOnlyCl100kSavingsPct:F1}% | {row.HandleCumulativeIncludingOpenResponse.Cl100kTokens:N0} / {row.HandleCumulativeIncludingOpenResponse.O200kTokens:N0} | {row.NetIncludingOpenCl100kSavingsPct:F1}% |");
        }

        sb.AppendLine();

        // API diff
        var diff = p.ApiDiff;
        sb.AppendLine("### API Surface Diff (`compare_api_surface` vs Raw API Dump / Diff)");
        sb.AppendLine();
        sb.AppendLine(inv, $"Corpus pair `{diff.LeftAssembly}` → `{diff.RightAssembly}`: **{diff.BreakingCount} breaking changes** (types +{diff.TypesAdded}/-{diff.TypesRemoved}/~{diff.TypesChanged}; members +{diff.MembersAdded}/-{diff.MembersRemoved}/~{diff.MembersChanged}).");
        sb.AppendLine();
        sb.AppendLine("| Representation | UTF-8 Bytes | `cl100k_base` | `o200k_base` | Savings vs Raw Both-Sides Dump (`cl100k`) |");
        sb.AppendLine("|---|---:|---:|---:|---:|");
        sb.AppendLine(inv, $"| `compare_api_surface` (`projection='summary'`) | {diff.CompareSummary.Utf8Bytes:N0} | {diff.CompareSummary.Cl100kTokens:N0} | {diff.CompareSummary.O200kTokens:N0} | **{diff.SummaryVsRawDumpCl100kSavingsPct:F1}%** |");
        sb.AppendLine(inv, $"| `compare_api_surface` (`projection='full'`) | {diff.CompareFull.Utf8Bytes:N0} | {diff.CompareFull.Cl100kTokens:N0} | {diff.CompareFull.O200kTokens:N0} | {diff.FullVsRawDumpCl100kSavingsPct:F1}% |");
        sb.AppendLine(inv, $"| Raw API line diff (v1 vs v2 text) | {diff.RawApiUnifiedDiff.Utf8Bytes:N0} | {diff.RawApiUnifiedDiff.Cl100kTokens:N0} | {diff.RawApiUnifiedDiff.O200kTokens:N0} | {SavingsPct(diff.RawApiDumpBothSides.Cl100kTokens, diff.RawApiUnifiedDiff.Cl100kTokens):F1}% |");
        sb.AppendLine(inv, $"| Raw API dump of both sides | {diff.RawApiDumpBothSides.Utf8Bytes:N0} | {diff.RawApiDumpBothSides.Cl100kTokens:N0} | {diff.RawApiDumpBothSides.O200kTokens:N0} | baseline |");
        sb.AppendLine();
        var rawDiffClause = diff.SummaryVsRawDiffCl100kSavingsPct >= 0
            ? FormattableString.Invariant($"saves **{diff.SummaryVsRawDiffCl100kSavingsPct:F1}%** over raw text diffing")
            : FormattableString.Invariant($"is {Math.Abs(diff.SummaryVsRawDiffCl100kSavingsPct):F1}% larger than raw text diffing");
        sb.AppendLine(inv, $"*`summary` saves **{diff.SummaryVsFullCl100kSavingsPct:F1}%** over `full` and {rawDiffClause} while adding explicit breaking-change classification and reasons.*");
        sb.AppendLine();

        AppendComparisonTable(sb, "Pagination Bounds (`maxItems` / `maxLines` vs Unpaged)", p.PaginationComparisons);

        if (p.WireDuplicationAudit is { } audit)
        {
            sb.AppendLine("### Wire vs Context Payload Breakdown (`content[0].text` vs `structuredContent` & `resource_link`)");
            sb.AppendLine();
            sb.AppendLine("The per-call efficiency tables above compare the single JSON envelope (`content[0].text`), which is the payload a spec-compliant MCP client feeds into the LLM context window once. On the raw JSON-RPC stdio wire (measured over `2025-11-25`; `2026-07-28` additionally appends `resultType` and `_meta.io.modelcontextprotocol/serverInfo`), `CallToolResult` also carries `structuredContent` (on the 22 structured core tools), JSON string escaping inside `content[0].text` (`\\\"` / `\\n`), and `resource_link` blocks on type/member discovery tools.");
            sb.AppendLine();
            sb.AppendLine(inv, $"- **Structured core tools without `resource_link`** ({audit.StructuredCallsWithoutResourceLinks} measured calls): full wire is **{audit.StructuredNoLinksMinBytesRatio:F2}×–{audit.StructuredNoLinksMaxBytesRatio:F2}×** bytes (median **{audit.StructuredNoLinksMedianBytesRatio:F2}×**) and **{audit.StructuredNoLinksMinCl100kRatio:F2}×–{audit.StructuredNoLinksMaxCl100kRatio:F2}×** `cl100k` tokens (median **{audit.StructuredNoLinksMedianCl100kRatio:F2}×**) vs `content[0].text`. The >2× token multiplier comes from both `structuredContent` duplication (~1×) and JSON quote-escaping inside `content[0].text` (~0.5×–1.0× additional tokens).");
            sb.AppendLine(inv, $"- **Structured core tools with `resource_link` blocks** ({audit.StructuredCallsWithResourceLinks} measured calls): full wire is **{audit.StructuredWithLinksMinBytesRatio:F2}×–{audit.StructuredWithLinksMaxBytesRatio:F2}×** bytes (median **{audit.StructuredWithLinksMedianBytesRatio:F2}×**) and **{audit.StructuredWithLinksMinCl100kRatio:F2}×–{audit.StructuredWithLinksMaxCl100kRatio:F2}×** `cl100k` tokens (median **{audit.StructuredWithLinksMedianCl100kRatio:F2}×**). On multi-item discovery pages (`get_types_from_assembly`, `search_members`, `find_*`), `resource_link` blocks are often larger than `structuredContent` itself.");
            sb.AppendLine(inv, $"- **Unstructured tools (`decompile_type`)** ({audit.UnstructuredCalls} measured calls): full wire is up to **{audit.UnstructuredMaxBytesRatio:F2}×** bytes / **{audit.UnstructuredMaxCl100kRatio:F2}×** `cl100k` tokens (no `structuredContent`; JSON string escaping + wrapper only).");
            sb.AppendLine();
            sb.AppendLine("| Tool & Variant | Target | `content[0].text` (`cl100k` / B) | `structuredContent` (`cl100k` / B) | `resource_link`s (cnt / `cl100k`) | Full Wire (`cl100k` / B) | Wire / Text (B / `cl100k`) |");
            sb.AppendLine("|---|---|---:|---:|---:|---:|---:|");
            foreach (var call in audit.Calls)
            {
                var b = call.Breakdown;
                var structuredCol = b.HasStructuredContent
                    ? FormattableString.Invariant($"{b.StructuredContent.Cl100kTokens:N0} / {b.StructuredContent.Utf8Bytes:N0}")
                    : "—";
                var linksCol = b.ResourceLinkCount > 0
                    ? FormattableString.Invariant($"{b.ResourceLinkCount} / {b.ResourceLinks.Cl100kTokens:N0}")
                    : "0 / —";
                var toolLabel = FormatWireToolLabel(call.ToolName, call.Variant);
                sb.AppendLine(inv, $"| {toolLabel} | `{call.Target}` | {b.ContentText.Cl100kTokens:N0} / {b.ContentText.Utf8Bytes:N0} | {structuredCol} | {linksCol} | {b.FullWireResult.Cl100kTokens:N0} / {b.FullWireResult.Utf8Bytes:N0} | {b.WireToContentTextBytesRatio:F2}× / {b.WireToContentTextCl100kRatio:F2}× |");
            }

            sb.AppendLine();
            sb.AppendLine("### Major MCP Client Ingestion Audit (`content` vs `structuredContent`) & Server Decision");
            sb.AppendLine();
            sb.AppendLine("| MCP Client | Ingested by LLM Context | `structuredContent` Role | Empty-`content` Risk |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var entry in audit.ClientAudit)
            {
                sb.AppendLine(inv, $"| **{entry.Client}** | {entry.IngestedByModel} | {entry.StructuredContentRole} | {entry.EmptyContentRisk} |");
            }

            sb.AppendLine();
            sb.AppendLine(inv, $"> **Server-side verdict**: {audit.ServerSideRecommendation}");
            sb.AppendLine();
            foreach (var point in audit.ServerSideRationale)
                sb.AppendLine(inv, $"- {point}");
            sb.AppendLine();
        }

        // Section 3: Architecture & Speed Baselines
        sb.AppendLine("## 3. Runtime Speed & Architectural Baselines");
        sb.AppendLine();
        sb.AppendLine("### Server Startup Latency (Process Spawn → `initialize` Response)");
        sb.AppendLine();
        sb.AppendLine("| Profile | Runs | Min (ms) | Median (ms) | P95 (ms) | Max (ms) |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|");
        AppendStartupRow(sb, a.FullProfileStartup);
        AppendStartupRow(sb, a.CoreProfileStartup);
        sb.AppendLine();

        sb.AppendLine("### Binary & Package Footprint (Post-Roslyn Removal #147)");
        sb.AppendLine();
        var bin = a.BinaryFootprint;
        sb.AppendLine(inv, $"- **Server output directory**: `{bin.ServerOutputDirectory}` ({bin.OutputAssemblyCount} DLLs, total **{FormatBytes(bin.TotalOutputDllBytes)}**)");
        sb.AppendLine(inv, $"- **`Sherlock.MCP.Server.dll`**: {FormatBytes(bin.ServerDllBytes)}");
        sb.AppendLine(inv, $"- **`Sherlock.MCP.Runtime.dll`**: {FormatBytes(bin.RuntimeDllBytes)}");
        if (bin.NupkgBytes.HasValue && bin.NupkgFileName is not null)
            sb.AppendLine(inv, $"- **Published `.nupkg` (`{bin.NupkgFileName}`)**: **{FormatBytes(bin.NupkgBytes.Value)}** ({bin.NupkgBytes.Value:N0} bytes)");
        else
            sb.AppendLine("- **Published `.nupkg`**: not provided (run `dotnet pack src/server/Sherlock.MCP.Server.csproj -c Release -o ./artifacts` and pass `--nupkg`)");
        sb.AppendLine(inv, $"- **Roslyn referenced**: server=`{bin.RoslynReferencedByServer}`, runtime=`{bin.RoslynReferencedByRuntime}` — {bin.Notes}");
        sb.AppendLine();

        var iso = a.MetadataIsolation;
        sb.AppendLine("### `MetadataLoadContext` Isolation Verification");
        sb.AppendLine();
        sb.AppendLine(inv, $"- Inspected `{iso.InspectedAssemblyPath}` (`{iso.InspectedAssemblyName}`, {iso.InspectedTypeCount} types) via `SharedInspectionContextProvider`.");
        sb.AppendLine(inv, $"- Loaded in `AppDomain.CurrentDomain`: before=`{iso.LoadedIntoAppDomainBefore}`, after=`{iso.LoadedIntoAppDomainAfter}` → **Isolated: `{(iso.Isolated ? "PASS" : "FAIL")}`**.");
        sb.AppendLine();

        if (a.Benchmarks.Count > 0)
        {
            sb.AppendLine("### BenchmarkDotNet Latency Baselines");
            sb.AppendLine();
            sb.AppendLine("| Benchmark Class | Method | Parameters | Mean | Median | StdDev | Allocated |");
            sb.AppendLine("|---|---|---|---:|---:|---:|---:|");
            foreach (var row in a.Benchmarks)
            {
                sb.AppendLine(inv, $"| `{row.TypeName}` | `{row.Method}` | `{row.Parameters}` | {FormatDuration(row.MeanNanoseconds)} | {(row.MedianNanoseconds.HasValue ? FormatDuration(row.MedianNanoseconds.Value) : "—")} | {(row.StdDevNanoseconds.HasValue ? FormatDuration(row.StdDevNanoseconds.Value) : "—")} | {(row.AllocatedBytes.HasValue ? FormatBytes(row.AllocatedBytes.Value) : "—")} |");
            }

            sb.AppendLine();
        }

        // Section 4: Recommendation
        sb.AppendLine("## 4. Default Profile Recommendation (`full` vs `core`) & Schema Trimming");
        sb.AppendLine();
        sb.AppendLine(inv, $"**Recommended default profile**: `{r.RecommendedDefaultProfile}`");
        sb.AppendLine();
        sb.AppendLine(r.Headline);
        sb.AppendLine();
        sb.AppendLine("### Evidence");
        sb.AppendLine();
        foreach (var point in r.Rationale)
            sb.AppendLine(inv, $"- {point}");
        sb.AppendLine();

        sb.AppendLine("### Quantified Schema-Trimming Opportunities");
        sb.AppendLine();
        sb.AppendLine("| Area | Finding | Est. `cl100k` Savings | Est. `o200k` Savings | Risk | Suggested Action |");
        sb.AppendLine("|---|---|---:|---:|:---:|---|");
        foreach (var opp in r.SchemaTrimOpportunities)
        {
            sb.AppendLine(inv, $"| {opp.Area} | {opp.Finding} | ~{opp.EstimatedCl100kTokenSavings:N0} | ~{opp.EstimatedO200kTokenSavings:N0} | {opp.RiskLevel} | {opp.SuggestedAction} |");
        }

        sb.AppendLine();
        sb.AppendLine("### Tradeoffs & Open Considerations");
        sb.AppendLine();
        foreach (var tradeoff in r.OpenTradeoffs)
            sb.AppendLine(inv, $"- {tradeoff}");

        if (report.Workflows is { } w)
        {
            sb.AppendLine();
            AppendWorkflowSection(sb, w);
        }

        return sb.ToString();
    }

    private static void AppendMetricRow(StringBuilder sb, string label, string count, TokenMetrics m) =>
        sb.AppendLine(CultureInfo.InvariantCulture, $"| {label} | {count} | {m.Utf8Bytes:N0} | {m.Cl100kTokens:N0} | {m.O200kTokens:N0} |");

    private static void AppendCachingSurfaceRow(
        StringBuilder sb,
        string label,
        DiscoveryFootprintReport.SurfaceCachingOverhead surface) =>
        AppendProtocolComparisonRow(
            sb,
            label,
            surface.Protocol20251125WireResult,
            surface.Protocol20260728WireResult,
            surface.OverheadDelta,
            surface.TtlMs,
            surface.CacheScope,
            surface.ResultType);

    private static void AppendProtocolComparisonRow(
        StringBuilder sb,
        string label,
        TokenMetrics m2025,
        TokenMetrics m2026,
        TokenMetrics delta,
        long? ttlMs,
        string? cacheScope,
        string? resultType)
    {
        var inv = CultureInfo.InvariantCulture;
        var ttlCol = ttlMs.HasValue ? ttlMs.Value.ToString("N0", inv) : "—";
        var scopeCol = !string.IsNullOrEmpty(cacheScope) ? $"`{cacheScope}`" : "—";
        var typeCol = !string.IsNullOrEmpty(resultType) ? $"`{resultType}`" : "—";
        sb.AppendLine(inv, $"| {label} | {m2025.Cl100kTokens:N0} / {m2025.Utf8Bytes:N0} | {m2026.Cl100kTokens:N0} / {m2026.Utf8Bytes:N0} | {delta.Cl100kTokens:+#,0;-#,0;0} / {delta.O200kTokens:+#,0;-#,0;0} / {delta.Utf8Bytes:+#,0;-#,0;0} B | {ttlCol} | {scopeCol} | {typeCol} |");
    }

    private static void AppendFieldPairRow(StringBuilder sb, string label, TokenMetrics full, TokenMetrics core) =>
        sb.AppendLine(CultureInfo.InvariantCulture, $"| {label} | {full.Utf8Bytes:N0} | {full.Cl100kTokens:N0} | {full.O200kTokens:N0} | {core.Utf8Bytes:N0} | {core.Cl100kTokens:N0} | {core.O200kTokens:N0} |");

    private static void AppendOutlierTable(StringBuilder sb, string title, IReadOnlyList<DiscoveryFootprintReport.FieldOutlier> rows)
    {
        sb.AppendLine(CultureInfo.InvariantCulture, $"#### {title}");
        sb.AppendLine();
        sb.AppendLine("| Tool | Profile / Group | UTF-8 Bytes | `cl100k_base` | `o200k_base` | Share of Field (`cl100k`) |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|");
        foreach (var row in rows)
        {
            var tag = row.IsCore ? "`core`" : $"`{row.Group ?? "non-core"}`";
            sb.AppendLine(CultureInfo.InvariantCulture, $"| `{row.ToolName}` | {tag} | {row.Metrics.Utf8Bytes:N0} | {row.Metrics.Cl100kTokens:N0} | {row.Metrics.O200kTokens:N0} | {row.ShareOfFieldTotalCl100kPct:F1}% |");
        }

        sb.AppendLine();
    }

    private static void AppendComparisonTable(StringBuilder sb, string heading, IReadOnlyList<PayloadEfficiencyReport.ComparisonRow> rows)
    {
        sb.AppendLine(CultureInfo.InvariantCulture, $"### {heading}");
        sb.AppendLine();
        sb.AppendLine("| Scenario | Target | Optimized (`cl100k` / `o200k`) | Baseline (`cl100k` / `o200k`) | Savings (`cl100k` / `o200k`) | Compression (`cl100k`) |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|");
        foreach (var row in rows)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"| {row.Scenario} | `{row.Target}` | {row.Optimized.Cl100kTokens:N0} / {row.Optimized.O200kTokens:N0} ({row.OptimizedLabel}) | {row.Baseline.Cl100kTokens:N0} / {row.Baseline.O200kTokens:N0} ({row.BaselineLabel}) | **{row.Cl100kSavingsPct:F1}%** / {row.O200kSavingsPct:F1}% | {row.Cl100kCompressionRatio:F1}× |");
        }

        sb.AppendLine();
    }

    private static void AppendStartupRow(StringBuilder sb, ArchitectureBaselineReport.StartupLatencyMetrics s) =>
        sb.AppendLine(CultureInfo.InvariantCulture, $"| `{s.Profile}` | {s.Runs} | {s.MinMs:F1} | {s.MedianMs:F1} | {s.P95Ms:F1} | {s.MaxMs:F1} |");

    private static string FormatWireToolLabel(string toolName, string variant)
    {
        var trimmed = variant.Trim();
        if (string.Equals(trimmed, toolName, StringComparison.Ordinal))
            return $"`{toolName}`";

        if (trimmed.StartsWith(toolName + " ", StringComparison.Ordinal))
            trimmed = trimmed[(toolName.Length + 1)..].Trim();

        if (trimmed.StartsWith('(') && trimmed.EndsWith(')') && trimmed.Length > 2)
            trimmed = trimmed[1..^1].Trim();

        return string.IsNullOrEmpty(trimmed) ? $"`{toolName}`" : $"`{toolName}` ({trimmed})";
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1_048_576 => FormattableString.Invariant($"{bytes / 1_048_576.0:F2} MB"),
        >= 1_024 => FormattableString.Invariant($"{bytes / 1_024.0:F1} KB"),
        _ => FormattableString.Invariant($"{bytes:N0} B")
    };

    private static string FormatDuration(double nanoseconds) => nanoseconds switch
    {
        >= 1_000_000_000 => FormattableString.Invariant($"{nanoseconds / 1_000_000_000.0:F2} s"),
        >= 1_000_000 => FormattableString.Invariant($"{nanoseconds / 1_000_000.0:F2} ms"),
        >= 1_000 => FormattableString.Invariant($"{nanoseconds / 1_000.0:F2} us"),
        _ => FormattableString.Invariant($"{nanoseconds:F1} ns")
    };

    private static void AppendWorkflowSection(StringBuilder sb, WorkflowComparisonReport w)
    {
        var inv = CultureInfo.InvariantCulture;
        sb.AppendLine("## 5. Multi-Step Agent Workflow Comparisons & Break-Even Analysis");
        sb.AppendLine();
        sb.AppendLine(inv, $"Deterministic, offline scripted tool-call sequences executed live against the stdio MCP server in both `core` (upfront discovery: {w.UpfrontDiscoveryCore.Cl100kTokens:N0} `cl100k` / {w.UpfrontDiscoveryCore.O200kTokens:N0} `o200k`; `tools/list`: {w.UpfrontToolsListCore.Cl100kTokens:N0} / {w.UpfrontToolsListCore.O200kTokens:N0}) and `full` (upfront discovery: {w.UpfrontDiscoveryFull.Cl100kTokens:N0} `cl100k` / {w.UpfrontDiscoveryFull.O200kTokens:N0} `o200k`; `tools/list`: {w.UpfrontToolsListFull.Cl100kTokens:N0} / {w.UpfrontToolsListFull.O200kTokens:N0}) profiles with zero LLM API calls. Cumulative totals include upfront discovery plus every tool call's arguments and response text (`content[0].text`).");
        sb.AppendLine();

        sb.AppendLine("### End-to-End Workflow Cumulative Token Comparison");
        sb.AppendLine();
        sb.AppendLine("| Workflow | Calls | Sherlock Calls Only (`cl100k` / `o200k`) | `core` Total incl. Upfront (`cl100k` / `o200k`) | `full` Total incl. Upfront (`cl100k` / `o200k`) | Naive Baseline (`cl100k` / `o200k`) | Net Savings `core` / `full` (`cl100k`) | Net Savings `core` / `full` (`o200k`) |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var wf in w.Workflows)
        {
            sb.AppendLine(inv, $"| {wf.Title} | {wf.Core.CallCount} | {wf.Core.CallsTotal.Cl100kTokens:N0} / {wf.Core.CallsTotal.O200kTokens:N0} | {wf.Core.CumulativeIncludingUpfront.Cl100kTokens:N0} / {wf.Core.CumulativeIncludingUpfront.O200kTokens:N0} | {wf.Full.CumulativeIncludingUpfront.Cl100kTokens:N0} / {wf.Full.CumulativeIncludingUpfront.O200kTokens:N0} | {wf.NaiveBaseline.Total.Cl100kTokens:N0} / {wf.NaiveBaseline.Total.O200kTokens:N0} | **{FormatSignedPct(wf.Core.NetIncludingUpfrontCl100kSavingsPct)}** / **{FormatSignedPct(wf.Full.NetIncludingUpfrontCl100kSavingsPct)}** | {FormatSignedPct(wf.Core.NetIncludingUpfrontO200kSavingsPct)} / {FormatSignedPct(wf.Full.NetIncludingUpfrontO200kSavingsPct)} |");
        }

        var combined = w.CombinedSession;
        sb.AppendLine(inv, $"| **Combined {combined.WorkflowCount}-workflow session** | **{combined.TotalCallCount}** | **{combined.CoreCallsTotal.Cl100kTokens:N0} / {combined.CoreCallsTotal.O200kTokens:N0}** | **{combined.CoreCumulativeIncludingUpfront.Cl100kTokens:N0} / {combined.CoreCumulativeIncludingUpfront.O200kTokens:N0}** | **{combined.FullCumulativeIncludingUpfront.Cl100kTokens:N0} / {combined.FullCumulativeIncludingUpfront.O200kTokens:N0}** | **{combined.NaiveBaselineTotal.Cl100kTokens:N0} / {combined.NaiveBaselineTotal.O200kTokens:N0}** | **{FormatSignedPct(combined.CoreNetIncludingUpfrontCl100kSavingsPct)}** / **{FormatSignedPct(combined.FullNetIncludingUpfrontCl100kSavingsPct)}** | **{FormatSignedPct(combined.CoreNetIncludingUpfrontO200kSavingsPct)}** / **{FormatSignedPct(combined.FullNetIncludingUpfrontO200kSavingsPct)}** |");
        sb.AppendLine();

        sb.AppendLine("### Per-Workflow Step-by-Step Breakdown");
        sb.AppendLine();
        for (var idx = 0; idx < w.Workflows.Count; idx++)
        {
            var wf = w.Workflows[idx];
            sb.AppendLine(inv, $"#### {idx + 1}. {wf.Title} (`{wf.Id}`)");
            sb.AppendLine();
            sb.AppendLine(inv, $"- **Target**: `{wf.Target}`");
            sb.AppendLine(inv, $"- **Scope**: {wf.Description}");
            sb.AppendLine(inv, $"- **Single-run ROI (`cl100k_base`)**: calls-only {FormatSavingsPhrase(wf.Core.CallsOnlyCl100kSavingsPct)} ({wf.Core.CallsTotal.Cl100kTokens:N0} vs {wf.NaiveBaseline.Total.Cl100kTokens:N0}); including `tools/list` tax {FormatSavingsPhrase(wf.Core.NetIncludingToolsListCl100kSavingsPct)} (`core`) / {FormatSavingsPhrase(wf.Full.NetIncludingToolsListCl100kSavingsPct)} (`full`); including full upfront discovery {FormatSavingsPhrase(wf.Core.NetIncludingUpfrontCl100kSavingsPct)} (`core`) / {FormatSavingsPhrase(wf.Full.NetIncludingUpfrontCl100kSavingsPct)} (`full`).");
            sb.AppendLine();
            sb.AppendLine("| Step | Tool | Action | Args (`cl100k` / `o200k`) | Response (`cl100k` / `o200k`) | Step Total (`cl100k` / `o200k`) | Cumulative `core` (`cl100k`) | Cumulative `full` (`cl100k`) |");
            sb.AppendLine("|---:|---|---|---:|---:|---:|---:|---:|");
            for (var s = 0; s < wf.Core.Steps.Count; s++)
            {
                var coreStep = wf.Core.Steps[s];
                var fullCumCol = s < wf.Full.Steps.Count
                    ? wf.Full.Steps[s].CumulativeIncludingUpfront.Cl100kTokens.ToString("N0", inv)
                    : "—";
                sb.AppendLine(inv, $"| {coreStep.StepNumber} | `{coreStep.ToolName}` | {coreStep.Summary} | {coreStep.Arguments.Cl100kTokens:N0} / {coreStep.Arguments.O200kTokens:N0} | {coreStep.Response.Cl100kTokens:N0} / {coreStep.Response.O200kTokens:N0} | {coreStep.StepTotal.Cl100kTokens:N0} / {coreStep.StepTotal.O200kTokens:N0} | {coreStep.CumulativeIncludingUpfront.Cl100kTokens:N0} | {fullCumCol} |");
            }

            sb.AppendLine();
            sb.AppendLine(inv, $"**Naive baseline ({wf.NaiveBaseline.Total.Cl100kTokens:N0} `cl100k` / {wf.NaiveBaseline.Total.O200kTokens:N0} `o200k`)**: {wf.NaiveBaseline.Description}");
            foreach (var component in wf.NaiveBaseline.Components)
            {
                sb.AppendLine(inv, $"- {component.Label} (`{component.Source}`): {component.Metrics.Cl100kTokens:N0} `cl100k` / {component.Metrics.O200kTokens:N0} `o200k` ({component.Metrics.Utf8Bytes:N0} B)");
            }

            sb.AppendLine();
        }

        sb.AppendLine("### Exact Break-Even Analysis (Calls to Pay Back Upfront Discovery Tax)");
        sb.AppendLine();
        sb.AppendLine(inv, $"> {w.BreakEven.Summary}");
        sb.AppendLine();
        sb.AppendLine("| Workload / Call Pattern | Calls / Unit | Mean Savings / Call (`cl100k` / `o200k`) | Pay Back `tools/list` `core` (`cl100k` / `o200k`) | Pay Back `tools/list` `full` (`cl100k` / `o200k`) | Pay Back Full Upfront `core` (`cl100k` / `o200k`) | Pay Back Full Upfront `full` (`cl100k` / `o200k`) | Workflow Runs `core` / `full` (`cl100k`) |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var row in w.BreakEven.Scenarios)
        {
            var runsCol = row.CoreBreakEvenWorkflowRunsCl100k.HasValue || row.FullBreakEvenWorkflowRunsCl100k.HasValue
                ? FormattableString.Invariant($"{FormatBreakEvenCell(row.CoreBreakEvenWorkflowRunsCl100k)} / {FormatBreakEvenCell(row.FullBreakEvenWorkflowRunsCl100k)}")
                : "—";
            sb.AppendLine(inv, $"| {row.Name} | {row.CallsPerUnit} | {row.MeanSavingsPerCallCl100k:N1} / {row.MeanSavingsPerCallO200k:N1} | {FormatBreakEvenCell(row.CoreBreakEvenCallsToolsListCl100k)} / {FormatBreakEvenCell(row.CoreBreakEvenCallsToolsListO200k)} | {FormatBreakEvenCell(row.FullBreakEvenCallsToolsListCl100k)} / {FormatBreakEvenCell(row.FullBreakEvenCallsToolsListO200k)} | {FormatBreakEvenCell(row.CoreBreakEvenCallsUpfrontCl100k)} / {FormatBreakEvenCell(row.CoreBreakEvenCallsUpfrontO200k)} | {FormatBreakEvenCell(row.FullBreakEvenCallsUpfrontCl100k)} / {FormatBreakEvenCell(row.FullBreakEvenCallsUpfrontO200k)} | {runsCol} |");
        }
    }

    private static string FormatSignedPct(double pct) =>
        FormattableString.Invariant($"{pct:F1}%");

    private static string FormatSavingsPhrase(double pct) =>
        pct >= 0
            ? FormattableString.Invariant($"saves **{pct:F1}%**")
            : FormattableString.Invariant($"incurs **+{Math.Abs(pct):F1}%** net overhead");

    private static string FormatBreakEvenCell(int? count) =>
        count.HasValue ? count.Value.ToString("N0", CultureInfo.InvariantCulture) : "never";

    private static double SavingsPct(int baseline, int optimized) =>
        baseline > 0 ? Math.Round((baseline - optimized) * 100.0 / baseline, 1) : 0.0;
}

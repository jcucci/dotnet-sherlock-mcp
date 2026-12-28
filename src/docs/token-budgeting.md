# Token-Budgeting & Profile Selection Guide

A practical guide for developers and agent authors on getting maximum accuracy per token from **Sherlock MCP (`v4.0.1`)**.

Every number below is measured offline against the live stdio server (`cl100k_base` and `o200k_base` via `Microsoft.ML.Tokenizers`) and checked into [`context-footprint.json`](context-footprint.json) ([Markdown](context-footprint.md)). For full benchmark tables, 108-run live agent evaluation methodology, and raw datasets, see [`performance-and-context.md`](performance-and-context.md).

## Quick-Reference Rules

| Decision | Default Choice | Switch When… |
|---|---|---|
| **Tool profile** | `--profile full` (default, 40 tools, 15,869 `cl100k`) | Running alongside many other MCP servers near a strict tool-list ceiling → `--profile core` (24 tools, 12,036 `cl100k`) |
| **Assembly handles** | Direct `assemblyPath` for 1–2 calls | Expecting **≥3 calls** against the same assembly or passing `additionalAssemblies` → `open_assembly` (`asm_…`) |
| **Projection** | `projection='summary'` (default; saves **69.9%–88.5%**) | You already narrowed to specific types/members and need structured parameters, modifiers, or attributes → `projection='full'` |
| **Source / decompilation** | `get_member_source` or `decompile_member` (with `parameterTypes`) | You genuinely need an entire type's layout → `decompile_type` with a small `maxLines` |
| **XML documentation** | `get_xml_docs_for_type` / `get_xml_docs_for_member` | Never read raw NuGet `.xml` files into context (saves **99.9%–100.0%**) |
| **Pagination** | Keep default `maxItems` (50; 25 for `find_references_to`) or lower (`20–25`) | Follow `continuationToken` rather than requesting large unpaged dumps; `ResponseTooLarge` enforces a **100,000-char** ceiling |
| **Sherlock vs plain tools** | Sherlock for compiled DLLs, NuGet APIs, IL call graphs, API diffs, C# 14/15 | Plain `read_file` / `grep` for straightforward edits to local `.cs` or small `.csproj`/JSON files on disk |

---

## 1. Choosing `--profile full` vs `--profile core`

### Upfront Discovery Cost (`v4.0.1`)

After `outputSchema` compaction (`#172`) and description tightening (`#173`), Sherlock's upfront discovery footprint is compact in both profiles (measured over MCP `2025-11-25`):

| Profile | Tools | `tools/list` (`cl100k` / `o200k`) | Total Upfront Discovery (`cl100k` / `o200k`) | Equivalent C# Lines (`cl100k`) | `tools/list` `cacheScope` |
|---|---:|---:|---:|---:|:---:|
| **`full`** *(default)* | 40 | 14,709 / 15,453 (68.3 KB) | **15,869 / 16,637** (73.4 KB) | ~1,721 lines | `public` |
| **`core`** *(opt-in)* | 24 | 10,876 / 11,481 (50.0 KB) | **12,036 / 12,665** (55.1 KB) | ~1,305 lines | `private` |
| **Delta (`core − full`)** | −16 | **−3,833 (−26.1%)** / −3,972 (−25.7%) | **−3,833 (−24.2%)** / −3,972 (−23.9%) | −416 lines | — |

Total upfront discovery includes `initialize` (562 `cl100k`, of which `instructions` is 439), `prompts/list` (341), `resources/templates/list` (257), and `tools/list`. Under MCP `2026-07-28` (`server/discover` + 1-hour `ttlMs=3600000` caching hints), total upfront adds **+160 `cl100k`** (+575 B in `full`, +576 B in `core`, ~1.0%–1.3%).

> **Wire vs LLM context note**: The 22 non-loader core tools publish a compacted `outputSchema` (4,619 `cl100k` total: 31.4% of `full` `tools/list`, 42.5% of `core`) and return both `content[0].text` and `structuredContent` per the MCP spec. Spec-compliant hosts ingest **one** representation into LLM context, so the 2.17×–2.67× stdio wire byte multiplier on structured calls is not double context billing (see the client audit in [`context-footprint.md`](context-footprint.md#major-mcp-client-ingestion-audit-content-vs-structuredcontent--server-decision)).

### On-Demand Group Costs Under `core` (`load_tools`)

Under `core`, the 18 non-core tools are partitioned into 5 groups loaded on demand via `load_tools`:

| Group | Tools Added | Capabilities | `load_tools` Response (`cl100k` / `o200k`) | `tools/list` Delta (`cl100k` / `o200k`) | `tools/list` After (`cl100k`) |
|---|---:|---|---:|---:|---:|
| `decompile` | 1 | `decompile_type` | 281 / 290 | +250 / +257 | 11,126 |
| `config` | 2 | `get_runtime_options`, `update_runtime_options` | 581 / 589 | +582 / +590 | 11,458 |
| `project` | 5 | Solution/project evaluation, NuGet graph, `deps.json` | 789 / 819 | +893 / +919 | 11,769 |
| `metadata` | 6 | `analyze_assembly`, generics, nested types, attributes | 955 / 1,005 | +1,084 / +1,132 | 11,960 |
| `frameworks` | 4 | ASP.NET endpoints, DI registrations, EF entities, MediatR handlers | 1,307 / 1,361 | +1,370 / +1,426 | 12,246 |
| **All 5 combined** | **18** | Every deferred group | **3,913 / 4,064** | **+4,179 / +4,324** | **15,055** |

### The Crossover Point (Why `full` Is the Default)

Each `load_tools` call pays **twice**: the `load_tools` tool result stays in the conversation transcript, and `tools/list` expands by the newly registered schemas.

- **0 groups loaded**: `core` saves **3,833 `cl100k`** upfront (12,036 vs 15,869).
- **1 group loaded** (e.g., `frameworks`): effective `core` reaches **14,713 `cl100k`** (`12,036 + 1,307 + 1,370`), leaving only **1,156 tokens** of headroom.
- **2 groups loaded** (`frameworks` + `metadata`): effective `core` reaches **16,752 `cl100k`** — **883 tokens more than starting in `full`**.
- **All 5 groups loaded**: effective `core` reaches **20,128 `cl100k`** — **4,259 tokens more than `full`**.

Beyond raw tokens, loading groups mid-session has three practical costs:
1. **Prompt-cache invalidation**: mutating `tools/list` mid-conversation invalidates provider prompt-cache prefixes. In the 108-run live evaluation ([`performance-and-context.md`](performance-and-context.md#31-overall-arm-comparison-108-live-runs)), `full` achieved higher accuracy (**88.9% vs 80.6%**) and lower uncached input tokens (**36.7k vs 41.7k**) at the exact same **$0.0118/task** mean cost.
2. **Client refresh friction**: clients that don't handle `notifications/tools/list_changed` must fall back to `invoke_tool` (an extra round trip with untyped JSON arguments).
3. **Private tool-list caching**: `core` must advertise `cacheScope: private` instead of `public`.

### When to Choose Each Profile

- **Use `full` (default)** for dedicated .NET work, multi-turn sessions with prompt caching, or any session that touches framework patterns (`frameworks`), project graphs (`project`), or attribute/generic metadata (`metadata`).
- **Use `core`** when running Sherlock alongside several other MCP servers where combined tool descriptions risk tripping a client's tool-list ceiling (such as Claude Code's ~10% Tool Search threshold—the `sherlock` Claude Code plugin enables `core` by default) and your typical queries stay within the 22 core tools.

Enable `core` via CLI argument or environment variable (CLI flag wins):

```jsonc
{
  "servers": {
    "sherlock": {
      "command": "sherlock-mcp",
      "args": ["--profile", "core"]
      // or: "env": { "SHERLOCK_TOOL_PROFILE": "core" }
    }
  }
}
```

---

## 2. When to Use `open_assembly` Handles

Every tool that accepts `assemblyPath` also accepts `assemblyHandle` (`asm_…` returned by `open_assembly`). A handle encapsulates both the primary assembly path and any `additionalAssemblies`, persists across server restarts in `handles.json` (under `SHERLOCK_STATE_DIR`), and detects rebuilds automatically via `StaleAssemblyHandle`.

### Per-Call Savings & Exact Break-Even

Measured on a representative multi-assembly scope (`/workspace/contoso-platform/src/Contoso.Orders.Api/bin/Release/net10.0/Contoso.Orders.Api.dll` + 3 `additionalAssemblies`):

- **Raw path arguments per call**: **124 `cl100k`** / **138 `o200k`** (531 UTF-8 B)
- **Handle arguments per call**: **26 `cl100k`** / **28 `o200k`** (97 UTF-8 B) → saves **98 `cl100k` (−79.0%)** / **110 `o200k` (−79.7%)** per call
- **One-time `open_assembly` cost**: 111 args + 169 response = **280 `cl100k`** (123 + 181 = **304 `o200k`**)
- **Exact break-even**: **3 calls** (`cl100k` and `o200k`)

| Calls | Raw Path Args (`cl100k` / `o200k`) | Handle Args Only (`cl100k` / `o200k`) | Net incl. `open_assembly` (`cl100k` / `o200k`) | Net Savings (`cl100k` / `o200k`) |
|---:|---:|---:|---:|---:|
| 5 | 620 / 690 | 130 / 140 | 410 / 444 | **33.9%** / 35.7% |
| 10 | 1,240 / 1,380 | 260 / 280 | 540 / 584 | **56.5%** / 57.7% |
| 20 | 2,480 / 2,760 | 520 / 560 | 800 / 864 | **67.7%** / 68.7% |

**Practical rule**:
- For **1–2 quick calls** against a single DLL, pass `assemblyPath` directly—calling `open_assembly` adds net tokens and an extra turn.
- For **≥3 calls** against the same assembly—or **any** multi-assembly sweep using `additionalAssemblies`—call `open_assembly` first and reuse `assemblyHandle`.

---

## 3. Staying Lean by Default

Most wasted context in MCP sessions comes from response payloads, not tool schemas. Sherlock gives you five levers to keep responses tiny.

### 3.1 Start with `projection='summary'` (69.9%–88.5% Savings)

Fourteen enumerating and analysis tools support `projection` and default to `summary` (compact `{ kind, name, signature }` rows or summary counts), reserving `full` for structured parameters, custom attributes, and modifiers:

| Tool | Target | `summary` / Filtered (`cl100k`) | `full` / Broad (`cl100k`) | Savings |
|---|---|---:|---:|---:|
| `get_type_members` | `System.Text.Json.JsonSerializer` (`maxItems=50`) | 1,902 | 16,512 | **88.5%** (8.7×) |
| `compare_api_surface` | `Acme.Platform` v1 → v2 | 711 | 6,252 | **88.6%** (8.8×) |
| `get_types_from_assembly` | `Sherlock.MCP.Runtime.dll` (`maxItems=50`) | 1,348 | 8,233 | **83.6%** (6.1×) |
| `search_members` *(filtered vs broad)* | `System.Text.Json.dll`, `nameContains='Serialize'` | 1,037 | 5,056 | **79.5%** (4.9×) |
| `get_type_members` | `CSharpDecompiler` (`maxItems=50`) | 1,229 | 5,196 | **76.3%** (4.2×) |
| `find_references_to` | `System.Text.Json.dll` → `JsonSerializerOptions` | 1,392 | 5,659 | **75.4%** (4.1×) |
| `get_method_calls` | `MemberAnalysisService.GetMethodsPage` | 255 | 1,004 | **74.6%** (3.9×) |
| `find_implementations_of` | `ICSharpCode.Decompiler.dll` → `IAstVisitor` | 403 | 1,396 | **71.1%** (3.5×) |

**Pattern**: browse with `summary` (and `kinds`, `nameContains`, `hasAttributeContains`, or `namespaceFilter`), then escalate to `projection='full'` or `analyze_method` only for the specific symbols you care about.

### 3.2 Slice Single Members Instead of Whole Files or Types (95.9%–99.4% Savings)

| Approach | Target | Targeted (`cl100k`) | Whole File / Type (`cl100k`) | Savings |
|---|---|---:|---:|---:|
| `get_member_source` vs full `.cs` | `CSharpMemberScanner.Scan` | 226 | 8,736 | **97.4%** (38.6×) |
| `get_member_source` vs full `.cs` | `MemberAnalysisService.GetMethodsPage` | 316 | 7,784 | **95.9%** (24.6×) |
| `decompile_member` vs `decompile_type` | `CSharpDecompiler.DecompileTypeAsString(FullTypeName)` | 237 | 36,916 | **99.4%** (155.8×) |
| `decompile_member` vs `decompile_type` | `JsonSerializer.Serialize(object, Type, JsonSerializerOptions)` | 696 | 77,244 | **99.1%** (111.0×) |

**Pattern**: prefer `get_member_source` (reads original PDB/local/Source Link code with comments, falling back cleanly to decompiled C#) or `decompile_member`. Pass `parameterTypes` (e.g., `"object,Type,JsonSerializerOptions"`, or `""` for parameterless) on overloaded methods so you only pull the overload you need. Treat `decompile_type` as a last resort.

### 3.3 Query Targeted XML Docs Instead of Raw `.xml` Files (99.9%–100.0% Savings)

NuGet XML documentation files routinely exceed 100k–250k tokens. Query the single symbol instead:

- `get_xml_docs_for_type` (`ModelContextProtocol.Client.McpClient`): **67 vs 210,501 `cl100k`** (**100.0%**, 3,142×)
- `get_xml_docs_for_type` (`CSharpDecompiler`): **86 vs 252,466 `cl100k`** (**100.0%**, 2,936×)
- `get_xml_docs_for_member` (`System.Text.Json.JsonSerializer.Serialize`): **175 vs 129,861 `cl100k`** (**99.9%**, 742×)

### 3.4 Bound Pages with `maxItems` and `maxLines`

- **List/search tools** default to `maxItems=50` (`find_references_to` defaults to `25`, `compare_api_surface` to `100`; adjustable via `update_runtime_options`). Lowering `maxItems` cuts both JSON text and per-type `resource_link` blocks:
  - `get_types_from_assembly` (`maxItems=25` vs `200`): **709 vs 5,592 `cl100k`** (**87.3%**, 7.9×)
  - `get_type_members` (`maxItems=20` vs `500`): **796 vs 4,262 `cl100k`** (**81.3%**, 5.3×)
- **Source/decompilation tools** (`get_member_source`, `decompile_member`, `decompile_type`) default to `maxLines=400` (max `5,000`), clip lines over `2,000` characters, and stop a page automatically around **90,000 characters**. Paging `decompile_type` with `maxLines=80` vs unpaged cuts `CSharpDecompiler` from **36,916 → 1,041 `cl100k`** (**97.2%**, 35.5×). Because full decompilation is cached by file stamp, following `continuationToken` is cheap.

### 3.5 The 100,000-Character `ResponseTooLarge` Guardrail

`ResponseSizeHelper.MaxResponseSize` enforces a hard **100,000-character** ceiling on serialized envelopes (including estimated `resource_link` blocks). If a query would exceed that ceiling, Sherlock refuses to dump it into your context window and instead returns an `isError: true` payload with `code: "ResponseTooLarge"` plus tool-specific `suggestion`, `alternativeTools`, and `recommendedParams` (for example, `maxItems: 25`, `projection: "summary"`, `maxLines: 200`, or switching to `decompile_member`). Treat `ResponseTooLarge` as a signal to narrow filters or switch to `summary` rather than retrying with the same parameters.

---

## 4. Multi-Step Workflow ROI & When to Use Sherlock vs Plain Grep / File Reads

### Workflow Break-Even Summary

In the offline scripted workflow benchmarks ([`context-footprint.md` §5](context-footprint.md#5-multi-step-agent-workflow-comparisons--break-even-analysis)), paying the entire upfront discovery tax (`12,036` `core` / `15,869` `full` `cl100k`) breaks even quickly once queries touch compiled assemblies:

- **Understand an unfamiliar NuGet type & method** (5 calls: `open_assembly` → `get_type_info` → `get_type_members(summary)` → `get_xml_docs_for_member` → `decompile_member`): **15,203** `core` / **19,036** `full` total vs **207,105** naive baseline (**92.7% / 90.8%** net savings; pays back upfront in **1 call**).
- **Trace inbound IL callers & read one implementation** (3 calls: `open_assembly` → `find_references_to(analysisDepth='il')` → `get_member_source`): **15,781** `core` / **19,614** `full` total vs **55,760** grep + 13 `.cs` files (**71.7% / 64.8%** net savings; pays back upfront in **1 call**).
- **Small 2-call breaking-upgrade diff** (`compare_api_surface(summary)` + `decompile_member`): **930** calls-only vs **6,917** naive (**86.6%** calls-only savings); on a single tiny diff the upfront schema tax dominates, paying back across **3 workflow runs** (or 5–6 calls).
- **Combined 3-workflow session (10 calls)**: **19,878** `core` / **23,711** `full` total vs **269,782** naive (**92.6% / 91.2%** net savings).

In the 108-run live A/B/C evaluation ([`performance-and-context.md` §3](performance-and-context.md#3-end-to-end-agent-evaluation--break-even-analysis)), Sherlock `full` also cut turns from **14.3 → 9.3**, output tokens by **68.4%** (9,619 → 3,036), wall-clock latency **2.9×** (63.2 s → 21.6 s), and total billed cost by **31.4%** ($0.0172 → $0.0118) while raising accuracy from **70.5% → 88.9%**.

### When to Reach for Sherlock vs Plain Grep / File Reads

- **Use Sherlock** when truth lives in compiled binaries: verifying NuGet/BCL signatures & XML docs, tracing inbound/outbound IL calls across `async`/iterator state machines, diffing two versions of a library (`compare_api_surface`), reading C# 14 extension blocks or C# 15 unions/closed hierarchies, scanning zero-source frameworks (ASP.NET endpoints, DI, EF Core, MediatR), or slicing a single compiled method.
- **Use plain `read_file` / `grep`** when source is already local and small: editing local `.cs` files you already have open, checking small `.csproj` or `appsettings.json` files, or running single-turn uncached sessions where all truth is on disk. In the Category D local-source negative control ([`performance-and-context.md` §5](performance-and-context.md#5-honest-decision-matrix-when-to-use-sherlock-vs-grep--file-reads)), both approaches scored 100%, but plain file reads cost **$0.0010** vs **$0.0031–$0.0034** (**3.1×–3.4× cheaper**).

---

## 5. Regenerating & Verifying Numbers Offline

All footprint numbers in this guide are verified offline (no LLM API keys or network calls) by [`src/footprint`](../footprint/README.md).

### Fast Budget Check (Local & CI)

Verify live `tools/list` and `initialize.instructions` token/byte ceilings against `FootprintBudget.Default` and diff per-tool growth against `src/docs/context-footprint.json` (~1 second):

```bash
dotnet run -c Release --project src/footprint -f net10.0 -- --check
```

This same check runs automatically on every PR in `.github/workflows/ci.yml` and inside `dotnet test` via `src/unit-tests/FootprintBudgetTests.cs`. Current ceilings (`cl100k` / `o200k` / UTF-8 bytes):

| Surface | Checked-In Baseline | CI Ceiling |
|---|---:|---:|
| `tools/list` (`full`, 40 tools) | 14,709 / 15,453 / 68,334 B | 16,200 / 17,000 / 75,500 B |
| `tools/list` (`core`, 24 tools) | 10,876 / 11,481 / 49,969 B | 12,000 / 12,700 / 55,500 B |
| `initialize.instructions` | 439 / 443 / 2,067 B | 500 / 510 / 2,400 B |
| Max single-tool `description` | 106 / 107 / 395 B | 120 / 125 / 460 B |
| Max single-tool `outputSchema` | 535 / 585 / 2,343 B | 600 / 660 / 2,700 B |

### Regenerating `src/docs/context-footprint.{json,md}` Locally

```bash
# Optional: pack Release .nupkg and run BenchmarkDotNet so architecture baselines refresh too
dotnet pack src/server/Sherlock.MCP.Server.csproj -c Release --no-restore -o ./artifacts
dotnet run -c Release --project src/benchmarks -f net10.0 -- \
  --filter '*TypeMembers*' '*SearchMembers*' '*ReverseLookup*' '*Decompilation*' '*SourceSlicer*' \
  --job short

# Regenerate the checked-in footprint baseline reports
dotnet run -c Release --project src/footprint -f net10.0 -- \
  --json src/docs/context-footprint.json \
  --markdown src/docs/context-footprint.md \
  --benchmarks-dir BenchmarkDotNet.Artifacts/results \
  --startup-runs 5 \
  --deterministic
```

*(Pass `--preserve-architecture src/docs/context-footprint.json` if you only want to refresh schema/payload numbers without re-running BenchmarkDotNet.)*

### On-Demand GitHub Actions Workflow (`Benchmarks`)

The on-demand **`Benchmarks`** workflow ([`.github/workflows/benchmarks.yml`](../../.github/workflows/benchmarks.yml), triggered via `workflow_dispatch` with optional `filter` and `job` inputs) automates the full pipeline on `ubuntu-latest`:

1. Packs `Sherlock.MCP.Server.csproj` (`Release`) to `./artifacts`.
2. Runs `src/benchmarks` with the chosen `--filter` and `--job` (`dry` / `short` / `default`).
3. Runs `src/footprint` with `--out artifacts/footprint --benchmarks-dir BenchmarkDotNet.Artifacts/results --startup-runs 5 --deterministic`.
4. Uploads both `benchmark-results` and `context-footprint-report` (`footprint-report.md` + `footprint-report.json`) as workflow artifacts and appends the Executive Summary table to `$GITHUB_STEP_SUMMARY`.

See [`src/footprint/README.md`](../footprint/README.md) for the full CLI reference.

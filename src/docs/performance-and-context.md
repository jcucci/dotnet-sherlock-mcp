# Sherlock MCP — Performance, Context Efficiency & Break-Even Report

Every MCP server charges an upfront context-window tax before an agent makes its first tool call. This report puts exact, reproducible numbers on both sides of the ledger for **Sherlock MCP (`v4.1.0`)**:

- **The Tax** — exact UTF-8 bytes and `cl100k_base` / `o200k_base` tokens for discovery (`initialize`, `prompts/list`, `resources/templates/list`, `tools/list` in `full` vs `core`), per-field `outputSchema` overhead, and on-demand `load_tools` deltas.
- **The Payoff** — measured per-call payload reductions (`summary` vs `full` projections, single-member source slicing and decompilation, targeted XML docs, assembly handles, API diffs, pagination) and **108 live A/B/C agent evaluation runs** (`gemini-3.5-flash`, 12 deterministic tasks × 3 arms × 3 repetitions).
- **The Guardrails** — BenchmarkDotNet warm/cold/cache-hit latency baselines, Roslyn-free package footprint, `MetadataLoadContext` isolation proof, CI-enforced footprint budgets, and an honest decision matrix for when plain `grep`/file reads beat Sherlock.

All raw machine-readable datasets and companion guides are checked into the repository:

- Practical operator & agent-author guide: [`src/docs/token-budgeting.md`](token-budgeting.md)
- Offline context-footprint & runtime baselines: [`src/docs/context-footprint.json`](context-footprint.json) ([Markdown](context-footprint.md))
- 108-run live agent evaluation & break-even model: [`src/docs/agent-evaluation.json`](agent-evaluation.json) ([Markdown](agent-evaluation.md))
- Chart-ready web showcase datasets (JSON + CSV): [`src/docs/showcase/data/`](showcase/data/)

---

## Executive Summary

| Dimension | Baseline (No Sherlock) | Sherlock (`core`, 24 tools) | Sherlock (`full`, 40 tools) | Headline Takeaway |
|---|---:|---:|---:|---|
| **Upfront discovery (`cl100k` / `o200k`)** | 0 / 0 | 12,036 / 12,665 | 15,869 / 16,637 | `full` ≈ **1,721 lines of C#** (leaner than pre-trim `core` at 18,786) |
| **`tools/list` only (`cl100k` / `o200k`)** | 0 / 0 | 10,876 / 11,481 | 14,709 / 15,453 | Schema trimming (`#172`+`#173`) cut `tools/list` by **33.4%** (`full`) / **37.0%** (`core`) |
| **Agent accuracy (108 runs, 12 tasks)** | 70.5% | 80.6% | **88.9%** | **+18.4 pp** accuracy (`+25.0 pp` pass rate: 63.9% → 88.9%) |
| **Agent accuracy — Category C (upgrade & arch)** | 55.6% | **100.0%** | **100.0%** | **100% accuracy / 0% hallucinations** vs 55.6% / 75.0% baseline |
| **Hallucination rate (overall)** | 47.6% | 45.2% | **28.6%** | **−19.0 pp** fewer hallucination traps tripped |
| **Mean cost per task (billed USD)** | $0.0172 | **$0.0118** | **$0.0118** | **31.4% cheaper** end-to-end despite upfront schema tax |
| **Mean wall-clock latency per task** | 63.2 s | 21.7 s | **21.6 s** | **2.9× faster** (9.25 turns vs 14.28 turns; 3,036 vs 9,619 output tokens) |
| **Negative control (Category D — local `.cs`)** | **$0.0010** (100%) | $0.0031 (100%) | $0.0034 (100%) | **Plain file reads are 3.1×–3.4× cheaper** when source is on disk |
| **Runtime latency (`get_type_members`)** | — | 36.3–37.0 µs (cache hit) | 109.5–138.5 µs (warm) | Cold load 3.55–8.17 ms; server startup median **142–143 ms** (−57.5% via `#180`) |
| **Install size & safety** | — | **7.66 MB** `.nupkg` | **0** Roslyn refs | `MetadataLoadContext` isolation **PASS** (zero user code executed) |

---

## 1. Upfront Context Tax (`full` vs `core` & Schema Trimming Impact)

### 1.1 Protocol Handshake & Discovery Surfaces

Measured live over stdio against `Sherlock.MCP.Server` `4.1.0` on `.NET 10.0.15` using offline `Microsoft.ML.Tokenizers` (`3.0.0`) with both `cl100k_base` and `o200k_base` (MCP `2025-11-25` shown below; MCP `2026-07-28` `server/discover` + 1-hour `ttlMs=3600000` caching hints add **+160 `cl100k` / +575 B** [+1.01% of `full` upfront] — see [`context-footprint.md`](context-footprint.md#mcp-2026-07-28-serverdiscover--caching-hints-vs-2025-11-25-initialize)):

| MCP Surface | Count | UTF-8 Bytes | `cl100k_base` | `o200k_base` | Notes |
|---|---:|---:|---:|---:|---|
| `initialize` (wire result) | 1 | 2,403 | 562 | 568 | Includes `instructions` (439 / 443 tok), `serverInfo` (19), `capabilities` (33) |
| `prompts/list` | 3 | 1,547 | 341 | 348 | `explore_package`, `explain_type`, `who_calls` |
| `resources/templates/list` | 3 | 1,151 | 257 | 268 | Type, XML doc, and NuGet URI templates |
| `tools/list` (`full` profile — default) | 40 | 68,334 | 14,709 | 15,453 | Every analysis tool directly callable (`cacheScope: public`) |
| `tools/list` (`core` profile — opt-in) | 24 | 49,969 | 10,876 | 11,481 | 22 core tools + `load_tools` / `invoke_tool` (`cacheScope: private`) |
| **Total upfront (`full`)** | **47** | **73,435** | **15,869** | **16,637** | **≈ 1,721 lines of C#** (`1.73×` decompiled `MemberAnalysisService`) |
| **Total upfront (`core`)** | **31** | **55,070** | **12,036** | **12,665** | **≈ 1,305 lines of C#** (`1.31×` decompiled `MemberAnalysisService`); saves **3,833 `cl100k` (−24.2%)** |

> **Relatable scale**: Using `src/runtime/MemberAnalysisService.cs` (844 lines, 7,784 `cl100k` / 8,023 `o200k` tokens → **9.22 `cl100k` tokens/line**), loading the entire 40-tool `full` surface costs the equivalent of opening roughly **two medium C# source files** (~1,721 lines).

### 1.2 Before & After Schema Trimming (`#172` + `#173`) and CI Budgets (`#178`)

After the initial `#168` audit (commit `c32cb91`), two targeted engineering changes cut roughly one-third of the upfront schema footprint without removing any tool capability:

- **`OutputSchemaCompactor` (`#172`)**: strips nested `required` and implied container `type` boilerplate and hoists repeated sub-schemas into short `$defs`/`$ref` entries at startup while keeping root envelope validation intact.
- **Description tightening (`#173`)**: trimmed repeated parameter boilerplate and long outlier descriptions across all 42 tools and `ServerInstructions`.
- **Automated budget guard (`#178`)**: `FootprintBudgetTests` (`dotnet test`) and `src/footprint --check` fail CI if any surface exceeds its ceiling.

| Surface | Pre-Trim (`c32cb91`) `cl100k` | Post-Trim (`4.1.0`) `cl100k` | Reduction | CI Budget Ceiling (`cl100k` / `o200k` / Bytes) |
|---|---:|---:|---:|---:|
| `initialize.instructions` | 772 | **439** | **−43.1%** | 500 / 510 / 2,400 B |
| `tools/list` (`full`, 40 tools) | 22,099 | **14,709** | **−33.4%** | 16,200 / 17,000 / 75,500 B |
| `tools/list` (`core`, 24 tools) | 17,266 | **10,876** | **−37.0%** | 12,000 / 12,700 / 55,500 B |
| Total upfront (`full`) | 23,619 | **15,869** | **−32.8%** | — |
| Total upfront (`core`) | 18,786 | **12,036** | **−35.9%** | — |
| `full` `outputSchema` (22 tools) | 7,462 | **4,619** | **−38.1%** | Max single tool: 600 / 660 / 2,700 B |
| `full` `description` (40 tools) | 3,318 | **1,676** | **−49.5%** | Max single tool: 120 / 125 / 460 B |
| `full` `inputSchema` (40 tools) | 9,489 | **6,588** | **−30.6%** | — |

Post-trim `full` (40 tools, **15,869** `cl100k`) is **15.5% smaller** than pre-trim `core` (24 tools, 18,786 `cl100k`).

### 1.3 Per-Field Breakdown of `tools/list` (`outputSchema` Share)

| Field | `full` UTF-8 B | `full` `cl100k` | `full` Share | `core` UTF-8 B | `core` `cl100k` | `core` Share |
|---|---:|---:|---:|---:|---:|---:|
| `inputSchema` | 30,905 | 6,588 | 44.8% | 18,520 | 3,947 | 36.3% |
| `outputSchema` (22 structured core tools) | 20,644 | 4,619 | **31.4%** | 20,644 | 4,619 | **42.5%** |
| `description` | 8,246 | 1,676 | 11.4% | 5,587 | 1,184 | 10.9% |
| `annotations` | 3,900 | 983 | 6.7% | 2,309 | 587 | 5.4% |
| JSON structure & keys | 2,923 | 403 | 2.7% | 1,899 | 267 | 2.5% |
| `name` | 858 | 222 | 1.5% | 505 | 139 | 1.3% |
| `title` / other metadata | 858 | 218 | 1.5% | 505 | 133 | 1.2% |
| **Total `tools/list`** | **68,334** | **14,709** | **100%** | **49,969** | **10,876** | **100%** |

`outputSchema` is published on the 22 non-loader core tools (`load_tools` and `invoke_tool` omit it). Its largest contributors after compaction are `get_type_members` (535 `cl100k`), `compare_api_surface` (380), and `get_type_hierarchy` (379).

### 1.4 Per-Group `load_tools` Cost Under `core`

| On-Demand Group | Added Tools | `load_tools` Response (`cl100k` / `o200k`) | `tools/list` Delta (`cl100k` / `o200k`) | `tools/list` After (`cl100k`) |
|---|---:|---:|---:|---:|
| `frameworks` | 4 | 1,307 / 1,361 | +1,370 / +1,426 | 12,246 |
| `metadata` | 6 | 955 / 1,005 | +1,084 / +1,132 | 11,960 |
| `project` | 5 | 789 / 819 | +893 / +919 | 11,769 |
| `config` | 2 | 581 / 589 | +582 / +590 | 11,458 |
| `decompile` | 1 | 281 / 290 | +250 / +257 | 11,126 |
| **All 5 groups combined** | **18** | **3,913 / 4,064** | **+4,179 / +4,324** | **15,055** |

Because each `load_tools` call pays **both** its tool-result response and the subsequent `tools/list` expansion, loading **2 groups** (`frameworks` + `metadata`) brings effective `core` discovery to **16,752 `cl100k` tokens** — **883 tokens more than starting in `full` (15,869)**, before accounting for prompt-cache prefix invalidation. For practical profile selection, handle break-even, and response-sizing rules of thumb, see [`token-budgeting.md`](token-budgeting.md).

---

## 2. Per-Call Payload Efficiency ("The Payoff")

Measured live over stdio against a fixed 7-assembly corpus (`Sherlock.MCP.Runtime.dll`, `ICSharpCode.Decompiler.dll`, `ModelContextProtocol.Core.dll`, `ModelContextProtocol.dll`, `System.Text.Json.dll`, and the deterministic Roslyn `Acme.Platform` v1/v2 pair).

### 2.1 `summary` vs `full` Projections (67.3%–88.5% Reduction)

Most enumerating tools default to `projection='summary'` (returning compact `{ kind, name, signature }` entries) and reserve `projection='full'` for calls that need structured parameters, modifiers, or custom attributes. Across all 9 measured projection scenarios, **`summary` cuts payload tokens by 67.3%–88.5% (`3.1×–8.7×` compression)**:

| Tool & Scenario | Target | `summary` / Filtered (`cl100k` / `o200k`) | `full` / Broad (`cl100k` / `o200k`) | Savings (`cl100k`) | Compression |
|---|---|---:|---:|---:|---:|
| `get_type_members` | `System.Text.Json.JsonSerializer` (`maxItems=50`) | 1,902 / 2,012 | 16,512 / 17,287 | **88.5%** | **8.7×** |
| `get_types_from_assembly` | `Sherlock.MCP.Runtime.dll` (`maxItems=50`) | 1,336 / 1,383 | 8,221 / 8,409 | **83.7%** | **6.2×** |
| `get_types_from_assembly` | `ICSharpCode.Decompiler.dll` (`maxItems=50`) | 1,355 / 1,410 | 8,094 / 8,263 | **83.3%** | **6.0×** |
| `search_members` (filtered vs broad) | `System.Text.Json.dll`, `nameContains='Serialize'` | 1,037 / 1,106 | 5,056 / 5,428 | **79.5%** | **4.9×** |
| `get_type_members` | `CSharpDecompiler` (`maxItems=50`) | 1,229 / 1,225 | 5,196 / 5,273 | **76.3%** | **4.2×** |
| `find_references_to` | `System.Text.Json.dll` → `JsonSerializerOptions` | 1,392 / 1,446 | 5,659 / 5,986 | **75.4%** | **4.1×** |
| `get_method_calls` | `MemberAnalysisService.GetMethodsPage` | 255 / 257 | 1,004 / 1,033 | **74.6%** | **3.9×** |
| `find_implementations_of` | `ICSharpCode.Decompiler.dll` → `IAstVisitor` | 403 / 421 | 1,396 / 1,450 | **71.1%** | **3.5×** |
| `find_references_to` | `Sherlock.MCP.Runtime.dll` → `RuntimeOptions` | 405 / 419 | 1,237 / 1,280 | **67.3%** | **3.1×** |

### 2.2 Single-Member Slicing vs Whole-File / Whole-Type Dumps (95.5%–99.4% Reduction)

| Tool & Comparison | Target | Targeted Slice (`cl100k` / `o200k`) | Whole File / Type (`cl100k` / `o200k`) | Savings (`cl100k`) | Compression |
|---|---|---:|---:|---:|---:|
| `decompile_member` vs `decompile_type` | `CSharpDecompiler.DecompileTypeAsString(FullTypeName)` | 237 / 247 | 36,916 / 37,057 | **99.4%** | **155.8×** |
| `decompile_member` vs `decompile_type` | `JsonSerializer.Serialize(object, Type, JsonSerializerOptions)` | 696 / 711 | 77,244 / 79,234 | **99.1%** | **111.0×** |
| `get_member_source` vs whole `.cs` file | `CSharpMemberScanner.Scan` (1,303-line file) | 260 / 264 | 8,736 / 8,727 | **97.0%** | **33.6×** |
| `get_member_source` vs whole `.cs` file | `MemberAnalysisService.GetMethodsPage` (844-line file) | 347 / 359 | 7,784 / 8,023 | **95.5%** | **22.4×** |

### 2.3 Targeted XML Docs vs Raw NuGet `.xml` Files (99.9%–100.0% Reduction)

| Tool | Target | Sherlock (`cl100k` / `o200k`) | Raw `.xml` File (`cl100k` / `o200k`) | Savings (`cl100k`) | Compression |
|---|---|---:|---:|---:|---:|
| `get_xml_docs_for_type` | `ModelContextProtocol.Client.McpClient` | 67 / 67 | 210,501 / 211,979 (1.06 MB) | **100.0%** | **3,141.8×** |
| `get_xml_docs_for_type` | `ICSharpCode.Decompiler.CSharp.CSharpDecompiler` | 86 / 86 | 252,466 / 252,546 (1.17 MB) | **100.0%** | **2,935.7×** |
| `get_xml_docs_for_member` | `System.Text.Json.JsonSerializer.Serialize` | 175 / 181 | 129,861 / 131,719 (585.6 KB) | **99.9%** | **742.1×** |

### 2.4 API Surface Diff, Pagination Bounds, and Assembly Handles

- **`compare_api_surface`** (`Acme.Platform` v1 → v2, 9 breaking changes; types `+2/−1/~1`, members `+68/−2/~4`):
  - `projection='summary'`: **711 `cl100k`** (725 `o200k`, 3,065 B) — **87.6% smaller** than dumping both sides (5,742 `cl100k`), **88.6% smaller** than `projection='full'` (6,252 `cl100k`), and **51.9% smaller** than a raw unified text diff (1,479 `cl100k`) while adding explicit breaking-change classification and reasons.
- **Pagination (`maxItems` / `maxLines`)**:
  - `get_types_from_assembly` (`ICSharpCode.Decompiler.dll`, `maxItems=25` vs `200`): **709 vs 5,592 `cl100k`** (**87.3%**, `7.9×`).
  - `get_type_members` (`JsonSerializer`, `maxItems=20` vs `500`): **796 vs 4,262 `cl100k`** (**81.3%**, `5.3×`).
  - `decompile_type` (`CSharpDecompiler`, `maxLines=80` vs unpaged): **1,041 vs 36,916 `cl100k`** (**97.2%**, `35.5×`).
- **Assembly handles (`open_assembly` + `asm_…`)**:
  - Representative multi-assembly scope (primary DLL + 3 `additionalAssemblies`): per-call arguments drop from **124 → 26 `cl100k` tokens** (**−79.0%**). Including the one-time `open_assembly` call (111 args + 169 response = 280 `cl100k`), handles **break even at 3 calls** and deliver **33.9% / 56.5% / 67.7% net argument savings** over 5 / 10 / 20 calls.
- **Deterministic multi-step workflows (`#175`)**:
  - Across 3 scripted offline workflows (10 total tool calls: breaking upgrade audit, unfamiliar NuGet type/method investigation, and inbound IL caller trace + source slice), cumulative tokens including full upfront discovery are **19,929 (`core`) / 23,762 (`full`) `cl100k`** vs **269,782** naive baseline (**92.6% / 91.2%** net savings; pays back upfront in **1 call** on average — see [`context-footprint.md` §5](context-footprint.md#5-multi-step-agent-workflow-comparisons--break-even-analysis)).
- **`structuredContent` wire vs. LLM context audit (`#177`)**:
  - The 22 structured core tools return both `content[0].text` and `structuredContent` per the MCP spec (`2.17×–2.67×` stdio wire bytes without resource links). Spec-compliant hosts (Claude Code, VS Code/Copilot, Cursor, Antigravity) ingest **one** representation into LLM context, so wire duplication does not double-bill prompt tokens (see [`context-footprint.md`](context-footprint.md#major-mcp-client-ingestion-audit-content-vs-structuredcontent--server-decision)).

---

## 3. End-to-End Agent Evaluation & Break-Even Analysis

To measure real-world impact beyond static payload sizes, [`src/eval`](../eval/README.md) ran **108 live agent evaluations** (`gemini-3.5-flash`, 12 deterministic tasks × 3 arms × 3 repetitions; `MaxTurns = 20`) comparing:

1. **Baseline (`baseline`)**: sandboxed `list_files`, `read_file`, `grep_files`, and `run_shell` (with `dotnet` SDK available; no web access, no `ilspycmd`, no MCP servers).
2. **Sherlock (`sherlock-core`)**: `Sherlock.MCP.Server --profile core` (24 tools + on-demand groups) alongside the same workspace tools.
3. **Sherlock (`sherlock-full`)**: `Sherlock.MCP.Server --profile full` (all 40 tools upfront) alongside the same workspace tools.

Every task is graded deterministically against machine-checked JSON ground truth assertions, including explicit **hallucination traps** (e.g., removed `SseClientTransport`, stale `Task<CallToolResponse>`, raw `<G>$` / `MoveNext` compiler skeletons, or wrong breaking-change counts).

### 3.1 Overall Arm Comparison (108 Live Runs)

| Arm | Runs | Accuracy | Pass Rate | Hallucination Rate | Upfront Schema (`cl100k`) | Mean Uncached In | Mean Cache Read | Mean Out | Mean Tool Payload (`cl100k`) | Mean Cost ($) | Mean Turns | Failed Calls | Mean Latency |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Baseline (No Sherlock) | 36 | 70.5% | 63.9% | 47.6% | 0 | 48,671 | 111,375 | 9,619 | 8,111 | $0.0172 | 14.28 | 2.97 | 63.2 s |
| Sherlock (`core`) | 36 | 80.6% | 80.6% | 45.2% | 12,036 | 41,698 | 97,454 | 3,143 | 6,269 | $0.0118 | 9.78 | 0.25 | 21.7 s |
| Sherlock (`full`) | 36 | **88.9%** | **88.9%** | **28.6%** | 15,869 | **36,674** | 119,648 | **3,036** | **5,113** | **$0.0118** | **9.25** | **0.08** | **21.6 s** |

Why did Sherlock finish **31.4% cheaper** and **2.9× faster** despite paying 15.9k upfront schema tokens? Without Sherlock, the Baseline agent repeatedly spent 13–20 turns, 60–111 s, and ~9.6k output tokens writing, compiling, debugging, and re-running throwaway `dotnet new console` reflection/IL scripts (averaging **2.97 failed tool calls/task** vs **0.08** with Sherlock `full`).

### 3.2 Results by Task Category

| Category | Arm | Accuracy | Pass Rate | Hallucination Rate | Mean Uncached In | Mean Tool Payload (`cl100k`) | Mean Cost ($) | Mean Turns | Mean Latency |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| **A. Compiled NuGet API Verification** (3 tasks) | `baseline` | 77.8% | 77.8% | 27.8% | 59,907 | 9,172 | $0.0214 | 17.78 | 79.0 s |
| | `sherlock-core` | 66.7% | 66.7% | 50.0% | 53,281 | 11,532 | $0.0143 | 11.78 | 21.7 s |
| | `sherlock-full` | 77.8% | 77.8% | 33.3% | 48,867 | 9,348 | $0.0155 | 11.89 | 25.6 s |
| **B. Semantic IL & Modern C# Queries** (3 tasks) | `baseline` | 63.5% | 55.6% | 50.0% | 60,038 | 10,650 | $0.0222 | 16.11 | 84.5 s |
| | `sherlock-core` | 55.6% | 55.6% | 83.3% | 54,135 | 4,715 | $0.0161 | 14.11 | 34.3 s |
| | `sherlock-full` | **77.8%** | **77.8%** | 50.0% | 43,657 | **3,875** | **$0.0149** | 12.44 | 30.4 s |
| **C. Upgrade, Dependency & Architecture** (4 tasks) | `baseline` | 55.6% | 41.7% | 75.0% | 54,423 | 9,336 | $0.0185 | 15.75 | 64.0 s |
| | `sherlock-core` | **100.0%** | **100.0%** | **0.0%** | 36,408 | 6,495 | $0.0111 | 8.67 | 20.2 s |
| | `sherlock-full` | **100.0%** | **100.0%** | **0.0%** | **33,145** | **5,253** | **$0.0109** | **8.17** | **19.8 s** |
| **D. Local-Source Control — Negative Cases** (2 tasks) | `baseline` | **100.0%** | **100.0%** | **0.0%** | **3,264** | 264 | **$0.0010** | 3.33 | 6.0 s |
| | `sherlock-core` | 100.0% | 100.0% | 0.0% | 16,246 | 255 | $0.0031 | 2.50 | 5.6 s |
| | `sherlock-full` | 100.0% | 100.0% | 0.0% | 14,969 | 338 | $0.0034 | 2.67 | 6.1 s |

#### Key Empirical Findings & Transparent Trace Notes

1. **Why `full` beat `core` empirically (`#176` + `#169`)**: `core` discovered the expected on-demand group in **6/6 (100%)** runs on `C2`/`C3` (adding only `+0.33` turns on those tasks and `+0.53` overall). Even so, `full` outperformed `core` on accuracy (**88.9% vs 80.6%**), uncached input tokens (**36.7k vs 41.7k**), and cache read utilization (**119.6k vs 97.5k**) at the exact same **$0.0118** mean cost. Mid-session `load_tools` mutates the tool schema and invalidates prompt-cache prefixes—independently confirming `full` as the right zero-config default, with `core` kept opt-in (`--profile core` / `SHERLOCK_TOOL_PROFILE=core`) and default for the Claude Code plugin.
2. **Honest negative control (`Category D`)**: On straightforward local-source tasks (`D1`, `D2`), all three arms scored **100.0%**, but Baseline cost **$0.0010** (3,264 uncached input tokens) vs **$0.0031** (`core`) and **$0.0034** (`full`)—**3.1×–3.4× cheaper** with zero MCP upfront schema tax.
3. **Transparent trace anomaly (`A3` & `B1`)**: On `A3` (`ContentBlock` subclasses / `IClientTransport` / `IMcpServerBuilder`) and `B1` (multi-assembly async/iterator inbound IL callers), Sherlock returned the exact target hits on turns 1–3 (`find_implementations_of` / `find_references_to`), but `gemini-3.5-flash` then spent turns 4–20 sequentially double-checking every individual subclass or caller via `get_type_info`/`get_method_calls` and hit the `MaxTurns = 20` ceiling before emitting its final JSON (`33%` pass rate in `full`, `0%` in `core`, vs `67%` in Baseline). This is an agentic stop-condition behavior under a 20-turn cap rather than missing metadata from Sherlock, and it is included unmodified in the headline averages above.

### 3.3 Break-Even Analysis

#### Lookups Needed to Pay Back Upfront Schema Tax

Upfront schema tax is **12,036 `cl100k`** (`core`) vs **15,869 `cl100k`** (`full`, delta `3,833`). Modeling both one-time amortization and multi-turn prompt caching (Anthropic `1.25×` cache write / `0.10×` read; OpenAI `1.0×` write / `0.50×` read):

| Lookup Scenario | Per-Lookup Savings (`cl100k`) | `core` Amortized | `full` Amortized | `core` Anthropic 90% Cache | `full` Anthropic 90% Cache | `core` OpenAI 50% Cache | `full` OpenAI 50% Cache |
|---|---:|---:|---:|---:|---:|---:|---:|
| XML doc lookup vs raw NuGet `.xml` (`McpClient`) | 210,434 | **1** | **1** | **1** | **1** | **1** | **1** |
| `decompile_member` vs `decompile_type` (`CSharpDecompiler`) | 36,679 | **1** | **1** | **1** | **1** | **1** | **1** |
| `get_type_members` `summary` vs `full` (`JsonSerializer`) | 14,610 | **1** | **2** | **2** | **2** | **1** | **2** |
| `get_member_source` vs whole `.cs` (`MemberAnalysisService`) | 7,468 | **2** | **3** | **3** | **4** | 5 | never |
| `compare_api_surface` `summary` vs raw both-sides dump | 5,031 | **3** | **4** | **4** | **6** | never | never |
| Empirical non-control task mean tool-payload saving | 2,209 | 6 | 8 | 14 | 30 | never | never |

> **Note on total cost vs payload-only break-even**: The payload-only row above ignores **turn reduction** and **output-token savings**. In the live 108-run evaluation, Sherlock cut mean output tokens by **68.4%** (9,619 → 3,036, which are priced ~5×–10× higher than cached input tokens) and cut turns from 14.3 → 9.3, making Sherlock `full` **31.4% cheaper overall on single tasks** across Categories A–C.

#### Multi-Turn Upfront Schema Tax Accumulation (`cl100k` Effective Input Tokens)

| Session Turns | `core` Uncached | `full` Uncached | `core` Anthropic Cached (1.25×/0.10×) | `full` Anthropic Cached | `core` OpenAI Cached (1.0×/0.50×) | `full` OpenAI Cached | `full − core` (Anthropic Cached) |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 12,036 | 15,869 | 15,045 | 19,836 | 12,036 | 15,869 | +4,791 |
| 3 | 36,108 | 47,607 | 17,452 | 23,010 | 24,072 | 31,738 | +5,558 |
| 5 | 60,180 | 79,345 | 19,859 | 26,184 | 36,108 | 47,607 | +6,324 |
| 10 | 120,360 | 158,690 | 25,877 | 34,118 | 66,198 | 87,280 | +8,241 |
| 20 | 240,720 | 317,380 | 37,913 | 49,987 | 126,378 | 166,624 | +12,074 |

#### `core` On-Demand Group Loading Crossover vs `full`

| Groups Loaded | Added Tools | Cumulative `load_tools` Response (`cl100k`) | Cumulative `tools/list` Delta (`cl100k`) | Effective `core` (`cl100k`) | `full` (`cl100k`) | Remaining `core` Advantage |
|---|---:|---:|---:|---:|---:|---:|
| None (`core` only) | 0 | 0 | +0 | 12,036 | 15,869 | **+3,833** |
| `frameworks` (1) | 4 | 1,307 | +1,370 | 14,713 | 15,869 | **+1,156** |
| `frameworks + metadata` (2) | 10 | 2,262 | +2,454 | 16,752 | 15,869 | **−883** |
| `+ project` (3) | 15 | 3,051 | +3,347 | 18,434 | 15,869 | **−2,565** |
| `+ config` (4) | 17 | 3,632 | +3,929 | 19,597 | 15,869 | **−3,728** |
| `+ decompile` (all 5) | 18 | 3,913 | +4,179 | 20,128 | 15,869 | **−4,259** |

---

## 4. Runtime Speed, Package Size & Safety Proofs

### 4.1 BenchmarkDotNet Warm / Cold / Cache-Hit Latency Baselines

Measured via `src/benchmarks` (`--job short`) on `.NET 10.0.15` (Linux x64). Corpus: `small` = `Sherlock.MCP.Runtime.dll` (889.5 KB), `large` = `Microsoft.CodeAnalysis.CSharp.dll` (+ `Microsoft.CodeAnalysis.dll`), `nuget` = `ICSharpCode.Decompiler.dll` (3.00 MB).

| Scenario | Corpus / Scope | Response Cache Hit | Warm Contexts | Cold (Fresh Service Graph) | Key Speedup |
|---|---|---:|---:|---:|---|
| `get_type_members` (`TypeMembersBenchmarks`) | `small` | **36.27 µs** (34.0 KB) | 109.49 µs (179.0 KB) | 3.55 ms (3.15 MB) | **98×** cache vs cold |
| `get_type_members` (`TypeMembersBenchmarks`) | `large` | **37.00 µs** (34.2 KB) | 138.45 µs (221.9 KB) | 8.17 ms (12.52 MB) | **221×** cache vs cold |
| `search_members` (`SearchMembersBenchmarks`) | `small` | — | **78.02 µs** (73.1 KB) | 7.17 ms (10.95 MB) | **92×** warm vs cold |
| `search_members` (`SearchMembersBenchmarks`) | `large` | — | **177.26 µs** (218.7 KB) | 20.57 ms (28.23 MB) | **116×** warm vs cold |
| `search_members` (`SearchMembersBenchmarks`) | `nuget` | — | **239.43 µs** (214.5 KB) | 41.46 ms (67.76 MB) | **173×** warm vs cold |
| `find_implementations_of` (`ReverseLookup`) | 3 assemblies | — | **120.03 µs** (205.4 KB) | 15.00 ms (21.18 MB) | **125×** warm vs cold |
| `find_references_to` (signatures) | 3 assemblies | — | **1.08 ms** (4.79 MB) | 69.44 ms (76.83 MB) | **64×** warm vs cold |
| `find_references_to` (`analysisDepth='il'`) | 3 assemblies | — | **1.70 ms** (3.17 MB) | 13.29 ms (9.10 MB) | **7.8×** warm vs cold |
| `decompile_member` (`DecompilationBenchmarks`) | `small` | — | **2.06 ms** (509.3 KB) | 16.19 ms (4.40 MB) | **7.9×** cached `TypeSystem` (`#146`) |
| `decompile_member` (`DecompilationBenchmarks`) | `nuget` | — | **531.82 µs** (352.4 KB) | 56.48 ms (17.12 MB) | **106.2×** faster, **49.7×** less alloc |
| `CSharpMemberScanner` (`SourceSlicerBenchmarks`) | `small` / `medium` / `large` `.cs` | **419–507 ns** (pre-parsed, 3.2–6.3 KB) | **3.18 / 90.27 / 103.10 µs** (parse+slice, 5.6–46.9 KB) | — | Zero-dep scanner (`#147`), sub-millisecond |

*(Full 28-row BenchmarkDotNet table with mean, median, StdDev, and allocated bytes is in [`context-footprint.md`](context-footprint.md#benchmarkdotnet-latency-baselines) and [`showcase/data/runtime-benchmarks.csv`](showcase/data/runtime-benchmarks.csv).)*

### 4.2 Server Startup, Package Size & `MetadataLoadContext` Isolation

- **Server startup latency (`spawn → initialize`, 5 runs each, post-`#180` lazy primitive registration & lightweight DI)**:
  - `full`: median **143.2 ms** (min 140.8 ms, p95/max 143.6 ms) — **2.35× faster** than pre-`#180` 333.9 ms.
  - `core`: median **142.3 ms** (min 141.4 ms, p95 145.8 ms, max 146.5 ms) — **2.35× faster** than pre-`#180` 334.6 ms.
- **Binary & package footprint (post-Roslyn removal `#147`)**:
  - Replaced the 9.8 MB `Microsoft.CodeAnalysis.CSharp` dependency with a zero-dependency C# lexer and declaration scanner (`CSharpMemberScanner`).
  - Release output (`src/server/bin/Release/net10.0`): 42 DLLs, **9.75 MB** total (`Sherlock.MCP.Server.dll` = 681.5 KB, `Sherlock.MCP.Runtime.dll` = 889.5 KB).
  - Published NuGet tool package (`Sherlock.MCP.Server.linux-x64.4.1.0.nupkg`): **7.66 MB** (8,035,948 bytes).
  - Roslyn reference check: `roslynReferencedByServer = false`, `roslynReferencedByRuntime = false`.
- **Execution safety (`MetadataLoadContext` isolation)**:
  - Automated check loads `Acme.Platform.v1.dll` (20 types) through `SharedInspectionContextProvider` and inspects `AppDomain.CurrentDomain.GetAssemblies()`: `loadedIntoAppDomainBefore = false`, `loadedIntoAppDomainAfter = false` → **`PASS`**. No user assembly is ever executed, no module initializers run, and DLL files on disk are never locked.

---

## 5. Honest Decision Matrix: When to Use Sherlock vs. Grep / File Reads

| Scenario | Best Choice | Why (Measured Evidence) |
|---|---|---|
| **Verifying NuGet / BCL APIs** (overloads, `ref`/`out`, optional defaults, attributes, XML docs) | **Sherlock** | Source is not on disk. `analyze_method` / `get_xml_docs_for_member` answer in 1–2 calls (67–787 tok) vs 210k-token raw `.xml` dumps or throwaway reflection scripts (100% accuracy on `A1`/`A2`, 3×–5× faster). |
| **Inbound/outbound call tracing across `async` & iterator state machines** | **Sherlock** | `grep` misses compiled callers, chokes on overloads, and trips on same-named decoys. `find_references_to(analysisDepth='il')` and `get_method_calls` map `MoveNext` / .NET 11 runtime-async back to source methods in ~1.7 ms. |
| **Package upgrade & breaking-change audits** | **Sherlock** | `compare_api_surface(summary)` classifies breaking changes with reasons in **711 `cl100k` tokens** (87.6% smaller than raw dumps; 100% accuracy in 28 s vs Baseline's 55.6% in 105 s on `C1`). |
| **C# 14 extension blocks & C# 15 unions / closed hierarchies** | **Sherlock** | Decodes `<G>$`/`<M>$` extension skeletons, `[Union]` cases, and `[IsClosedType]` permitted subclasses cleanly (`B3`: **100% accuracy** in `full` vs **23.8%** Baseline). |
| **Zero-source framework archaeology** (ASP.NET Core endpoints, DI, EF Core `DbSet<T>`, MediatR) | **Sherlock** | Scans compiled IL & metadata directly (`C3`: **100% accuracy** in 30 s vs **33.3%** Baseline in 80 s). |
| **Inspecting one method's implementation in a compiled DLL / PDB** | **Sherlock** | `get_member_source` / `decompile_member` slices one method (226–1,110 tok, **95.9%–99.4% smaller** than whole-file/type dumps; `C4`: 2 turns, 7 s, $0.0031, 100% accuracy). |
| **Reading or editing local C# source files you already have open** | **Plain `read_file` / `grep`** | Category D negative control: both achieve 100% accuracy, but plain tools pay **0 upfront schema tokens** (**3.1×–3.4× cheaper**: $0.0010 vs $0.0031–$0.0034). |
| **Small human-readable config/project files** (`.csproj`, `appsettings.json`, small `project.assets.json`) | **Plain `read_file`** | `C2` & `D2`: direct JSON/XML reads avoid MCP overhead when the file is already small and local (Sherlock shines once graphs grow large or require MSBuild evaluation across `Directory.Build.props`). |
| **Single-turn uncached sessions with 1 trivial lookup** | **Plain tools** (or `--profile core` if Sherlock is needed) | Without prompt caching, 12k–16k upfront tokens outweigh small payload savings unless eliminating API hallucination is the primary goal. |

---

## 6. Reproducibility Metadata & Commands

### Environment & Dataset Provenance

| Parameter | Value |
|---|---|
| **Baseline Commit SHA** | `d6238b1ad73bc49e2834dd46cf5ec0fca093e9e7` (post-`#168`/`#169`/`#172`/`#173`/`#176`/`#178`) |
| **Pre-Trim Comparison Commit** | `c32cb91` (original `#168` harness baseline) |
| **Sherlock Server Version** | `4.1.0` (108-run live eval executed on `4.0.1` commit `d6238b1`; identical tool surface & schemas) |
| **.NET SDK / Runtime / OS** | SDK `11.0.100` (`global.json`), target runtime `.NET 10.0.15` (`net10.0`), Linux x64 (`Omarchy`) |
| **MCP Protocol Revision** | `2025-11-25` (`initialize`) & `2026-07-28` (`server/discover` + caching hints; `ModelContextProtocol` `2.1.0` GA server) |
| **Tokenizers** | `cl100k_base` & `o200k_base` via `Microsoft.ML.Tokenizers` `3.0.0` (offline, deterministic) |
| **Corpus Package Versions** | `ModelContextProtocol` `2.1.0`, `System.Text.Json` `11.0.1`, `ICSharpCode.Decompiler` `11.2.0.10050`, `Microsoft.CodeAnalysis.CSharp` `5.12.0` (benchmarks/test fixtures only) |
| **Live Agent Evaluation** | `gemini` driver, model `gemini-3.5-flash`, **108 runs** (12 tasks × 3 arms × 3 reps), `MaxTurns = 20`, generated `2026-12-25T19:19:07Z` |

### Commands to Reproduce Every Measurement

```bash
# 1. Verify upfront footprint budgets against src/docs/context-footprint.json (~1s, offline)
dotnet run -c Release --project src/footprint -f net10.0 -- --check

# 2. Pack Release server, run BenchmarkDotNet suite, and regenerate context-footprint.{json,md}
dotnet pack src/server/Sherlock.MCP.Server.csproj -c Release -o ./artifacts
dotnet run -c Release --project src/benchmarks -f net10.0 -- \
  --filter '*TypeMembers*' '*SearchMembers*' '*ReverseLookup*' '*Decompilation*' '*SourceSlicer*' \
  --job short
dotnet run -c Release --project src/footprint -f net10.0 -- \
  --json src/docs/context-footprint.json \
  --markdown src/docs/context-footprint.md \
  --benchmarks-dir BenchmarkDotNet.Artifacts/results \
  --startup-runs 5 \
  --deterministic

# 3. Offline deterministic verification of all 12 agent eval tasks & break-even math (no API keys)
dotnet run -c Release --project src/eval -f net10.0 -- --driver verify --deterministic --out artifacts/eval

# 4. Live 108-run A/B/C agent evaluation (swap --driver claude|anthropic|openai|gemini)
dotnet run -c Release --project src/eval -f net10.0 -- \
  --driver gemini \
  --model gemini-3.5-flash \
  --runs 3 \
  --parallel 4 \
  --json src/docs/agent-evaluation.json \
  --markdown src/docs/agent-evaluation.md

# 5. Run the unit test suite (including FootprintBudgetTests and ShowcaseDataTests)
dotnet test src/unit-tests/Sherlock.MCP.Tests.csproj
```

# Sherlock MCP — Context-Footprint & Payload-Efficiency Report

- **Server version**: `4.0.1` (`.NETCoreApp,Version=v10.0`, `.NET 10.0.15`, `Omarchy`)
- **MCP protocol revisions**: `2025-11-25` (`initialize`) and `2026-07-28` (`server/discover` + caching hints)
- **Tokenizers**: `cl100k_base` (GPT-4 / GPT-3.5) and `o200k_base` (GPT-4o / o-series) via `Microsoft.ML.Tokenizers` (offline)

## Executive Summary

| Metric | `full` profile (40 tools) | `core` profile (24 tools) | Delta |
|---|---:|---:|---:|
| `tools/list` (`cl100k_base`) | 14,709 | 10,876 | -3,833 (-26.1%) |
| `tools/list` (`o200k_base`) | 15,453 | 11,481 | -3,972 (-25.7%) |
| Total upfront discovery (`cl100k_base`) | 15,869 | 12,036 | -3,833 |
| Total upfront discovery (`o200k_base`) | 16,637 | 12,665 | -3,972 |
| Equivalent C# lines (`cl100k_base`) | ~1,721 lines | ~1,305 lines | - |
| `outputSchema` share of `tools/list` (`cl100k`) | 31.4% | 42.5% | - |

> **Recommendation (`full`)**: Keep 'full' as the default: upfront discovery is already compact (15,869 cl100k / 16,637 o200k tokens, ~1,721 lines of C#), so saving 3,833 cl100k tokens (26.1% of tools/list, 24.2% of total upfront) with 'core' does not justify hiding 18 tools or adding load_tools/invoke_tool friction on clients without tools/list_changed refresh. Keep 'core' opt-in (--profile core / SHERLOCK_TOOL_PROFILE=core) and as the Claude Code plugin default.

## 1. Upfront MCP Discovery & Schema Tax

### Protocol Handshake & Discovery Payloads

| MCP Surface | Count | UTF-8 Bytes | `cl100k_base` | `o200k_base` |
|---|---:|---:|---:|---:|
| `initialize` (wire result) | 1 | 2,403 | 562 | 568 |
| ↳ `instructions` (text) | 1 | 2,067 | 439 | 443 |
| ↳ `serverInfo` | 1 | 50 | 19 | 19 |
| ↳ `capabilities` | 1 | 124 | 33 | 33 |
| `prompts/list` | 3 | 1,547 | 341 | 348 |
| `resources/templates/list` | 3 | 1,151 | 257 | 268 |
| `tools/list` (`full` profile) | 40 | 68,334 | 14,709 | 15,453 |
| `tools/list` (`core` profile) | 24 | 49,969 | 10,876 | 11,481 |

### MCP `2026-07-28` (`server/discover` & Caching Hints) vs `2025-11-25` (`initialize`)

Under MCP `2026-07-28`, clients replace stateful `initialize` + `notifications/initialized` with stateless `server/discover` and per-request `_meta` metadata (`io.modelcontextprotocol/protocolVersion`, `clientCapabilities`, `clientInfo`). In return, list and read responses carry `ttlMs`, `cacheScope`, `resultType`, and `_meta.io.modelcontextprotocol/serverInfo`.

| MCP Surface | `2025-11-25` (`cl100k` / UTF-8 B) | `2026-07-28` (`cl100k` / UTF-8 B) | Overhead Delta (`cl100k` / `o200k` / UTF-8 B) | `ttlMs` | `cacheScope` | `resultType` |
|---|---:|---:|---:|---:|:---:|:---:|
| `server/discover` vs `initialize` | 562 / 2,403 | 584 / 2,498 | +22 / +22 / +95 B | 0 | `private` | `complete` |
| `prompts/list` | 341 / 1,547 | 387 / 1,707 | +46 / +46 / +160 B | 3,600,000 | `public` | `complete` |
| `resources/templates/list` | 257 / 1,151 | 303 / 1,311 | +46 / +46 / +160 B | 3,600,000 | `public` | `complete` |
| `tools/list` (`full` profile) | 14,709 / 68,334 | 14,755 / 68,494 | +46 / +46 / +160 B | 3,600,000 | `public` | `complete` |
| `tools/list` (`core` profile) | 10,876 / 49,969 | 10,922 / 50,130 | +46 / +46 / +161 B | 3,600,000 | `private` | `complete` |
| `resources/read` (sample type) | 478 / 1,425 | 523 / 1,585 | +45 / +45 / +160 B | 300,000 | `private` | `complete` |
| **Total upfront (`full` profile)** | 15,869 / 73,435 | 16,029 / 74,010 | +160 / +160 / +575 B | — | — | — |
| **Total upfront (`core` profile)** | 12,036 / 55,070 | 12,196 / 55,646 | +160 / +160 / +576 B | — | — | — |

- **Caching-hint wire overhead**: `+575` UTF-8 bytes (`+160` `cl100k` / `+160` `o200k`, **+1.01%** of `full` upfront) across `server/discover` + `prompts/list` + `resources/templates/list` + `tools/list`, and `+576` UTF-8 bytes (`+160` `cl100k`, **+1.33%** of `core` upfront) in exchange for 1-hour client-side cacheability (`ttlMs=3600000`).
- **`cacheScope` split**: `tools/list` advertises `public` under `full` (static tool set) vs `private` under `core` (`load_tools` mutates the session tool set); `resources/read` (`sherlock://assembly/.../Sherlock.MCP.Runtime.dll/type/Sherlock.MCP.Runtime.RuntimeOptions`) advertises `private` with `ttlMs=300000` matching `RuntimeOptions.CacheTtlSeconds`.
- **Outbound per-request `_meta` overhead**: `207` UTF-8 bytes (`53` `cl100k` / `54` `o200k`) attached by the client to each stateless `2026-07-28` request.

### Per-Field Token Breakdown of `tools/list`

| Field | `full` UTF-8 B | `full` `cl100k` | `full` `o200k` | `core` UTF-8 B | `core` `cl100k` | `core` `o200k` |
|---|---:|---:|---:|---:|---:|---:|
| `name` | 858 | 222 | 231 | 505 | 139 | 142 |
| `description` | 8,246 | 1,676 | 1,695 | 5,587 | 1,184 | 1,197 |
| `inputSchema` | 30,905 | 6,588 | 6,939 | 18,520 | 3,947 | 4,159 |
| `outputSchema` | 20,644 | 4,619 | 5,027 | 20,644 | 4,619 | 5,027 |
| `annotations` | 3,900 | 983 | 1,017 | 2,309 | 587 | 608 |
| `title` / other metadata | 858 | 218 | 213 | 505 | 133 | 131 |
| JSON structure & keys | 2,923 | 403 | 331 | 1,899 | 267 | 217 |
| **Total `tools/list` wire result** | 68,334 | 14,709 | 15,453 | 49,969 | 10,876 | 11,481 |

*`outputSchema` is published on 22 tools in `core` (42.5% of `cl100k`, 43.8% of `o200k`) and 22 tools in `full` (31.4% of `cl100k`, 32.5% of `o200k`).*

### On-Demand Tool Groups (`core` + `load_tools`)

| Group | Added Tools | `load_tools` Response (`cl100k` / `o200k`) | `tools/list` Delta (`cl100k` / `o200k`) | `tools/list` After (`cl100k`) | `list_changed` |
|---|---:|---:|---:|---:|:---:|
| `frameworks` | 4 | 1,307 / 1,361 | +1,370 / +1,426 | 12,246 | yes |
| `project` | 5 | 789 / 819 | +893 / +919 | 11,769 | yes |
| `metadata` | 6 | 955 / 1,005 | +1,084 / +1,132 | 11,960 | yes |
| `decompile` | 1 | 281 / 290 | +250 / +257 | 11,126 | yes |
| `config` | 2 | 581 / 589 | +582 / +590 | 11,458 | yes |

### Schema & Description Outliers (Top 8 across all 42 tools)

#### Largest `description` fields

| Tool | Profile / Group | UTF-8 Bytes | `cl100k_base` | `o200k_base` | Share of Field (`cl100k`) |
|---|---|---:|---:|---:|---:|
| `load_tools` | `core` | 351 | 106 | 107 | 5.8% |
| `get_type_members` | `core` | 395 | 81 | 81 | 4.5% |
| `analyze_project` | `project` | 264 | 63 | 61 | 3.5% |
| `get_member_source` | `core` | 282 | 63 | 63 | 3.5% |
| `get_method_calls` | `core` | 264 | 58 | 58 | 3.2% |
| `find_service_registrations` | `frameworks` | 293 | 56 | 57 | 3.1% |
| `compare_api_surface` | `core` | 267 | 54 | 55 | 3.0% |
| `find_references_to` | `core` | 260 | 54 | 55 | 3.0% |

#### Largest `inputSchema` fields

| Tool | Profile / Group | UTF-8 Bytes | `cl100k_base` | `o200k_base` | Share of Field (`cl100k`) |
|---|---|---:|---:|---:|---:|
| `update_runtime_options` | `config` | 1,731 | 426 | 434 | 6.3% |
| `get_type_members` | `core` | 1,875 | 389 | 409 | 5.8% |
| `find_references_to` | `core` | 1,292 | 273 | 288 | 4.1% |
| `find_service_registrations` | `frameworks` | 1,283 | 268 | 282 | 4.0% |
| `find_handlers` | `frameworks` | 1,260 | 265 | 276 | 3.9% |
| `find_ef_entities` | `frameworks` | 1,239 | 261 | 273 | 3.9% |
| `decompile_member` | `core` | 1,204 | 252 | 265 | 3.8% |
| `get_member_source` | `core` | 1,204 | 252 | 265 | 3.8% |

#### Largest `outputSchema` fields

| Tool | Profile / Group | UTF-8 Bytes | `cl100k_base` | `o200k_base` | Share of Field (`cl100k`) |
|---|---|---:|---:|---:|---:|
| `get_type_members` | `core` | 2,343 | 535 | 585 | 11.6% |
| `compare_api_surface` | `core` | 1,699 | 380 | 410 | 8.2% |
| `get_type_hierarchy` | `core` | 1,712 | 379 | 410 | 8.2% |
| `get_types_from_assembly` | `core` | 1,510 | 332 | 360 | 7.2% |
| `analyze_method` | `core` | 1,329 | 301 | 333 | 6.5% |
| `get_type_info` | `core` | 1,360 | 300 | 325 | 6.5% |
| `find_references_to` | `core` | 1,011 | 221 | 247 | 4.8% |
| `get_assembly_info` | `core` | 947 | 210 | 222 | 4.5% |

### Relatable Developer Equivalence

Using `src/runtime/MemberAnalysisService.cs` (844 lines, 7,784 `cl100k` / 8,023 `o200k` tokens → **9.22 `cl100k` tokens/line**, **9.51 `o200k` tokens/line**):

- **`full` upfront discovery** ≈ **1,721 lines of C#** (`cl100k`) / **1,750 lines** (`o200k`), or **1.73×** the decompiled `Sherlock.MCP.Runtime.MemberAnalysisService` class (1,131 lines, 9,196 `cl100k` tokens).
- **`core` upfront discovery** ≈ **1,305 lines of C#** (`cl100k`) / **1,332 lines** (`o200k`), or **1.31×** the decompiled `Sherlock.MCP.Runtime.MemberAnalysisService` class.

## 2. Per-Call Payload Efficiency Comparisons

### Fixed Local Corpus

| Corpus ID | Assembly | Assembly Size | XML Doc Size | Source |
|---|---|---:|---:|---|
| `sherlock-runtime` | `Sherlock.MCP.Runtime.dll` | 889.5 KB | — | build output |
| `icsharpcode-decompiler` | `ICSharpCode.Decompiler.dll` | 3.00 MB | 1.17 MB | NuGet cache |
| `modelcontextprotocol-core` | `ModelContextProtocol.Core.dll` | 1.24 MB | 1.06 MB | NuGet cache |
| `modelcontextprotocol` | `ModelContextProtocol.dll` | 88.5 KB | 84.9 KB | NuGet cache |
| `system-text-json` | `System.Text.Json.dll` | 716.3 KB | 585.6 KB | NuGet cache |
| `acme-platform-apidiff-v1` | `Acme.Platform.v1.dll` | 14.0 KB | — | deterministic Roslyn fixture |
| `acme-platform-apidiff-v2` | `Acme.Platform.v2.dll` | 19.5 KB | — | deterministic Roslyn fixture |

### Summary vs Full Projections

| Scenario | Target | Optimized (`cl100k` / `o200k`) | Baseline (`cl100k` / `o200k`) | Savings (`cl100k` / `o200k`) | Compression (`cl100k`) |
|---|---|---:|---:|---:|---:|
| get_types_from_assembly (summary vs full) | `Sherlock.MCP.Runtime.dll (maxItems=50)` | 1,348 / 1,399 (projection='summary') | 8,233 / 8,425 (projection='full') | **83.6%** / 83.4% | 6.1× |
| get_types_from_assembly (summary vs full) | `ICSharpCode.Decompiler.dll (maxItems=50)` | 1,355 / 1,410 (projection='summary') | 8,094 / 8,263 (projection='full') | **83.3%** / 82.9% | 6.0× |
| get_type_members (summary vs full) | `ICSharpCode.Decompiler.CSharp.CSharpDecompiler (maxItems=50)` | 1,229 / 1,225 (projection='summary') | 5,196 / 5,273 (projection='full') | **76.3%** / 76.8% | 4.2× |
| get_type_members (summary vs full) | `System.Text.Json.JsonSerializer (maxItems=50)` | 1,902 / 2,012 (projection='summary') | 16,512 / 17,287 (projection='full') | **88.5%** / 88.4% | 8.7× |
| search_members (filtered vs broad; always summary-shaped) | `System.Text.Json.dll nameContains='Serialize'` | 1,037 / 1,106 (search_members (lean by design, memberKinds='method', maxItems=25)) | 5,056 / 5,428 (search_members (all kinds, maxItems=200)) | **79.5%** / 79.6% | 4.9× |
| find_implementations_of (summary vs full) | `ICSharpCode.Decompiler.dll -> IAstVisitor (maxItems=50)` | 403 / 421 (projection='summary') | 1,396 / 1,450 (projection='full') | **71.1%** / 71.0% | 3.5× |
| get_method_calls (summary vs full) | `Sherlock.MCP.Runtime.MemberAnalysisService.GetMethodsPage` | 255 / 257 (projection='summary') | 1,004 / 1,033 (projection='full') | **74.6%** / 75.1% | 3.9× |
| find_references_to (summary vs full) | `Sherlock.MCP.Runtime.dll -> RuntimeOptions (maxItems=50)` | 421 / 437 (projection='summary') | 1,397 / 1,460 (projection='full') | **69.9%** / 70.1% | 3.3× |
| find_references_to (summary vs full) | `System.Text.Json.dll -> JsonSerializerOptions (maxItems=50)` | 1,392 / 1,446 (projection='summary') | 5,659 / 5,986 (projection='full') | **75.4%** / 75.8% | 4.1× |

### Targeted Member Slicing vs Whole-File / Whole-Type Dumps

| Scenario | Target | Optimized (`cl100k` / `o200k`) | Baseline (`cl100k` / `o200k`) | Savings (`cl100k` / `o200k`) | Compression (`cl100k`) |
|---|---|---:|---:|---:|---:|
| get_member_source vs whole .cs file | `MemberAnalysisService.GetMethodsPage` | 316 / 330 (get_member_source (origin=local)) | 7,784 / 8,023 (Full MemberAnalysisService.cs) | **95.9%** / 95.9% | 24.6× |
| get_member_source vs whole .cs file | `CSharpMemberScanner.Scan` | 226 / 232 (get_member_source (origin=local)) | 8,736 / 8,727 (Full CSharpMemberScanner.cs) | **97.4%** / 97.3% | 38.6× |
| decompile_member vs decompile_type | `CSharpDecompiler.DecompileTypeAsString(FullTypeName)` | 237 / 247 (decompile_member (single overload)) | 36,916 / 37,057 (decompile_type (whole CSharpDecompiler)) | **99.4%** / 99.3% | 155.8× |
| decompile_member vs decompile_type | `JsonSerializer.Serialize(object, Type, JsonSerializerOptions)` | 696 / 711 (decompile_member (single overload)) | 77,244 / 79,234 (decompile_type (whole JsonSerializer)) | **99.1%** / 99.1% | 111.0× |

### Targeted XML Docs vs Raw `.xml` Files

| Scenario | Target | Optimized (`cl100k` / `o200k`) | Baseline (`cl100k` / `o200k`) | Savings (`cl100k` / `o200k`) | Compression (`cl100k`) |
|---|---|---:|---:|---:|---:|
| get_xml_docs_for_type vs raw .xml file | `ModelContextProtocol.Client.McpClient` | 67 / 67 (get_xml_docs_for_type) | 210,501 / 211,979 (Raw ModelContextProtocol.Core.xml) | **100.0%** / 100.0% | 3141.8× |
| get_xml_docs_for_member vs raw .xml file | `System.Text.Json.JsonSerializer.Serialize` | 175 / 181 (get_xml_docs_for_member) | 129,861 / 131,719 (Raw System.Text.Json.xml) | **99.9%** / 99.9% | 742.1× |
| get_xml_docs_for_type vs raw .xml file | `ICSharpCode.Decompiler.CSharp.CSharpDecompiler` | 86 / 86 (get_xml_docs_for_type) | 252,466 / 252,546 (Raw ICSharpCode.Decompiler.xml) | **100.0%** / 100.0% | 2935.7× |

### Assembly Handles (`open_assembly` vs Repeated Paths + `additionalAssemblies`)

Representative target: `/workspace/contoso-platform/src/Contoso.Orders.Api/bin/Release/net10.0/Contoso.Orders.Api.dll` + 3 `additionalAssemblies`. Per-call arguments drop from **124** to **26 `cl100k` tokens** (and 138 → 28 `o200k`). Including the one-time `open_assembly` call (111 args + 169 response = 280 `cl100k` tokens), handles break even at **3 calls** (`cl100k`) / **3 calls** (`o200k`).

| Calls | Raw Path Args (`cl100k` / `o200k`) | Handle Args Only (`cl100k` / `o200k`) | Args Savings (`cl100k`) | Net incl. `open_assembly` (`cl100k` / `o200k`) | Net Savings (`cl100k`) |
|---:|---:|---:|---:|---:|---:|
| 5 | 620 / 690 | 130 / 140 | 79.0% | 410 / 444 | 33.9% |
| 10 | 1,240 / 1,380 | 260 / 280 | 79.0% | 540 / 584 | 56.5% |
| 20 | 2,480 / 2,760 | 520 / 560 | 79.0% | 800 / 864 | 67.7% |

### API Surface Diff (`compare_api_surface` vs Raw API Dump / Diff)

Corpus pair `Acme.Platform.v1.dll` → `Acme.Platform.v2.dll`: **9 breaking changes** (types +2/-1/~1; members +68/-2/~4).

| Representation | UTF-8 Bytes | `cl100k_base` | `o200k_base` | Savings vs Raw Both-Sides Dump (`cl100k`) |
|---|---:|---:|---:|---:|
| `compare_api_surface` (`projection='summary'`) | 3,065 | 711 | 725 | **87.6%** |
| `compare_api_surface` (`projection='full'`) | 26,950 | 6,252 | 6,362 | -8.9% |
| Raw API line diff (v1 vs v2 text) | 5,743 | 1,479 | 1,523 | 74.2% |
| Raw API dump of both sides | 24,143 | 5,742 | 6,019 | baseline |

*`summary` saves **88.6%** over `full` and saves **51.9%** over raw text diffing while adding explicit breaking-change classification and reasons.*

### Pagination Bounds (`maxItems` / `maxLines` vs Unpaged)

| Scenario | Target | Optimized (`cl100k` / `o200k`) | Baseline (`cl100k` / `o200k`) | Savings (`cl100k` / `o200k`) | Compression (`cl100k`) |
|---|---|---:|---:|---:|---:|
| get_types_from_assembly paged vs unpaged | `ICSharpCode.Decompiler.dll (summary)` | 709 / 733 (maxItems=25) | 5,592 / 5,727 (maxItems=200) | **87.3%** / 87.2% | 7.9× |
| get_type_members paged vs unpaged | `System.Text.Json.JsonSerializer (summary)` | 796 / 833 (maxItems=20) | 4,262 / 4,511 (maxItems=500) | **81.3%** / 81.5% | 5.3× |
| decompile_type paged vs full dump | `ICSharpCode.Decompiler.CSharp.CSharpDecompiler` | 1,041 / 1,031 (maxLines=80) | 36,916 / 37,057 (unpaged (all lines)) | **97.2%** / 97.2% | 35.5× |

### Wire vs Context Payload Breakdown (`content[0].text` vs `structuredContent` & `resource_link`)

The per-call efficiency tables above compare the single JSON envelope (`content[0].text`), which is the payload a spec-compliant MCP client feeds into the LLM context window once. On the raw JSON-RPC stdio wire (measured over `2025-11-25`; `2026-07-28` additionally appends `resultType` and `_meta.io.modelcontextprotocol/serverInfo`), `CallToolResult` also carries `structuredContent` (on the 22 structured core tools), JSON string escaping inside `content[0].text` (`\"` / `\n`), and `resource_link` blocks on type/member discovery tools.

- **Structured core tools without `resource_link`** (18 measured calls): full wire is **2.17×–2.67×** bytes (median **2.45×**) and **2.37×–3.57×** `cl100k` tokens (median **3.15×**) vs `content[0].text`. The >2× token multiplier comes from both `structuredContent` duplication (~1×) and JSON quote-escaping inside `content[0].text` (~0.5×–1.0× additional tokens).
- **Structured core tools with `resource_link` blocks** (14 measured calls): full wire is **2.31×–5.63×** bytes (median **3.01×**) and **2.86×–7.71×** `cl100k` tokens (median **4.05×**). On multi-item discovery pages (`get_types_from_assembly`, `search_members`, `find_*`), `resource_link` blocks are often larger than `structuredContent` itself.
- **Unstructured tools (`decompile_type`)** (3 measured calls): full wire is up to **1.10×** bytes / **1.29×** `cl100k` tokens (no `structuredContent`; JSON string escaping + wrapper only).

| Tool & Variant | Target | `content[0].text` (`cl100k` / B) | `structuredContent` (`cl100k` / B) | `resource_link`s (cnt / `cl100k`) | Full Wire (`cl100k` / B) | Wire / Text (B / `cl100k`) |
|---|---|---:|---:|---:|---:|---:|
| `get_types_from_assembly` (projection='summary') | `Sherlock.MCP.Runtime.dll (maxItems=50)` | 1,348 / 6,030 | 1,348 / 6,030 | 50 / 5,745 | 10,387 / 33,936 | 5.63× / 7.71× |
| `get_types_from_assembly` (projection='full') | `Sherlock.MCP.Runtime.dll (maxItems=50)` | 8,233 / 38,159 | 8,233 / 38,159 | 50 / 5,745 | 32,747 / 112,576 | 2.95× / 3.98× |
| `get_types_from_assembly` (projection='summary') | `ICSharpCode.Decompiler.dll (maxItems=50)` | 1,355 / 6,055 | 1,355 / 6,055 | 50 / 4,981 | 9,642 / 30,900 | 5.10× / 7.12× |
| `get_types_from_assembly` (projection='full') | `ICSharpCode.Decompiler.dll (maxItems=50)` | 8,094 / 36,822 | 8,094 / 36,822 | 50 / 4,981 | 31,885 / 107,110 | 2.91× / 3.94× |
| `get_type_members` (projection='summary') | `ICSharpCode.Decompiler.CSharp.CSharpDecompiler (maxItems=50)` | 1,229 / 5,496 | 1,229 / 5,496 | 0 / — | 4,101 / 13,686 | 2.49× / 3.34× |
| `get_type_members` (projection='full') | `ICSharpCode.Decompiler.CSharp.CSharpDecompiler (maxItems=50)` | 5,196 / 21,505 | 5,196 / 21,505 | 0 / — | 17,344 / 55,101 | 2.56× / 3.34× |
| `get_type_members` (projection='summary') | `System.Text.Json.JsonSerializer (maxItems=50)` | 1,902 / 9,156 | 1,902 / 9,156 | 0 / — | 5,973 / 21,810 | 2.38× / 3.14× |
| `get_type_members` (projection='full') | `System.Text.Json.JsonSerializer (maxItems=50)` | 16,512 / 75,330 | 16,512 / 75,330 | 0 / — | 53,039 / 185,066 | 2.46× / 3.21× |
| `search_members` (lean by design, memberKinds='method', maxItems=25) | `System.Text.Json.dll nameContains='Serialize'` | 1,037 / 5,163 | 1,037 / 5,163 | 1 / 84 | 3,535 / 12,871 | 2.49× / 3.41× |
| `search_members` (all kinds, maxItems=200) | `System.Text.Json.dll nameContains='Serialize'` | 5,056 / 25,816 | 5,056 / 25,816 | 11 / 979 | 17,281 / 65,049 | 2.52× / 3.42× |
| `find_implementations_of` (projection='summary') | `ICSharpCode.Decompiler.dll -> IAstVisitor (maxItems=50)` | 403 / 1,767 | 403 / 1,767 | 12 / 1,318 | 2,567 / 8,643 | 4.89× / 6.37× |
| `find_implementations_of` (projection='full') | `ICSharpCode.Decompiler.dll -> IAstVisitor (maxItems=50)` | 1,396 / 5,564 | 1,396 / 5,564 | 12 / 1,318 | 5,106 / 17,081 | 3.07× / 3.66× |
| `get_method_calls` (projection='summary') | `Sherlock.MCP.Runtime.MemberAnalysisService.GetMethodsPage` | 255 / 1,041 | 255 / 1,041 | 0 / — | 711 / 2,444 | 2.35× / 2.79× |
| `get_method_calls` (projection='full') | `Sherlock.MCP.Runtime.MemberAnalysisService.GetMethodsPage` | 1,004 / 4,378 | 1,004 / 4,378 | 0 / — | 2,669 / 9,833 | 2.25× / 2.66× |
| `find_references_to` (projection='summary') | `Sherlock.MCP.Runtime.dll -> RuntimeOptions (maxItems=50)` | 421 / 1,876 | 421 / 1,876 | 6 / 709 | 2,140 / 7,112 | 3.79× / 5.08× |
| `find_references_to` (projection='full') | `Sherlock.MCP.Runtime.dll -> RuntimeOptions (maxItems=50)` | 1,397 / 6,171 | 1,397 / 6,171 | 6 / 709 | 4,429 / 16,246 | 2.63× / 3.17× |
| `find_references_to` (projection='summary') | `System.Text.Json.dll -> JsonSerializerOptions (maxItems=50)` | 1,392 / 7,101 | 1,392 / 7,101 | 4 / 339 | 5,729 / 19,578 | 2.76× / 4.12× |
| `find_references_to` (projection='full') | `System.Text.Json.dll -> JsonSerializerOptions (maxItems=50)` | 5,659 / 26,883 | 5,659 / 26,883 | 4 / 339 | 16,170 / 62,202 | 2.31× / 2.86× |
| `get_member_source` (origin=local) | `MemberAnalysisService.GetMethodsPage` | 316 / 1,301 | 316 / 1,301 | 0 / — | 844 / 2,987 | 2.30× / 2.67× |
| `get_member_source` (origin=local) | `CSharpMemberScanner.Scan` | 226 / 819 | 226 / 819 | 0 / — | 663 / 2,022 | 2.47× / 2.93× |
| `decompile_member` (single overload) | `CSharpDecompiler.DecompileTypeAsString(FullTypeName)` | 237 / 915 | 237 / 915 | 0 / — | 666 / 2,180 | 2.38× / 2.81× |
| `decompile_type` (whole CSharpDecompiler) | `ICSharpCode.Decompiler.CSharp.CSharpDecompiler` | 36,916 / 128,694 | — | 0 / — | 47,664 / 141,368 | 1.10× / 1.29× |
| `decompile_member` (single overload) | `JsonSerializer.Serialize(object, Type, JsonSerializerOptions)` | 696 / 2,562 | 696 / 2,562 | 0 / — | 1,651 / 5,553 | 2.17× / 2.37× |
| `decompile_type` (whole JsonSerializer) | `System.Text.Json.JsonSerializer` | 77,244 / 258,563 | — | 0 / — | 93,033 / 277,449 | 1.07× / 1.20× |
| `get_xml_docs_for_type` | `ModelContextProtocol.Client.McpClient` | 67 / 282 | 67 / 282 | 0 / — | 226 / 754 | 2.67× / 3.37× |
| `get_xml_docs_for_member` | `System.Text.Json.JsonSerializer.Serialize` | 175 / 771 | 175 / 771 | 0 / — | 616 / 2,012 | 2.61× / 3.52× |
| `get_xml_docs_for_type` | `ICSharpCode.Decompiler.CSharp.CSharpDecompiler` | 86 / 374 | 86 / 374 | 0 / — | 272 / 948 | 2.53× / 3.16× |
| `open_assembly` (canonical response) | `Contoso.Orders.Api + 3 additionalAssemblies` | 169 / 645 | 169 / 645 | 0 / — | 461 / 1,540 | 2.39× / 2.73× |
| `compare_api_surface` (projection='summary') | `Acme.Platform.v1.dll -> Acme.Platform.v2.dll` | 711 / 3,065 | 711 / 3,065 | 0 / — | 2,538 / 8,026 | 2.62× / 3.57× |
| `compare_api_surface` (projection='full') | `Acme.Platform.v1.dll -> Acme.Platform.v2.dll` | 6,252 / 26,950 | 6,252 / 26,950 | 0 / — | 21,412 / 68,878 | 2.56× / 3.42× |
| `get_types_from_assembly` (maxItems=25) | `ICSharpCode.Decompiler.dll (summary)` | 709 / 3,055 | 709 / 3,055 | 25 / 2,480 | 4,918 / 15,501 | 5.07× / 6.94× |
| `get_types_from_assembly` (maxItems=200) | `ICSharpCode.Decompiler.dll (summary)` | 5,592 / 26,366 | 5,592 / 26,366 | 200 / 20,489 | 39,173 / 130,738 | 4.96× / 7.01× |
| `get_type_members` (maxItems=20) | `System.Text.Json.JsonSerializer (summary)` | 796 / 3,735 | 796 / 3,735 | 0 / — | 2,585 / 9,102 | 2.44× / 3.25× |
| `get_type_members` (maxItems=500) | `System.Text.Json.JsonSerializer (summary)` | 4,262 / 20,648 | 4,262 / 20,648 | 0 / — | 12,947 / 48,380 | 2.34× / 3.04× |
| `decompile_type` (maxLines=80) | `ICSharpCode.Decompiler.CSharp.CSharpDecompiler` | 1,041 / 4,040 | — | 0 / — | 1,278 / 4,386 | 1.09× / 1.23× |

### Major MCP Client Ingestion Audit (`content` vs `structuredContent`) & Server Decision

| MCP Client | Ingested by LLM Context | `structuredContent` Role | Empty-`content` Risk |
|---|---|---|---|
| **Claude Code (Anthropic)** | Single representation (content text fallback or structuredContent depending on client build; does not double-feed both into LLM context in normal operation) | Machine-readable schema-validated payload for programmatic / typed tool consumers | High — returning only structuredContent with an empty content array has caused Claude clients to pass an empty tool result to the model |
| **VS Code / GitHub Copilot** | Prefers structuredContent when outputSchema is declared (serializing it for model context or MCP Apps); falls back to content text blocks | Primary typed payload validated against outputSchema and routed to MCP Apps / Copilot agent handlers | Medium — legacy host paths and non-structured handlers still rely on content text blocks |
| **Cursor** | Primarily reads content text blocks into LLM model context | Rendered in Cursor's structured tool-call UI cards | Critical — documented behavior where empty content + structuredContent renders in the UI card while the LLM receives an empty result |
| **Antigravity** | Reads content blocks into LLM model context | Typed client payload and MCP Apps UI frame bridge (@modelcontextprotocol/ext-apps) | High — omitting content risks starving the LLM context while UI/typed bridges expect structuredContent for schema-declared tools |

> **Server-side verdict**: Keep StructuredOutput.Apply unchanged (populate both content[0].text and structuredContent on all 22 structured core tools); no server config flag warranted.

- MCP specification compliance: tools declaring outputSchema MUST populate structuredContent on non-error results and SHOULD also include the serialized JSON in a TextContent block for backwards compatibility.
- Cross-client safety: omitting content[0].text breaks Cursor and older Claude/Antigravity paths (LLM receives an empty result), while omitting structuredContent breaks strict outputSchema validators and VS Code/MCP SDK clients.
- No LLM context-window double billing on spec-compliant hosts: clients consume one representation (content or structuredContent) for the model prompt; the 2.17x-2.67x byte (2.37x-3.57x cl100k due to JSON string quote escaping in content[0].text) multiplier on structured tools without resource links is a local stdio wire/logging artifact, not double prompt context.
- Resource links dominate wire expansion on list/search tools: get_types_from_assembly, search_members, find_implementations_of, and find_references_to emit one resource_link block per result type, pushing wire/text ratios to 2.86x-7.71x in cl100k tokens (larger than structuredContent itself on large pages).
- Do not add a non-standard opt-out flag (e.g. SHERLOCK_STRUCTURED_OUTPUT=off): disabling structuredContent would also require dynamically stripping outputSchema from tools/list, multiplying the profile matrix (full/core x structured/unstructured) with no context-window savings on compliant hosts. Revisit only if a major host demonstrably double-injects both fields into LLM context.

## 3. Runtime Speed & Architectural Baselines

### Server Startup Latency (Process Spawn → `initialize` Response)

| Profile | Runs | Min (ms) | Median (ms) | P95 (ms) | Max (ms) |
|---|---:|---:|---:|---:|---:|
| `full` | 5 | 141.3 | 141.8 | 144.2 | 144.3 |
| `core` | 5 | 140.7 | 141.9 | 142.2 | 142.2 |

### Binary & Package Footprint (Post-Roslyn Removal #147)

- **Server output directory**: `src/server/bin/Release/net10.0` (42 DLLs, total **9.75 MB**)
- **`Sherlock.MCP.Server.dll`**: 681.5 KB
- **`Sherlock.MCP.Runtime.dll`**: 889.5 KB
- **Published `.nupkg` (`Sherlock.MCP.Server.linux-x64.4.0.1.nupkg`)**: **7.64 MB** (8,006,864 bytes)
- **Roslyn referenced**: server=`False`, runtime=`False` — Post-#147 zero-dependency CSharpMemberScanner: neither Sherlock.MCP.Server nor Sherlock.MCP.Runtime references Microsoft.CodeAnalysis (Roslyn).

### `MetadataLoadContext` Isolation Verification

- Inspected `Acme.Platform.v1.dll` (`Acme.Platform`, 20 types) via `SharedInspectionContextProvider`.
- Loaded in `AppDomain.CurrentDomain`: before=`False`, after=`False` → **Isolated: `PASS`**.

### BenchmarkDotNet Latency Baselines

| Benchmark Class | Method | Parameters | Mean | Median | StdDev | Allocated |
|---|---|---|---:|---:|---:|---:|
| `DecompilationBenchmarks` | `CachedTypeSystem` | `Corpus=nuget` | 531.82 us | 531.42 us | 25.20 us | 352.4 KB |
| `DecompilationBenchmarks` | `CachedTypeSystem` | `Corpus=small` | 2.06 ms | 1.63 ms | 996.00 us | 509.3 KB |
| `DecompilationColdBenchmarks` | `UncachedTypeSystem` | `Corpus=nuget` | 56.48 ms | 57.65 ms | 5.27 ms | 17.12 MB |
| `DecompilationColdBenchmarks` | `UncachedTypeSystem` | `Corpus=small` | 16.19 ms | 13.21 ms | 5.57 ms | 4.40 MB |
| `ReverseLookupBenchmarks` | `FindImplementations` | `` | 120.03 us | 120.81 us | 1.43 us | 205.4 KB |
| `ReverseLookupBenchmarks` | `FindInboundCallers` | `` | 1.70 ms | 1.70 ms | 8.28 us | 3.17 MB |
| `ReverseLookupBenchmarks` | `FindReferences` | `` | 1.08 ms | 1.08 ms | 14.72 us | 4.79 MB |
| `ReverseLookupColdBenchmarks` | `FindImplementations` | `` | 15.00 ms | 14.44 ms | 5.09 ms | 21.18 MB |
| `ReverseLookupColdBenchmarks` | `FindInboundCallers` | `` | 13.29 ms | 13.17 ms | 421.09 us | 9.10 MB |
| `ReverseLookupColdBenchmarks` | `FindReferences` | `` | 69.44 ms | 69.30 ms | 2.04 ms | 76.83 MB |
| `SearchMembersBenchmarks` | `Warm` | `Corpus=large` | 177.26 us | 176.89 us | 768.0 ns | 218.7 KB |
| `SearchMembersBenchmarks` | `Warm` | `Corpus=nuget` | 239.43 us | 239.42 us | 1.86 us | 214.5 KB |
| `SearchMembersBenchmarks` | `Warm` | `Corpus=small` | 78.02 us | 77.60 us | 962.5 ns | 73.1 KB |
| `SearchMembersColdBenchmarks` | `Cold` | `Corpus=large` | 20.57 ms | 20.50 ms | 844.14 us | 28.23 MB |
| `SearchMembersColdBenchmarks` | `Cold` | `Corpus=nuget` | 41.46 ms | 39.36 ms | 4.70 ms | 67.76 MB |
| `SearchMembersColdBenchmarks` | `Cold` | `Corpus=small` | 7.17 ms | 7.17 ms | 101.75 us | 10.95 MB |
| `SourceSlicerBenchmarks` | `ParseAndSlice` | `FileSize=large` | 103.10 us | 103.12 us | 650.0 ns | 46.9 KB |
| `SourceSlicerBenchmarks` | `ParseAndSlice` | `FileSize=medium` | 90.27 us | 90.36 us | 333.8 ns | 31.4 KB |
| `SourceSlicerBenchmarks` | `ParseAndSlice` | `FileSize=small` | 3.18 us | 3.18 us | 12.4 ns | 5.6 KB |
| `SourceSlicerBenchmarks` | `SlicePreparsed` | `FileSize=large` | 419.2 ns | 420.4 ns | 2.4 ns | 3.2 KB |
| `SourceSlicerBenchmarks` | `SlicePreparsed` | `FileSize=medium` | 506.8 ns | 507.0 ns | 5.0 ns | 6.3 KB |
| `SourceSlicerBenchmarks` | `SlicePreparsed` | `FileSize=small` | 506.5 ns | 506.7 ns | 2.1 ns | 4.5 KB |
| `TypeMembersBenchmarks` | `ResponseCacheHit` | `Corpus=large` | 37.00 us | 37.02 us | 50.5 ns | 34.2 KB |
| `TypeMembersBenchmarks` | `ResponseCacheHit` | `Corpus=small` | 36.27 us | 36.31 us | 228.7 ns | 34.0 KB |
| `TypeMembersBenchmarks` | `WarmContexts` | `Corpus=large` | 138.45 us | 140.27 us | 3.68 us | 221.9 KB |
| `TypeMembersBenchmarks` | `WarmContexts` | `Corpus=small` | 109.49 us | 109.14 us | 802.5 ns | 179.0 KB |
| `TypeMembersColdBenchmarks` | `Cold` | `Corpus=large` | 8.17 ms | 8.08 ms | 318.82 us | 12.52 MB |
| `TypeMembersColdBenchmarks` | `Cold` | `Corpus=small` | 3.55 ms | 3.58 ms | 120.72 us | 3.15 MB |

## 4. Default Profile Recommendation (`full` vs `core`) & Schema Trimming

**Recommended default profile**: `full`

Keep 'full' as the default: upfront discovery is already compact (15,869 cl100k / 16,637 o200k tokens, ~1,721 lines of C#), so saving 3,833 cl100k tokens (26.1% of tools/list, 24.2% of total upfront) with 'core' does not justify hiding 18 tools or adding load_tools/invoke_tool friction on clients without tools/list_changed refresh. Keep 'core' opt-in (--profile core / SHERLOCK_TOOL_PROFILE=core) and as the Claude Code plugin default.

### Evidence

- Full profile (40 tools) costs 15,869 cl100k (16,637 o200k) upfront wire tokens across initialize + tools/list + prompts/list + resources/templates/list (~1,721 lines of C#), under the 18,000 cl100k budget threshold.
- Core profile (24 tools, including load_tools and invoke_tool) costs 12,036 cl100k (12,665 o200k) upfront wire tokens (~1,305 lines of C#), saving 3,833 cl100k (26.1% of tools/list, 24.2% of total upfront) and 3,972 o200k (25.7% of tools/list).
- outputSchema across the 22 structured core tools consumes 4,619 cl100k tokens (42.5% of core tools/list, 31.4% of full tools/list); load_tools + invoke_tool add 346 cl100k tokens (0 outputSchema tokens) in core.
- Loading an on-demand group in core adds ~836 cl100k tokens to tools/list plus ~783 cl100k tokens in the load_tools response (all 5 groups combined add 4,179 cl100k to tools/list), so loading 2-3 groups erases the upfront savings of core.
- Remaining low/medium-risk schema trimming opportunities total ~97 cl100k tokens in both profiles without hiding any tools.

### Quantified Schema-Trimming Opportunities

| Area | Finding | Est. `cl100k` Savings | Est. `o200k` Savings | Risk | Suggested Action |
|---|---|---:|---:|:---:|---|
| outputSchema footprint (22 core tools, post-compaction) | Compacted outputSchema (#172) consumes 4,619 cl100k / 5,027 o200k tokens (42.5% of core tools/list, 31.4% of full). Top 3: get_type_members (535), compare_api_surface (380), get_type_hierarchy (379). | ~1,155 | ~1,257 | High | Boilerplate stripping and $defs/$ref hoisting are already applied; further reduction would require omitting outputSchema on lower-value tools or dropping optional projection='full' fields (trades away structured-output schema fidelity). |
| Long outlier tool descriptions | 2 tool descriptions exceed 65 cl100k tokens (top: load_tools (106), get_type_members (81)). | ~97 | ~98 | Low | Trim redundant clauses that restate parameter descriptions or ServerInstructions while keeping key differentiators and 'prefer X over Y' guidance. |

### Tradeoffs & Open Considerations

- Real-world MCP client support for dynamic notifications/tools/list_changed refresh is uneven (and under MCP 2026-07-28 requires client opt-in via subscriptions/listen); Sherlock's invoke_tool fallback avoids hard failure but adds an extra round trip and untyped JSON arguments.
- Under 'core', tools/list must advertise cacheScope='private' rather than 'public' because the tool list grows per session when groups are loaded.
- Modern MCP hosts with tight tool-list budgets (such as Claude Code Tool Search and lazy-loading clients) increasingly defer schemas client-side, while users who want a smaller surface upfront can opt in with --profile core / SHERLOCK_TOOL_PROFILE=core (already the default in the Claude Code plugin).
- Keeping 'full' as the zero-config default avoids a breaking change for existing sherlock-mcp installations and prompts that expect all 40 tools without calling load_tools first.

## 5. Multi-Step Agent Workflow Comparisons & Break-Even Analysis

Deterministic, offline scripted tool-call sequences executed live against the stdio MCP server in both `core` (upfront discovery: 12,036 `cl100k` / 12,665 `o200k`; `tools/list`: 10,876 / 11,481) and `full` (upfront discovery: 15,869 `cl100k` / 16,637 `o200k`; `tools/list`: 14,709 / 15,453) profiles with zero LLM API calls. Cumulative totals include upfront discovery plus every tool call's arguments and response text (`content[0].text`).

### End-to-End Workflow Cumulative Token Comparison

| Workflow | Calls | Sherlock Calls Only (`cl100k` / `o200k`) | `core` Total incl. Upfront (`cl100k` / `o200k`) | `full` Total incl. Upfront (`cl100k` / `o200k`) | Naive Baseline (`cl100k` / `o200k`) | Net Savings `core` / `full` (`cl100k`) | Net Savings `core` / `full` (`o200k`) |
|---|---:|---:|---:|---:|---:|---:|---:|
| Diagnose a NuGet / library breaking upgrade | 2 | 930 / 955 | 12,966 / 13,620 | 16,799 / 17,592 | 6,917 / 7,227 | **-87.5%** / **-142.9%** | -88.5% / -143.4% |
| Understand an unfamiliar NuGet type & method | 5 | 3,167 / 3,308 | 15,203 / 15,973 | 19,036 / 19,945 | 207,105 / 210,953 | **92.7%** / **90.8%** | 92.4% / 90.5% |
| Trace callers & read one implementation | 3 | 3,745 / 3,853 | 15,781 / 16,518 | 19,614 / 20,490 | 55,760 / 57,492 | **71.7%** / **64.8%** | 71.3% / 64.4% |
| **Combined 3-workflow session** | **10** | **7,842 / 8,116** | **19,878 / 20,781** | **23,711 / 24,753** | **269,782 / 275,672** | **92.6%** / **91.2%** | **92.5%** / **91.0%** |

### Per-Workflow Step-by-Step Breakdown

#### 1. Diagnose a NuGet / library breaking upgrade (`breaking-upgrade`)

- **Target**: `Acme.Platform.v1.dll -> Acme.Platform.v2.dll (OrderProcessor.SubmitAsync)`
- **Scope**: Identify breaking API changes between two assembly versions with compare_api_surface(summary) and inspect one broken method with decompile_member, vs reading both versions' API dumps and full changed types.
- **Single-run ROI (`cl100k_base`)**: calls-only saves **86.6%** (930 vs 6,917); including `tools/list` tax incurs **+70.7%** net overhead (`core`) / incurs **+126.1%** net overhead (`full`); including full upfront discovery incurs **+87.5%** net overhead (`core`) / incurs **+142.9%** net overhead (`full`).

| Step | Tool | Action | Args (`cl100k` / `o200k`) | Response (`cl100k` / `o200k`) | Step Total (`cl100k` / `o200k`) | Cumulative `core` (`cl100k`) | Cumulative `full` (`cl100k`) |
|---:|---|---|---:|---:|---:|---:|---:|
| 1 | `compare_api_surface` | Diff Acme.Platform v1 -> v2 (projection='summary') | 34 / 36 | 711 / 725 | 745 / 761 | 12,781 | 16,614 |
| 2 | `decompile_member` | Decompile broken OrderProcessor.SubmitAsync in v2 | 28 / 30 | 157 / 164 | 185 / 194 | 12,966 | 16,799 |

**Naive baseline (6,917 `cl100k` / 7,227 `o200k`)**: Read raw public API surface dumps of both v1 & v2 plus full decompiled source of the 4 breaking-affected types (7 type dumps across v1/v2).
- Raw API dumps (v1 + v2) (`Acme.Platform.v1.dll + Acme.Platform.v2.dll`): 5,742 `cl100k` / 6,019 `o200k` (24,143 B)
- Full decompiled breaking-affected types (7 dumps) (`LegacyClient (v1), PipelineHook (v1/v2), IOrderRepository (v1/v2), OrderProcessor (v1/v2)`): 1,175 `cl100k` / 1,208 `o200k` (4,391 B)

#### 2. Understand an unfamiliar NuGet type & method (`unfamiliar-nuget-type`)

- **Target**: `System.Text.Json.JsonSerializer.Serialize(object, Type, JsonSerializerOptions)`
- **Scope**: Explore a compiled NuGet type and one target overload via open_assembly + get_type_info + get_type_members(summary) + get_xml_docs_for_member + decompile_member, vs reading raw System.Text.Json.xml + decompile_type.
- **Single-run ROI (`cl100k_base`)**: calls-only saves **98.5%** (3,167 vs 207,105); including `tools/list` tax saves **93.2%** (`core`) / saves **91.4%** (`full`); including full upfront discovery saves **92.7%** (`core`) / saves **90.8%** (`full`).

| Step | Tool | Action | Args (`cl100k` / `o200k`) | Response (`cl100k` / `o200k`) | Step Total (`cl100k` / `o200k`) | Cumulative `core` (`cl100k`) | Cumulative `full` (`cl100k`) |
|---:|---|---|---:|---:|---:|---:|---:|
| 1 | `open_assembly` | Open System.Text.Json.dll and cache handle | 14 / 15 | 75 / 75 | 89 / 90 | 12,125 | 15,958 |
| 2 | `get_type_info` | Inspect System.Text.Json.JsonSerializer metadata | 20 / 21 | 210 / 215 | 230 / 236 | 12,355 | 16,188 |
| 3 | `get_type_members` | List JsonSerializer members (projection='summary', maxItems=50) | 29 / 30 | 1,885 / 1,995 | 1,914 / 2,025 | 14,269 | 18,102 |
| 4 | `get_xml_docs_for_member` | Fetch XML docs for JsonSerializer.Serialize | 25 / 26 | 175 / 181 | 200 / 207 | 14,469 | 18,302 |
| 5 | `decompile_member` | Decompile single JsonSerializer.Serialize overload | 38 / 39 | 696 / 711 | 734 / 750 | 15,203 | 19,036 |

**Naive baseline (207,105 `cl100k` / 210,953 `o200k`)**: Read the raw System.Text.Json.xml NuGet documentation file plus the full decompiled System.Text.Json.JsonSerializer class.
- Raw NuGet XML doc file (`System.Text.Json.xml`): 129,861 `cl100k` / 131,719 `o200k` (599,657 B)
- Full decompile_type dump (`System.Text.Json.JsonSerializer`): 77,244 `cl100k` / 79,234 `o200k` (258,563 B)

#### 3. Trace callers & read one implementation (`trace-callers-and-source`)

- **Target**: `Sherlock.MCP.Runtime.RuntimeOptions -> SharedInspectionContextProvider.EvictOverflow`
- **Scope**: Trace signature and inbound IL callers with open_assembly + find_references_to(analysisDepth='il') and slice one target caller with get_member_source, vs grepping and reading every referencing .cs file in src/runtime/.
- **Single-run ROI (`cl100k_base`)**: calls-only saves **93.3%** (3,745 vs 55,760); including `tools/list` tax saves **73.8%** (`core`) / saves **66.9%** (`full`); including full upfront discovery saves **71.7%** (`core`) / saves **64.8%** (`full`).

| Step | Tool | Action | Args (`cl100k` / `o200k`) | Response (`cl100k` / `o200k`) | Step Total (`cl100k` / `o200k`) | Cumulative `core` (`cl100k`) | Cumulative `full` (`cl100k`) |
|---:|---|---|---:|---:|---:|---:|---:|
| 1 | `open_assembly` | Open Sherlock.MCP.Runtime.dll and cache handle | 22 / 23 | 85 / 85 | 107 / 108 | 12,143 | 15,976 |
| 2 | `find_references_to` | Trace signature + IL inbound callers of RuntimeOptions (analysisDepth='il') | 42 / 43 | 3,149 / 3,255 | 3,191 / 3,298 | 15,334 | 19,167 |
| 3 | `get_member_source` | Slice SharedInspectionContextProvider.EvictOverflow from local PDB source | 35 / 35 | 412 / 412 | 447 / 447 | 15,781 | 19,614 |

**Naive baseline (55,760 `cl100k` / 57,492 `o200k`)**: Grep src/runtime/**/*.cs for 'RuntimeOptions' and read all 13 referencing .cs files (excluding RuntimeOptions.cs).
- Grep matches ('RuntimeOptions') (`src/runtime/**/*.cs (33 matching lines)`): 795 `cl100k` / 779 `o200k` (3,738 B)
- Read every referencing .cs file (13 files) (`src/runtime/Caching/InMemoryToolResponseCache.cs, src/runtime/Decompilation/DecompilerService.cs, src/runtime/FrameworkPatterns/FrameworkPatternService.cs, src/runtime/Handles/AssemblyHandleRegistry.cs, +9 more`): 54,965 `cl100k` / 56,713 `o200k` (286,575 B)

### Exact Break-Even Analysis (Calls to Pay Back Upfront Discovery Tax)

> Across the 3 scripted workflows (10 total Sherlock tool calls), mean payload savings are 26,194.0 cl100k (26,755.6 o200k) tokens/call—paying back the entire tools/list tax (10,876 core / 14,709 full cl100k) in 1 call (core) / 1 call (full), and full upfront discovery (12,036 core / 15,869 full) in 1 call / 1 call.

| Workload / Call Pattern | Calls / Unit | Mean Savings / Call (`cl100k` / `o200k`) | Pay Back `tools/list` `core` (`cl100k` / `o200k`) | Pay Back `tools/list` `full` (`cl100k` / `o200k`) | Pay Back Full Upfront `core` (`cl100k` / `o200k`) | Pay Back Full Upfront `full` (`cl100k` / `o200k`) | Workflow Runs `core` / `full` (`cl100k`) |
|---|---:|---:|---:|---:|---:|---:|---:|
| Workflow: Diagnose a NuGet / library breaking upgrade | 2 | 2,993.5 / 3,136.0 | 4 / 4 | 5 / 5 | 5 / 5 | 6 / 6 | 3 / 3 |
| Workflow: Understand an unfamiliar NuGet type & method | 5 | 40,787.6 / 41,529.0 | 1 / 1 | 1 / 1 | 1 / 1 | 1 / 1 | 1 / 1 |
| Workflow: Trace callers & read one implementation | 3 | 17,338.3 / 17,879.7 | 1 / 1 | 1 / 1 | 1 / 1 | 1 / 1 | 1 / 1 |
| Combined 3-workflow agent session | 10 | 26,194.0 / 26,755.6 | 1 / 1 | 1 / 1 | 1 / 1 | 1 / 1 | 1 / 1 |
| Single call: get_xml_docs_for_type vs raw NuGet .xml (McpClient) | 1 | 210,434.0 / 211,912.0 | 1 / 1 | 1 / 1 | 1 / 1 | 1 / 1 | — |
| Single call: decompile_member vs decompile_type (CSharpDecompiler) | 1 | 36,679.0 / 36,810.0 | 1 / 1 | 1 / 1 | 1 / 1 | 1 / 1 | — |
| Single call: get_type_members summary vs full (JsonSerializer) | 1 | 14,610.0 / 15,275.0 | 1 / 1 | 2 / 2 | 1 / 1 | 2 / 2 | — |
| Single call: get_member_source vs whole .cs file (MemberAnalysisService) | 1 | 7,468.0 / 7,693.0 | 2 / 2 | 2 / 3 | 2 / 2 | 3 / 3 | — |
| Single call: compare_api_surface summary vs raw both-sides dump | 1 | 5,031.0 / 5,294.0 | 3 / 3 | 3 / 3 | 3 / 3 | 4 / 4 | — |

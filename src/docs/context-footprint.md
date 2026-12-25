# Sherlock MCP — Context-Footprint & Payload-Efficiency Report

- **Server version**: `4.0.1` (`.NETCoreApp,Version=v10.0`, `.NET 10.0.15`, `Omarchy`)
- **MCP protocol revision**: `2025-11-25`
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
| get_types_from_assembly (summary vs full) | `Sherlock.MCP.Runtime.dll (maxItems=50)` | 1,350 / 1,401 (projection='summary') | 8,235 / 8,427 (projection='full') | **83.6%** / 83.4% | 6.1× |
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

## 3. Runtime Speed & Architectural Baselines

### Server Startup Latency (Process Spawn → `initialize` Response)

| Profile | Runs | Min (ms) | Median (ms) | P95 (ms) | Max (ms) |
|---|---:|---:|---:|---:|---:|
| `full` | 5 | 331.0 | 333.9 | 338.5 | 339.5 |
| `core` | 5 | 332.7 | 334.6 | 334.9 | 335.0 |

### Binary & Package Footprint (Post-Roslyn Removal #147)

- **Server output directory**: `src/server/bin/Release/net10.0` (42 DLLs, total **9.70 MB**)
- **`Sherlock.MCP.Server.dll`**: 632.0 KB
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

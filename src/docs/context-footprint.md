# Sherlock MCP — Context-Footprint & Payload-Efficiency Report

- **Server version**: `4.0.1` (`.NETCoreApp,Version=v10.0`, `.NET 10.0.15`, `Omarchy`)
- **MCP protocol revision**: `2025-11-25`
- **Tokenizers**: `cl100k_base` (GPT-4 / GPT-3.5) and `o200k_base` (GPT-4o / o-series) via `Microsoft.ML.Tokenizers` (offline)

## Executive Summary

| Metric | `full` profile (40 tools) | `core` profile (24 tools) | Delta |
|---|---:|---:|---:|
| `tools/list` (`cl100k_base`) | 22,099 | 17,266 | -4,833 (-21.9%) |
| `tools/list` (`o200k_base`) | 23,026 | 18,055 | -4,971 (-21.6%) |
| Total upfront discovery (`cl100k_base`) | 23,619 | 18,786 | -4,833 |
| Total upfront discovery (`o200k_base`) | 24,578 | 19,607 | -4,971 |
| Equivalent C# lines (`cl100k_base`) | ~2,561 lines | ~2,037 lines | - |
| `outputSchema` share of `tools/list` (`cl100k`) | 33.8% | 45.0% | - |

> **Recommendation (`full`)**: Keep 'full' as the default for now and trim outputSchema/description overhead first: 'core' currently saves only 4,833 cl100k tokens (21.9% of tools/list) because all 24 core tools carry outputSchema (7,764 cl100k tokens, 45.0% of core tools/list).

## 1. Upfront MCP Discovery & Schema Tax

### Protocol Handshake & Discovery Payloads

| MCP Surface | Count | UTF-8 Bytes | `cl100k_base` | `o200k_base` |
|---|---:|---:|---:|---:|
| `initialize` (wire result) | 1 | 4,087 | 922 | 936 |
| ↳ `instructions` (text) | 1 | 3,692 | 772 | 783 |
| ↳ `serverInfo` | 1 | 50 | 19 | 19 |
| ↳ `capabilities` | 1 | 124 | 33 | 33 |
| `prompts/list` | 3 | 1,547 | 341 | 348 |
| `resources/templates/list` | 3 | 1,151 | 257 | 268 |
| `tools/list` (`full` profile) | 40 | 100,102 | 22,099 | 23,026 |
| `tools/list` (`core` profile) | 24 | 77,545 | 17,266 | 18,055 |

### Per-Field Token Breakdown of `tools/list`

| Field | `full` UTF-8 B | `full` `cl100k` | `full` `o200k` | `core` UTF-8 B | `core` `cl100k` | `core` `o200k` |
|---|---:|---:|---:|---:|---:|---:|
| `name` | 858 | 222 | 231 | 505 | 139 | 142 |
| `description` | 15,415 | 3,318 | 3,346 | 11,002 | 2,414 | 2,433 |
| `inputSchema` | 42,792 | 9,489 | 9,888 | 26,647 | 5,951 | 6,196 |
| `outputSchema` | 33,356 | 7,462 | 7,997 | 34,646 | 7,764 | 8,320 |
| `annotations` | 3,900 | 983 | 1,017 | 2,309 | 587 | 608 |
| `title` / other metadata | 858 | 218 | 213 | 505 | 133 | 131 |
| JSON structure & keys | 2,923 | 407 | 334 | 1,931 | 278 | 225 |
| **Total `tools/list` wire result** | 100,102 | 22,099 | 23,026 | 77,545 | 17,266 | 18,055 |

*`outputSchema` is published on 24 tools in `core` (45.0% of `cl100k`, 46.1% of `o200k`) and 22 tools in `full` (33.8% of `cl100k`, 34.7% of `o200k`).*

### On-Demand Tool Groups (`core` + `load_tools`)

| Group | Added Tools | `load_tools` Response (`cl100k` / `o200k`) | `tools/list` Delta (`cl100k` / `o200k`) | `tools/list` After (`cl100k`) | `list_changed` |
|---|---:|---:|---:|---:|:---:|
| `frameworks` | 4 | 2,182 / 2,252 | +2,245 / +2,317 | 19,511 | yes |
| `project` | 5 | 1,074 / 1,105 | +1,178 / +1,205 | 18,444 | yes |
| `metadata` | 6 | 1,160 / 1,210 | +1,289 / +1,337 | 18,555 | yes |
| `decompile` | 1 | 372 / 382 | +341 / +349 | 17,607 | yes |
| `config` | 2 | 581 / 589 | +582 / +590 | 17,848 | yes |

### Schema & Description Outliers (Top 8 across all 42 tools)

#### Largest `description` fields

| Tool | Profile / Group | UTF-8 Bytes | `cl100k_base` | `o200k_base` | Share of Field (`cl100k`) |
|---|---|---:|---:|---:|---:|
| `get_type_members` | `core` | 1,136 | 238 | 238 | 6.6% |
| `load_tools` | `core` | 759 | 173 | 173 | 4.8% |
| `compare_api_surface` | `core` | 764 | 165 | 166 | 4.6% |
| `get_method_calls` | `core` | 712 | 165 | 164 | 4.6% |
| `find_handlers` | `frameworks` | 594 | 163 | 163 | 4.6% |
| `find_extension_methods_for` | `core` | 680 | 155 | 160 | 4.3% |
| `find_service_registrations` | `frameworks` | 760 | 149 | 149 | 4.2% |
| `get_package_graph` | `project` | 652 | 140 | 140 | 3.9% |

#### Largest `inputSchema` fields

| Tool | Profile / Group | UTF-8 Bytes | `cl100k_base` | `o200k_base` | Share of Field (`cl100k`) |
|---|---|---:|---:|---:|---:|
| `get_type_members` | `core` | 2,503 | 541 | 570 | 5.6% |
| `find_references_to` | `core` | 1,987 | 448 | 465 | 4.6% |
| `get_method_calls` | `core` | 1,947 | 448 | 463 | 4.6% |
| `update_runtime_options` | `config` | 1,731 | 426 | 434 | 4.4% |
| `find_service_registrations` | `frameworks` | 1,875 | 415 | 433 | 4.3% |
| `find_handlers` | `frameworks` | 1,783 | 408 | 424 | 4.2% |
| `get_package_graph` | `project` | 1,712 | 389 | 399 | 4.0% |
| `decompile_member` | `core` | 1,734 | 380 | 392 | 3.9% |

#### Largest `outputSchema` fields

| Tool | Profile / Group | UTF-8 Bytes | `cl100k_base` | `o200k_base` | Share of Field (`cl100k`) |
|---|---|---:|---:|---:|---:|
| `get_type_members` | `core` | 3,486 | 793 | 839 | 10.2% |
| `compare_api_surface` | `core` | 2,970 | 652 | 691 | 8.4% |
| `get_type_hierarchy` | `core` | 2,785 | 623 | 664 | 8.0% |
| `get_types_from_assembly` | `core` | 2,415 | 539 | 571 | 6.9% |
| `analyze_method` | `core` | 2,215 | 492 | 532 | 6.3% |
| `get_type_info` | `core` | 2,064 | 452 | 483 | 5.8% |
| `get_assembly_info` | `core` | 1,620 | 358 | 377 | 4.6% |
| `find_references_to` | `core` | 1,473 | 325 | 355 | 4.2% |

### Relatable Developer Equivalence

Using `src/runtime/MemberAnalysisService.cs` (844 lines, 7,784 `cl100k` / 8,023 `o200k` tokens → **9.22 `cl100k` tokens/line**, **9.51 `o200k` tokens/line**):

- **`full` upfront discovery** ≈ **2,561 lines of C#** (`cl100k`) / **2,586 lines** (`o200k`), or **2.57×** the decompiled `Sherlock.MCP.Runtime.MemberAnalysisService` class (1,131 lines, 9,196 `cl100k` tokens).
- **`core` upfront discovery** ≈ **2,037 lines of C#** (`cl100k`) / **2,063 lines** (`o200k`), or **2.04×** the decompiled `Sherlock.MCP.Runtime.MemberAnalysisService` class.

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
| get_types_from_assembly (summary vs full) | `Sherlock.MCP.Runtime.dll (maxItems=50)` | 1,352 / 1,401 (projection='summary') | 8,237 / 8,427 (projection='full') | **83.6%** / 83.4% | 6.1× |
| get_types_from_assembly (summary vs full) | `ICSharpCode.Decompiler.dll (maxItems=50)` | 1,355 / 1,410 (projection='summary') | 8,094 / 8,263 (projection='full') | **83.3%** / 82.9% | 6.0× |
| get_type_members (summary vs full) | `ICSharpCode.Decompiler.CSharp.CSharpDecompiler (maxItems=50)` | 1,229 / 1,225 (projection='summary') | 5,196 / 5,273 (projection='full') | **76.3%** / 76.8% | 4.2× |
| get_type_members (summary vs full) | `System.Text.Json.JsonSerializer (maxItems=50)` | 1,902 / 2,012 (projection='summary') | 16,512 / 17,287 (projection='full') | **88.5%** / 88.4% | 8.7× |
| search_members (filtered vs broad; always summary-shaped) | `System.Text.Json.dll nameContains='Serialize'` | 1,037 / 1,106 (search_members (lean by design, memberKinds='method', maxItems=25)) | 5,056 / 5,428 (search_members (all kinds, maxItems=200)) | **79.5%** / 79.6% | 4.9× |
| find_implementations_of (summary vs full) | `ICSharpCode.Decompiler.dll -> IAstVisitor (maxItems=50)` | 403 / 421 (projection='summary') | 1,396 / 1,450 (projection='full') | **71.1%** / 71.0% | 3.5× |
| get_method_calls (summary vs full) | `Sherlock.MCP.Runtime.MemberAnalysisService.GetMethodsPage` | 255 / 257 (projection='summary') | 1,004 / 1,033 (projection='full') | **74.6%** / 75.1% | 3.9× |
| find_references_to (summary vs full) | `Sherlock.MCP.Runtime.dll -> RuntimeOptions (maxItems=50)` | 422 / 437 (projection='summary') | 1,407 / 1,460 (projection='full') | **70.0%** / 70.1% | 3.3× |
| find_references_to (summary vs full) | `System.Text.Json.dll -> JsonSerializerOptions (maxItems=50)` | 1,392 / 1,446 (projection='summary') | 5,659 / 5,986 (projection='full') | **75.4%** / 75.8% | 4.1× |

### Targeted Member Slicing vs Whole-File / Whole-Type Dumps

| Scenario | Target | Optimized (`cl100k` / `o200k`) | Baseline (`cl100k` / `o200k`) | Savings (`cl100k` / `o200k`) | Compression (`cl100k`) |
|---|---|---:|---:|---:|---:|
| get_member_source vs whole .cs file | `MemberAnalysisService.GetMethodsPage` | 317 / 330 (get_member_source (origin=local)) | 7,784 / 8,023 (Full MemberAnalysisService.cs) | **95.9%** / 95.9% | 24.6× |
| get_member_source vs whole .cs file | `CSharpMemberScanner.Scan` | 227 / 232 (get_member_source (origin=local)) | 8,736 / 8,727 (Full CSharpMemberScanner.cs) | **97.4%** / 97.3% | 38.5× |
| decompile_member vs decompile_type | `CSharpDecompiler.DecompileTypeAsString(FullTypeName)` | 237 / 247 (decompile_member (single overload)) | 36,916 / 37,057 (decompile_type (whole CSharpDecompiler)) | **99.4%** / 99.3% | 155.8× |
| decompile_member vs decompile_type | `JsonSerializer.Serialize(object, Type, JsonSerializerOptions)` | 696 / 711 (decompile_member (single overload)) | 77,244 / 79,234 (decompile_type (whole JsonSerializer)) | **99.1%** / 99.1% | 111.0× |

### Targeted XML Docs vs Raw `.xml` Files

| Scenario | Target | Optimized (`cl100k` / `o200k`) | Baseline (`cl100k` / `o200k`) | Savings (`cl100k` / `o200k`) | Compression (`cl100k`) |
|---|---|---:|---:|---:|---:|
| get_xml_docs_for_type vs raw .xml file | `ModelContextProtocol.Client.McpClient` | 67 / 67 (get_xml_docs_for_type) | 210,501 / 211,979 (Raw ModelContextProtocol.Core.xml) | **100.0%** / 100.0% | 3141.8× |
| get_xml_docs_for_member vs raw .xml file | `System.Text.Json.JsonSerializer.Serialize` | 175 / 181 (get_xml_docs_for_member) | 129,861 / 131,719 (Raw System.Text.Json.xml) | **99.9%** / 99.9% | 742.1× |
| get_xml_docs_for_type vs raw .xml file | `ICSharpCode.Decompiler.CSharp.CSharpDecompiler` | 86 / 86 (get_xml_docs_for_type) | 252,466 / 252,546 (Raw ICSharpCode.Decompiler.xml) | **100.0%** / 100.0% | 2935.7× |

### Assembly Handles (`open_assembly` vs Repeated Paths + `additionalAssemblies`)

Representative target: `/workspace/contoso-platform/src/Contoso.Orders.Api/bin/Release/net10.0/Contoso.Orders.Api.dll` + 3 `additionalAssemblies`. Per-call arguments drop from **124** to **28 `cl100k` tokens** (and 138 → 30 `o200k`). Including the one-time `open_assembly` call (111 args + 171 response = 282 `cl100k` tokens), handles break even at **3 calls** (`cl100k`) / **3 calls** (`o200k`).

| Calls | Raw Path Args (`cl100k` / `o200k`) | Handle Args Only (`cl100k` / `o200k`) | Args Savings (`cl100k`) | Net incl. `open_assembly` (`cl100k` / `o200k`) | Net Savings (`cl100k`) |
|---:|---:|---:|---:|---:|---:|
| 5 | 620 / 690 | 140 / 150 | 77.4% | 422 / 456 | 31.9% |
| 10 | 1,240 / 1,380 | 280 / 300 | 77.4% | 562 / 606 | 54.7% |
| 20 | 2,480 / 2,760 | 560 / 600 | 77.4% | 842 / 906 | 66.0% |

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
| `full` | 5 | 326.3 | 327.9 | 330.5 | 330.9 |
| `core` | 5 | 325.0 | 326.7 | 327.9 | 328.0 |

### Binary & Package Footprint (Post-Roslyn Removal #147)

- **Server output directory**: `src/server/bin/Release/net10.0` (42 DLLs, total **9.72 MB**)
- **`Sherlock.MCP.Server.dll`**: 648.5 KB
- **`Sherlock.MCP.Runtime.dll`**: 889.5 KB
- **Published `.nupkg` (`Sherlock.MCP.Server.linux-x64.4.0.1.nupkg`)**: **7.64 MB** (8,010,367 bytes)
- **Roslyn referenced**: server=`False`, runtime=`False` — Post-#147 zero-dependency CSharpMemberScanner: neither Sherlock.MCP.Server nor Sherlock.MCP.Runtime references Microsoft.CodeAnalysis (Roslyn).

### `MetadataLoadContext` Isolation Verification

- Inspected `Acme.Platform.v1.dll` (`Acme.Platform`, 20 types) via `SharedInspectionContextProvider`.
- Loaded in `AppDomain.CurrentDomain`: before=`False`, after=`False` → **Isolated: `PASS`**.

### BenchmarkDotNet Latency Baselines

| Benchmark Class | Method | Parameters | Mean | Median | StdDev | Allocated |
|---|---|---|---:|---:|---:|---:|
| `DecompilationBenchmarks` | `CachedTypeSystem` | `Corpus=nuget` | 531.90 us | 530.76 us | 29.90 us | 352.4 KB |
| `DecompilationBenchmarks` | `CachedTypeSystem` | `Corpus=small` | 994.30 us | 1.00 ms | 53.18 us | 513.2 KB |
| `DecompilationColdBenchmarks` | `UncachedTypeSystem` | `Corpus=nuget` | 57.88 ms | 60.17 ms | 8.90 ms | 17.12 MB |
| `DecompilationColdBenchmarks` | `UncachedTypeSystem` | `Corpus=small` | 16.07 ms | 13.31 ms | 5.10 ms | 4.40 MB |
| `ReverseLookupBenchmarks` | `FindImplementations` | `` | 120.91 us | 121.24 us | 1.71 us | 205.4 KB |
| `ReverseLookupBenchmarks` | `FindInboundCallers` | `` | 1.60 ms | 1.60 ms | 2.94 us | 3.17 MB |
| `ReverseLookupBenchmarks` | `FindReferences` | `` | 1.03 ms | 1.03 ms | 10.39 us | 4.79 MB |
| `ReverseLookupColdBenchmarks` | `FindImplementations` | `` | 14.77 ms | 14.58 ms | 5.33 ms | 21.17 MB |
| `ReverseLookupColdBenchmarks` | `FindInboundCallers` | `` | 13.10 ms | 13.03 ms | 461.46 us | 9.10 MB |
| `ReverseLookupColdBenchmarks` | `FindReferences` | `` | 64.91 ms | 65.54 ms | 2.76 ms | 76.88 MB |
| `SearchMembersBenchmarks` | `Warm` | `Corpus=large` | 178.65 us | 178.69 us | 754.2 ns | 218.7 KB |
| `SearchMembersBenchmarks` | `Warm` | `Corpus=nuget` | 254.58 us | 253.65 us | 1.99 us | 214.5 KB |
| `SearchMembersBenchmarks` | `Warm` | `Corpus=small` | 78.29 us | 78.06 us | 504.4 ns | 73.1 KB |
| `SearchMembersColdBenchmarks` | `Cold` | `Corpus=large` | 20.11 ms | 20.08 ms | 682.15 us | 28.23 MB |
| `SearchMembersColdBenchmarks` | `Cold` | `Corpus=nuget` | 39.28 ms | 38.34 ms | 2.14 ms | 67.76 MB |
| `SearchMembersColdBenchmarks` | `Cold` | `Corpus=small` | 7.17 ms | 7.15 ms | 111.40 us | 10.95 MB |
| `SourceSlicerBenchmarks` | `ParseAndSlice` | `FileSize=large` | 103.13 us | 103.12 us | 130.1 ns | 46.9 KB |
| `SourceSlicerBenchmarks` | `ParseAndSlice` | `FileSize=medium` | 90.46 us | 90.45 us | 174.9 ns | 31.4 KB |
| `SourceSlicerBenchmarks` | `ParseAndSlice` | `FileSize=small` | 3.20 us | 3.20 us | 4.5 ns | 5.6 KB |
| `SourceSlicerBenchmarks` | `SlicePreparsed` | `FileSize=large` | 420.9 ns | 421.0 ns | 0.6 ns | 3.2 KB |
| `SourceSlicerBenchmarks` | `SlicePreparsed` | `FileSize=medium` | 519.4 ns | 520.9 ns | 6.1 ns | 6.3 KB |
| `SourceSlicerBenchmarks` | `SlicePreparsed` | `FileSize=small` | 506.0 ns | 504.1 ns | 5.2 ns | 4.5 KB |
| `TypeMembersBenchmarks` | `ResponseCacheHit` | `Corpus=large` | 37.49 us | 37.37 us | 455.6 ns | 34.2 KB |
| `TypeMembersBenchmarks` | `ResponseCacheHit` | `Corpus=small` | 36.96 us | 36.94 us | 185.0 ns | 34.0 KB |
| `TypeMembersBenchmarks` | `WarmContexts` | `Corpus=large` | 139.27 us | 139.38 us | 1.33 us | 221.8 KB |
| `TypeMembersBenchmarks` | `WarmContexts` | `Corpus=small` | 110.92 us | 110.39 us | 1.26 us | 179.0 KB |
| `TypeMembersColdBenchmarks` | `Cold` | `Corpus=large` | 8.12 ms | 7.94 ms | 405.57 us | 12.52 MB |
| `TypeMembersColdBenchmarks` | `Cold` | `Corpus=small` | 3.65 ms | 3.70 ms | 176.33 us | 3.15 MB |

## 4. Default Profile Recommendation (`full` vs `core`) & Schema Trimming

**Recommended default profile**: `full`

Keep 'full' as the default for now and trim outputSchema/description overhead first: 'core' currently saves only 4,833 cl100k tokens (21.9% of tools/list) because all 24 core tools carry outputSchema (7,764 cl100k tokens, 45.0% of core tools/list).

### Evidence

- Full profile (40 tools) costs 23,619 cl100k (24,578 o200k) upfront wire tokens across initialize + tools/list + prompts/list + resources/templates/list (~2,561 lines of C#).
- Core profile (24 tools, including load_tools and invoke_tool) costs 18,786 cl100k (19,607 o200k) upfront wire tokens (~2,037 lines of C#), saving 4,833 cl100k (21.9%) and 4,971 o200k (21.6%) on tools/list.
- outputSchema is the single largest token driver in core: across 24 core tools it consumes 7,764 cl100k tokens (45.0% of core tools/list, vs 7,462 cl100k / 33.8% in full, where load_tools and invoke_tool are omitted).
- Loading an on-demand group in core adds ~1,127 cl100k tokens on average to tools/list (all 5 groups combined add 5,635 cl100k tokens) plus a one-time load_tools call response.
- Targeted schema trimming across outputSchema, repeated parameter descriptions, and verbose tool descriptions can recover an estimated ~5,351 cl100k tokens in both profiles without removing any tools.

### Quantified Schema-Trimming Opportunities

| Area | Finding | Est. `cl100k` Savings | Est. `o200k` Savings | Risk | Suggested Action |
|---|---|---:|---:|:---:|---|
| outputSchema verbosity (24 core tools) | outputSchema consumes 7,764 cl100k / 8,320 o200k tokens (45.0% of core tools/list). Top 3: get_type_members (793), compare_api_surface (652), get_type_hierarchy (623). | ~2,717 | ~2,912 | Medium | Deduplicate shared sub-schemas (ToolHintItem, PaginationInfo, member records) via $defs/$ref or emit concise schemas without repeating full envelope/nullable boilerplate on every core tool. |
| Repeated parameter descriptions across inputSchema | Common parameters repeat across tools totaling 2,983 cl100k / 3,010 o200k tokens in description text alone (projection ×14 (716 cl100k), assemblyPath ×29 (625 cl100k), assemblyHandle ×28 (527 cl100k), additionalAssemblies ×14 (253 cl100k)). | ~1,492 | ~1,505 | Low | Tighten boilerplate descriptions on universal parameters (assemblyPath, assemblyHandle, additionalAssemblies, noCache, caseSensitive, continuationToken, maxItems) to 3-6 words; ServerInstructions already explains handle/paging/caching semantics once. |
| Long outlier tool descriptions | 8 tool descriptions exceed 65 cl100k tokens (top: get_type_members (238), load_tools (173), compare_api_surface (165), get_method_calls (165)). | ~988 | ~993 | Low | Trim redundant clauses that restate parameter descriptions or ServerInstructions while keeping key differentiators and 'prefer X over Y' guidance. |
| initialize ServerInstructions | ServerInstructions is 772 cl100k / 783 o200k tokens (3,692 UTF-8 bytes). | ~154 | ~157 | Low | Keep instructions tight and avoid repeating tool-group prose that already appears in load_tools's description. |

### Tradeoffs & Open Considerations

- Not all MCP clients automatically refresh tools/list on notifications/tools/list_changed; Sherlock mitigates this via invoke_tool, but that still adds one extra round trip when a non-core tool is needed.
- In 'core', load_tools + invoke_tool themselves add upfront schema overhead (both carry outputSchema and detailed descriptions), partially offsetting the removal of 18 non-core tools.
- If outputSchema is kept on all 24 core tools, compacting nullable/union JSON Schema boilerplate or moving verbose schema definitions to concise descriptions yields bigger savings than hiding non-core tools alone.

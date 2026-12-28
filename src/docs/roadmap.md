# Sherlock MCP for .NET — Roadmap

This roadmap summarizes what has shipped and what is planned. Past umbrella tracking epics ([#87](https://github.com/jcucci/dotnet-sherlock-mcp/issues/87), [#171](https://github.com/jcucci/dotnet-sherlock-mcp/issues/171)) are complete; new work is tracked via GitHub issues.

## Goals
- Richer semantic context for types and members (attributes, docs, generics, inheritance, call relationships).
- Safe, scalable inspection across many assemblies and projects.
- Source‑level reasoning (decompiled or original source, API diffs, framework patterns).
- LLM‑friendly responses (stable schemas, lean projections, paging, actionable errors).

## Shipped
- **Metadata-only inspection**: the tool surface runs on `MetadataLoadContext`, so no user code executes during analysis ([#19](https://github.com/jcucci/dotnet-sherlock-mcp/issues/19)).
- **Summary/full projections** on listing tools, with `maxItems` and continuation-token paging ([#21](https://github.com/jcucci/dotnet-sherlock-mcp/issues/21)).
- **Reverse lookup**: `find_implementations_of`, `find_methods_returning`, `find_references_to` ([#22](https://github.com/jcucci/dotnet-sherlock-mcp/issues/22)).
- **NuGet package lookup**: `find_assembly_by_nuget_package` ([#23](https://github.com/jcucci/dotnet-sherlock-mcp/issues/23)).
- **Assembly-wide member search**: `search_members` ([#33](https://github.com/jcucci/dotnet-sherlock-mcp/issues/33)).
- **Extension method discovery**: `find_extension_methods_for` ([#34](https://github.com/jcucci/dotnet-sherlock-mcp/issues/34)).
- **IL call analysis**: `get_method_calls` for outbound calls and field accesses, and `analysisDepth='il'` on `find_references_to` for inbound callers ([#35](https://github.com/jcucci/dotnet-sherlock-mcp/issues/35)).
- **Assembly identity**: `get_assembly_info` for attributes, target framework, and references ([#36](https://github.com/jcucci/dotnet-sherlock-mcp/issues/36)).
- **`.slnx` solutions** in `analyze_solution` ([#37](https://github.com/jcucci/dotnet-sherlock-mcp/issues/37)).
- **Derived types** in `get_type_hierarchy` via `additionalAssemblies` ([#38](https://github.com/jcucci/dotnet-sherlock-mcp/issues/38)).
- **End-to-end stdio integration tests** ([#40](https://github.com/jcucci/dotnet-sherlock-mcp/issues/40)).
- **ModelContextProtocol 2.1.0 GA**, with behavioural annotations on every tool and caching hints on `tools/list` ([#41](https://github.com/jcucci/dotnet-sherlock-mcp/issues/41)).
- **Runtime configuration**: `get_runtime_options` / `update_runtime_options` for paging, caching, and search defaults.
- **Resource templates** for type info and XML docs, with `resource_link` results from search and reverse-lookup tools ([#64](https://github.com/jcucci/dotnet-sherlock-mcp/issues/64)).
- **Assembly locator fixes**: pruned, ranked, and cheaper file-system searches ([#78](https://github.com/jcucci/dotnet-sherlock-mcp/issues/78)).
- **Elicitation for ambiguous inputs**: ambiguous type names and multi-TFM packages are resolved by asking the client ([#67](https://github.com/jcucci/dotnet-sherlock-mcp/issues/67)).
- **Structured tool output**: core tools publish an `outputSchema` and return `structuredContent` alongside the text block, and every response is compact JSON ([#58](https://github.com/jcucci/dotnet-sherlock-mcp/issues/58)).
- **Consolidated member listing**: `get_type_members` with a `kinds` filter replaces the per-kind member tools (removed in v4.0.0), and a `core` tool profile (`--profile core` / `SHERLOCK_TOOL_PROFILE`) exposes 24 tools ([#60](https://github.com/jcucci/dotnet-sherlock-mcp/issues/60), [#148](https://github.com/jcucci/dotnet-sherlock-mcp/issues/148)).
- **Assembly handles**: `open_assembly` returns a short `asm_…` handle that any tool accepts as `assemblyHandle` instead of `assemblyPath`, carries `additionalAssemblies`, and survives server restarts ([#68](https://github.com/jcucci/dotnet-sherlock-mcp/issues/68)).
- **Decompilation to C#**: `decompile_member` (in the `core` profile) and `decompile_type`, paged by line and cached by file stamp ([#70](https://github.com/jcucci/dotnet-sherlock-mcp/issues/70)).
- **Original source via Source Link and PDBs**: `get_member_source` (in the `core` profile) reads embedded source, the local build file or the Source Link URL (known hosts by default), verified against the PDB checksum, falling back to decompilation ([#71](https://github.com/jcucci/dotnet-sherlock-mcp/issues/71)).
- **API diff**: `compare_api_surface` diffs two assembly or NuGet package versions and flags breaking changes ([#72](https://github.com/jcucci/dotnet-sherlock-mcp/issues/72)).
- **Restored dependency resolution**: assemblies in a project's build output resolve NuGet dependencies from `obj/project.assets.json` at the restored versions, and `get_package_graph` exposes the restored graph ([#73](https://github.com/jcucci/dotnet-sherlock-mcp/issues/73)).
- **Tool error guidance**: `isError` on failures with did-you-mean candidates and fix-it suggestions ([#59](https://github.com/jcucci/dotnet-sherlock-mcp/issues/59)), and snake_case wire names throughout descriptions and instructions ([#61](https://github.com/jcucci/dotnet-sherlock-mcp/issues/61)).
- **Claude Code plugin** bundling the server and a Sherlock skill ([#62](https://github.com/jcucci/dotnet-sherlock-mcp/issues/62)), and the NuGet `McpServer` package type with `dnx` launch ([#63](https://github.com/jcucci/dotnet-sherlock-mcp/issues/63)).
- **Completions** for resource template variables and prompt arguments ([#65](https://github.com/jcucci/dotnet-sherlock-mcp/issues/65)).
- **Cancellation and progress notifications** for long scans ([#66](https://github.com/jcucci/dotnet-sherlock-mcp/issues/66)).
- **Workflow prompts**: `explore_package`, `explain_type`, `who_calls` ([#69](https://github.com/jcucci/dotnet-sherlock-mcp/issues/69)).
- **Reference-pack resolution**: framework types resolve against the target framework's reference packs, reported as `frameworkResolution` ([#74](https://github.com/jcucci/dotnet-sherlock-mcp/issues/74)).
- **MSBuild evaluation** for project analysis, with an XML fallback ([#75](https://github.com/jcucci/dotnet-sherlock-mcp/issues/75)).
- **Framework pattern detectors**: `find_endpoints`, `find_service_registrations`, `find_ef_entities`, `find_handlers` ([#76](https://github.com/jcucci/dotnet-sherlock-mcp/issues/76)).
- **Mermaid output** for type hierarchies and call graphs ([#77](https://github.com/jcucci/dotnet-sherlock-mcp/issues/77)).
- **On-demand tool groups** and discovery hints for the `core` profile ([#118](https://github.com/jcucci/dotnet-sherlock-mcp/issues/118)).
- **.NET 11 and C# 14/15 assemblies**: async and iterator bodies (including runtime async), unions, closed hierarchies and extension blocks across the type, member, IL and API-diff tools, plus net11 framework resolution ([#124](https://github.com/jcucci/dotnet-sherlock-mcp/issues/124)).
- **v4.0.0 tool surface & schema consolidation**: removed the 7 deprecated `legacy` tools, switched all JSON wire payloads to camelCase with string enums (envelope schema `2.0.0`), extended `outputSchema` coverage to every core tool and `projection='full'` fields, forwarded handle `additionalAssemblies` across all handle-accepting tools, aligned `AssemblyResources.ReadType` with `get_type_info`, and upgraded `analyze_method` ([#148](https://github.com/jcucci/dotnet-sherlock-mcp/issues/148)).
- **Performance & quality**: memoized NuGet cache enumeration ([#79](https://github.com/jcucci/dotnet-sherlock-mcp/issues/79)), reused IL metadata readers ([#80](https://github.com/jcucci/dotnet-sherlock-mcp/issues/80)), BenchmarkDotNet benchmarks ([#81](https://github.com/jcucci/dotnet-sherlock-mcp/issues/81)), response caching for every assembly and project tool ([#82](https://github.com/jcucci/dotnet-sherlock-mcp/issues/82)), dead-code removal ([#83](https://github.com/jcucci/dotnet-sherlock-mcp/issues/83)), CI on Windows and macOS ([#84](https://github.com/jcucci/dotnet-sherlock-mcp/issues/84)), golden-file tests for tool response shapes ([#85](https://github.com/jcucci/dotnet-sherlock-mcp/issues/85)), single-pass JSON serialization with byte-bounded LRU response caching ([#145](https://github.com/jcucci/dotnet-sherlock-mcp/issues/145)), cached `DecompilerTypeSystem` with restored NuGet package resolution ([#146](https://github.com/jcucci/dotnet-sherlock-mcp/issues/146)), and a zero-dependency C# declaration slicer replacing the 9.8 MB Roslyn dependency ([#147](https://github.com/jcucci/dotnet-sherlock-mcp/issues/147)).
- **Context-footprint harness, schema trimming, CI budgets & lazy startup**: offline token-footprint and payload-efficiency harness (`src/footprint`, [context-footprint.md](context-footprint.md), [#168](https://github.com/jcucci/dotnet-sherlock-mcp/issues/168)), `OutputSchemaCompactor` (`$defs`/`$ref` hoisting and boilerplate stripping, [#172](https://github.com/jcucci/dotnet-sherlock-mcp/issues/172)), and tightened parameter/tool descriptions ([#173](https://github.com/jcucci/dotnet-sherlock-mcp/issues/173)), cutting upfront `tools/list` tokens by 33.4% in `full` (22.1k → 14.7k `cl100k`) and 37.0% in `core` (17.3k → 10.9k `cl100k`). Re-evaluation ([#176](https://github.com/jcucci/dotnet-sherlock-mcp/issues/176)) confirmed keeping `full` as the zero-config default while keeping `core` opt-in (`--profile core` / `SHERLOCK_TOOL_PROFILE=core`) and the default for the Claude Code plugin. Added MCP `2026-07-28` `server/discover` & `structuredContent` client audit ([#177](https://github.com/jcucci/dotnet-sherlock-mcp/issues/177)), multi-step agent workflow comparisons ([#175](https://github.com/jcucci/dotnet-sherlock-mcp/issues/175)), CI `--check` budget enforcement + `FootprintBudgetTests` ([#178](https://github.com/jcucci/dotnet-sherlock-mcp/issues/178)), automated report generation in `benchmarks.yml` ([#181](https://github.com/jcucci/dotnet-sherlock-mcp/issues/181)), and lazy primitive registration + lightweight DI cutting cold startup 2.35× from 334 ms → 142–143 ms ([#180](https://github.com/jcucci/dotnet-sherlock-mcp/issues/180)).
- **End-to-end agent evaluation suite & published guides**: 12-task controlled A/B/C evaluation harness (`src/eval`, [agent-evaluation.md](agent-evaluation.md), [agent-evaluation.json](agent-evaluation.json), [#169](https://github.com/jcucci/dotnet-sherlock-mcp/issues/169)) comparing Baseline vs Sherlock (`core`) vs Sherlock (`full`) with deterministic ground-truth grading and cached/uncached break-even analysis. Across 108 live runs (`gemini-3.5-flash`, 3× per task/arm), Sherlock `full` improved accuracy from 70.5% → 88.9% (100% on Category C architecture/upgrade tasks), cut hallucinations from 47.6% → 28.6%, ran 2.9× faster (21.6 s vs 63.2 s), and lowered mean billed cost by 31.4% ($0.0118 vs $0.0172), while honestly confirming local-source-only tasks (Category D) remain 3.1×–3.4× cheaper without MCP overhead. Synthesized into the full benchmark and break-even report ([performance-and-context.md](performance-and-context.md)), operator guide ([token-budgeting.md](token-budgeting.md), [#174](https://github.com/jcucci/dotnet-sherlock-mcp/issues/174)), README showcase, and chart-ready `jcucci.dev/sherlock` content package ([`showcase/`](showcase/), [#170](https://github.com/jcucci/dotnet-sherlock-mcp/issues/170), [#179](https://github.com/jcucci/dotnet-sherlock-mcp/issues/179), [#171](https://github.com/jcucci/dotnet-sherlock-mcp/issues/171)).

## Planned

Nothing is scheduled right now; both tracking epics ([#87](https://github.com/jcucci/dotnet-sherlock-mcp/issues/87) and [#171](https://github.com/jcucci/dotnet-sherlock-mcp/issues/171)) are complete. The persistent on-disk index for reverse lookup ([#39](https://github.com/jcucci/dotnet-sherlock-mcp/issues/39)) was dropped after the benchmarks showed the parallel scans are fast enough.

## Ideas (not yet tracked)
- `ExplainType` / `ExplainMember`: concise natural-language summaries from metadata and XML docs.
- Code metrics (complexity, member counts) via an opt-in tool.
- `ListCapabilities`: tool names, parameters, and schema versions in one call.
- Opt-in telemetry: tool durations and cache hit rates, no PII.
- Source-level call graph via Roslyn. The IL analysis above covers most caller/callee questions against compiled assemblies.

## Risks & Considerations
- Performance: reflection, IL walking, and decompilation can be heavy; mitigate with caching, paging, and lean projections.
- Safety: keep analysis on `MetadataLoadContext` so user code never executes.
- Cross‑platform paths and case sensitivity differ across Windows, Linux, and macOS ([#84](https://github.com/jcucci/dotnet-sherlock-mcp/issues/84)).
- Dependency weight: decompiler and metadata packages grow the tool's install size (the 9.8 MB Roslyn dependency was removed in [#147](https://github.com/jcucci/dotnet-sherlock-mcp/issues/147)).

## Open Questions
- Should decompilation, source, and MSBuild-backed tools stay out of the `core` tool profile ([#60](https://github.com/jcucci/dotnet-sherlock-mcp/issues/60)), or sit behind a dedicated profile, given their dependency size?
- How much call-graph precision is worth the cost beyond single-method IL analysis?
- Should there be pluggable filters or predicates for organization-specific patterns?

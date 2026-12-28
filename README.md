# Sherlock MCP for .NET

**Sherlock MCP for .NET** is a comprehensive Model Context Protocol (MCP) server that provides deep introspection capabilities for .NET assemblies. It enables Language Learning Models (LLMs) to analyze and understand your .NET code with precision, delivering accurate and context-aware responses for complex development scenarios.

This tool is essential for developers who want to harness LLM capabilities for:

*   **Deep codebase analysis** - Understanding complex .NET architectures and dependencies
*   **Precise type information** - Getting detailed metadata about types, members, and their signatures
*   **Automated documentation** - Extracting and utilizing XML documentation and attributes
*   **Custom tooling** - Building sophisticated tools that interact with .NET assemblies
*   **Code generation** - Creating accurate code based on existing type structures

## Key Features

*   **Comprehensive MCP Server**: Provides 40 specialized tools for .NET assembly analysis (42 total including on-demand loaders), with an optional 24-tool `core` profile whose other tools load on demand in groups
*   **Advanced Assembly Introspection**: Deep reflection-based analysis of types, members, and metadata
*   **Rich Member Analysis**: Detailed inspection of methods, properties, fields, events, and constructors
*   **Smart Filtering & Pagination**: Advanced filtering by name/attributes with efficient pagination for large datasets
*   **XML Documentation Integration**: Automatic extraction of summary, parameters, returns, and remarks
*   **Performance Optimized**: Caching, pagination, and memory-efficient processing
*   **Stable JSON API**: Consistent envelopes with versioning and structured error codes
*   **Modern .NET**: Targets .NET 10 and 11
*   **Project Integration**: Solution and project file analysis with dependency resolution
*   **Workflow Prompts**: `explore_package`, `explain_type` and `who_calls` prompts give one-click entry points into common analysis workflows
*   **Current MCP SDK**: Built on `ModelContextProtocol` 2.1.0 (GA)
*   **Current MCP Specification**: Speaks protocol revision `2026-07-28`, and negotiates down automatically for clients on earlier revisions

## Why Sherlock? (Context Efficiency & Benchmarks)

Every MCP server has an upfront context-window cost. Rather than guessing, Sherlock measures both **the tax** (offline `cl100k_base` / `o200k_base` schema footprint) and **the payoff** (per-call payload savings + a 108-run live A/B/C agent evaluation across 12 deterministic .NET tasks on `gemini-3.5-flash`). For practical guidance on choosing `full` vs `core`, assembly handle break-even, projections, slicing, and pagination, see the [Token-Budgeting & Profile Selection Guide](src/docs/token-budgeting.md). Full methodology, tables, and reproduction commands live in [`src/docs/performance-and-context.md`](src/docs/performance-and-context.md) (with raw data in [`context-footprint.json`](src/docs/context-footprint.json), [`agent-evaluation.json`](src/docs/agent-evaluation.json), and [`src/docs/showcase/`](src/docs/showcase/)).

| Metric | Baseline (No Sherlock) | Sherlock (`core`, 24 tools) | Sherlock (`full`, 40 tools) |
|---|---:|---:|---:|
| **Upfront discovery** (`cl100k` / `o200k`) | 0 / 0 | 12,036 / 12,665 (~1,305 C# lines) | 15,869 / 16,637 (~1,721 C# lines) |
| **Agent accuracy** (108 runs, 12 tasks) | 70.5% | 80.6% | **88.9%** (`+18.4 pp`) |
| **Upgrade & architecture accuracy** (Cat C) | 55.6% | **100.0%** | **100.0%** (0% hallucinations vs 75%) |
| **Hallucination rate** (overall) | 47.6% | 45.2% | **28.6%** (`-19.0 pp`) |
| **Mean billed cost / task** | $0.0172 | **$0.0118** | **$0.0118** (`-31.4%`) |
| **Mean latency / turns** | 63.2 s / 14.3 turns | 21.7 s / 9.8 turns | **21.6 s / 9.3 turns** (**2.9× faster**) |

**Measured per-call payload savings & runtime speed** (`v4.1.0`, `.NET 10.0.15`, Linux x64):

- **`summary` vs `full` projections**: **67.3%–88.5%** fewer `cl100k` tokens (**3.1×–8.7×** compression) across `get_type_members`, `get_types_from_assembly`, `find_references_to`, `find_implementations_of`, and `get_method_calls`.
- **Single-member slicing**: `get_member_source` saves **95.5%–97.0%** (**22.4×–33.6×**) vs reading full `.cs` files; `decompile_member` saves **99.1%–99.4%** (**111×–156×**) vs `decompile_type`.
- **Targeted XML docs, API diffs & multi-step workflows**: `get_xml_docs_for_{type,member}` saves **99.9%–100.0%** (**742×–3,142×**) vs raw NuGet `.xml` files; `compare_api_surface(summary)` saves **87.6%** vs dumping both sides (711 vs 5,742 tokens) while classifying breaking changes; across a 10-call 3-workflow scripted session, Sherlock saves **92.6% (`core`) / 91.2% (`full`)** net tokens *including* upfront discovery.
- **Fast & isolated**: **142–143 ms** cold server startup (`spawn → initialize`, **2.35×** faster after lazy primitive init), **36–37 µs** response-cache hits, **109–239 µs** warm metadata queries, **1.70 ms** cross-assembly IL caller scans, **532 µs** cached decompilation (**106×** faster than cold), **7.66 MB** Roslyn-free `.nupkg`, and verified `MetadataLoadContext` isolation (zero user code executed).
- **Honest trade-off**: On straightforward local-source reads (Category D negative control), all arms scored 100%, but plain file reads/grep cost **$0.0010** vs **$0.0031–$0.0034** (**3.1×–3.4× cheaper** without MCP schema overhead). Skip Sherlock for trivial edits to local C# files already on disk; reach for it whenever truth lives in compiled NuGet packages, IL call graphs, API diffs, C# 14/15 metadata, or zero-source assemblies.

## What's New in 4.1.0

- **33.4%–37.0% smaller upfront MCP schemas**: `OutputSchemaCompactor` (`$defs`/`$ref` hoisting + boilerplate stripping, omitting `outputSchema` on `load_tools`/`invoke_tool`) and tightened parameter/tool descriptions cut `tools/list` from `22.1k → 14.7k` (`full`) and `17.3k → 10.9k` (`core`) `cl100k` tokens ([#172](https://github.com/jcucci/dotnet-sherlock-mcp/issues/172), [#173](https://github.com/jcucci/dotnet-sherlock-mcp/issues/173)).
- **2.35× faster cold server startup (`334 ms → 142–143 ms`)**: lightweight DI (`SherlockServiceProvider`) and lazy tool/resource/prompt registration (`ServerPrimitiveCatalog`) defer schema materialization until discovery or invocation ([#180](https://github.com/jcucci/dotnet-sherlock-mcp/issues/180)).
- **Context-footprint & agent evaluation suites + published guides**: added `src/footprint` (with CI `--check` budget guard, MCP `2026-07-28` / `structuredContent` audit, and multi-step workflow benchmarks), `src/eval` (12-task A/B/C harness), [`src/docs/performance-and-context.md`](src/docs/performance-and-context.md), and [`src/docs/token-budgeting.md`](src/docs/token-budgeting.md) ([#168](https://github.com/jcucci/dotnet-sherlock-mcp/issues/168)–[#181](https://github.com/jcucci/dotnet-sherlock-mcp/issues/181)).

## What's New in 4.0.0

- **Consistent camelCase + string-enum wire payloads (envelope `2.0.0`)**: every serialized type, hierarchy, attribute, XML doc, and project-evaluation payload now uses camelCase keys and readable camelCase enum names (`"class"`, `"public"`, `"all"`, …) instead of mixed PascalCase and raw integers ([#148](https://github.com/jcucci/dotnet-sherlock-mcp/issues/148)).
- **Removed deprecated `legacy` tools**: `analyze_type`, `get_all_type_members`, and `get_type_{methods,properties,fields,events,constructors}` have been removed in favor of `get_type_info` and `get_type_members` (with `kinds` and `projection='full'`).
- **Complete core `outputSchema` coverage**: all 24 `core` tools now advertise an MCP `outputSchema` and return `structuredContent`, including optional `projection='full'` fields on projected tools.
- **Over 50% smaller binary (zero-dependency C# source slicer)**: replaced the 9.8 MB `Microsoft.CodeAnalysis.CSharp` dependency in `get_member_source` with a lightweight C# declaration scanner that also handles `#if` blocks, field-like events, and raw string literals ([#147](https://github.com/jcucci/dotnet-sherlock-mcp/issues/147)).
- **Faster responses & decompilation**: single-pass JSON serialization with a byte-bounded LRU response cache (`maxCachedBytes`) ([#145](https://github.com/jcucci/dotnet-sherlock-mcp/issues/145)), stamp-validated `DecompilerTypeSystem` caching with restored NuGet package resolution ([#146](https://github.com/jcucci/dotnet-sherlock-mcp/issues/146)), zero-alloc IL reading ([#140](https://github.com/jcucci/dotnet-sherlock-mcp/issues/140)), and span-based generic type matching ([#141](https://github.com/jcucci/dotnet-sherlock-mcp/issues/141)).
- **Consistent handle forwarding, upgraded `analyze_method`, and richer XML docs**: every handle-accepting tool forwards `additionalAssemblies`, `analyze_method` supports `includeNonPublic`/`caseSensitive`/extension blocks, `get_xml_docs_for_member` adds full ECMA-334 doc IDs + `parameterTypes` overload selection + inline tag rendering ([#136](https://github.com/jcucci/dotnet-sherlock-mcp/issues/136)), and `sherlock://assembly/{path}/type/{fullName}` shares caching and `hints[]` with `get_type_info`.
- **Security & reliability hardening**: MSBuild property injection and NuGet path-traversal guards ([#132](https://github.com/jcucci/dotnet-sherlock-mcp/issues/132)), Source Link SSRF protection + `SHA-384`/`SHA-512` checksums ([#143](https://github.com/jcucci/dotnet-sherlock-mcp/issues/143)), plus broad accuracy and concurrency fixes across reflection, IL, API diff, framework patterns, and project analysis ([#133](https://github.com/jcucci/dotnet-sherlock-mcp/issues/133)–[#144](https://github.com/jcucci/dotnet-sherlock-mcp/issues/144)). See `CHANGELOG.md` for full details.

## What's New in 3.0.0

- **.NET 11 and C# 14/15 assemblies**: Sherlock reads assemblies built with the .NET 11 SDK accurately ([#124](https://github.com/jcucci/dotnet-sherlock-mcp/issues/124)).
- **Async methods read through their bodies**: `get_method_calls` and IL callers in `find_references_to` follow compiler state machines and understand .NET 11 runtime async, so classic and runtime-async builds give the same answer; `bodyKind` says which a method is.
- **Unions and closed hierarchies**: `get_type_info` reports a union's cases and a closed type's permitted subclasses, `get_type_hierarchy` lists them without a scan, and `compare_api_surface` flags added cases and subclasses as breaking.
- **Extension blocks**: extension properties, indexers and methods appear once, as declared and grouped by receiver, in `get_type_members`, `search_members`, `find_extension_methods_for` and the API diff, instead of as compiler-generated types and accessor methods.
- **net11 apps**: when the .NET 11 targeting pack is missing, the nine `Microsoft.Extensions.*` assemblies that moved into the shared framework resolve from the local NuGet cache; if the cache doesn't have them either, the error says to install the .NET 11 SDK or targeting pack.
- **Breaking**: the server now needs the .NET 10 runtime or later (it ships `net10.0` and `net11.0` builds). See `CHANGELOG.md` for full details.

## Installation

Sherlock runs on the .NET 10 runtime or later; its package ships `net10.0` and `net11.0` builds. Version 2.15.0 is the last release that runs on .NET 8 or .NET 9.

With the .NET 10 SDK or later, install the global .NET tool from NuGet (adds `sherlock-mcp` to your `PATH`):

```bash
dotnet tool install -g Sherlock.MCP.Server
```

To upgrade an existing installation:

```bash
dotnet tool update -g Sherlock.MCP.Server
```

Alternatively, during development you can run the server locally from source:

```bash
dotnet run --project src/server/Sherlock.MCP.Server.csproj
```

## Configure Your MCP Client

Sherlock runs as a standard MCP server over stdio using the `sherlock-mcp` command. No arguments are required — the server self-registers all tools when launched.

### CLI agents

- **Claude Code**:

```bash
claude mcp add sherlock -- sherlock-mcp
```

- **OpenAI Codex CLI**:

```bash
codex mcp add sherlock -- sherlock-mcp
```

- **Gemini CLI**:

```bash
gemini mcp add sherlock sherlock-mcp
```

### JSON configuration

**VS Code** (`.vscode/mcp.json`) and **Visual Studio** (`.mcp.json`):

```json
{
  "servers": {
    "sherlock": {
      "type": "stdio",
      "command": "sherlock-mcp"
    }
  }
}
```

**Antigravity** (`agy` CLI, App, and IDE), **Cursor**, **Claude Desktop**, **Windsurf**, and other `mcpServers`-based clients:

- Antigravity: `~/.gemini/config/mcp_config.json` (global) or `.agents/mcp_config.json` (workspace)
- Cursor: `~/.cursor/mcp.json` (global) or `.cursor/mcp.json` (workspace)
- Claude Desktop: `claude_desktop_config.json`

```json
{
  "mcpServers": {
    "sherlock": {
      "command": "sherlock-mcp"
    }
  }
}
```

### Claude Code plugin

This repository is also a Claude Code plugin marketplace. The `sherlock` plugin bundles the server (launched with `dnx`, so it needs the .NET 10 SDK) and a skill that teaches the agent the locate → orient → drill-in → relationships workflow:

```text
/plugin marketplace add jcucci/dotnet-sherlock-mcp
/plugin install sherlock@dotnet-sherlock-mcp
```

The plugin starts the server with the `core` [tool profile](#tool-profiles), which matches the tools the skill covers. The agent can add the other tools by group with `load_tools` when it needs them (see [Tool groups](#tool-groups)). To expose every tool from the start, set `SHERLOCK_TOOL_PROFILE=full` in the environment Claude Code is launched from.

Each user runs these commands once; restart Claude Code (or run `/reload-plugins`) afterwards. To pick up a new release, run `/plugin marketplace update dotnet-sherlock-mcp`. If you previously registered Sherlock with `claude mcp add`, remove that entry (`claude mcp remove sherlock`) so the tools aren't loaded twice.

#### Team setup

To offer the plugin to everyone working in a repository, commit the following to that repository's `.claude/settings.json`. Claude Code prompts each teammate to install it when they trust the folder, so nobody has to type the commands above:

```json
{
  "extraKnownMarketplaces": {
    "dotnet-sherlock-mcp": {
      "source": {
        "source": "github",
        "repo": "jcucci/dotnet-sherlock-mcp"
      }
    }
  },
  "enabledPlugins": {
    "sherlock@dotnet-sherlock-mcp": true
  }
}
```

Teammates still need the .NET 10 SDK on their `PATH` for `dnx`.

### Tool profiles

Large tool lists cost agents context and discoverability (Claude Code switches to deferred Tool Search once tool descriptions grow past roughly 10% of the context window). Sherlock can start with a smaller surface:

| Profile | Tools | Contents |
|---|---|---|
| `full` (default) | 40 | Every analysis tool (no `load_tools` / `invoke_tool`) |
| `core` | 24 | `load_tools` and `invoke_tool` (see [Tool groups](#tool-groups)), discovery (`find_assembly_by_class_name`, `find_assembly_by_file_name`, `find_assembly_by_nuget_package`, `get_project_output_paths`, `open_assembly`), orientation (`get_assembly_info`, `get_types_from_assembly`, `get_type_info`, `get_type_hierarchy`), members and docs (`get_type_members`, `search_members`, `analyze_method`, `get_xml_docs_for_type`, `get_xml_docs_for_member`) and relationships (`find_implementations_of`, `find_methods_returning`, `find_extension_methods_for`, `find_references_to`, `get_method_calls`), source (`get_member_source`, `decompile_member`) and API diffs (`compare_api_surface`) |

Select a profile with the `--profile` argument or the `SHERLOCK_TOOL_PROFILE` environment variable (the argument wins). An unknown profile name stops the server with an error.

**Which profile should you pick?** Based on our post-trimming footprint audit ([`#176`](https://github.com/jcucci/dotnet-sherlock-mcp/issues/176)) and 108-run live agent evaluation ([`#169`](https://github.com/jcucci/dotnet-sherlock-mcp/issues/169)) — summarized in [`src/docs/performance-and-context.md`](src/docs/performance-and-context.md) and the [Token-Budgeting & Profile Selection Guide](src/docs/token-budgeting.md) — **`full` is the recommended zero-config default**:

- After schema compaction (`#172` + `#173`), `full` costs **14,709 `cl100k` tokens** for `tools/list` (**15,869** total upfront, ~1,721 lines of C#) — **15.5% leaner than pre-trim `core`**.
- `core` saves **3,833 `cl100k` tokens** upfront (**10,876** `tools/list`, `-26.1%`), and agents discovered the right on-demand group in 6/6 evaluation runs. However, loading **2+ groups** (`frameworks` + `metadata`) crosses `full`'s upfront cost (16,752 vs 15,869), and mid-session `load_tools` mutates the tool list and invalidates prompt-cache prefixes — which is why `full` outperformed `core` on accuracy (**88.9% vs 80.6%**) and uncached input tokens (**36.7k vs 41.7k**) at identical mean cost (**$0.0118**).
- Opt into `--profile core` / `SHERLOCK_TOOL_PROFILE=core` when running alongside many other MCP servers under a strict client tool-list budget (the Claude Code plugin enables `core` by default).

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

### Tool groups

Under the `core` profile every other tool belongs to a group that the agent can load when it needs it:

| Group | Tools |
|---|---|
| `frameworks` | `find_endpoints`, `find_service_registrations`, `find_ef_entities`, `find_handlers` |
| `project` | `analyze_solution`, `analyze_project`, `resolve_package_references`, `get_package_graph`, `find_deps_json_dependencies` |
| `metadata` | `analyze_assembly`, `get_generic_type_info`, `get_nested_types`, `get_type_attributes`, `get_member_attributes`, `get_parameter_attributes` |
| `decompile` | `decompile_type` |
| `config` | `get_runtime_options`, `update_runtime_options` |

- **`load_tools`**: with no arguments, lists every group, its tools and whether it is loaded. With `groups=['frameworks', …]`, it adds those tools to the server's tool list and returns each loaded tool's name, description and input schema. The server then sends `notifications/tools/list_changed`. Under protocol revision 2026-07-28 that only reaches clients that asked for it through `subscriptions/listen`.
- **`invoke_tool`**: calls a loaded tool by `name` with its `arguments` object and returns that tool's own result. Clients that never refresh their tool list can still use loaded groups this way. Calling a tool whose group isn't loaded fails with `ToolNotLoaded` and names the group.
- **Discovery hints**: core results can carry `hints[]`, each `{ tool, reason, group }`, pointing at a related tool. Examples:
  - `get_type_info` on a type with nested types or generic parameters, or one that is a `DbContext`, controller or MediatR handler;
  - `find_implementations_of` / `find_references_to` / `find_extension_methods_for` on those framework types or `IServiceCollection`;
  - `decompile_member` → `decompile_type`;
  - `get_project_output_paths` → `analyze_project` and `get_package_graph`.

  Dependency errors suggest `get_package_graph`. `group` is null for core tools.
- **Tool list caching**: under `core`, `tools/list` is marked `cacheScope: private`, since a session's tool list grows as groups load. Under `full`, it stays `public`.

The `full` profile lists every tool and omits `load_tools` and `invoke_tool`.

## Auto-Configure for .NET Projects

**You usually don't need to paste anything.** Sherlock ships its usage guidance in the MCP `instructions` field returned at initialize, and most MCP clients (including Claude Code) surface that to the agent automatically — so the guidance stays correct and versioned with the package, with no copy-paste to maintain.

The snippets below are **optional reinforcement**. Keep them short and principle-based rather than enumerating tool names and workflows: a static list pasted into your repo will drift as Sherlock's tools evolve, whereas the tools' own descriptions (and the server `instructions`) always match the version you're running.

> Tool names are exposed in `snake_case` (`get_type_members`, `search_members`, …); argument names stay camelCase (`projection`, `nameContains`).

### Claude Code (CLAUDE.md)

If you installed the [Claude Code plugin](#claude-code-plugin), its skill already covers this. Otherwise, you can add a short, optional pointer to your project's `CLAUDE.md`:

```markdown
## .NET Assembly Analysis

Use the Sherlock MCP tools (`get_type_members`, `search_members`, …) for .NET type/assembly
questions instead of guessing. Locate DLLs with the `find_assembly_by_*` / `get_project_output_paths`
tools rather than hardcoding bin paths. Start lean — `search_members` or `get_types_from_assembly`,
then drill in — and pass `projection='full'` only when you need parameters/attributes/modifiers.
The tools' own descriptions cover the specifics.
```

### Cursor (.cursor/rules)

The single-file `.cursorrules` format is **deprecated** (and silently ignored in Cursor's Agent mode).
Add a Project Rule at `.cursor/rules/sherlock.mdc` instead:

```mdc
---
description: Use Sherlock MCP for .NET assembly/type analysis
alwaysApply: true
---

- Prefer the Sherlock MCP tools (snake_case, e.g. `get_type_members`, `search_members`) over guessing about .NET APIs.
- Find DLLs with `find_assembly_by_*` / `get_project_output_paths`; don't hardcode `bin/Debug/<tfm>/*.dll`.
- Start lean (`search_members` / `get_types_from_assembly`); request `projection='full'` only when you need parameters/attributes/modifiers.
```

### Other agents (AGENTS.md)

For tools that follow the cross-editor `AGENTS.md` convention, the same short pointer works — drop the Claude Code snippet above into your `AGENTS.md`.

### Global configuration

For system-wide usage, add to your global agent settings:

```text
For .NET work, use the Sherlock MCP tools (snake_case) to analyze assemblies, types, and members instead of guessing. Start lean and opt into projection='full' only when you need detail.
```

## How To Prompt It

Below are compact prompt snippets you can paste into your chat to get productive fast. Adjust paths to your local DLLs.

General setup

```text
You have access to an MCP server named "sherlock" that can analyze .NET assemblies. Prefer these tools for .NET questions and include short reasoning for which tool you chose. Ask me for the assembly path if missing.
```

Enumerate members for a type

```text
Analyze: /absolute/path/to/MyLib/bin/Debug/net10.0/MyLib.dll
Type: MyNamespace.MyType
List methods, including non-public, filter name contains "Async", include attributes, return JSON.
```

Get XML docs for a member

```text
Use GetXmlDocsForMember on /abs/path/MyLib.dll, type MyNamespace.MyType, member TryParse. Summarize the summary + params.
```

Find types and drill in

```text
List types from /abs/path/MyLib.dll; then get type info for the first result and list its nested types.
```

Tune paging and filters

```text
Use GetTypeMembers on /abs/path/MyLib.dll, type MyNamespace.MyType, kinds method, sortBy name, sortOrder asc, skip 0, take 25, hasAttributeContains Obsolete.
```

Browse lean, then get detail (projection)

```text
On /abs/path/MyLib.dll, run GetTypeMembers for MyNamespace.MyType with the default summary projection to see signatures. Then re-call GetTypeMembers with kinds method, nameContains and projection='full' only for the methods I name to get their parameters and attributes.
```

Trace relationships and call sites

```text
On /abs/path/MyLib.dll: FindImplementationsOf MyNamespace.IMyService. Then FindReferencesTo that interface with analysisDepth='il' to find callers, and GetMethodCalls on the most relevant method to see what it invokes.
```

## Tools Overview

> **Tool names:** MCP clients call these tools in `snake_case` — `GetTypeMembers` → `get_type_members`, `SearchMembers` → `search_members`, and so on. The PascalCase names used throughout this README match the underlying C# methods and the tool descriptions your client displays.

### Assembly Discovery & Analysis
- **`OpenAssembly`**: Returns a short `asm_…` handle to pass as `assemblyHandle` instead of `assemblyPath` on any tool that takes an assembly. The handle carries `additionalAssemblies` too, persists across server restarts (in `handles.json` under `SHERLOCK_STATE_DIR`, default the user's local app-data `sherlock` folder) and is pinned to the current build: after a rebuild, calls fail with `StaleAssemblyHandle` until it is reopened
- **`AnalyzeAssembly`**: Complete assembly overview with public types and metadata
- **`GetAssemblyInfo`**: Assembly-level metadata — identity/version, target framework, and referenced assemblies (`projection=full` adds all assembly attributes); `frameworkResolution` reports what framework types were resolved against: the target framework's reference pack (`referencePack`, e.g. `Microsoft.NETCore.App.Ref/8.0.x/ref/net8.0`, plus `Microsoft.AspNetCore.App.Ref` and other packs named by the project's `FrameworkReference`s or the app's `runtimeconfig.json`), the assembly's own folder for self-contained output (`appLocal`), or the server's runtime when no matching pack is installed or the target is .NET Framework (`hostRuntime`, with the unmatched frameworks in `missingFrameworks`)
- **`FindAssemblyByClassName`**: Locate assemblies declaring a public type by simple, full or nested name; skips `obj/`, `ref/`, `refint/`, `node_modules/`, `packages/`, `TestResults/` and dot-directories, and ranks `bin/` matches first
- **`FindAssemblyByFileName`**: Find assemblies by file name under a root directory, with the same exclusions and ranking
- **`FindAssemblyByNugetPackage`**: Resolve a DLL from the local NuGet cache by package id (optional `version`/`tfm`)

### Type Introspection
- **`GetTypesFromAssembly`**: List all public types with metadata (paginated); C# 15 unions and closed types are flagged `isUnion` / `isClosed`
- **`GetTypeInfo`**: Detailed type metadata (accessibility, generics, nested types), plus `unionCases` for C# 15 unions and `closedDerivedTypes` for closed types
- **`GetTypeHierarchy`**: Inheritance chain and interface implementations; `format='mermaid'` returns a Mermaid `classDiagram`. A closed type lists the subclasses it permits in `derivedTypes` without `additionalAssemblies`
- **`GetGenericTypeInfo`**: Generic parameters, arguments, and variance information
- **`GetTypeAttributes`**: Custom attributes declared on types
- **`GetNestedTypes`**: Nested type declarations

### Member Analysis (Filterable & Paginated)
- **`GetTypeMembers`**: Methods, properties, fields, events and constructors of a type in one paginated list. Narrow with `kinds` (`method|property|field|event|constructor`), `nameContains` and `hasAttributeContains`; `summary` items are `{ kind, name, signature }`, `projection=full` adds each kind's structured fields. On a static class with C# 14 extension blocks, extension methods, properties and indexers are listed as declared, after the kind's other members and grouped by `receiver`, instead of as their static implementation methods.
- **`AnalyzeMethod`**: Deep method analysis with overloads, friendly C# signatures, structured attributes, `bodyKind` (`runtimeAsync`, `asyncStateMachine`, `iterator`, `asyncIterator`), `includeNonPublic`, `caseSensitive`, and C# 14 extension blocks

### Member Search
- **`SearchMembers`**: Search a whole assembly for members whose name contains a fragment — the entry point when you know a member name but not its declaring type. Filter by `memberKinds` (`method|property|field|event|type`). Extension-block members are reported once, as declared, with their `extension(...)` receiver in the signature.

### Reverse Lookup
- **`FindImplementationsOf`**: Types implementing an interface or deriving from a base class (open-generic match supported)
- **`FindMethodsReturning`**: Methods whose return type matches a given type (open-generic match supported)
- **`FindExtensionMethodsFor`**: Extension members that extend a given type: classic extension methods (by `this` parameter) and C# 14 extension-block methods, properties and indexers (by receiver; `memberKind` is `property` for properties and indexers)
- **`FindReferencesTo`**: Broader sweep across parameters, fields, properties, events, and generic arguments; pass `analysisDepth='il'` to also resolve inbound callers from method bodies

### Framework Patterns
In the `frameworks` [tool group](#tool-groups) (always listed under `full`). Each tool scans one or more assemblies (`additionalAssemblies`) and pages with `maxItems` / `continuationToken`. The default `summary` projection is lean, and `projection='full'` adds the assembly path and detail fields.
- **`FindEndpoints`**: ASP.NET Core endpoints. Controller actions are read from `[Route]` / `[Http*]` / `[AcceptVerbs]` attribute routes, with `[controller]` / `[action]` substituted. Minimal APIs come from `Map{Get,Post,Put,Delete,Patch,Methods,Group,Fallback}` calls read from IL. Filter with `routeContains` and `httpMethod`. Minimal-API routes and handlers are taken from the string literal and method reference next to each call, so a route held in a variable or field comes back as `null`, and `MapGroup` prefixes are listed as separate `minimalApiGroup` entries rather than combined
- **`FindServiceRegistrations`**: `Microsoft.Extensions.DependencyInjection` registrations, read from IL calls to `Add{Singleton,Scoped,Transient}`, `TryAdd*`, `AddKeyed*`, `AddHostedService` and the `ServiceDescriptor` factories. Lifetime, service and implementation come from generic arguments or `typeof(...)` operands, and factory and instance registrations report `implementation: null`. Filter with `serviceType`, `implementationType` and `lifetime`
- **`FindEfEntities`**: The `DbSet<T>` properties, declared or inherited, of every `DbContext` subclass. Filter with `contextType` and `entityType`
- **`FindHandlers`**: MediatR- and Mediator-style handlers: concrete class or struct implementations of `IRequestHandler<,>` / `IRequestHandler<>`, `ICommandHandler<,>` / `ICommandHandler<>`, `IQueryHandler<,>`, `INotificationHandler<>`, `IStreamRequestHandler<,>`, `IStreamCommandHandler<,>`, `IStreamQueryHandler<,>`, `IPipelineBehavior<,>`, and `IStreamPipelineBehavior<,>` from the `MediatR` or `Mediator` namespaces. Filter with `messageType` and `kind`

### IL Analysis
- **`GetMethodCalls`**: Read a method's IL body to list what it calls and which fields it touches — the "what does this method do?" question signature-level tools can't answer (aggregates across overloads; use `.ctor`/`.cctor` for constructors). `format='mermaid'` returns a Mermaid flowchart call graph, and `depth` (up to 5) follows callees defined in the same assembly. Async methods and iterators are read through their state machine or runtime-async body, so classic and .NET 11 runtime-async builds report the same calls

### API Diff
- **`CompareApiSurface`**: Diff the public API of two versions of an assembly. `left` (old) and `right` (new) each take an assembly path, an `asm_…` handle, or a NuGet package as `Package.Id@1.2.3` resolved from the local cache (omit the version for the highest cached one; `tfm` picks the target framework; by default both sides use one target framework both packages ship, with a warning when they share none). Public types and members, plus protected ones on inheritable types, are compared. Breaking changes are flagged with reasons: removed types or members, changed return/field/property types, reduced accessibility, classes that became sealed, abstract or static, removed base types or interfaces, new generic constraints, abstract members added to interfaces or inheritable classes, members that became static/instance, abstract or non-virtual, fields that became readonly, removed or less accessible property accessors, setters that became `init`, changed parameter modifiers, parameters that are no longer optional or `params`, and changed enum values. Additions and compatible changes (parameter renames, new default values, changed constants, new `params`, members moved to a base type) are listed without the flag. The default `summary` returns `counts` and the breaking changes; `projection='full'` lists every change with `leftSignature`, `rightSignature` and `reasons[]` (narrow with `breakingOnly` and `namespaceFilter`). Paged with `maxItems` / `continuationToken`

### Original Source & Decompilation
- **`GetMemberSource`**: The member's original source, with comments and real names, read through the assembly's portable PDB (embedded in the DLL or beside it). It uses source embedded in the PDB, then the local file the assembly was built from, then the file at the PDB's Source Link URL. Each candidate, embedded source included, must match the SHA-1/SHA-256/SHA-384/SHA-512 checksum the PDB recorded (CRLF/LF differences are tolerated); otherwise that overload falls back to decompiled C#. Local files are read only from absolute, non-UNC paths and only up to 5 MB. The result's `origin` is `embedded`, `local`, `sourcelink`, `decompiled` or `mixed`, each overload reports its `document`, `url` and `lines`, and `note` explains any fallback. The slice covers the member's `///` docs, attributes, signature and body
- **`DecompileMember`**: Decompile one member (method, property, field, event or constructor) to C# with ICSharpCode.Decompiler. Returns every overload of the name, or one overload when `parameterTypes` is given (e.g. `string,int`; an empty string selects the parameterless overload). Use `.ctor`/`.cctor` for constructors
- **`DecompileType`**: Decompile a whole type to C#. In the `decompile` [tool group](#tool-groups); prefer `DecompileMember`

All three tools page their source by line: `maxLines` (default 400, max 5000) caps the page size, a page also stops early once it reaches about 90,000 characters so it always fits the response limit, and each page reports `startLine`, `lineCount`, `totalLines`, `truncated` and a `continuationToken` for the next page. Lines over 2,000 characters are clipped with a `/* … more characters clipped */` marker and counted in `clippedLines`. Pass `additionalAssemblies` (or use an `assemblyHandle` opened with them) when dependencies live outside the assembly's folder; their folders are searched when resolving referenced types and their file stamps are part of the cache key. The full decompilation is cached by file stamp, so later pages are cheap. A type the assembly only forwards (e.g. `System.String` in a `System.Runtime.dll` facade) returns `TypeForwarded` with the defining assembly in `recommendedParams`.

### Attributes & Metadata
- **`GetMemberAttributes`**: Attributes for specific members
- **`GetParameterAttributes`**: Parameter-level attribute information

### XML Documentation
- **`GetXmlDocsForType`**: Extract type-level XML documentation (summary, remarks, typeparams, examples)
- **`GetXmlDocsForMember`**: Member-specific documentation (summary, remarks, typeparams, params, returns, exceptions, examples) with optional `parameterTypes` overload selection and `<inheritdoc/>` traversal

### Project & Solution Analysis
- **`AnalyzeSolution`**: Parse .sln files and enumerate projects
- **`AnalyzeProject`**: Project metadata, references, and build configuration
- **`GetProjectOutputPaths`**: Resolve output directories for different configurations
- **`ResolvePackageReferences`**: Map NuGet packages to cached assemblies
- **`GetPackageGraph`**: Restored NuGet graph from `obj/project.assets.json` (exact direct and transitive versions per target framework and RID)
- **`FindDepsJsonDependencies`**: Parse deps.json for runtime dependencies

Project tools evaluate the project with the installed .NET SDK (`dotnet msbuild -getProperty/-getItem`, evaluation only, no build), so `Directory.Build.props/targets`, central package management, conditions, imports and computed output paths are honoured. The SDK is chosen by the project's `global.json`. When no SDK is available (for example in the container image) or evaluation fails, they fall back to parsing the project file's XML, and `evaluation.mode` / `evaluation.reason` say so. Evaluation runs the repository's `.props`/`.targets` and SDK resolvers; set `SHERLOCK_PROJECT_EVALUATION=off` or call `update_runtime_options projectEvaluation=off` to use only the XML parser.

### Configuration & Runtime
- **`GetRuntimeOptions`**: Current server configuration and defaults
- **`UpdateRuntimeOptions`**: Modify pagination, caching (`maxCachedResponses`, `maxCachedBytes`, `cacheTtlSeconds`), Source Link fetch, and project evaluation behavior

`get_member_source` fetches Source Link files over HTTPS (port 443 only) from known source hosts by default (`raw.githubusercontent.com`, `gitlab.com`, `bitbucket.org`, `api.bitbucket.org`, `dev.azure.com`, `*.visualstudio.com`), because the URL comes from the PDB and could otherwise point anywhere. Set `SHERLOCK_SOURCE_FETCH` to `off`, `known-hosts` (default) or `any`, or change it at runtime with `update_runtime_options sourceFetch=…` and `addSourceFetchHosts` / `removeSourceFetchHosts`. Connections reject URL userinfo and non-public IP addresses (loopback, RFC 1918 private, and link-local/cloud metadata ranges), a host gets 5 seconds to respond and 30 seconds to deliver the file, files over 5 MB are refused, redirects are followed manually (at most 3) and each hop must pass the same checks, unreachable hosts enter a 1-minute cooldown before retrying, a fallback caused by a network failure (including HTTP `429`) is not cached, and verified files are cached under `SHERLOCK_STATE_DIR/sources` (capped at 50 MB).

### Resources
Three resource templates let clients fetch a single type, doc entry or cached package without another tool call. Every variable is percent-encoded.
- **`sherlock://assembly/{path}/type/{fullName}`**: Type metadata, the same payload as `get_type_info`
- **`sherlock://assembly/{path}/docs/{memberId}`**: XML documentation for a documentation id such as `T:Ns.Type` or `M:Ns.Type.Method(System.String)`
- **`sherlock://nuget/{packageId}/{version}`**: The assembly a cached NuGet package version resolves to, the same payload as `find_assembly_by_nuget_package`

`search_members`, `get_types_from_assembly` and the `find_*` reverse-lookup tools return a `resource_link` to the type resource for each distinct type on the page, after the JSON text block. `resources/read` carries private caching hints; a URI whose assembly, type, doc id or package doesn't exist fails with `-32602`.

Template variables support `completion/complete`, returning at most 100 values:
- `path`: recently loaded assemblies, then `.dll`/`.exe` files and subfolders of the folder being typed
- `fullName`: type names (metadata form, e.g. ``List`1``) from the assembly in the `path` context argument
- `memberId`: documentation ids from the XML file next to the `path` assembly
- `packageId` / `version`: package folders and their versions (newest first) in the local NuGet cache

### Prompts
Three prompts encode common tool sequences as one-click entry points (Claude Code lists them as `/mcp__sherlock__<name>` slash commands). Each returns a single user message that walks the agent through the tools; they only call tools in the `core` profile, so they work under either profile.
- **`explore_package`** (`packageId`, `version?`): Resolves the package from the local NuGet cache (highest cached version when `version` is omitted), orients on the assembly, and summarizes its main types and entry points
- **`explain_type`** (`assemblyPath`, `typeName`): Hierarchy, members, XML docs and usages of one type
- **`who_calls`** (`assemblyPath`, `typeName`, `memberName`, `additionalAssemblies?`): Inbound callers of a member from IL, optionally across a comma-separated list of other assemblies

`assemblyPath`, `typeName` (with `assemblyPath` in the completion context), `packageId` and `version` (with `packageId` in the context) support `completion/complete` the same way as the resource template variables. `prompts/list` carries the same public caching hints as `tools/list`.

### Advanced Filtering & Pagination

All member analysis tools support comprehensive filtering and pagination:

**Filtering Options:**
* `caseSensitive` (bool): Case-sensitive type/member matching
* `nameContains` (string): Filter by member name substring
* `hasAttributeContains` (string): Filter by attribute type substring
* `includePublic` / `includeNonPublic` (bool): Visibility filtering
* `includeStatic` / `includeInstance` (bool): Member type filtering

**Pagination:**
* `skip` / `take` (int): Standard offset pagination
* `maxItems` (int): Maximum results per request (default 50; `FindReferencesTo` defaults to 25)
* `continuationToken` (string): Token-based pagination for large datasets
* `sortBy` / `sortOrder` (string): Sort by name/access in asc/desc order

#### Response Shape (token efficiency)

Most enumerating tools default to a lean **`summary`** projection — saving a measured **69.9%–88.5% in `cl100k` tokens (`3.3×–8.7×` compression)** across listing and reverse-lookup tools (see the [Token-Budgeting & Profile Selection Guide](src/docs/token-budgeting.md) and [`src/docs/performance-and-context.md`](src/docs/performance-and-context.md)) — and let you opt into the heavier **`full`** payload only when you need it. Reach for `full` deliberately — `summary` is usually enough to decide your next call.

* `projection` (`summary` | `full`): supported by `GetTypesFromAssembly`, `GetTypeMembers`, `GetAssemblyInfo`, `GetMethodCalls`, `FindImplementationsOf`, `FindMethodsReturning`, `FindExtensionMethodsFor`, `FindReferencesTo`, `FindEndpoints`, `FindServiceRegistrations`, `FindEfEntities`, `FindHandlers`, `CompareApiSurface`, and `GetPackageGraph`. `summary` returns just enough to browse (e.g. `{ kind, name, signature }` for members); `full` adds structured fields (parameters, attributes, return type, modifiers, etc.).
* `analysisDepth` (`signatures` | `il`): `FindReferencesTo` only. `signatures` (default) scans member declarations; `il` additionally scans method bodies for inbound callers (slower).
* `format` (`json` | `mermaid`): supported by `GetTypeHierarchy` (`classDiagram`) and `GetMethodCalls` (`flowchart`, with `depth` for transitive calls). Mermaid results return `{ diagram, nodeCount, edgeCount, truncated, note }`, bounded by `maxNodes` (default 50, max 200).
* `additionalAssemblies` (string[]): widen the search scope for `GetTypeHierarchy` and the reverse-lookup tools. `GetTypeHierarchy.derivedTypes` stays `null` until you pass this, except for a C# 15 closed type.
* `noCache` (bool): bypass the response cache for a single call when you suspect stale results. Every tool that reads an assembly or project caches its response, keyed by the file stamps of its inputs (the assembly and any `additionalAssemblies`, the `project.assets.json` of the project whose `bin` output holds the assembly, the app's `runtimeconfig.json`, the XML doc file beside it, or the project file, `obj/project.assets.json` and any `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props` or `global.json` above it), so a rebuild or restore invalidates it automatically. The `find_assembly_by_*` lookups and `resolve_package_references` (which read the shared NuGet package cache), configuration and handle tools are not cached. Two cases the stamps don't catch, where `noCache=true` is the fix: a dependency DLL dropped in beside an assembly that previously resolved only partially (keys stamp the assembly, not its siblings), and a restore for a project whose `project.assets.json` lives outside `obj/` or `artifacts/obj/<project>/` (e.g. a custom `BaseIntermediateOutputPath`), and a targeting pack installed after an assembly was first resolved against the host runtime (a `noCache` call notices the new pack and rebuilds the assembly's inspection context).
* `assemblyHandle` (string): accepted by every tool that takes `assemblyPath`, as an alternative to it (pass one, not both). Get one from `open_assembly`; it also supplies the `additionalAssemblies` it was opened with, and any you pass explicitly are added to them.

**Type Resolution:**
* Supports full names (`Namespace.Type`), simple names (`Type`), and nested types (`Outer+Inner`)
* Case sensitivity controlled by `caseSensitive` parameter
* Automatic fallback resolution for ambiguous type names

### Response Schema

All tools return a stable JSON envelope:

```jsonc
{ "kind": "type.list|member.members|...", "version": "2.0.0", "data": { /* result */ }, "hints": [ /* optional */ ] }
```

The envelope is serialized as compact (unindented) JSON in the tool's text content block. All 22 non-loader `core` tools also advertise a compacted MCP `outputSchema` (covering both default `summary` and optional `projection='full'` fields) and return the same envelope as `structuredContent`, so clients can validate and consume results without parsing text (`load_tools` and `invoke_tool` omit `outputSchema`, though `invoke_tool` still populates `structuredContent` using the inner tool's schema). Error results never carry `structuredContent`.

Error results are flagged with MCP's `isError: true`, so clients can tell a failure from a result without parsing the text. Errors use a consistent shape. Every error carries `kind`, `version`, `code`, and `message`; some add `details`, and guided errors add a `suggestion`, `alternativeTools`, or `recommendedParams` to point the agent at a next step:

```jsonc
{
  "kind": "error",
  "version": "2.0.0",
  "code": "MethodNotFound",
  "message": "No method named 'Parse' was found on type 'MyApp.Config' in MyApp.dll.",
  "suggestion": "Verify the type and method names. Use get_type_members with kinds=method to list available methods, or set includeNonPublic=true for private methods.",
  "alternativeTools": ["get_type_members", "analyze_method"]
}
```

Error codes:

* **Not found:** `AssemblyNotFound` (`recommendedParams.similarFiles` lists near-miss assemblies in the same folder), `TypeNotFound` / `MemberNotFound` (`recommendedParams.candidates` lists the closest names), `MethodNotFound`, `PackageNotFound`, `VersionNotFound`, `XmlNotFound`, `ProjectNotFound`, `FileNotFound`, `OverloadNotFound`, `TypeForwarded` (`recommendedParams` names the defining assembly), `AssetsFileNotFound`, `TargetFrameworkNotFound`, `ToolNotFound`
* **Bad input:** `AmbiguousTypeName` (only for clients that can't elicit; `recommendedParams.candidates` lists the matching full names), `AmbiguousTargetFramework`, `InvalidArgument`, `InvalidProjection`, `InvalidAnalysisDepth`, `InvalidFormat`, `InvalidContinuationToken`
* **Handles & tool groups:** `StaleAssemblyHandle`, `UnknownAssemblyHandle`, `ToolNotLoaded` (the error names the group to load)
* **Loading:** `InvalidAssembly` (not a managed assembly), `DependencyNotFound` (a referenced assembly couldn't be loaded), `DependencyResolutionFailed`, `InvalidAssetsFile`, `AccessDenied`
* **Limits & internal:** `ResponseTooLarge`, `InternalError`

## Roadmap

Shipped features and planned work are summarized in [`src/docs/roadmap.md`](src/docs/roadmap.md); the live checklist is tracked in [#87](https://github.com/jcucci/dotnet-sherlock-mcp/issues/87).

## Contributing

Contributions are welcome. This repo includes an `.editorconfig` with modern C# preferences (file-scoped namespaces, expression-bodied members, 4-space indentation).

### Commit Message Format

This project uses [Conventional Commits](https://www.conventionalcommits.org/) for automated changelog generation. All commits must follow this format:

```
type(scope): description
```

**Valid types:**
- `feat` - A new feature
- `fix` - A bug fix
- `docs` - Documentation only changes
- `style` - Code style changes (formatting, semicolons, etc)
- `refactor` - Code change that neither fixes a bug nor adds a feature
- `perf` - Performance improvement
- `test` - Adding or correcting tests
- `build` - Changes to build system or dependencies
- `ci` - Changes to CI configuration
- `chore` - Other changes that don't modify src or test files
- `revert` - Reverts a previous commit

**Examples:**
```bash
git commit -m "feat(tools): add new assembly analysis tool"
git commit -m "fix: resolve null reference in type loader"
git commit -m "docs(readme): update installation instructions"
```

### Development Setup

```bash
# Restore .NET tools (versionize, husky)
dotnet tool restore

# Install git hooks for commit validation
dotnet husky install
```

### Guidelines

* Keep changes small and focused; add unit tests for new behavior.
* Follow the response envelope and error code conventions when adding tools.
* Run `dotnet build` and `dotnet test` locally before opening a PR.

### Creating a Release

Releases are cut from a pull request that bumps every version pin to the new version: `<Version>` in `src/server/Sherlock.MCP.Server.csproj`, both `version` fields in `server.json`, the Claude Code plugin's `version` in `plugins/sherlock/.claude-plugin/plugin.json` and `.claude-plugin/marketplace.json`, the pinned `dnx` version in `plugins/sherlock/.mcp.json`, and the `CHANGELOG.md` heading (`[Unreleased]` → `[x.y.z] - date`). `server.json` is packed into the NuGet package as `.mcp/server.json`. Don't run `dotnet versionize` on top of that; it would bump the version again.

After the PR merges, tag the merge commit on `main` and push the tag:

```bash
git tag -a vX.Y.Z -m "Release X.Y.Z"
git push origin vX.Y.Z
```

The release workflow will automatically:
1. Verify that the tag, `server.json`, the project version and the Claude Code plugin versions all match
2. Build and test the project
3. Create a GitHub Release with changelog notes
4. Publish the NuGet package and the MCP Registry entry

## MCP Registry
mcp-name: io.github.jcucci/dotnet-sherlock-mcp

## License

Sherlock MCP for .NET is licensed under the [MIT License](LICENSE).

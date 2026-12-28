# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [4.1.0] - 2026-12-27

Upfront MCP context-footprint reduction (−33.4% `full` / −37.0% `core`), 2.35× faster cold server startup (334 ms → ~142 ms), offline context-footprint & CI budget enforcement, a 12-task end-to-end agent evaluation suite, and comprehensive performance, token-budgeting, and benchmark documentation (#168–#181).

### Performance

- **2.35× faster cold server startup (`334 ms → 142–143 ms`)**: replaced `HostApplicationBuilder`/`ConsoleLogger` and eager reflection scans with direct `StdioServerTransport` + `McpServer.Create`, a lightweight singleton container (`SherlockServiceProvider`), `StderrLoggerFactory`, and lazy tool/resource/prompt wrappers (`ServerPrimitiveCatalog`, `LazyMcpServerTool`, `LazyMcpServerResource`, `LazyMcpServerPrompt`) that defer JSON Schema generation and compaction until `tools/list` or `tools/call`. (#180)
- **33.4%–37.0% smaller upfront `tools/list` schemas**: added `OutputSchemaCompactor` (stripping nested `required`/container boilerplate, hoisting repeated sub-schemas into compact `$defs`/`$ref` entries, and omitting `outputSchema` on `load_tools`/`invoke_tool`, cutting `outputSchema` by 38.1%, #172) and standardized concise `ParameterDescriptions` + tightened outlier tool descriptions and `ServerInstructions` (−49.5% tool descriptions, −43.1% instructions, #173). Post-trim `full` (`15,869 cl100k` total upfront) is now 15.5% smaller than pre-trim `core` (`18,786`).

### Added

- **Offline context-footprint & payload-efficiency harness (`src/footprint`)**: measures `2025-11-25` (`initialize`) and `2026-07-28` (`server/discover` + caching hints) discovery, per-field `tools/list` tokens (`cl100k_base` & `o200k_base`), per-call payload savings, `structuredContent` wire vs. LLM-context client audit, deterministic multi-step agent workflow comparisons & break-even math, startup latency, and `MetadataLoadContext` isolation, generating checked-in `src/docs/context-footprint.{json,md}`. (#168, #175, #177)
- **CI context-footprint budget regression guard**: added `src/footprint --check` in `.github/workflows/ci.yml` and `FootprintBudgetTests` enforcing token/byte ceilings with exact per-tool regression deltas. (#178)
- **End-to-end agent evaluation suite (`src/eval`)**: 12 deterministic .NET tasks across 4 categories comparing Baseline vs. Sherlock (`core`) vs. Sherlock (`full`) with deterministic ground-truth grading, break-even analysis, offline `--driver verify`, and live drivers (`claude`, `anthropic`, `openai`, `gemini`, `agy`). (#169)
- **Automated footprint + benchmark workflow**: extended `.github/workflows/benchmarks.yml` (`workflow_dispatch`) to pack `Sherlock.MCP.Server`, run BenchmarkDotNet (`DecompilationBenchmarks`, `SourceSlicerBenchmarks`, etc.), generate fresh footprint artifacts, and publish the executive summary to `$GITHUB_STEP_SUMMARY`. (#181)

### Changed

- **Confirmed `full` as default tool profile**: re-evaluation after schema trimming (#176) and 108 live agent runs (#169) confirmed keeping `full` as the zero-config default (higher accuracy, better prompt-cache reuse, and 2 loaded `core` groups already cross `full`), while keeping `--profile core` opt-in and default for the Claude Code plugin.

### Documentation

- Added [`src/docs/performance-and-context.md`](src/docs/performance-and-context.md), [`src/docs/token-budgeting.md`](src/docs/token-budgeting.md), chart-ready showcase datasets under [`src/docs/showcase/`](src/docs/showcase/), and a verified `Why Sherlock?` benchmark section in `README.md`. (#170, #174, #179)

## [4.0.1] - 2026-12-24

### Changed

- Updated NuGet `PackageProjectUrl` to point to `https://jcucci.dev/sherlock`. (#167)

## [4.0.0] - 2026-12-10

Tool surface consolidation, camelCase + string-enum wire schemas, complete core `outputSchema` coverage, zero-dependency C# source slicing (removing 9.8 MB Roslyn), single-pass JSON serialization with byte-bounded caching, cached decompilation with NuGet resolution, and broad security, correctness, and concurrency hardening (#132–#148).

### Breaking

- **Wire payloads are now camelCase with camelCase string enums** (`JsonHelpers.DefaultOptions`, envelope schema version `2.0.0`). Serialized contract records (`TypeSummary`, `TypeInfo`, `TypeHierarchy`, `DerivedTypeRef`, `GenericTypeInfo`, `GenericParameterInfo`, `AttributeInfo`, `TypeRef`, `XmlDocInfo`, `ProjectEvaluationInfo`, `ProjectAnalysisResult`, `ProjectInfo`, `PackageReference`, `ProjectReference`, `RuntimeDependency`) now serialize in camelCase with string enum values (e.g. `"kind": "class"`, `"accessibility": "public"`, `"validOn": "all"`) instead of PascalCase keys and raw integer enums. (#148)
- **Removed the 7 deprecated `legacy` tools** (`analyze_type`, `get_all_type_members`, `get_type_methods`, `get_type_properties`, `get_type_fields`, `get_type_events`, `get_type_constructors`) and the `legacy` tool group. Use `get_type_info` and `get_type_members` (with `kinds` and `projection='full'`). The `full` profile now exposes 40 tools (42 total including `load_tools` and `invoke_tool` in `core`). (#148)
- **`analyze_method` overloads** now emit friendly C# signatures, structured `AttributeInfo` objects (replacing broken `EcmaCustomAttributeData` `toString` output), and additional overload/parameter metadata (`accessModifier`, `isSealed`, `isOverride`, `isExtensionMethod`, `genericTypeParameters`, `isOptional`, `isRef`, parameter `attributes`, and optional `receiver` on C# 14 extension blocks). (#148)
- **Removed unused `searchRoots` and `includeNonPublicByDefault` options** from `get_runtime_options` / `update_runtime_options` and `RuntimeOptions`; invalid numeric option ranges now return `InvalidArgument` instead of being silently ignored. (#137)
- **Runtime service interfaces** (`ITypeAnalysisService`, `IMemberAnalysisService`, `ISearchService`, `IIlAnalysisService`) add an optional `additionalSearchDirectories = null` parameter to support forwarding handle-scoped dependencies; custom implementations of those interfaces must update their signatures. (#148)

### Security

- **MSBuild property injection & NuGet path traversal**: validated MSBuild property/item names and rejected global property values containing `;`, `,`, `=`, `"`, or control characters in `DotnetCliProjectEvaluator` and `ProjectAnalysisService`; enforced strict `nugetCachePath` containment in `ResolvePackageAssemblyPathsAsync`. (#132)
- **Source Link SSRF protection**: validated resolved IP addresses and port `443` in `SocketsHttpHandler.ConnectCallback` (blocking loopback, RFC 1918 private networks, link-local/cloud metadata, non-443 ports, and URL userinfo) even under `SHERLOCK_SOURCE_FETCH=any`. (#143)
- **CI & release hardening**: passed `workflow_dispatch` inputs via `env:` in `benchmarks.yml` to prevent shell injection, pinned `mcp-publisher` to `v1.8.23` with SHA-256 checksum verification in `release.yml`, and pinned `System.Text.Json` `11.0.1` (`GHSA-jhxf-6qff-p2jg`). (#132, #148)

### Added

- Complete MCP `outputSchema` and `structuredContent` coverage across all 24 `core` tools (`get_type_hierarchy`, `analyze_method`, `get_xml_docs_for_type`, `get_xml_docs_for_member`, `get_project_output_paths`, `find_assembly_by_class_name`, `find_assembly_by_file_name`, `find_assembly_by_nuget_package`, `load_tools`, and `invoke_tool`), plus optional `projection='full'` fields in `TypeSchemas`, `MemberSchemas`, `ApiDiffSchemas`, and `ReverseLookupSchemas`. (#148)
- `analyze_method` now supports `includeNonPublic`, `caseSensitive`, friendly C# signatures, and C# 14 extension-block methods. (#148)
- `get_xml_docs_for_member` now accepts optional `parameterTypes` to disambiguate overloads, extracts `<exception>`, `<typeparam>`, and `<example>` sections, and traverses base types/interfaces for bare `<inheritdoc/>`. (#136)
- `maxCachedBytes` option on `get_runtime_options` / `update_runtime_options` for byte-bounded response caching. (#145)
- `get_member_source` now verifies `SHA-384` and `SHA-512` PDB checksums in addition to `SHA-1` and `SHA-256`. (#143)
- `find_handlers` now detects `Mediator`'s `ICommandHandler`, `IQueryHandler`, `IStreamCommandHandler`, `IStreamQueryHandler`, and `IStreamPipelineBehavior` interfaces as well as `struct` handlers. (#142)
- Documented `SHERLOCK_PROJECT_EVALUATION` and `SHERLOCK_STATE_DIR` in `server.json` and synced tool counts across `server.json` and `src/docs/roadmap.md`. (#148)

### Performance

- **Removed the 9.8 MB `Microsoft.CodeAnalysis.CSharp` / `Microsoft.CodeAnalysis` dependency**: replaced Roslyn parsing in `SourceSlicer` with a lightweight, zero-dependency C# lexer and declaration-span scanner (`CSharpMemberScanner`), cutting published binary size by over half while adding support for `#if` regions, field-like events, raw string literals, and multi-member single lines via `StartColumn`. (#147)
- **Eliminated multi-pass JSON serialization and byte-bounded the response cache**: tools serialize once before size validation, `IToolResponseCache` caches structured `ToolResponse` entries directly (zero JSON parse/deserialization on cache hits), `SourcePager` uses an $O(n)$ escape scan instead of per-line serialization, and `InMemoryToolResponseCache` enforces a byte-bounded LRU with monotonic `TimeProvider` timestamps. (#145)
- **Cached `DecompilerTypeSystem` and wired restored NuGet paths**: `DecompilerService` now caches stamp-validated `(PEFile, DecompilerTypeSystem)` instances and feeds restored NuGet package directories from `project.assets.json` into `UniversalAssemblyResolver`. (#146)
- **Faster scans & lower cache-hit overhead**: switched `IlInstructionReader` to zero-alloc `BlobReader` + flat opcode tables and cached per-assembly state-machine maps on `MetadataEntry` (#140); introduced span-based `CompiledTypeNameMatcher` and lazy signature formatting in reverse lookup/search (#141); added `TypeReference` pre-filtering, opt-in operand capture, and unpaged result caching in `FrameworkPatterns` (#142) and `ApiDiff` (#138); throttled `PacksChanged` checks on `SharedInspectionContextProvider` cache hits and keyed `NuGetCacheProbe` by `consumingTfm` only (#144).

### Fixed

- **Handle forwarding & resources**: forwarded `assemblyHandle`-carried `additionalAssemblies` across every handle-accepting tool via `DependencyScope.Build`; aligned `AssemblyResources.ReadType` with `get_type_info` (`ToolHints` + shared `ToolMiddleware` caching) and added caching to `AssemblyResources.ReadDocs`. (#148)
- **Pagination, cache keys & middleware**: rejected negative pagination offsets, resolved `pageSize` and validated `continuationToken` before scanning/caching, stopped caching error payloads in `ToolMiddleware`, replaced unescaped `|` cache keys with length-prefixed SHA-256 hashes, made `RuntimeOptions` thread-safe, set `load_tools` `ReadOnly = false`, applied `StructuredOutput.Apply` inside `invoke_tool`, guarded `Elicitation` deserialization, and added response-size validation to remaining unguarded tools. (#137)
- **Metadata fidelity**: fixed non-virtual interface implementations falsely marked `sealed` and `sealed override` omitting `sealed`, fixed `in`/`ref`/`out` parameter classification and double `&` rendering, added C# 13 `params` collections and `init;` rendering, used `Type.IsVisible` for public filtering (stopping nested-type visibility leaks and compiler-generated nested types in `get_types_from_assembly`), fixed `GetParameterAttributes` constructor fallback and `GetMemberAttributes` validation, fixed closed interface kind, and guarded per-item `MetadataLoadContext` reads. (#135)
- **XML docs**: implemented full ECMA-334 doc ID encoding (nested `.`, `#ctor`/`#cctor`, method generic arity `` ``N ``, `{...}` / `` `0 `` / `` ``0 ``, `@`/`*`, `[0:,0:]`, indexer parameters), added exact name delimiters to fallback lookups, rendered inline `<see>`/`<paramref>`/`<typeparamref>`/`<c>` tags, and switched `_docs` to `PathComparers.Comparer` with LRU eviction. (#136)
- **API diff (`compare_api_surface`)**: fixed `abstract` → non-virtual and `no longer closed` breaking-change classification, `IsExtensible` gating, cycle/visibility guards in `IsExternallyExtensible`, override/variance/`allows ref struct`/`unmanaged`/enum underlying/`ref struct`/`readonly struct`/`required`/`op_CheckedExplicit`/extension-identity coverage, visibility checks before formatting in `IdentityOf`, and stronger `IsCompatibleReplacement` checks. (#138)
- **C# 14 extension members & decompilation targets**: included extension and regular operators (`!MemberAnalysisService.IsAccessorMethod`), avoided corrupting string literals/identifiers during `$T<n>` normalization, added `allows ref struct`/`unmanaged` constraints, indexed container implementations by `(Name, GenericArity)`, and supported C# 14 extension members, tuple parameters, and `ref`/`out`/`in`/`Nullable<T>` filters in `DecompilationTargets`. (#139)
- **IL analysis**: classified `ldflda` (`0x7C`) and `ldsflda` (`0x7F`) as field accesses, caught `BadImageFormatException` and fixed array rank + nested generic formatting in `MetadataTokenResolver`, prevented false overload self-loops in `GetCallGraph`, made parallel `HardCap` truncation deterministic with an explicit `Truncated` flag, and fixed `.ctor`/`.cctor` casing & `IncludeNonPublic` handling. (#140)
- **Reverse lookup & type matching**: replaced dead `genericArg` code with `FindMatchingType` on base types/interfaces plus coverage for generic constraints, indexer parameters, custom attributes, and extension blocks; fixed nested and multi-argument generic matching/formatting across `TypeNameMatcher`, `MetadataTypeNameMatcher`, `TypeNameFormatter`, `NameSuggestions`, and `TypeNameResolver`. (#141)
- **Framework patterns**: fixed `MinimalApiDetector` route selection, `MapGroup` filtering/handlers, and cross-assembly handler links; fixed `IlCallSiteWalker` operand clearing, local function naming, and `StateMachines` reuse; fixed `ServiceRegistrationDetector` factory `AddHostedService`, generic params, and `ServiceDescriptor`/keyed `typeof` handling; fixed `ControllerEndpointReader` (`[NonController]`/`[NonAction]` inheritance, POCO controllers, `[ActionName]`, `[Area]`, `~/`), `FindEfEntities` deduplication/`IncludeNonPublic`, and per-item guards. (#142)
- **Source Link**: percent-encoded path segments and ranked exact matches over wildcards in `SourceLinkMap`, made CRLF/LF checksum fallback allocation lazy, checked `HasChecksum` before HTTP fetch, treated HTTP `429` as transient, caught malformed redirect/TLS exceptions, replaced permanent host blacklisting with a 1-minute TTL cooldown, capped the on-disk source cache at 50 MB with `.tmp` cleanup, opened PDBs with `FileShare.ReadWrite`, followed iterator property getters through `WithStateMachine`, and fetched distinct partial-class files concurrently. (#143)
- **Concurrency, Linux paths & core services**: standardized `PathComparers.Comparer` across caches/sets, fixed `SharedInspectionContextProvider` `Dispose()`/TOCTOU/eviction races and `_mlc` leak, preserved multi-candidate paths per name in `MetadataResolverFactory` (restoring `PublicKeyToken` disambiguation), fixed `FrameworkReferenceResolver` sorting/self-contained layout, and hardened `AssemblyLocator`, `ProjectAssetsReader`/`Locator`, `AssemblyHandleRegistry` (staleness before LRU bump, mtime guard, cross-process safe persistence), and `CompletionService`/`CompletionHandler`. (#144)
- **Project analysis & `deps.json`**: removed `Console.WriteLine` from `ParseDepsJsonFileAsync` (preventing MCP stdio corruption), parsed `"targets"[runtimeTarget.name]` joined with `"libraries"`, resolved `.deps.json` via evaluated `AssemblyName`, stopped caching XML-fallback results under `"msbuild"` in `find_deps_json_dependencies` (#133); normalized Windows backslashes and bare relative paths, consolidated TFM/SemVer comparison with `NuGetVersions.Comparer` and platform suffixes, fixed `TargetFrameworkNames.AliasForTargetKey`, hardened XML fallback (`Update`/`Remove`, `VersionOverride`, legacy MSBuild namespace, `ref/` lookup), and capped concurrent MSBuild evaluations with fail-fast cancellation and cached `LocateDotnet()` (#134).
- **Scripts & release workflow**: fixed changelog extraction (`awk`) and fixed-string `grep -Fq` in `release.yml`, fixed leading-space shebangs and trailing newlines in `tool-install.sh`/`tool-uninstall.sh`, and replaced the `src/example/Program.cs` stub with a runnable `Sherlock.MCP.Runtime` introspection example. (#132, #148)

### Development

- Merged duplicate 3-OS CI `build` and `test` matrix jobs into a single `build-and-test` job in `.github/workflows/ci.yml`. (#132)
- Consolidated `CLAUDE.md` into `AGENTS.md` (#131), simplified `README.md` installation and MCP client setup (#130), and stabilized stdio protocol integration tests on slow runners (#129).

## [3.0.0] - 2026-11-28

Support for .NET 11 and C# 14/15 assemblies (#124). This is a major release because the server now needs the .NET 10 runtime or later.

### Breaking

- The server now targets .NET 10 and .NET 11 (`net10.0` and `net11.0`) and needs the .NET 10 runtime or later. .NET 8 and .NET 9 reached end of support on 2026-11-10. Users on only those runtimes should stay on 2.15.0 or install the .NET 10 runtime. `dnx` already needed the .NET 10 SDK, so its launch command is unchanged. (#123)

### Added

- `bodyKind` on methods in `get_type_members`/`get_type_methods` with `projection='full'`, and on `analyze_method` overloads. It is `runtimeAsync` for .NET 11 runtime-async methods (`MethodImplAttributes.Async`, no state machine), `asyncStateMachine`, `iterator` or `asyncIterator` for compiler state machines, and `null` otherwise. (#124)
- C# 15 unions and closed hierarchies in the type tools. `get_type_info` (and `get_types_from_assembly` with `projection='full'`) reports a union's `UnionCases` (the type of each public single-parameter constructor of a `[Union]` type) and a closed type's `ClosedDerivedTypes` (from `[IsClosedType]`), and the summary type list marks them `IsUnion`/`IsClosed`. The fields are omitted on other types. `get_type_info` on a closed type hints at `get_type_hierarchy`. (#124)
- `get_type_hierarchy` fills `derivedTypes` for a closed type from the subclasses it permits, without `additionalAssemblies`. The note says when some of them are not sealed and could have further descendants; passing `additionalAssemblies` still scans for every descendant. (#124)
- `compare_api_surface` reports unions as kind `union` with their cases in the signature (`public union Shape(Circle, Square)`) and closed classes with the `closed` modifier. A union case added or removed, a class that became closed and a derived type added to or removed from a closed hierarchy are breaking; a class that is no longer closed is not. A class that became closed is reported as that alone, not as "became abstract" plus the removal of its constructors. A closed class's constructors are not part of its surface, and its protected members and nested types are only when one of its permitted subclasses can still be derived from outside the assembly. Union cases and closed derived types are compared by position, so renaming a generic parameter is not a change. (#124)
- `find_extension_methods_for` also returns extension-block properties, indexers and static members whose receiver matches, with `memberKind` `property` (for properties and indexers, as in `search_members`; omitted for methods) and the `extension(...)` receiver, including any `where` constraints, in the signature. (#124)
- `find_references_to` now checks constructor parameters, so it finds a union's case types (`Shape(Circle value)`) and any other type taken by a constructor. These hits have `memberKind` `constructor`. (#124)

### Changed

- C# 14 extension blocks are shown as declared. The compiler's nested `<G>$…` grouping and `<M>$…` marker types no longer appear in `get_types_from_assembly`, `get_nested_types`, `analyze_assembly`, `analyze_type`, `analyze_method`, type completions, near-miss suggestions or the reverse-lookup and search scans. On a static class with extension blocks, `get_type_members` (and the deprecated `get_type_methods`/`get_type_properties`) lists extension properties and indexers as properties and extension methods as methods, with a `receiver` field (e.g. `string s`) and a signature that starts with `extension(...)`, after the kind's other members and grouped by receiver. `includeStatic`/`includeInstance` apply to them as declared, so an `extension(string s)` member counts as an instance member although it compiles to a static method. Their static implementation methods (`get_IsBlank(string s)`, `Shout(string s)`) are no longer listed, while a classic extension method of the same name stays. `bodyKind` comes from the implementation. Generic blocks show their source type-parameter names instead of `$T0`, and by-reference receivers keep their modifier (`extension(ref int value)`, `in`, `ref readonly`). (#124)
- `compare_api_surface` compares extension-block properties and indexers as properties of their receiver instead of their `get_X(receiver)` accessor implementations. Extension methods keep the identity of their implementation, so moving a classic `this` method into an extension block is not reported as a change. A constraint added to a generic block's type parameter is breaking, and a removed one is not. Generic methods (classic or in a block) are now also compared by their own type-parameter constraints, matched by position, so an added constraint is reported as breaking and a constrained classic method moved into an equally constrained block is still not a change. (#124)
- `get_method_calls` and its Mermaid call graph now read async methods and iterators through their body instead of the stub that starts the state machine. For compiler state machines, that is the `MoveNext` method and any iterator `finally` blocks. Builder and `AsyncHelpers` calls are left out, and so are the async iterator's own `ManualResetValueTaskSourceCore` promise calls, the awaiter calls of each compiler-generated `await` (`GetAwaiter`, `IsCompleted`, `GetResult` around a suspension) and the state machine's own fields (hoisted locals, state, builder). Awaiter calls written in the method (`GetAwaiter().GetResult()`, polling `IsCompleted`) and calls on a value-task source the method owns are kept. Calls to the compiler's `<>n__N` proxies, which let a state machine call a `base` method, are reported as the base method. As a result, the same method reports the same calls whether it was compiled with a state machine (.NET 10 and earlier, async iterators) or with .NET 11 runtime async, which the .NET 11 libraries use. Before, a classic `async` method listed only `AsyncTaskMethodBuilder.Create/Start/get_Task`. (#124)
- `find_references_to` with `analysisDepth='il'` reports callers inside async methods and iterators as the method itself, not as `<Method>d__N.MoveNext` on the compiler-generated type. Callers inside public async methods and iterators are now found without `includeNonPublic`; they used to be missed because their state machines are private nested types. The state machine's own scaffolding (`GetEnumerator`, `Reset`, `SetStateMachine`, builders, awaiters and the `<>n__N` base-call proxies) is no longer reported as a caller. (#124)
- `Microsoft.CodeAnalysis.CSharp` goes from 4.14.0 to 5.12.0, so `get_member_source` parses source using C# 14 and C# 15 syntax. `ICSharpCode.Decompiler` goes from 11.1.0.9782 to 11.2.0.10050. (#124)
- `Microsoft.Extensions.Hosting`, `Microsoft.Extensions.Logging`, `Microsoft.Extensions.Logging.Console`, `Microsoft.Extensions.Logging.Abstractions` and `System.Reflection.MetadataLoadContext` go from 9.0.6 to 11.0.0. (#123)

### Fixed

- When the target framework's reference pack is not installed, assemblies the framework would provide are resolved from the NuGet cache before the tools give up. .NET 11 moved nine `Microsoft.Extensions.*` assemblies (`DependencyInjection.Abstractions`, `Options`, `Logging.Abstractions`, `Hosting.Abstractions`, `Configuration.Abstractions`, `Primitives`, `Caching.Abstractions`, `Diagnostics.Abstractions` and `FileProviders.Abstractions`) into the shared framework, so a net11 app's build output no longer contains them. On a server without the .NET 11 targeting pack, types such as `BackgroundService`, `IOptions<T>` and `ILogger<T>` used to fail with `DependencyNotFound`. When they still cannot be found, the error now says the assembly belongs to a newer .NET framework and that the server needs that version's SDK or targeting pack, instead of only pointing at the build output. (#124)
- The project-file fallback (used when `dotnet msbuild` evaluation is off or fails) reads `TargetFramework`/`TargetFrameworks` from the nearest `Directory.Build.props` when the project file has none, ignores values it cannot evaluate (`$(…)`), and reports the first of `TargetFrameworks` as `TargetFramework`. With no target framework anywhere it assumes `net10.0` instead of `net9.0`. Before, a project that set its frameworks in `Directory.Build.props`, or only set `TargetFrameworks`, was reported as `net9.0` with `bin/<config>/net9.0` output paths. (#124)
- `search_members` reports each extension-block member once instead of twice (skeleton and implementation). (#124)
- `get_member_attributes` and `get_xml_docs_for_member` find extension-block properties and indexers by name on their static class, and `get_member_attributes` reads an extension-block method's attributes from its declaration. Attributes come from the declared member, without the compiler's `[ExtensionMarker]`. (#124)
- `get_xml_docs_for_member`, `get_xml_docs_for_type` and the docs resource follow an `<inheritdoc cref="…"/>` that points at another member of the same XML file. The compiler writes the docs of an extension-block member on its declaration and only an `inheritdoc` on the implementation method, so docs for block methods such as `Shout` used to come back empty. The member's own `summary`, `remarks`, `returns` and `param` entries take precedence, and inherited ones fill only what it leaves out. (#124)

### Development

- Building the repository needs the .NET 11 SDK, pinned to 11.0.100 in a new `global.json` (`rollForward: latestFeature`). CI installs the 10.0 and 11.0 SDKs, and `scripts/run-linux-integration-tests.sh` runs `TEST_TFM=net10.0` (the default) or `net11.0` in the matching SDK image, ignoring the `global.json` pin there. (#123)

### Removed

- The `net8.0` and `net9.0` builds of the tool package. (#123)

## [2.15.0] - 2026-10-05

### Added

- On-demand tool groups for the `core` profile. Every non-core tool now belongs to one group: `frameworks`, `project`, `metadata`, `decompile`, `config` or `legacy`. Two new core tools load them:
  - `load_tools` with no arguments lists the groups, their tools and whether each is loaded. With `groups`, it adds those tools to the session's tool list, so the server sends `notifications/tools/list_changed`, and returns each tool's name, description and input schema.
  - `invoke_tool(name, arguments)` calls a loaded tool for clients that never refresh their tool list. Under protocol 2026-07-28, `list_changed` only reaches clients that subscribed through `subscriptions/listen`. Calling a tool whose group isn't loaded fails with `ToolNotLoaded`, naming the group.

  The server instructions and the plugin skill describe the groups. Under `core`, `tools/list` is now marked `cacheScope: private`. The `core` profile has 24 tools. `full` is unchanged at 47 tools and omits the two loaders. (#118)
- Discovery hints. Core results can carry an optional envelope-level `hints[]` of `{ tool, reason, group }` that points at a related tool and the group to load for it:
  - `get_type_info` → `get_nested_types` and `get_generic_type_info` for types with nested types or generic parameters, and the matching framework tool for `DbContext`, controllers and MediatR handlers;
  - `find_implementations_of`, `find_references_to` and `find_extension_methods_for` → the framework tool for those types and `IServiceCollection`;
  - `decompile_member` → `decompile_type`;
  - `get_project_output_paths` → `analyze_project` and `get_package_graph`.

  `DependencyNotFound` and `DependencyResolutionFailed` errors now suggest `get_package_graph`. (#118)
- Framework pattern detection, with four full-profile tools. `find_endpoints` lists ASP.NET Core endpoints: controller actions with their attribute routes (`[Route]`, `[Http*]` and `[AcceptVerbs]` combined, `[controller]` and `[action]` substituted, `[NonAction]` and `[NonController]` honoured), and minimal APIs (`Map{Get,Post,Put,Delete,Patch,Methods,Group,Fallback}` calls read from IL, with the route literal, the HTTP methods and the handler method or lambda). Filter with `routeContains` and `httpMethod`. `find_service_registrations` lists `Microsoft.Extensions.DependencyInjection` registrations (`Add{Singleton,Scoped,Transient}`, `TryAdd*`, `AddKeyed*`, `AddHostedService`, and the `ServiceDescriptor` factories) with their lifetime, service and implementation types, taken from the generic arguments or the `typeof(...)` operands. Factory and instance registrations are flagged and report no implementation. Filter with `serviceType`, `implementationType` and `lifetime`. `find_ef_entities` lists the `DbSet<T>` properties, declared or inherited, of each `DbContext` subclass. Filter with `contextType` and `entityType`. `find_handlers` lists MediatR request, notification, stream and pipeline-behavior handlers. Filter with `messageType` and `kind`. All four scan `additionalAssemblies` in parallel with progress notifications, page with `maxItems`/`continuationToken`, take `assemblyHandle`, return `summary`/`full` projections with type resource links, and are cached by assembly stamp. The IL-based results come from the operands next to each call, so routes and types held in variables are reported as `null`. They are in the `frameworks` tool group. (#76)
- Mermaid diagrams. `get_type_hierarchy` and `get_method_calls` take `format` (`json`, the default, or `mermaid`). With `mermaid`, `get_type_hierarchy` returns a `classDiagram` of the base-class chain, the implemented interfaces and, when `additionalAssemblies` is passed, the derived types. `get_method_calls` returns a `flowchart LR` call graph, and `depth` (1–5, default 1) expands callees defined in the same assembly, so calls into other assemblies appear as dashed leaf nodes. Overloads are merged into one node, and recursion is drawn as a back-edge. Both tools return `{ diagram, nodeCount, edgeCount, truncated, note }` in the usual envelope, stop at `maxNodes` (default 50, max 200) with `truncated: true` and a note, and cache each format separately. `depth > 1` without `format='mermaid'` fails with `InvalidArgument`. JSON `get_method_calls` results now include `format: "json"`. (#77)
- Restored package graph. `get_package_graph` reads `obj/project.assets.json` and lists the exact package versions a project restored, direct and transitive, for one target framework and optional `runtimeIdentifier`. Pass `projectPath` (a project file, its directory, or the assets file) or an `assemblyPath`/`assemblyHandle` from the project's build output, whose output folder picks the target. With several targets and no `targetFramework`, clients that support elicitation are asked which one to use; otherwise the call fails with `AmbiguousTargetFramework` and the candidates. The `summary` projection lists `{ id, version, type, direct, dependencyCount }`; `projection='full'` adds each package's dependency ranges and resolved compile assemblies. Results are filterable with `packageIdContains`, paged, and cached by the assets file's stamp; a missing assets file fails with `AssetsFileNotFound` and suggests `dotnet restore`. The tool is full-profile only. (#73)
- API diff and breaking-change detection. `compare_api_surface(left, right)` compares the public API of two versions of an assembly, where each side is an assembly path, an `asm_…` handle, or a NuGet package as `Package.Id@1.2.3` resolved from the local NuGet cache (the version may be omitted for the highest cached one). For packages, `tfm` picks the target framework; by default both sides are compared on the best target framework both packages ship, and `warnings` says so when they share none. Public types and members, plus protected members of inheritable types, are compared, and each added, removed or changed type or member carries `breaking` and its reasons: removed types or members, changed return/field/property types, reduced accessibility, classes that became sealed, abstract or static, removed base types or interfaces, new generic constraints, abstract members added to interfaces or inheritable classes, members that became static/instance, abstract or non-virtual, fields that became readonly or changed const-ness, removed or less accessible property accessors, setters that became `init`, changed parameter modifiers, parameters that are no longer optional or `params`, and changed enum values. Parameter renames, changed default values, changed constants, new `params` and members that moved to a base type (still inherited) are reported as non-breaking; generic constraints are matched by position, so renaming a type parameter is not a change. The default `summary` projection returns `counts` and the breaking changes; `projection='full'` lists every change with `leftSignature`, `rightSignature` and `reasons[]`, filterable with `breakingOnly` and `namespaceFilter`. Results are paged (`maxItems`, default 100, and `continuationToken`) and cached by both files' stamps. Types whose members can't be read because a dependency is missing are listed in `warnings` instead of being reported as removed. The tool is in the `core` profile, which now has 22 tools, and publishes an `outputSchema`. (#72)
- Original source via portable PDBs and Source Link. `get_member_source(typeName, memberName, parameterTypes?)` takes the same arguments as `decompile_member` and returns each overload's original source, with comments and real names, sliced to the member's `///` docs, attributes, signature and body. It reads the PDB embedded in the assembly or beside it and tries, in order, source embedded in the PDB, the local file the assembly was built from, and the file at the PDB's Source Link URL. Every candidate, embedded source included, must match the SHA-1/SHA-256 checksum recorded in the PDB (content that differs only in CRLF/LF line endings is accepted); overloads without a match, fields, and assemblies without a portable PDB fall back to decompiled C#. The result's `origin` is `embedded`, `local`, `sourcelink`, `decompiled` or `mixed`, each overload carries `document`, `url` and `lines`, and `note` says why a fallback happened. Fetching is on by default but limited to HTTPS on known source hosts (GitHub raw, GitLab, Bitbucket, Azure DevOps); `SHERLOCK_SOURCE_FETCH` (`known-hosts`, `any`, `off`) and the new `sourceFetch`, `addSourceFetchHosts` and `removeSourceFetchHosts` options of `update_runtime_options` change that. A host gets 5 seconds to respond and 30 seconds to deliver the file, downloads are capped at 5 MB and cached on disk under `SHERLOCK_STATE_DIR/sources` once verified, a host that couldn't be connected to is not retried for the rest of the session, and decompiled fallbacks caused by network failures are not cached. Redirects are followed manually, at most 3 hops, and each hop must pass the same HTTPS and host checks. A local file is read only when the PDB records its checksum, from an absolute, non-UNC path, and only up to 5 MB. The tool is in the `core` profile, which now has 21 tools, publishes an `outputSchema`, and is marked `openWorldHint: true` because it can reach the network. (#71)
- Decompilation to C# through ICSharpCode.Decompiler. `decompile_member(typeName, memberName, parameterTypes?)` returns the source of every overload of a method, property, field, event or constructor (`.ctor` / `.cctor`), or of the single overload whose parameters match `parameterTypes` (e.g. `string,int`; unmatched lists fail with `OverloadNotFound` and the available signatures). `decompile_type(typeName)` decompiles a whole type. Both page the source by line with `maxLines` (default 400, an upper bound; a page also stops at about 90,000 characters) and `continuationToken`, take `additionalAssemblies` (merged with an `assemblyHandle`'s) to resolve dependencies outside the assembly's folder, report `startLine`, `lineCount`, `totalLines` and `truncated`, and cache the full decompilation by file stamp. Lines longer than 2,000 characters (large array initializers, long constants) are clipped with a marker and counted in `clippedLines`, so every page fits the response limit. A type that the given assembly only type-forwards fails with `TypeForwarded`, naming the assembly that defines it. `decompile_member` is in the `core` profile, which now has 20 tools, and publishes an `outputSchema`; `decompile_type` is full-profile only. (#70)
- Workflow prompts. `explore_package` (`packageId`, `version?`), `explain_type` (`assemblyPath`, `typeName`) and `who_calls` (`assemblyPath`, `typeName`, `memberName`, `additionalAssemblies?`) each return a user message that walks the agent through the right tool sequence, using only `core`-profile tools. Their `assemblyPath`, `typeName`, `packageId` and `version` arguments support `completion/complete`, and `prompts/list` carries public caching hints. An `upgrade_check` prompt is deferred until the API-diff tool (#72) exists. (#69)
- `SHERLOCK_PROJECT_EVALUATION` and the `projectEvaluation` option of `get_runtime_options` / `update_runtime_options`: `auto` (default) evaluates projects with MSBuild, `off` keeps the XML parser. (#75)
- Assembly handles. `open_assembly(assemblyPath, additionalAssemblies?)` returns `{ handle, name, version, targetFramework, assemblyPath, additionalAssemblies }`, where `handle` is a short `asm_…` id, and every tool that took `assemblyPath` now also accepts `assemblyHandle` instead (pass exactly one; explicit `additionalAssemblies` are added to the handle's). The id is derived from the paths and file stamps of the assembly and its additional assemblies, so reopening the same build returns the same handle, and handles are persisted to `handles.json` under `SHERLOCK_STATE_DIR` (default: the user's local app-data `sherlock` folder) so they survive server restarts. A handle whose files were rebuilt, moved or deleted fails with `StaleAssemblyHandle`, and one that was never issued or has been evicted fails with `UnknownAssemblyHandle`; both point back at `open_assembly`, and when the files were rebuilt in place the stale error's `recommendedParams` carry the paths to reopen; when a file was moved or deleted it lists `details.missingFiles` and points at the assembly-discovery tools instead. The registry keeps the 256 most recently used handles (`maxAssemblyHandles` in `update_runtime_options`). `open_assembly` is in the `core` profile, which now has 19 tools, and publishes an `outputSchema`. (#68)

### Changed

- `analyze_project`, `get_project_output_paths`, `resolve_package_references` and `find_deps_json_dependencies` now evaluate the project with the installed .NET SDK (`dotnet msbuild -getProperty/-getItem`, evaluation only, no build) instead of parsing the project file's XML. They now honour `Directory.Build.props/targets`, central package management (`Directory.Packages.props`, `VersionOverride`), conditions and imports, and report computed output directories (custom `OutputPath`, artifacts layout) for every configuration and target framework. Implicit package references are left out. When no SDK is found, the SDK pinned by `global.json` is missing or evaluation fails, they fall back to the XML parser. Results carry `evaluation: { Mode: "msbuild" | "xml", Reason }`. A result that fell back to XML while evaluation was enabled is not cached, so a one-off failure such as a timeout isn't served from the cache afterwards. `find_deps_json_dependencies` reuses the cached `get_project_output_paths` result instead of evaluating the project on every call. Response-cache keys for project tools now also stamp `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props` and `global.json` in the project's ancestor directories, plus the evaluation mode. `GetProjectOutputPathsAsync` and `ResolvePackageReferencesAsync` on `IProjectAnalysisService` now return `ProjectOutputPaths` and `ResolvedPackageReferences`. (#75)
- Assemblies in a project's build output (`<project>/bin/…`, or `artifacts/bin/<project>/…` with `UseArtifactsOutput`) now resolve NuGet dependencies from the project's `project.assets.json`, at the versions it restored, including RID-specific assets when the output folder names a runtime identifier, and resolve referenced projects from their matching build output. This fixes `DependencyNotFound` for library outputs, which don't copy their package dependencies. The highest-cached-version probe of the NuGet cache is now only a fallback for assemblies with no assets file. Response-cache keys and shared inspection contexts for these assemblies also stamp the assets file, so a restore invalidates them. (#73)
- Framework types now resolve against the assembly's target framework instead of the server's own runtime. Sherlock reads the assembly's `TargetFrameworkAttribute` and uses the matching `Microsoft.NETCore.App.Ref` reference pack (from the .NET install's `packs` folder, the assets file's package folders or the NuGet cache, honouring versions pinned by the assets file), plus the packs for the project's `FrameworkReference`s or the app's `runtimeconfig.json` frameworks (`Microsoft.AspNetCore.App`, and `Microsoft.WindowsDesktop.App` for WPF and Windows Forms). netstandard targets use `NETStandard.Library.Ref` or the `netstandard.library` package, and self-contained output that ships `System.Private.CoreLib.dll` resolves from its own folder. When no matching pack is installed, or for .NET Framework targets, it falls back to the host runtime. `get_assembly_info` reports the choice as `frameworkResolution` (`referencePack`, `appLocal` or `hostRuntime`, with any unmatched frameworks in `missingFrameworks`), dependency errors mention it, and `decompile_member`/`decompile_type` search the same directories. Response-cache keys also stamp the app's `runtimeconfig.json`, and an inspection context with missing frameworks is rebuilt once the pack is installed. (#74)
- Type, reflection, XML-doc and project tools now go through the response cache, keyed by the assembly's file stamp (plus the `.xml` doc file beside it, or the project file and `obj/project.assets.json`), and accept `noCache` like the other tools. `resolve_package_references` stays uncached because it reads the shared NuGet package cache. (#82)
- IL analysis (`get_method_calls`, `find_references_to analysisDepth='il'`, the framework pattern tools) reuses one `PEReader`/`MetadataReader` and token resolver per assembly across calls instead of re-reading the file each time. They are invalidated by file stamp and capped by `maxLoadedAssemblies` like the inspection contexts. (#80)
- `assemblyPath` is no longer a required argument on the 27 tools that take it, because `assemblyHandle` can be passed instead; calling with neither returns `InvalidArgument`. In the C# tool methods, `assemblyPath` and `assemblyHandle` now follow the required parameters such as `typeName`, so code that calls the methods with positional arguments has to switch to named ones. MCP clients pass arguments by name and are unaffected.

### Development

- CI builds and tests on Ubuntu, Windows and macOS. (#84)
- Golden-file tests snapshot every tool's response shape with Verify against a generated fixture assembly. (#85)
- BenchmarkDotNet benchmarks for the lookup and scan paths in `src/benchmarks`, run on demand through the `Benchmarks` workflow. (#81)

### Removed

- The unused `AssemblyValidator` helper.

### Fixed

- On Windows, assemblies that Sherlock has inspected are no longer locked, so rebuilding a project no longer fails while the server holds its output in the shared inspection cache. Inspection contexts and IL metadata readers now load each assembly (and its resolved dependencies) into memory and close the file straight away, instead of keeping it open or memory-mapped until the context is evicted. Decompiled source now uses `\n` line endings on every OS. (#84)
- `analyze_type` no longer fails on methods whose parameters have default values. (#82)
- A malformed metadata directory no longer leaks the assembly's file handle during IL analysis. (#80)
- The first launch of a new version through the Claude Code plugin no longer fails to connect. On a fresh download `dnx` printed "Skipping NuGet package signature verification." to stdout, corrupting the MCP stream, so the client dropped the connection until a manual reconnect. The plugin now runs `dnx -v q --yes Sherlock.MCP.Server@<version>` (options before the package id, since later arguments are forwarded to the server), and the README's `dnx` examples do the same.

## [2.14.0] - 2026-10-01

### Added

- A Claude Code plugin. This repository is now a plugin marketplace (`/plugin marketplace add jcucci/dotnet-sherlock-mcp`, then `/plugin install sherlock@dotnet-sherlock-mcp`). The `sherlock` plugin launches the server through `dnx` with the `core` tool profile (override with `SHERLOCK_TOOL_PROFILE`) and bundles a skill that teaches the locate → orient → drill-in → relationships workflow, replacing the CLAUDE.md snippet users previously copied. The README documents per-user and team (`.claude/settings.json`) setup, and the release workflow now checks that the plugin's versions and `dnx` pin match the tag. (#62)
- `get_type_members` lists a type's methods, properties, fields, events and constructors in one paginated call. `kinds` (csv: `method|property|field|event|constructor`) narrows the kinds, alongside the usual `nameContains` / `hasAttributeContains` / sort / paging parameters. Members are grouped by kind and sorted within each kind, and `countsByKind` reports the per-kind totals. The default `summary` projection returns `{ kind, name, signature }`, and `projection='full'` adds each kind's structured fields (constructors now also carry `name` and `attributes`). The tool publishes an `outputSchema` and returns `structuredContent`. Error guidance (`MemberNotFound`, `MethodNotFound`, oversized responses) now points at `get_type_members`. (#60)
- Tool profiles: start the server with `--profile core` or `SHERLOCK_TOOL_PROFILE=core` to expose an 18-tool core set (discovery, orientation, `get_type_members`, `search_members`, `analyze_method`, XML docs, `find_implementations_of`, `find_methods_returning`, `find_extension_methods_for`, `find_references_to`, `get_method_calls`) instead of all 37. `full` stays the default, and an unknown profile stops the server with an error. `server.json` declares the environment variable. (#60)
- The NuGet package is now published with the `McpServer` package type and embeds `server.json` as `.mcp/server.json`, so NuGet.org lists it as an MCP server. The README documents launching it without installing anything via the .NET 10 SDK's `dnx` (`dnx Sherlock.MCP.Server@<version> --yes`), with Claude Code and VS Code config examples. The release workflow now checks that the tag, both `server.json` versions and the project version all match, and that the packed package carries the `McpServer` type and `.mcp/server.json`. (#63)
- Long-running tools can now be cancelled and report progress. Every scanning tool takes the request's `CancellationToken`, so a client's `notifications/cancelled` stops reverse lookups, IL inbound-caller scans, `search_members`, `get_method_calls`, the assembly locators and project analysis part-way through. A cancelled call is never cached and is no longer reported as an `InternalError` payload. When the client sends a `progressToken`, `find_references_to` (both phases of `analysisDepth='il'` on one scale), `find_implementations_of`, `find_methods_returning`, `find_extension_methods_for`, `get_type_hierarchy` (with `additionalAssemblies`) and `find_assembly_by_class_name` emit `notifications/progress` per assembly or file scanned, throttled to about 100 updates. The `io.modelcontextprotocol/tasks` extension was evaluated but is not available in `ModelContextProtocol` 2.1.0. (#66)
- Ambiguous inputs are resolved through elicitation (MRTR `input_required`, spec 2026-07-28). A simple type name that matches several types (e.g. `Widget` in two namespaces) used to resolve silently to the first match; every single-type tool (`get_type_info`, `get_type_hierarchy`, `get_generic_type_info`, `get_type_attributes`, `get_nested_types`, the `get_type_*` member tools, `get_all_type_members`, `get_member_attributes`, `get_parameter_attributes`, `analyze_type`, `analyze_method`, `get_method_calls` and the XML-doc tools) now asks the client which full name was meant. Clients that cannot elicit get an `AmbiguousTypeName` error whose `recommendedParams.candidates` lists the full names; the type resource template returns `InvalidParams` with the candidates. `find_assembly_by_nuget_package` asks which target framework to inspect when `tfm` is omitted and the package ships several (other clients keep the automatic pick), its success payload now includes `availableVersions` and `availableTfms`, and TFM folders without a DLL (e.g. `_._` placeholders) are no longer considered. The duplicated type-name lookups now share one resolver, `TypeNameResolver`. (#67)
- Tool errors are now flagged with MCP's `isError: true` (set centrally by a `tools/call` filter, so it also applies to cached responses) and carry guidance. `TypeNotFound` and `MemberNotFound` list the closest names in `recommendedParams.candidates` ("did you mean"), `AssemblyNotFound` points at the assembly-discovery tools and lists similarly named assemblies in the same folder, and common exceptions map to specific codes instead of `InternalError`: `InvalidAssembly` (`BadImageFormatException`), `DependencyNotFound` (unloadable reference), `AccessDenied`, `InvalidArgument`, and `ProjectNotFound` / `FileNotFound` for the project tools. `DependencyResolutionFailed` guidance now applies to every tool, not only `get_types_from_assembly`, and a type lookup that fails while the assembly has unresolved dependencies reports them instead of a bare `TypeNotFound`. (#59)

### Deprecated

- `get_type_methods`, `get_type_properties`, `get_type_fields`, `get_type_events`, `get_type_constructors`, `get_all_type_members` and `analyze_type` still work unchanged, but their descriptions now point at `get_type_members` (and `get_type_info` for type metadata). They are left out of the `core` profile and will be removed in a future release. (#60)

### Removed

- The no-op `enableStreaming` option is gone from `get_runtime_options` and `update_runtime_options`. Unused internals were removed along with it: the `forceRuntimeLoad` isolated load-context path, the placeholder assembly-index service, and `TypeAnalysisService.LoadAssembly` with its never-released pinned leases. (#83)

### Fixed

- `FindAssemblyByClassName` and `FindAssemblyByFileName` no longer scan every directory under `workingDirectory`. They now walk the tree lazily, skipping `obj/`, `ref/`, `refint/`, `node_modules/`, `packages/`, `TestResults/`, dot-directories and symlinked directories. Matches are ranked deterministically (`bin/` first, then newest, then shortest path), so a stale `obj/` or reference-assembly copy is no longer returned by chance. The response keeps `foundAssembly` and adds `candidateCount` plus up to 10 `candidates` when there are several matches. Class lookup reads type names through `System.Reflection.Metadata` instead of creating a `MetadataLoadContext` per DLL, and also matches full and nested (`Outer+Inner`) names. A missing `workingDirectory` now returns `InvalidArgument` rather than `InternalError`, not-found errors carry guidance, and both tool descriptions no longer claim to search only `bin/Debug` and `bin/Release`. (#78)

## [2.13.0] - 2026-08-06

### Added

- Behavioural annotations on all 36 tools (`readOnlyHint`, `destructiveHint`, `openWorldHint`, `idempotentHint`) alongside a human-readable title. Every tool was previously declared with a bare `[McpServerTool]`, so the SDK advertised its pessimistic defaults (`destructiveHint: true`, `readOnlyHint: false`) — inaccurate for the 35 tools that only read metadata. Assembly-discovery tools remain open-world since they scan search roots for an unbounded set of assemblies, and `UpdateRuntimeOptions` is the only mutating tool. (#56)
- Caching hints on `tools/list` (`ttlMs`, `cacheScope`), introduced by MCP revision `2026-07-28`. The tool set is scanned once at startup and holds no per-caller data, so it is advertised as publicly cacheable for one hour. Tools are also returned in a deterministic order, which keeps client caches and LLM prompt caches stable across reconnects. (#56)

### Changed

- Upgraded `ModelContextProtocol` from 1.4.0 to 2.1.0, which implements MCP specification revision `2026-07-28`. Clients now negotiate the current revision rather than falling back to an older one, and the handshake-less request flow — no `initialize` exchange, with the protocol version declared per request in `_meta` — is supported. Clients speaking earlier revisions continue to work unchanged and are not sent any of the new result fields. The server remains stdio-only. (#56)
- Updated the `server.json` registry schema reference from `2025-09-16` to `2025-12-11`. (#56)

### Removed

- `GEMINI.md`. The agent-facing guidance in `CLAUDE.md` and `README.md` remains current.

## [2.12.0] - 2026-06-21

### Added

- Transitive dependency resolution from the NuGet global packages cache. When an assembly is loaded from an isolated `lib/<tfm>` folder (e.g. `~/.nuget/packages/.../lib/net8.0/`) whose dependencies are not sitting alongside it, the loader now probes the cache for the best framework-compatible build of each dependency package. This makes type introspection work against bare NuGet assemblies (such as `Azure.ResourceManager.MachineLearning`) without needing a build output directory.
- `GetTypesFromAssembly` now accepts an optional `additionalAssemblies` parameter so callers can point at sibling dependency DLLs (e.g. a `bin/Debug/<tfm>` folder) to resolve types when automatic probing is insufficient.

### Fixed

- `GetTypesFromAssembly` no longer returns a silent empty result when an assembly's dependencies cannot be resolved. It now reports a structured `DependencyResolutionFailed` error naming the unresolved assemblies and how to supply them, instead of masking the failure behind an empty list.

## [2.11.0] - 2026-06-12

### Added

- The server now emits MCP usage instructions to connecting clients, giving agents built-in guidance on how to drive the introspection tools — token-efficient `summary`/`full` projections and the discovery → type → member workflow — without relying on external documentation. (#54)

### Changed

- Refreshed the agent-facing guidance in `CLAUDE.md`, `GEMINI.md`, `README.md`, and the runtime member-analysis docs to document the snake_case tool names exposed on the wire, the lean `projection` defaults, and the recommended analysis workflow. (#54)

## [2.10.0] - 2026-06-12

### Added

- `SearchMembers` — a single assembly-wide member search tool that scans every type in an assembly and returns methods, properties, fields, events, and constructors matching a name query, following the existing pagination, projection, and caching conventions. This avoids having to enumerate types first and then probe each one individually. (#33)
- `FindExtensionMethodsFor` — a reverse-lookup tool that discovers extension methods applicable to a given type across one or more assemblies. Scans are pre-filtered to static, non-generic classes (the only place extension methods can be declared) to keep large-assembly lookups fast. (#34)
- `GetAssemblyInfo` — an assembly-level metadata tool reporting identity, target framework, referenced assemblies, and module information. Output is projection-validated and guarded against oversized responses so large dependency graphs don't blow the token budget. (#36)
- `GetMethodCalls` plus a new `analysisDepth='il'` mode — IL-level call analysis. `GetMethodCalls` reports a method's *outbound* call and field-access targets, while `FindReferencesTo` with `analysisDepth='il'` resolves *inbound* callers from IL rather than signature matching alone. Static constructors are included and duplicate inbound hits are de-duplicated. (#35)
- `GetTypeHierarchy` now populates `DerivedTypes` when given an optional `additionalAssemblies` search scope, so subclasses defined in other assemblies are discovered instead of silently omitted. Derived-type scanning keys off the resolved `hierarchy.TypeName`. (#38)
- End-to-end MCP integration tests that launch the server over stdio and exercise the full client/server protocol round-trip, complementing the existing unit suite. (#40)

### Changed

- The build is now centralized through a root `Directory.Build.props` with warnings-as-errors and the .NET analyzers enabled across all projects, raising the code-quality baseline for every build. (#42)
- Upgraded the `ModelContextProtocol` SDK to 1.4.0 across the server and integration-test projects. (#41)

### Fixed

- `AnalyzeSolution` now parses `.slnx` (XML-format) solution files; it previously returned zero projects for the newer solution format. (#37)
- Package-version resolution now applies a deterministic tie-break when only prerelease versions are available, so repeated runs resolve to the same version. (#37)
- The release pipeline now waits for NuGet to finish indexing a freshly pushed package before attempting the MCP Registry publish, eliminating a race that could fail the publish step.

## [2.9.1] - 2026-05-05

### Fixed

- Excessive inotify watch consumption on Linux that could exhaust `fs.inotify.max_user_watches`. The host builder previously wired up the default `appsettings.json` reload pipeline, which on Linux backs `PhysicalFileProvider` with a `FileSystemWatcher` rooted at the process working directory and configured with `IncludeSubdirectories = true`. When `sherlock-mcp` was launched from a project root or `$HOME` (the typical client CWD for a stdio MCP server installed as a `dotnet tool`), this recursively allocated one inotify watch per subdirectory across the entire tree. Sherlock does not consume `IConfiguration` anywhere, so the host now uses `Host.CreateEmptyApplicationBuilder`, eliminating the watcher entirely. A new `Sherlock.MCP.IntegrationTests` project pins the contract on Linux by spawning the server in a directory of stub subdirectories and asserting the resulting inotify watch count via `/proc/<pid>/fdinfo`. (#31)

## [2.9.0] - 2026-04-19

### Added

- Three new reverse-lookup MCP tools for answering "what implements / returns / references this type?" across one or more assemblies: `FindImplementationsOf`, `FindMethodsReturning`, `FindReferencesTo`. All three follow the existing pagination / projection / caching conventions (summary vs full). `FindReferencesTo` enforces a hard scan cap (defaults to max(maxItems*4, 500)) and reports `truncated: true` when hit. A new `TypeNameMatcher` normalizes simple, full, open-generic (`Foo<>`, `Foo<T>`, `Foo\`1`), nested (`Outer+Inner` or `Outer.Inner`), array/byref/pointer, nullable (`int?`), and built-in alias (`int`, `string`) forms. (#22)
- `FindAssemblyByNugetPackage(packageId, version?, tfm?)` resolves DLLs directly from the local NuGet cache without requiring a `.csproj`. When `version` or `tfm` is omitted, the highest available version and best-matching framework are selected automatically; lookup failures return structured errors that include `availableVersions` and `availableTfms` to aid retry. `ResolvePackageReferences` and the new tool now honor the `NUGET_PACKAGES` environment variable instead of hardcoding `~/.nuget/packages`. (#23)

### Changed

- Listing tools `GetTypesFromAssembly` and `GetTypeMethods` now default to the lean `summary` projection, reducing typical response size by roughly 80% to avoid token blowouts on mid-sized assemblies. Callers that require the prior detailed payload (attributes, interfaces, generics, structured parameters) must now pass `projection: "full"` explicitly. (#21)

### Fixed

- Signature rendering polish for consumer-facing JSON output: `Nullable<T>` now renders as `T?`, default values use C# casing (`true` / `false` / `null`), interface-member signatures no longer repeat the implied `public` / `abstract` modifiers, and consumer-facing type names strip arity backticks (e.g., `` List`1 `` → `List<T>`). Internal reflection paths and XML-doc lookups are intentionally left on the canonical form. (#24)

## [2.7.2] - 2026-04-18

### Fixed

- Attribute dumping no longer crashes JSON serialization when an attribute argument is a `typeof(...)` value. `AttributeUtils` now projects `Type` arguments (including `Type[]`) to a serializable `TypeRef { FullName, AssemblyName }` contract at extraction time, so consumers of `get_member_attributes`, `get_type_methods`, and related tools can serialize results without hitting `Serialization and deserialization of 'System.RuntimeType' instances is not supported`. (#20)

## [2.7.1] - 2026-04-17

### Fixed

- Inspection tools no longer fail with `Could not load file or assembly` when inspected types reference attributes whose dependencies are absent on disk. The default inspection context now uses `System.Reflection.MetadataLoadContext` (inspection-only) instead of loading assemblies into the default `AssemblyLoadContext`, so attribute metadata is readable without resolving the attribute's runtime dependencies. Six MLC-incompatible reflection patterns (attribute lookups, `typeof()` type comparisons, `GetBaseDefinition`, `DefaultValue`) were migrated to MLC-safe equivalents. (#19)

## [2.7.0] - 2025-01-18

This is the baseline release for conventional commits adoption. Prior versions were not tracked with structured release notes.

### Features

- **28+ MCP Tools**: Comprehensive .NET assembly analysis capabilities
- **Assembly Discovery**: `AnalyzeAssembly`, `FindAssemblyByClassName`, `FindAssemblyByFileName`
- **Type Introspection**: `GetTypesFromAssembly`, `GetTypeInfo`, `GetTypeHierarchy`, `GetGenericTypeInfo`, `GetTypeAttributes`, `GetNestedTypes`, `AnalyzeType`
- **Member Analysis**: `GetTypeMethods`, `GetTypeProperties`, `GetTypeFields`, `GetTypeEvents`, `GetTypeConstructors`, `GetAllTypeMembers`, `AnalyzeMethod`
- **Attributes & Documentation**: `GetMemberAttributes`, `GetParameterAttributes`, `GetXmlDocsForType`, `GetXmlDocsForMember`
- **Project Analysis**: `AnalyzeSolution`, `AnalyzeProject`, `GetProjectOutputPaths`, `ResolvePackageReferences`, `FindDepsJsonDependencies`
- **Configuration**: `GetRuntimeOptions`, `UpdateRuntimeOptions`
- **Multi-platform Support**: .NET 8.0, 9.0, and 10.0 targets
- **Container Support**: Alpine-based Docker images
- **Performance Features**: Smart pagination, response size validation, caching layer, streaming support
- **Transitive Assembly Resolution**: Directory-based dependency resolver for complex assembly graphs

### Previous Versions

Versions prior to 2.7.0 were not tracked with conventional commits. This changelog begins with 2.7.0 as the baseline.

[Unreleased]: https://github.com/jcucci/dotnet-sherlock-mcp/compare/v4.1.0...HEAD
[4.1.0]: https://github.com/jcucci/dotnet-sherlock-mcp/releases/tag/v4.1.0
[4.0.1]: https://github.com/jcucci/dotnet-sherlock-mcp/releases/tag/v4.0.1
[4.0.0]: https://github.com/jcucci/dotnet-sherlock-mcp/releases/tag/v4.0.0
[3.0.0]: https://github.com/jcucci/dotnet-sherlock-mcp/releases/tag/v3.0.0
[2.15.0]: https://github.com/jcucci/dotnet-sherlock-mcp/releases/tag/v2.15.0
[2.14.0]: https://github.com/jcucci/dotnet-sherlock-mcp/releases/tag/v2.14.0
[2.13.0]: https://github.com/jcucci/dotnet-sherlock-mcp/releases/tag/v2.13.0
[2.12.0]: https://github.com/jcucci/dotnet-sherlock-mcp/releases/tag/v2.12.0
[2.11.0]: https://github.com/jcucci/dotnet-sherlock-mcp/releases/tag/v2.11.0
[2.10.0]: https://github.com/jcucci/dotnet-sherlock-mcp/releases/tag/v2.10.0
[2.9.1]: https://github.com/jcucci/dotnet-sherlock-mcp/releases/tag/v2.9.1
[2.9.0]: https://github.com/jcucci/dotnet-sherlock-mcp/releases/tag/v2.9.0
[2.7.2]: https://github.com/jcucci/dotnet-sherlock-mcp/releases/tag/v2.7.2
[2.7.1]: https://github.com/jcucci/dotnet-sherlock-mcp/releases/tag/v2.7.1
[2.7.0]: https://github.com/jcucci/dotnet-sherlock-mcp/releases/tag/v2.7.0


<a name="2.9.2"></a>
## [2.9.2](https://www.github.com/jcucci/dotnet-sherlock-mcp/releases/tag/v2.9.2) (2026-06-11)

### Bug Fixes

* **ci:** remove invalid commitParser key from .versionize config ([b298257](https://www.github.com/jcucci/dotnet-sherlock-mcp/commit/b298257f73acca9d9a14ebc153de0b485b08cb9b))

### Performance Improvements

* **runtime:** shared assembly contexts, mtime-aware caching, parallel reverse lookup ([6d0b22c](https://www.github.com/jcucci/dotnet-sherlock-mcp/commit/6d0b22c3fcb165feb1cc00e0a19dd3651abaf450))


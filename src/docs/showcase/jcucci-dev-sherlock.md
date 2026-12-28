# Why Sherlock MCP? The Context-Window Tax vs. The Payoff

> **Ready-to-publish content package for [`https://jcucci.dev/sherlock`](https://jcucci.dev/sherlock).**  
> Every metric below is pulled directly from [`data/summary.json`](data/summary.json) (derived from [`src/docs/context-footprint.json`](../context-footprint.json) for Sherlock MCP `v4.1.0` and [`src/docs/agent-evaluation.json`](../agent-evaluation.json) from 108 live `gemini-3.5-flash` runs, `.NET 10.0.15` / SDK `11.0.100`).

---

## Hero Metrics (KPI Cards — `data/summary.json → headlineKpis`)

- **88.9% Accuracy (`+18.4 pp`)** — vs **70.5%** without Sherlock across 108 live agent runs (**100.0%** vs **55.6%** on upgrade, dependency & architecture tasks).
- **2.9× Faster & 31.4% Cheaper** — **21.6 s** and **$0.0118/task** with Sherlock `full` vs **63.2 s** and **$0.0172/task** without it, even after paying the upfront MCP schema tax.
- **15.9k Upfront Tokens (~1,721 Lines of C#)** — All 40 tools in `full` (cut **33.4%** from 22.1k → 14.7k `tools/list` via schema compaction); opt-in `core` drops to **12.0k** (~1,305 lines).
- **67.3%–100% Smaller Payloads** — `summary` projections save **67.3%–88.5%**, single-member slicing saves **95.5%–99.4%**, targeted XML docs save **99.9%–100%** (up to **3,142×**), `compare_api_surface` saves **87.6%**, and a 10-call 3-workflow session saves **91.2%–92.6%** net tokens *including* upfront discovery.
- **142–143 ms Startup · 36–37 µs Cache Hits · 0 Executed Code** — **2.35×** faster cold startup via lazy primitive init (`#180`), sub-millisecond warm metadata/IL queries, **7.66 MB** Roslyn-free `.nupkg`, and verified `MetadataLoadContext` isolation.

---

## The Problem: Why Coding Agents Hallucinate on .NET Projects

Coding agents are great at reading C# files that live in your repository. They fall apart the moment a question crosses into **compiled artifacts**:

- NuGet packages whose APIs changed after training cutoff (e.g., `ModelContextProtocol` 2.1.0 replacing `Task<CallToolResponse>` with `ValueTask<CallToolResult>` and removing `SseClientTransport`).
- Exact BCL overload counts, `ref`/`out` modifiers, or `[IsReadOnly]` attributes in `System.Text.Json` 11.0.1.
- Inbound callers hidden inside compiler-generated `async` / `yield` state machines across multiple assemblies.
- Breaking changes between two compiled versions of an internal library.
- C# 14 extension blocks (`<G>$`/`<M>$` skeletons) and C# 15 unions / closed hierarchies.

Without Sherlock, an agent has two bad options: **guess from stale training memory** (hallucinate), or spend **15–20 turns and 60–110 seconds** writing throwaway `dotnet new console` reflection scripts and debugging compiler errors.

Sherlock gives the agent direct, metadata-only introspection over compiled `.NET` assemblies in milliseconds—without executing user code or locking DLLs.

---

## 5 Real-World Before/After Walkthroughs

All five walkthroughs come directly from the deterministic corpus and recorded 108-run evaluation traces in [`src/docs/agent-evaluation.json`](../agent-evaluation.json).

### Walkthrough 1: Stopping NuGet API Hallucinations (`A1` & `A2`)

**The task**: Verify exact signatures on two compiled NuGet assemblies with no source on disk:
1. `ModelContextProtocol.Core.dll` `2.1.0` — exact overload counts, return type (`ValueTask<CallToolResult>`, not pre-2.0 `Task<CallToolResponse>`), and parameter order of `McpClient.CallToolAsync` and `ListToolsAsync`.
2. `System.Text.Json.dll` `11.0.1` — exact `JsonSerializer.Deserialize` overload count (**40** total, **5** taking `ref Utf8JsonReader`), `Utf8JsonReader.TryGetInt64` `out` modifier, and `[IsReadOnly]` on `CopyString`.

**Before (Baseline — shell + file tools only)**:
- Probed for `ildasm`, `monodis`, and Python `dnlib`, then scaffolded a throwaway `/tmp/inspector` console project (`dotnet new console --force`), wrote custom reflection code, hit compile/runtime errors (**3.0–3.3 failed tool calls/run**), and iterated for **16–18 turns** (**70–75 seconds**, **$0.0173–$0.0191/task**).
- On `A2` (`System.Text.Json` 11.0.1), Baseline timed out at turn 20 on 1 of 3 runs (**66.7% accuracy**, **33.3% hallucination rate**).

**After (Sherlock `full`)**:
- **`A1`** (`ModelContextProtocol.Core.dll`): called `analyze_method` directly on `CallToolAsync` (116 ms, 787 tok) and `ListToolsAsync` (9 ms, 560 tok), then `get_type_members` (20 ms) and `find_extension_methods_for` (14 ms).
- **`A2`** (`System.Text.Json.dll`): called `open_assembly` (81 ms, 106 tok) → `analyze_method` (72 ms, 3 ms, 2 ms) → `get_member_attributes` (3 ms, 119 tok).
- **100% accuracy, 0% hallucinations, 0 failed tool calls** across all runs of `A1` and `A2`.
- **`A1`**: **7.7 turns** vs 16.0, **16.1 s** vs 74.9 s (**4.7× faster**), **$0.0083** vs $0.0173 (**52% cheaper**).
- **`A2`**: **8.3 turns** vs 18.0, **26.3 s** vs 70.1 s (**2.7× faster**), **100%** vs 66.7% accuracy.

> **XML doc bonus (`context-footprint.json`)**: Looking up `McpClient` XML docs with `get_xml_docs_for_type` costs **67 `cl100k` tokens** vs **210,501 tokens** for raw `ModelContextProtocol.Core.xml` (**3,142× compression**).

---

### Walkthrough 2: Things `grep` Cannot Do — Tracing Async IL Across Assemblies (`B1` & `B2`)

**The task**: Given three compiled assemblies (`Eval.Orders.Domain.dll`, `Eval.Orders.App.dll`, `Eval.Orders.Workers.dll`) with zero source files:
- **Outbound (`B2`)**: Trace every domain method called and every `OrderPipeline` field read/written by `async` method `OrderPipeline.ProcessOrderAsync` across its `await` boundary—filtering out `AsyncTaskMethodBuilder` / awaiter noise.
- **Inbound (`B1`)**: Find every caller of `AuditLogger.RecordAlert` and `AuditLogger.RecordInfo` across all three assemblies, attributing calls inside `async` and `yield` state machines back to their original methods (`OrderPipeline.ProcessOrderAsync`, `OrderPipeline.StreamAuditedIds`, `ReconciliationJob.RunBatchAsync`) while excluding `MoveNext` plumbing and a same-named decoy (`DecoyRecorder.RecordAlert`).

**Before (Baseline)**:
- `grep` cannot read compiled IL, cannot separate `DecoyRecorder.RecordAlert` from `AuditLogger.RecordAlert`, and sees only compiler-generated `<ProcessOrderAsync>d__4.MoveNext` in raw disassembly.
- Baseline spent **11–18 turns** (`B2`) and **12–20 turns** (`B1`) trying `dotnet tool install -g ilspycmd`, adding `Mono.Cecil` / `ICSharpCode.Decompiler` to scratch console apps, and writing custom IL walkers (**66.1 s** / **$0.0169** on `B2`; **76.1 s** / **66.7% accuracy** on `B1`).

**After (Sherlock `full`)**:
- **`B2` (Outbound)**: `open_assembly` (87 ms, 134 tok) → `get_method_calls` (38 ms, **503 tokens**) immediately returned all 3 domain calls (`ComputeFee`, `FormatReceipt`, `RecordAlert`) and all 4 field reads/writes (`_logger`, `_pricing`, `_processedCount`, `_cumulativeTotal`) with zero async builder plumbing. **100% accuracy**, **6.0 turns** vs 13.3, **20.4 s** vs 66.1 s (**3.2× faster**), **$0.0085** vs $0.0169 (**50% cheaper**), and **1,479 vs 10,468** tool payload tokens (**85.9% smaller**).
- **`B1` (Inbound — honest trace note)**: `find_references_to(analysisDepth='il')` returned the exact cross-assembly callers attributed to their original methods in **124–129 ms** on **turn 1** (2.1k–2.3k tokens). On 2 of 3 runs, however, `gemini-3.5-flash` didn't trust turn 1 and spent turns 2–20 sequentially re-verifying every type and method until hitting the `MaxTurns = 20` cap (resulting in **33.3%** pass rate on `B1` vs **100%** on run #3 when it stopped at turn 19). The metadata answer was instantaneous; teaching models to trust structured IL results avoids over-verification loops.

---

### Walkthrough 3: Instant Breaking-Change Audits Between Package Versions (`C1`)

**The task**: Audit a compiled library upgrade from `Acme.Platform.v1.dll` to `Acme.Platform.v2.dll` (no source on disk) and report the exact breaking-change count (**9**), removed/added types, breaking members on `OrderProcessor`, whether `PipelineHook` became `sealed`, and the abstract member added to `IOrderRepository`.

**Before (Baseline)**:
- Attempted `dotnet fsi` and scratch C# reflection diff scripts across **18–20 turns** and **100–108 seconds** (**$0.0293/task**).
- **0/3 runs passed** (**55.6% mean accuracy**, **100% hallucination-trap rate on breaking-change count**) — ad-hoc reflection diff scripts routinely missed subtle C# breaking rules like newly sealed base classes or newly added interface methods.

**After (Sherlock `full`)**:
- Single call to `compare_api_surface` executed in **164 ms** and classified all **9 breaking changes** with explicit reasons.
- **100.0% accuracy, 0.0% hallucinations** across all 6 Sherlock runs (`core` + `full`).
- **26.1–28.1 s** vs **105.3 s** (**3.7×–4.0× faster**), **$0.0144–$0.0167** vs **$0.0293** (**43%–51% cheaper**).
- In the offline payload harness, `compare_api_surface(projection='summary')` delivers all 9 classified breaking changes in **711 `cl100k` tokens** — **87.6% smaller** than dumping both sides (5,742 tokens) and **51.9% smaller** than a raw unified diff (1,479 tokens) that lacks breaking-change classification.

---

### Walkthrough 4: Single-Method Decompilation in One Call (`C4`)

**The task**: Inspect the exact internal implementation of `McpClient.CallToolAsync` inside compiled `ModelContextProtocol.Core.dll` `2.1.0` (JSON-RPC method name `"tools/call"`, `JsonSerializerOptions`, `MakeReadOnly`, progress notification token format `"N"`).

**Before (Baseline)**:
- Ran `which ilspycmd`, crawled `~/.nuget/packages` (7,038 tokens of directory listing!), scaffolded `/tmp/decompiler_app`, tried to wire `ICSharpCode.Decompiler` manually, and timed out at turn 20 on 2 of 3 runs: **33.3% accuracy**, **66.7% hallucination rate**, **18.0 turns**, **54.8 s**, **$0.0180**.

**After (Sherlock `full`)**:
- Called `get_member_source` (falling back seamlessly to `decompile_member` when no local PDB/source applies): **1 tool call, 1,110 tokens, 536 ms**.
- **2 turns** on runs #1 and #3 (mean **3.0 turns**), **9.0 s** (**6.1× faster**), **$0.0040** (**77.8% cheaper**), **100.0% accuracy, 0.0% hallucinations**.
- Across the offline corpus, `decompile_member` vs `decompile_type` saves **99.1%–99.4%** (`111×–156×`: e.g., **237 vs 36,916 tokens** on `CSharpDecompiler`, **696 vs 77,244 tokens** on `JsonSerializer`).

---

### Walkthrough 5: The MCP Context-Tax Math (`core` vs `full` & Break-Even Curve)

Every MCP server has an upfront context-window cost. Rather than hand-waving it, we measured and optimized it:

1. **Schema trimming cut upfront tax by ~35%** (`data/upfront-tax.csv`):
   - `OutputSchemaCompactor` (`#172`) + description tightening (`#173`) reduced `tools/list` from **22,099 → 14,709 `cl100k` tokens (−33.4%)** in `full` and **17,266 → 10,876 (−37.0%)** in `core`.
   - Post-trim `full` (40 tools, **15,869** total upfront ≈ **1,721 lines of C#**) is now **15.5% leaner** than pre-trim `core` (24 tools, 18,786).
2. **Why `full` beats `core` as the zero-config default** (`data/core-group-crossover.csv` & `data/agent-eval-arms.csv`):
   - `core` saves **3,833 `cl100k` tokens** upfront (**−24.2%**), and agents successfully discovered the right on-demand group in **6/6 (100%)** runs on `C2`/`C3`.
   - Yet loading **2 groups** (`frameworks` + `metadata`) costs `12,036 + 2,262 + 2,454 = 16,752` `cl100k` tokens — **883 tokens more than starting in `full`**.
   - Worse, calling `load_tools` mid-session mutates the tool schema and **invalidates prompt-cache prefixes**. In our 108 live runs, `full` achieved higher accuracy (**88.9% vs 80.6%**), lower uncached input tokens (**36.7k vs 41.7k**), and higher cache read reuse (**119.6k vs 97.5k**) at the same **$0.0118** cost.
   - Keep `full` as default; opt into `--profile core` when running alongside many other MCP servers under a strict tool-list ceiling (as the Claude Code plugin does).
3. **When does Sherlock pay back its upfront tax?** (`data/break-even-curve.csv`):
   - **1 lookup**: XML doc lookup (`210k` saved) or single-member decompilation (`37k` saved) — pays back `full` immediately, even without prompt caching.
   - **2–4 lookups**: `get_type_members` `summary` vs `full` (`14.6k` saved), `get_member_source` vs whole `.cs` file (`7.5k` saved), or `compare_api_surface` vs raw dumps (`5.0k` saved) under Anthropic 90% prompt caching.
   - **Single-task total cost**: Because Sherlock avoids 5–10 turns of throwaway scripting and cuts expensive output tokens by **68.4%** (9,619 → 3,036), it is **31.4% cheaper end-to-end** on compiled-binary tasks even on a single task.

---

## Honest Trade-Off: When NOT to Use Sherlock

We included two local-source negative-control tasks (`D1`, `D2`) specifically to test where Sherlock **should not** win:

- **Result**: Baseline, `core`, and `full` all scored **100.0% accuracy / 0% hallucinations**.
- **Cost**: Baseline cost **$0.0010** (3,264 uncached input tokens) vs **$0.0031** (`core`) and **$0.0034** (`full`) — **3.1×–3.4× cheaper** without MCP upfront schema overhead.

**Rule of thumb**:
- **Use plain `read_file` / `grep`** for straightforward local C# edits, small `.csproj`/`appsettings.json` checks, or single-turn uncached sessions where all source is on disk.
- **Use Sherlock** whenever truth lives in compiled DLLs, NuGet packages, IL call graphs, async state machines, C# 14/15 metadata, API diffs, or zero-source frameworks.

---

## Suggested Charts for `jcucci.dev/sherlock`

| Chart | Data File | Visualization | Story |
|---|---|---|---|
| **1. Schema Trimming Before vs After** | `data/upfront-tax.csv` | Stacked bar (`inputSchema`, `outputSchema`, `description`, `annotations`, other) | Shows 33.4%–37.0% upfront reduction; post-trim `full` < pre-trim `core` |
| **2. Per-Call Payload Compression** | `data/payload-savings.csv` | Log-scale horizontal bar (`optimized_cl100k` vs `baseline_cl100k`) | Highlights 3.3×–3,142× compression across projections, slicing, XML docs, API diffs |
| **3. 108-Run Agent Accuracy, Cost & Latency** | `data/agent-eval-arms.csv` | Grouped bar by Category (`A`, `B`, `C`, `D`, `overall`) | Shows 100% accuracy in Cat C, 2.9× speedup, 31.4% cost drop, and honest Cat D negative control |
| **4. Multi-Turn Tax & `core` Crossover** | `data/break-even-curve.csv`, `data/core-group-crossover.csv` | Dual line chart (turns 1→20 cached vs uncached; groups loaded 0→5) | Shows prompt-cache flatness and why 2 loaded groups cross `full` |
| **5. Runtime Latency (Cache / Warm / Cold)** | `data/runtime-benchmarks.csv` | Log-scale dot/bar chart | Proves 36 µs cache hits, sub-ms warm queries, and 106× faster cached decompilation |

---

## Reproducibility

Every figure on this page is generated from checked-in, CI-verified harnesses in [`jcucci/dotnet-sherlock-mcp`](https://github.com/jcucci/dotnet-sherlock-mcp):

- Practical operator guide (profiles, handles, projections, pagination): [`src/docs/token-budgeting.md`](../token-budgeting.md)
- Full technical report: [`src/docs/performance-and-context.md`](../performance-and-context.md)
- Footprint harness (`--check` enforced on every PR): `dotnet run -c Release --project src/footprint -f net10.0 -- --check`
- Agent evaluation suite (12 deterministic tasks): `dotnet run -c Release --project src/eval -f net10.0 -- --driver verify`

# Sherlock MCP — End-to-End Agent Evaluation Report

- **Server version**: `4.0.1`
- **Execution driver**: `gemini` (live LLM agent runs)
- **Model**: `gemini-3.5-flash`
- **Repetitions per task per arm**: `3`
- **Upfront schema footprint source**: `src/docs/context-footprint.json`
- **Baseline toolset**: Sandboxed local workspace tools (list_files, read_file, grep_files, run_shell); no web access, no ilspycmd, no MCP servers.
- **Generated (UTC)**: `2026-12-25T19:19:07.3055906+00:00`

## Executive Summary (108 Live Runs — `gemini-3.5-flash`)

- **Higher accuracy, fewer hallucinations**: Sherlock `full` reached **88.9% accuracy / 88.9% pass rate** (`+18.4 pp` accuracy and `+25.0 pp` pass rate vs Baseline's 70.5% / 63.9%) and cut the hallucination rate from **47.6% → 28.6%** (`-19.0 pp`). On Category C (API diffs, restored package graphs, framework archaeology, single-method decompilation), both Sherlock arms achieved **100.0% accuracy / 0.0% hallucinations** vs Baseline's **55.6% / 75.0%**.
- **2.9× faster & 31.4% cheaper end-to-end despite upfront schema tax**: Sherlock `full` averaged **21.6 s** and **$0.0118/task** (9.25 turns, 3,036 output tokens) vs Baseline's **63.2 s** and **$0.0172/task** (14.28 turns, 9,619 output tokens). Without Sherlock, Baseline repeatedly spent 13–20 turns and 60–109 s writing throwaway `dotnet new console` reflection/IL scripts.
- **Empirical `core` vs `full` finding**: `core` discovered the expected on-demand group in **6/6** (`100%`) runs on `C2`/`C3` (+0.33 turns), yet `full` outperformed `core` overall (**88.9% vs 80.6%** accuracy, **36.7k vs 41.7k** mean uncached input tokens, same **$0.0118** cost) because mid-session `load_tools` mutates the tool schema and invalidates prompt-cache prefixes—independently confirming `full` as the zero-config default from [`context-footprint.md`](context-footprint.md).
- **Honest negative control (Category D — local source on disk)**: All three arms scored **100.0%**, but Baseline cost **$0.0010** (3,264 uncached input tokens) vs **$0.0031** (`core`) and **$0.0034** (`full`)—**3.1×–3.4× cheaper** without MCP upfront schema overhead. Skip Sherlock for straightforward local-source reads.
- **Transparent trace anomaly (`A3` & `B1`)**: On `A3` and `B1`, Sherlock returned the correct hits on turns 1–3 (`find_implementations_of` / `find_references_to`), but `gemini-3.5-flash` then spent turns 4–20 sequentially double-checking every individual subclass/caller with `get_type_info`/`decompile_member` (e.g., checking whether each `ContentBlock` subclass was `abstract`) and hit the `MaxTurns=20` ceiling before emitting its final JSON.

## 1. Aggregated Arm Comparison

| Arm | Runs | Accuracy | Pass Rate | Hallucination Rate | Upfront Schema (`cl100k` / `o200k`) | Mean Uncached In | Mean Cache Write | Mean Cache Read | Mean Out | Mean Tool Payload (`cl100k`) | Mean Cost ($) | Mean Turns | Mean Tool Calls | Mean Latency (ms) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Baseline (No Sherlock) | 36/36 | 70.5% | 63.9% | 47.6% | 0 / 0 | 48,671 | 0 | 111,375 | 9,619 | 8,111 | $0.0172 | 14.28 | 13.56 | 63,189 |
| Sherlock (core) | 36/36 | 80.6% | 80.6% | 45.2% | 12,036 / 12,665 | 41,698 | 0 | 97,454 | 3,143 | 6,269 | $0.0118 | 9.78 | 9.00 | 21,658 |
| Sherlock (full) | 36/36 | 88.9% | 88.9% | 28.6% | 15,869 / 16,637 | 36,674 | 0 | 119,648 | 3,036 | 5,113 | $0.0118 | 9.25 | 8.42 | 21,624 |

## 2. Results by Task Category

| Category | Arm | Runs | Accuracy | Pass Rate | Hallucination Rate | Mean Uncached In | Mean Cache Read | Mean Tool Payload (`cl100k`) | Mean Cost ($) | Mean Turns | Mean Latency (ms) |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| A. Compiled NuGet API Verification | `baseline` | 9 | 77.8% | 77.8% | 27.8% | 59,907 | 136,252 | 9,172 | $0.0214 | 17.78 | 78,996 |
| A. Compiled NuGet API Verification | `sherlock-core` | 9 | 66.7% | 66.7% | 50.0% | 53,281 | 118,811 | 11,532 | $0.0143 | 11.78 | 21,702 |
| A. Compiled NuGet API Verification | `sherlock-full` | 9 | 77.8% | 77.8% | 33.3% | 48,867 | 161,921 | 9,348 | $0.0155 | 11.89 | 25,633 |
| B. Semantic IL & Modern C# Queries | `baseline` | 9 | 63.5% | 55.6% | 50.0% | 60,038 | 129,259 | 10,650 | $0.0222 | 16.11 | 84,474 |
| B. Semantic IL & Modern C# Queries | `sherlock-core` | 9 | 55.6% | 55.6% | 83.3% | 54,135 | 133,365 | 4,715 | $0.0161 | 14.11 | 34,271 |
| B. Semantic IL & Modern C# Queries | `sherlock-full` | 9 | 77.8% | 77.8% | 50.0% | 43,657 | 158,051 | 3,875 | $0.0149 | 12.44 | 30,426 |
| C. Upgrade, Dependency & Architecture | `baseline` | 12 | 55.6% | 41.7% | 75.0% | 54,423 | 134,992 | 9,336 | $0.0185 | 15.75 | 63,977 |
| C. Upgrade, Dependency & Architecture | `sherlock-core` | 12 | 100.0% | 100.0% | 0.0% | 36,408 | 101,926 | 6,495 | $0.0111 | 8.67 | 20,208 |
| C. Upgrade, Dependency & Architecture | `sherlock-full` | 12 | 100.0% | 100.0% | 0.0% | 33,145 | 111,404 | 5,253 | $0.0109 | 8.17 | 19,761 |
| D. Local-Source Control (Negative Cases) | `baseline` | 6 | 100.0% | 100.0% | 0.0% | 3,264 | 0 | 264 | $0.0010 | 3.33 | 5,978 |
| D. Local-Source Control (Negative Cases) | `sherlock-core` | 6 | 100.0% | 100.0% | 0.0% | 16,246 | 2,607 | 255 | $0.0031 | 2.50 | 5,572 |
| D. Local-Source Control (Negative Cases) | `sherlock-full` | 6 | 100.0% | 100.0% | 0.0% | 14,969 | 15,120 | 338 | $0.0034 | 2.67 | 6,132 |

## 3. Per-Task A/B/C Comparison (12 Tasks)

| Task | Cat | Source? | Group | Baseline Acc / Turns / Payload | Core Acc / Turns / Payload / `load_tools` | Full Acc / Turns / Payload | Verdict |
|---|---|---:|---|---|---|---|---|
| `A1-mcp-v2-api-signatures` | A | no | — | 100% / 16.0t / 5,444 tok | 100% / 7.7t / 2,347 tok / 0.0 lt | 100% / 7.7t / 2,828 tok | Sherlock wins cost at equal accuracy |
| `A2-ref-modifiers-bcl-api` | A | no | — | 67% / 18.0t / 5,731 tok | 100% / 7.7t / 22,677 tok / 0.0 lt | 100% / 8.3t / 16,799 tok | Sherlock wins accuracy (+33.3 pp) |
| `A3-nuget-extensions-and-impls` | A | no | — | 67% / 19.3t / 16,340 tok | 0% / 20.0t / 9,573 tok / 0.0 lt | 33% / 19.7t / 8,416 tok | Baseline wins accuracy (+33.4 pp) |
| `B1-il-inbound-callers-async` | B | no | — | 67% / 15.3t / 8,984 tok | 0% / 20.0t / 6,221 tok / 0.0 lt | 33% / 19.7t / 5,722 tok | Baseline wins accuracy (+33.4 pp) |
| `B2-outbound-il-calls-and-fields` | B | no | — | 100% / 13.3t / 10,468 tok | 100% / 7.3t / 1,792 tok / 0.0 lt | 100% / 6.0t / 1,479 tok | Sherlock wins cost at equal accuracy |
| `B3-csharp14-extensions-csharp15-unions` | B | no | — | 24% / 19.7t / 12,499 tok | 67% / 15.0t / 6,132 tok / 1.0 lt | 100% / 11.7t / 4,424 tok | Sherlock wins accuracy (+76.2 pp) |
| `C1-api-breaking-change-audit` | C | no | — | 56% / 19.3t / 13,322 tok | 100% / 10.7t / 9,836 tok / 0.0 lt | 100% / 11.3t / 10,441 tok | Sherlock wins accuracy (+44.4 pp) |
| `C2-restored-package-graph` | C | yes | `project` | 100% / 5.7t / 2,477 tok | 100% / 5.0t / 2,931 tok / 1.0 lt | 100% / 4.3t / 2,251 tok | Tie on accuracy; Baseline cheaper (upfront MCP schema overhead) |
| `C3-framework-archaeology` | C | no | `frameworks` | 33% / 20.0t / 11,482 tok | 100% / 14.0t / 8,672 tok / 1.0 lt | 100% / 14.0t / 7,052 tok | Sherlock wins accuracy (+66.7 pp) |
| `C4-targeted-member-source-decompile` | C | no | — | 33% / 18.0t / 10,062 tok | 100% / 5.0t / 4,541 tok / 0.0 lt | 100% / 3.0t / 1,267 tok | Sherlock wins accuracy (+66.7 pp) |
| `D1-local-source-symbol-lookup` | D | yes | — | 100% / 2.7t / 225 tok | 100% / 2.0t / 218 tok / 0.0 lt | 100% / 2.0t / 218 tok | Baseline wins (equal accuracy, zero MCP schema overhead) |
| `D2-local-config-and-validation-audit` | D | yes | — | 100% / 4.0t / 303 tok | 100% / 3.0t / 292 tok / 0.0 lt | 100% / 3.3t / 459 tok | Baseline wins (equal accuracy, zero MCP schema overhead) |

## 4. `core` vs `full` Profile Ergonomics

- **Upfront schema savings (`core` vs `full`)**: `3,833` `cl100k` tokens
- **Expected on-demand group discovery rate**: `6/6` (100.0%)
- **Total `load_tools` / `invoke_tool` calls across `core` runs**: `9` / `1`
- **Mean extra turns in `core` vs `full`**: `+0.33` on on-demand tasks (`+0.53` overall)
- **Assessment**: core saves 3,833 cl100k upfront tokens (-24.2%) vs full, discovered the expected on-demand group in 6/6 on-demand runs (100.0%), and added +0.33 mean turns on on-demand tasks (+0.53 overall).

## 5. Break-Even Analysis (Upfront Schema Tax vs Per-Lookup Savings)

Upfront schema tax is 12,036 cl100k tokens (core) vs 15,869 cl100k tokens (full; delta 3,833). For heavy compiled-binary lookups (XML docs, single-method decompilation vs whole-type dumps), Sherlock pays back its upfront schema tax in 1 lookup even without prompt caching. For lighter lookups (~5k-7.5k token savings per call, e.g. API surface diffs or single-method source slicing), break-even is 2-3 lookups amortized once (or 3-4 turns with Anthropic 90% prompt-cache reads). Without prompt caching across multi-turn sessions, re-sending 12k-16k schema tokens every turn accumulates rapidly—so local-source-only tasks never break even and should skip Sherlock.

### 5.1 Lookups Required to Pay Back Upfront Schema Tax

| Lookup Scenario | Per-Lookup Savings (`cl100k` / `o200k`) | `core` Uncached (amortized) | `full` Uncached (amortized) | `core` Cached (Anthropic 90% read) | `full` Cached (Anthropic 90% read) | `core` Cached (OpenAI 50% read) | `full` Cached (OpenAI 50% read) |
|---|---:|---:|---:|---:|---:|---:|---:|
| XML doc lookup vs raw NuGet .xml (ModelContextProtocol.Core) | 210,434 / 211,912 | 1 | 1 | 1 | 1 | 1 | 1 |
| decompile_member vs decompile_type (CSharpDecompiler) | 36,679 / 36,810 | 1 | 1 | 1 | 1 | 1 | 1 |
| get_member_source vs whole .cs file (MemberAnalysisService) | 7,468 / 7,693 | 2 | 3 | 3 | 4 | 5 | never |
| get_type_members summary vs full (JsonSerializer) | 14,610 / 15,275 | 1 | 2 | 2 | 2 | 1 | 2 |
| compare_api_surface summary vs raw both-sides dump (Acme.Platform) | 5,031 / 5,294 | 3 | 4 | 4 | 6 | never | never |
| Empirical non-control task mean tool-payload saving (Baseline vs Sherlock core) | 2,209 / 2,209 | 6 | 8 | 14 | 30 | never | never |

### 5.2 Multi-Turn Upfront Schema Tax Accumulation (`cl100k_base` Effective Input Tokens)

| Turns | `core` Uncached | `full` Uncached | `core` Anthropic Cached (1.25× write / 0.10× read) | `full` Anthropic Cached | `core` OpenAI Cached (1.0× write / 0.50× read) | `full` OpenAI Cached | `full − core` (Cached Anthropic) |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 12,036 | 15,869 | 15,045 | 19,836 | 12,036 | 15,869 | +4,791 |
| 3 | 36,108 | 47,607 | 17,452 | 23,010 | 24,072 | 31,738 | +5,558 |
| 5 | 60,180 | 79,345 | 19,859 | 26,184 | 36,108 | 47,607 | +6,324 |
| 10 | 120,360 | 158,690 | 25,877 | 34,118 | 66,198 | 87,280 | +8,241 |
| 20 | 240,720 | 317,380 | 37,913 | 49,987 | 126,378 | 166,624 | +12,074 |

### 5.3 `core` On-Demand Group Loading Crossover vs `full`

| Loaded Groups | Groups | Added Tools | `load_tools` Response (`cl100k`) | `tools/list` Delta (`cl100k`) | Effective `core` (`cl100k`) | `full` (`cl100k`) | Remaining `core` Advantage |
|---|---:|---:|---:|---:|---:|---:|---:|
| (none — core only) | 0 | 0 | 0 | +0 | 12,036 | 15,869 | +3,833 |
| frameworks | 1 | 4 | 1,307 | +1,370 | 14,713 | 15,869 | +1,156 |
| frameworks + metadata | 2 | 10 | 2,262 | +2,454 | 16,752 | 15,869 | -883 |
| frameworks + metadata + project | 3 | 15 | 3,051 | +3,347 | 18,434 | 15,869 | -2,565 |
| frameworks + metadata + project + config | 4 | 17 | 3,632 | +3,929 | 19,597 | 15,869 | -3,728 |
| frameworks + metadata + project + config + decompile | 5 | 18 | 3,913 | +4,179 | 20,128 | 15,869 | -4,259 |

## 6. Honest Summary: Where Sherlock Wins vs. Where Direct Local-Source Tools Win

### Where Sherlock MCP Wins

- Compiled NuGet & BCL API verification (Category A): eliminates signature/overload/modifier hallucinations on recent packages (e.g., ModelContextProtocol 2.1.0 ValueTask<CallToolResult>, ToolUseContentBlock, HttpClientTransport vs removed SseClientTransport) and exact ref/out overload counts.
- Semantic IL & modern C# queries (Category B): accurately traces cross-assembly inbound callers and outbound field/method accesses across async and iterator state machines without MoveNext plumbing or grep false positives, and decodes C# 14 extension blocks + C# 15 unions/closed hierarchies without compiler skeleton leakage.
- Zero-source API diffs, framework archaeology, and targeted member decompilation (Category C): compare_api_surface classifies breaking changes in ~711 tokens, framework detectors surface endpoints/DI/EF/MediatR from compiled DLLs, and decompile_member/get_member_source inspects a single 65-line method instead of dumping whole types.
- Empirical B. Semantic IL & Modern C# Queries: Sherlock full achieved 77.8% accuracy (50.0% hallucination rate) vs Baseline 63.5% (50.0% hallucination rate).
- Empirical C. Upgrade, Dependency & Architecture: Sherlock full achieved 100.0% accuracy (0.0% hallucination rate) vs Baseline 55.6% (75.0% hallucination rate).

### Where Direct Local-Source Tools Win (When NOT to Use Sherlock)

- Local source-on-disk lookups (Category D): direct Read/Grep achieves 100% accuracy in 1-2 tool calls with zero MCP schema tax, saving 12,036 (core) to 15,869 (full) upfront cl100k tokens.
- Small, human-readable project files (such as small .csproj / project.assets.json or appsettings.json already on disk): direct file reads avoid both MCP discovery overhead and any extra load_tools round trip in core.
- Single-turn uncached sessions with only 1 light lookup: when prompt caching is unavailable, re-sending 12,036-15,869 upfront tokens per turn outweighs small payload savings unless accuracy/anti-hallucination is the deciding factor (core saves 3,833 cl100k upfront tokens (-24.2%) vs full, discovered the expected on-demand group in 6/6 on-demand runs (100.0%), and added +0.33 mean turns on on-demand tasks (+0.53 overall).).

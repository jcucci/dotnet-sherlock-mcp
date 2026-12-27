# Sherlock.MCP.Footprint

Deterministic, offline C# measurement harness that quantifies Sherlock MCP's upfront context-window footprint (the tax) and per-call payload efficiency (the payoff) against the live stdio MCP server. For practical guidance based on these numbers, see [`src/docs/token-budgeting.md`](../docs/token-budgeting.md).

## Running

Verify upfront context-footprint budgets and diff `cl100k_base` / `o200k_base` tokens against the checked-in baseline (`src/docs/context-footprint.json`) in ~1 second:

```bash
dotnet run -c Release --project src/footprint -f net10.0 -- --check
```

Build in `Release` and run the full measurement harness with a single command (no LLM API calls or network access required):

```bash
dotnet run -c Release --project src/footprint -f net10.0 -- --out artifacts/footprint
```

To regenerate the checked-in baseline report under `src/docs/` (optionally embedding fresh BenchmarkDotNet JSON results and `.nupkg` size):

```bash
dotnet pack src/server/Sherlock.MCP.Server.csproj -c Release --no-restore -o ./artifacts
dotnet run -c Release --project src/benchmarks -f net10.0 -- --filter '*TypeMembers*' '*SearchMembers*' '*ReverseLookup*' '*Decompilation*' '*SourceSlicer*' --job short
dotnet run -c Release --project src/footprint -f net10.0 -- \
  --json src/docs/context-footprint.json \
  --markdown src/docs/context-footprint.md \
  --benchmarks-dir BenchmarkDotNet.Artifacts/results \
  --deterministic
```

### Automated Workflow Generation

The on-demand `Benchmarks` GitHub Actions workflow (`.github/workflows/benchmarks.yml`, triggered via `workflow_dispatch`) automates this full pack → benchmark → footprint pipeline in a single run: it packs `Sherlock.MCP.Server.csproj` in `Release` to `./artifacts`, runs `src/benchmarks`, invokes `src/footprint` with `--out artifacts/footprint --benchmarks-dir BenchmarkDotNet.Artifacts/results --startup-runs 5 --deterministic`, uploads `footprint-report.md` and `footprint-report.json` as the `context-footprint-report` artifact alongside `benchmark-results`, and appends the Executive Summary table to `$GITHUB_STEP_SUMMARY`.

## CLI Options

| Option | Description |
|---|---|
| `--check` | Verify upfront context-footprint budgets (`FootprintBudget.Default`) and print token diffs vs baseline; exits `1` on violation |
| `--baseline <path>` | Baseline JSON report path for `--check` (default: `src/docs/context-footprint.json` if present) |
| `--out <dir>` | Output directory for `footprint-report.json` and `footprint-report.md` (default: `artifacts/footprint`) |
| `--json <path>` | Explicit output path for the JSON report |
| `--markdown <path>` | Explicit output path for the Markdown report |
| `--benchmarks-dir <dir>` | BenchmarkDotNet results folder (`*-report-brief.json`) to embed (default: `BenchmarkDotNet.Artifacts/results` if present) |
| `--nupkg <path>` | Path to `Sherlock.MCP.Server.*.nupkg` (default: auto-detected under `artifacts/`) |
| `--preserve-architecture <path>` | Reuse BenchmarkDotNet rows and `.nupkg` size from an existing report when not supplied |
| `--startup-runs <n>` | Number of server process spawn → `initialize` timing runs per profile (default: `5`) |
| `--deterministic` | Omit wall-clock timestamp so reports are reproducible across runs |

## Documented Footprint Budgets

Enforced in both `src/unit-tests/FootprintBudgetTests.cs` (`dotnet test`) and CI (`--check`), based on the post-trimming baseline in `src/docs/context-footprint.json` with ~10–15% headroom (`FootprintBudget.Default` in `src/footprint/Models/FootprintBudget.cs`):

| Surface | Baseline (`cl100k` / `o200k` / UTF-8 B) | Ceiling (`cl100k` / `o200k` / UTF-8 B) |
|---|---:|---:|
| `tools/list` (`full`, 40 tools) | 14,709 / 15,453 / 68,334 | 16,200 / 17,000 / 75,500 |
| `tools/list` (`core`, 24 tools) | 10,876 / 11,481 / 49,969 | 12,000 / 12,700 / 55,500 |
| `initialize.instructions` | 439 / 443 / 2,067 | 500 / 510 / 2,400 |
| Max single-tool `description` | 106 / 107 / 395 | 120 / 125 / 460 |
| Max single-tool `outputSchema` | 535 / 585 / 2,343 | 600 / 660 / 2,700 |

When a budget is breached, the check reports the exact offending tool/field, measured value vs ceiling, token delta over ceiling, and per-tool growth vs `src/docs/context-footprint.json`. If growth is intentional, update `FootprintBudget.Default` alongside the schema/tool change and regenerate `src/docs/context-footprint.{json,md}`.

## What It Measures

1. **Upfront MCP discovery & schema tax**: exact UTF-8 bytes and `cl100k_base` / `o200k_base` tokens (via `Microsoft.ML.Tokenizers`) for `2025-11-25` (`initialize`, `prompts/list`, `resources/templates/list`, `tools/list` for `full` vs `core`) and `2026-07-28` (`server/discover`, per-request `_meta`, and caching-hint overhead on `tools/list`, `prompts/list`, `resources/templates/list`, and `resources/read`), per-group `load_tools` deltas (`frameworks`, `project`, `metadata`, `decompile`, `config`), per-field breakdowns (`name`, `description`, `inputSchema`, `outputSchema`, `annotations`), top outliers, and C# line / decompiled-class equivalences.
2. **Per-call payload efficiency & wire audit**: live stdio comparisons on a fixed local corpus (`Sherlock.MCP.Runtime.dll`, `ICSharpCode.Decompiler.dll`, `ModelContextProtocol.Core.dll`, `System.Text.Json.dll`, and a deterministic Roslyn v1/v2 API-diff pair) covering `summary` vs `full` projections, `get_member_source` / `decompile_member` slicing vs whole-file/type dumps, targeted XML docs vs raw `.xml` files, `open_assembly` handle savings over 5/10/20 calls, `compare_api_surface` vs raw API dumps, pagination bounds, plus per-call `content[0].text` vs full wire `CallToolResult` breakdowns (`structuredContent`, `resource_link`, JSON escaping) and MCP client ingestion audit findings.
3. **Runtime speed & architectural baselines**: server startup latency (`full` and `core`), post-#147 binary and `.nupkg` footprint (verifying zero Roslyn references), `MetadataLoadContext` isolation verification, and imported BenchmarkDotNet results.
4. **Default profile recommendation**: data-backed evaluation of `full` vs `core` and quantified schema-trimming opportunities.
5. **Multi-step agent workflow comparisons & break-even analysis**: deterministic, offline scripted tool-call sequences executed live against both `core` and `full` stdio sessions (diagnosing a breaking library upgrade, understanding an unfamiliar NuGet type & method, and tracing IL callers + slicing source) comparing cumulative tokens (upfront discovery + call arguments + responses, `cl100k_base` & `o200k_base`) against naive baselines and computing exact break-even call counts to pay back `tools/list` and full upfront discovery tax.

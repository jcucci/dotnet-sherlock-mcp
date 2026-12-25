# Sherlock.MCP.Footprint

Deterministic, offline C# measurement harness that quantifies Sherlock MCP's upfront context-window footprint (the tax) and per-call payload efficiency (the payoff) against the live stdio MCP server.

## Running

Build in `Release` and run the harness with a single command (no LLM API calls or network access required):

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

## CLI Options

| Option | Description |
|---|---|
| `--out <dir>` | Output directory for `footprint-report.json` and `footprint-report.md` (default: `artifacts/footprint`) |
| `--json <path>` | Explicit output path for the JSON report |
| `--markdown <path>` | Explicit output path for the Markdown report |
| `--benchmarks-dir <dir>` | BenchmarkDotNet results folder (`*-report-brief.json`) to embed (default: `BenchmarkDotNet.Artifacts/results` if present) |
| `--nupkg <path>` | Path to `Sherlock.MCP.Server.*.nupkg` (default: auto-detected under `artifacts/`) |
| `--startup-runs <n>` | Number of server process spawn → `initialize` timing runs per profile (default: `5`) |
| `--deterministic` | Omit wall-clock timestamp so reports are reproducible across runs |

## What It Measures

1. **Upfront MCP discovery & schema tax**: exact UTF-8 bytes and `cl100k_base` / `o200k_base` tokens (via `Microsoft.ML.Tokenizers`) for `initialize`, `prompts/list`, `resources/templates/list`, `tools/list` (`full` vs `core`), per-group `load_tools` deltas (`frameworks`, `project`, `metadata`, `decompile`, `config`), per-field breakdowns (`name`, `description`, `inputSchema`, `outputSchema`, `annotations`), top outliers, and C# line / decompiled-class equivalences.
2. **Per-call payload efficiency**: live stdio comparisons on a fixed local corpus (`Sherlock.MCP.Runtime.dll`, `ICSharpCode.Decompiler.dll`, `ModelContextProtocol.Core.dll`, `System.Text.Json.dll`, and a deterministic Roslyn v1/v2 API-diff pair) covering `summary` vs `full` projections, `get_member_source` / `decompile_member` slicing vs whole-file/type dumps, targeted XML docs vs raw `.xml` files, `open_assembly` handle savings over 5/10/20 calls, `compare_api_surface` vs raw API dumps, and pagination bounds.
3. **Runtime speed & architectural baselines**: server startup latency (`full` and `core`), post-#147 binary and `.nupkg` footprint (verifying zero Roslyn references), `MetadataLoadContext` isolation verification, and imported BenchmarkDotNet results.
4. **Default profile recommendation**: data-backed evaluation of `full` vs `core` and quantified schema-trimming opportunities.

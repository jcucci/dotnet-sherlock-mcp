# Sherlock.MCP.Eval

End-to-end agent evaluation suite comparing an AI coding agent across three controlled arms:

1. **Baseline (`baseline`)**: standard file/grep/shell tools with no Sherlock MCP server (and no web search or external decompiler).
2. **Sherlock (`sherlock-core`)**: `Sherlock.MCP.Server --profile core` (24 core tools + `load_tools` / `invoke_tool` on-demand groups).
3. **Sherlock (`sherlock-full`)**: `Sherlock.MCP.Server --profile full` (all 40 tools exposed upfront).

## Task Corpus (12 Deterministic Tasks)

| Category | ID | Target | Source on Disk? | Core Group |
|---|---|---|---:|---|
| A. Compiled NuGet API | `A1-mcp-v2-api-signatures` | `ModelContextProtocol.Core.dll` 2.1.0 `McpClient` overloads & defaults | no | core |
| A. Compiled NuGet API | `A2-ref-modifiers-bcl-api` | `System.Text.Json.dll` 11.0.1 overload counts, `ref`/`out`, `[IsReadOnly]` | no | core |
| A. Compiled NuGet API | `A3-nuget-extensions-and-impls` | `ModelContextProtocol` 2.1.0 `ContentBlock` / `IClientTransport` / `IMcpServerBuilder` | no | core |
| B. Semantic IL & Modern C# | `B1-il-inbound-callers-async` | Multi-assembly inbound IL callers across `async`/iterator state machines + decoys | no | core |
| B. Semantic IL & Modern C# | `B2-outbound-il-calls-and-fields` | Outbound IL calls & field reads/writes across `await` boundary | no | core |
| B. Semantic IL & Modern C# | `B3-csharp14-extensions-csharp15-unions` | C# 14 extension blocks + C# 15 unions & closed hierarchies | no | core |
| C. Upgrade & Architecture | `C1-api-breaking-change-audit` | Breaking-change audit `Acme.Platform` v1 → v2 (9 breaking changes) | no | core |
| C. Upgrade & Architecture | `C2-restored-package-graph` | Restored direct/transitive NuGet graph from `obj/project.assets.json` | yes | `project` |
| C. Upgrade & Architecture | `C3-framework-archaeology` | Zero-source endpoints, DI registrations, EF Core `DbSet<T>`, MediatR handlers | no | `frameworks` |
| C. Upgrade & Architecture | `C4-targeted-member-source-decompile` | Single-method decompilation of `McpClient.CallToolAsync` internals | no | core |
| D. Local-Source Control | `D1-local-source-symbol-lookup` | Single-file local C# constant/rule lookup (honest negative control) | yes | — |
| D. Local-Source Control | `D2-local-config-and-validation-audit` | Local C# validator + `appsettings.json` audit (honest negative control) | yes | — |

## Running

### 1. Offline Deterministic Verification (CI-Safe, No LLM API Keys)

Verifies all 12 tasks materialize cleanly, runs the real `Sherlock.MCP.Server` (`core` and `full`) and local workspace tools against every task, grades live tool outputs against all deterministic ground-truth assertions, and computes the full break-even analysis from `src/docs/context-footprint.json`:

```bash
dotnet run -c Release --project src/eval -f net10.0 -- \
  --driver verify \
  --deterministic \
  --out artifacts/eval
```

### 2. Live Controlled A/B/C Agent Runs

#### Antigravity CLI (`--driver agy`, uses local `agy` login; supports Gemini Neon, Helium, Carbon, etc.)

```bash
dotnet run -c Release --project src/eval -f net10.0 -- \
  --driver agy \
  --model gemini-4-neon-high \
  --runs 3 \
  --parallel 2 \
  --raw-dir artifacts/eval/raw \
  --out artifacts/eval-agy
```

#### Claude Code CLI (`--driver claude`, uses local Claude login or `ANTHROPIC_API_KEY`)

```bash
dotnet run -c Release --project src/eval -f net10.0 -- \
  --driver claude \
  --model claude-sonnet-4-6 \
  --runs 3 \
  --raw-dir artifacts/eval/raw \
  --json src/docs/agent-evaluation.json \
  --markdown src/docs/agent-evaluation.md
```

#### Direct Anthropic Messages API (`--driver anthropic`, requires `ANTHROPIC_API_KEY`)

```bash
dotnet run -c Release --project src/eval -f net10.0 -- \
  --driver anthropic \
  --model claude-sonnet-4-6 \
  --runs 3 \
  --out artifacts/eval
```

#### Google Gemini API (`--driver gemini`, requires `GEMINI_API_KEY` or `GOOGLE_AI_API_KEY`)

```bash
dotnet run -c Release --project src/eval -f net10.0 -- \
  --driver gemini \
  --model gemini-3.5-flash \
  --runs 3 \
  --parallel 4 \
  --raw-dir artifacts/eval/raw \
  --json src/docs/agent-evaluation.json \
  --markdown src/docs/agent-evaluation.md
```

#### OpenAI-Compatible API (`--driver openai`, requires `OPENAI_API_KEY`)

```bash
dotnet run -c Release --project src/eval -f net10.0 -- \
  --driver openai \
  --model gpt-4.1 \
  --runs 3 \
  --out artifacts/eval
```

## CLI Options

| Option | Description |
|---|---|
| `--driver <name>` | `verify` (default, offline), `agy`, `claude`, `anthropic`, `openai`, or `gemini` |
| `--model <id>` | Model ID (default: `gemini-4-neon-high` for `agy`, `claude-sonnet-4-6` for `claude`/`anthropic`, `gemini-3.5-flash` for `gemini`, `gpt-4.1` for `openai`) |
| `--base-url <url>` | Custom API base URL for OpenAI-compatible or Anthropic proxy endpoints |
| `--arms <csv>` | Subset of arms: `baseline,sherlock-core,sherlock-full` |
| `--tasks <csv>` | Filter by task ID, prefix (e.g. `A1,B1,C3`), or category (`A,B,C,D`) |
| `--runs <n>` | Repetitions per task per arm (default: `1` for `verify`, `3` for live LLM drivers) |
| `--max-turns <n>` | Maximum agent turns per task for API drivers (default: `20`) |
| `--parallel <n>` | Max concurrent runs (`1`–`16`, default: `1`) |
| `--out <dir>` | Output directory for `eval-report.json` and `eval-report.md` (default: `artifacts/eval`) |
| `--json <path>` / `--markdown <path>` | Explicit output paths |
| `--raw-dir <dir>` | Save raw `stream-json` transcripts when using `--driver agy` or `--driver claude` |
| `--footprint-baseline <path>` | Path to `context-footprint.json` (default: `src/docs/context-footprint.json`) |
| `--deterministic` | Omit wall-clock timestamp from generated reports |
| `--list-tasks` | List all 12 tasks and exit |

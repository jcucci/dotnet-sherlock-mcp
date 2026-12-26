# Sherlock MCP Showcase Package (`jcucci.dev/sherlock`)

Ready-to-publish write-up material, before/after walkthroughs, and chart-ready datasets derived directly from the checked-in measurement artifacts ([`src/docs/context-footprint.json`](../context-footprint.json) and [`src/docs/agent-evaluation.json`](../agent-evaluation.json)).

## Contents

- **[`jcucci-dev-sherlock.md`](jcucci-dev-sherlock.md)** — Web-ready article & landing-page content ("The Tax vs. The Payoff") with 5 real-world before/after walkthroughs, honest trade-offs, and chart integration notes.
- **[`data/summary.json`](data/summary.json)** — Single structured JSON payload containing headline KPIs, pre-trim vs post-trim schema metrics, payload savings, 108-run evaluation aggregates, break-even tables, BenchmarkDotNet baselines, and reproducibility metadata. Verified in CI by `ShowcaseDataTests`.
- **Chart-ready CSV tables (`data/*.csv`)**:
  - [`data/upfront-tax.csv`](data/upfront-tax.csv) — Pre-trim vs post-trim upfront tokens and per-field breakdown (`full` vs `core`)
  - [`data/payload-savings.csv`](data/payload-savings.csv) — Per-call payload comparisons across projections, slicing, XML docs, API diff, pagination, and handles
  - [`data/agent-eval-arms.csv`](data/agent-eval-arms.csv) — Overall and per-category (A/B/C/D) A/B/C evaluation metrics
  - [`data/agent-eval-tasks.csv`](data/agent-eval-tasks.csv) — All 12 deterministic tasks × 3 arms
  - [`data/break-even-curve.csv`](data/break-even-curve.csv) — Multi-turn upfront tax accumulation (uncached vs Anthropic 90% vs OpenAI 50% prompt caching)
  - [`data/core-group-crossover.csv`](data/core-group-crossover.csv) — `core` + `load_tools` cumulative token crossover against `full`
  - [`data/runtime-benchmarks.csv`](data/runtime-benchmarks.csv) — All 28 BenchmarkDotNet latency and allocation baselines

For the full technical report, see [`src/docs/performance-and-context.md`](../performance-and-context.md).

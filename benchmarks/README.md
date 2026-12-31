# Benchmarks

Unpacked performance benchmarks for click-to-handler. Nothing in this directory is included in `ClickToHandler.slnx`, packed into NuGet/npm artifacts, or run by `scripts/test-all.sh`.

## What each benchmark measures

- **`ClickToHandler.Benchmarks`** (.NET 10, Release): Measures per-op median, IQR, min–max spread, and thread allocations across backend span recording/serialization (`SqlSummary`, the commands of Npgsql, SqlClient and EF Core, `SpanSerializer`, `MethodIdentity`, `ClickToHandlerExportProcessor`), OTLP ingest (`OtlpReader` protobuf/gzip/JSON), `TraceStore` insert/evict/summary listing, `LiveNotifier` summary batches, `TraceAnalyzer` + `Explainer` (demo 8-span, 2,000-span deep/wide, and 5,000-span deep/wide traces), and `PdbSourceMap` + `/api/source` on a 5,000-line compiled C# file.
  ```bash
  dotnet run --project benchmarks/ClickToHandler.Benchmarks -c Release
  ```
  Pass `--filter <substring>` to run a subset, or `--json` for machine-readable output.

- **`viewer-bench.mjs`** (Node + Vite SSR): Measures viewer tree model operations (`traceBounds`, `rows`, `indexTree`), live summary merging and filtering (500 traces), and React SSR rendering of `ExecutionTree`, `ActivityList`, `ExplainView`, and `Inspector` on demo, 2,000-span, and 5,000-span traces.
  ```bash
  node benchmarks/viewer-bench.mjs
  ```

- **`browser-render-bench.mjs`** (Node + headless Chromium CDP): Serves the built viewer (`src/ClickToHandler.Collector/wwwroot`, built via `scripts/build-viewer.sh`) and measures real browser trace switch-to-paint latency and `window.find()` reachability for 2,000-span wide, 2,000-span deep, and 5,000-span wide traces. Looks for `chrome-headless-shell` via `CHROME_HEADLESS_SHELL`, `PATH`, or common cache directories; set `CHROME_HEADLESS_SHELL` if your binary is elsewhere.
  ```bash
  CHROME_HEADLESS_SHELL=/path/to/chrome-headless-shell node benchmarks/browser-render-bench.mjs
  ```

- **`request-overhead.mjs`** (Node + Docker Postgres + .NET): Measures per-request latency of `samples/MinimalApiSample` (Debug) across interleaved rounds with `ClickToHandler:Enabled=false`, with the collector running, and with the collector stopped. Add `--sync-commit-off` to disable Postgres WAL fsync jitter on `POST /api/orders`.
  ```bash
  node benchmarks/request-overhead.mjs --rounds 7 --warmup 200 --requests 500 --sync-commit-off
  ```

## Measured per-request overhead

Measured on 2026-12-30 on an Apple Silicon Mac (Apple M6, macOS, .NET 10.0.404, Docker PostgreSQL 18) using `node benchmarks/request-overhead.mjs --rounds 7 --warmup 200 --requests 500 --sync-commit-off` (median across 7 interleaved rounds):

| Endpoint | Mode | Median | p95 | Overhead vs baseline |
|---|---|---:|---:|---:|
| `GET /api/products` (1 `SELECT`) | disabled (baseline) | 0.191 ms | 0.281 ms | baseline |
| `GET /api/products` (1 `SELECT`) | collector running | 0.208 ms | 0.299 ms | +0.017 ms (+17.1 us) |
| `GET /api/products` (1 `SELECT`) | collector stopped | 0.199 ms | 0.280 ms | +0.008 ms (+7.6 us) |
| `POST /api/orders` (`SELECT` + `UPDATE` + `INSERT`) | disabled (baseline) | 0.509 ms | 0.685 ms | baseline |
| `POST /api/orders` (`SELECT` + `UPDATE` + `INSERT`) | collector running | 0.538 ms | 0.796 ms | +0.030 ms (+29.7 us) |
| `POST /api/orders` (`SELECT` + `UPDATE` + `INSERT`) | collector stopped | 0.571 ms | 0.808 ms | +0.062 ms (+62.2 us) |

## Measured cost per database command

Measured on 2026-12-31 on the same Mac with `ClickToHandler.Benchmarks`, without a database: only the work of click-to-handler counts.

| Reported by | Time per command | Memory per command |
|---|---:|---:|
| Npgsql | 2.0 us | 1.9 KB |
| SqlClient | 2.0 to 2.3 us | 1.8 KB |
| EF Core (SQLite) | 2.0 to 2.5 us | 1.5 KB |

A real request with five EF Core commands on SQLite took 0.046 to 0.055 ms longer than with `ClickToHandler:Enabled=false` (median, three runs, Debug build, with a small receiver in place of the collector). The script for that measurement is not in this repository.

# Benchmarks

Unpacked performance benchmarks for click-to-handler. Nothing in this directory is included in `ClickToHandler.slnx`, packed into NuGet/npm artifacts, or run by `scripts/test-all.sh`.

## What each benchmark measures

- **`ClickToHandler.Benchmarks`** (.NET 10, Release): Measures per-op median, IQR, min–max spread, and thread allocations across backend span recording/serialization (`SqlSummary`, `SpanSerializer`, `MethodIdentity`, `ClickToHandlerExportProcessor`), OTLP ingest (`OtlpReader` protobuf/gzip/JSON), `TraceStore` insert/evict/summary listing, `LiveNotifier` summary batches, `TraceAnalyzer` + `Explainer` (demo 8-span, 2,000-span deep/wide, and 5,000-span deep/wide traces), and `PdbSourceMap` + `/api/source` on a 5,000-line compiled C# file.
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

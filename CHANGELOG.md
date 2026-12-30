# Changelog

## 0.2.0

click-to-handler links a click in your React app to the ASP.NET Core handler and PostgreSQL queries it ran, then opens the source in your editor.

Install `ClickToHandler` (.NET tool), `ClickToHandler.AspNetCore` (Debug only), and `click-to-handler` (npm) using the [quick start](https://github.com/lotus0000/click-to-handler#quick-start).

New since 0.1.0:
- One-line Vite plugin (`click-to-handler/vite`) and NuGet MSBuild targets instead of manual wiring.
- Automatic timing links for `XMLHttpRequest` and plain Axios alongside `fetch`.
- MCP server (`click-to-handler mcp`) and HTTP text API so coding agents can read recorded clicks.
- The same steps in apps with their own OpenTelemetry tracing, such as Aspire apps, without touching that tracing. The option `WrapperSpansBesideAppTracing` is gone.
- Readable lambda and local-function names, plus a source-first inspector and cleaner tree in the viewer.
- Faster span serialization, trace analysis, and viewer rendering on large traces, with Windows and macOS support.

Renamed from CodeAtlas Live: rename `CodeAtlas.AspNetCore`, `CodeAtlas.Collector` (`codeatlas`), `@codeatlas/web`, `CODEATLAS`, and `AddCodeAtlas()` to `ClickToHandler.AspNetCore`, `ClickToHandler` (`click-to-handler`), `click-to-handler`, `CLICK_TO_HANDLER`, and `AddClickToHandler()`.

## 0.1.0

Initial release (as CodeAtlas Live) with local OTLP collector, trace viewer, ASP.NET Core and React browser tracing, and editor source opening.

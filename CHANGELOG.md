# Changelog

## 0.3.0

Database calls of SQL Server, MySQL and SQLite are recorded, next to those of PostgreSQL. There is nothing to set up.

- SQL Server: the commands of `Microsoft.Data.SqlClient` and `System.Data.SqlClient`.
- MySQL and MariaDB: the commands of `MySqlConnector`.
- SQLite, Oracle, Firebird, `MySql.Data` and other relational databases: the commands that EF Core runs.
- SQL text and parameters stay out, as before. A step shows the operation and the tables.
- The name of a PostgreSQL step no longer gets a wrong word when a parameter is called `@from`.
- [Known limitations](https://github.com/lotus0000/click-to-handler/blob/main/docs/limitations.md#databases) names what some drivers do not report, such as errors in MySqlConnector 2.6.

To update, change the version of `ClickToHandler.AspNetCore` in your `.csproj`. The viewer and the npm package have not changed.

## 0.2.0

click-to-handler links a click in your React app to the ASP.NET Core handler and PostgreSQL queries it ran, then opens the source in your editor.

Install `ClickToHandler` (.NET tool), `ClickToHandler.AspNetCore` (Debug only), and `click-to-handler` (npm) using the [quick start](https://github.com/lotus0000/click-to-handler#quick-start).

New since 0.1.0:
- One-line Vite plugin (`click-to-handler/vite`) and NuGet MSBuild targets instead of manual wiring.
- A failed request opens your file at the line that threw, and every line of your own code in the stack trace can be opened.
- Automatic timing links for `XMLHttpRequest` and plain Axios alongside `fetch`, also for an API on another origin.
- MCP server (`click-to-handler mcp`) and HTTP text API so coding agents can read recorded clicks.
- The same request, endpoint, handler and database steps in apps with their own OpenTelemetry tracing or `ActivitySource`, such as Aspire apps, without touching that tracing. The option `WrapperSpansBesideAppTracing` is gone.
- Readable names for lambdas and local functions, and fewer notes in the viewer.
- Faster span serialization, trace analysis, and viewer rendering on large traces, with Windows and macOS support.

Renamed from CodeAtlas Live: rename `CodeAtlas.AspNetCore`, `CodeAtlas.Collector` (`codeatlas`), `@codeatlas/web`, `CODEATLAS`, and `AddCodeAtlas()` to `ClickToHandler.AspNetCore`, `ClickToHandler` (`click-to-handler`), `click-to-handler`, `CLICK_TO_HANDLER`, and `AddClickToHandler()`.

## 0.1.0

Initial release (as CodeAtlas Live) with local OTLP collector, trace viewer, ASP.NET Core and React browser tracing, and editor source opening.

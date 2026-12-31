# Contributing to click-to-handler

Thank you for helping improve click-to-handler.

## What you need

- .NET 10 SDK (see `global.json`)
- Node 24
- Docker (for the tests with PostgreSQL, SQL Server and MySQL, and for the sample shop)

## Running checks

Run the full automated suite before opening a pull request:

```bash
scripts/test-all.sh
```

This runs the browser package, viewer and sample web tests, the .NET unit and integration tests, the Release isolation check, the packed tool check, the demo startup check and the Playwright end-to-end suite.

## Rules every change must keep

1. **Show only recorded steps.** Never guess or invent unrecorded methods, links or call chains. When something is missing or linked by timing, mark it clearly.
2. **Record nothing private.** Never record SQL text, parameters, connection strings, URL query strings, headers, request or response bodies, client addresses or user inputs.
3. **Keep Release builds clean.** Nothing from click-to-handler may end up in a target app's Release build or production bundle. `scripts/verify-release.sh` checks this on every run.

## Pull requests

Keep pull requests small and focused, with tests for new behavior or bug fixes. Open an issue first if you want to discuss a larger change.

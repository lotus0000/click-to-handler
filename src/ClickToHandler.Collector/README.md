# ClickToHandler

Local OTLP collector and trace viewer (.NET tool) for [click-to-handler](https://github.com/lotus0000/click-to-handler) that shows recorded browser clicks, ASP.NET Core handlers, and database calls, and opens handler source files in your editor.

## Install and run

```bash
dotnet tool install -g ClickToHandler
```

Run it in your app's folder:

```bash
click-to-handler
```

Then open the printed viewer address (`http://127.0.0.1:4318/` by default).

Coding agents can read the same traces ("I clicked Create Order and it failed. Why?"). For Claude Code:

```bash
claude mcp add click-to-handler -- click-to-handler mcp
```

Other clients: <https://github.com/lotus0000/click-to-handler/blob/main/docs/coding-agents.md>

Documentation and source: <https://github.com/lotus0000/click-to-handler>

<!-- mcp-name: io.github.lotus0000/click-to-handler -->

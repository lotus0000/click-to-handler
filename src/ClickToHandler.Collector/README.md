# ClickToHandler

**Click a button in your React app. See the request, the ASP.NET Core handler and the database calls it ran. Open the source in your editor, or ask your coding agent why it failed.**

![A click on "Create Order" in a small shop shows the request, the endpoint, the handler, three database calls and the handler's source. A second click on "Create Order (out of stock)" shows the failing steps, the exception and the line that threw it, with the pointer resting on "Open in VS Code".](https://raw.githubusercontent.com/lotus0000/click-to-handler/main/docs/images/demo.gif)

Local OTLP collector and trace viewer (.NET tool) for [click-to-handler](https://github.com/lotus0000/click-to-handler).

## Install and run

```bash
dotnet tool install -g ClickToHandler
click-to-handler
```

Run it in your app's folder and open the printed viewer address (`http://127.0.0.1:4318/` by default). Without installing, `dnx ClickToHandler --yes` runs it once (.NET 10 SDK).

Coding agents can read the same traces ("My last click failed. Why?"). For Claude Code:

```bash
claude mcp add click-to-handler -- click-to-handler mcp
```

Other clients: <https://github.com/lotus0000/click-to-handler/blob/main/docs/coding-agents.md>

Documentation and source: <https://github.com/lotus0000/click-to-handler>

<!-- mcp-name: io.github.lotus0000/click-to-handler -->

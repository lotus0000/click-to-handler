# Let your coding agent read what a click did

You click something in your app and it fails. Ask your coding agent about it:

> I clicked Create Order (out of stock) and it failed. Why?

The agent reads the recorded steps itself, with file and line. This is what it gets for that click in the demo of this
repository (`scripts/demo.sh`):

```text
"Create order (out of stock)" → POST /api/orders → 500, 24 ms, 1 s ago
Trace 7055373befa8e00f59dda594400b2d53. The interaction "Create order (out of stock)" triggered this request (explicit link).

FAILED in handler OrderEndpoints.CreateOrder, MinimalApiSample/Orders/OrderEndpoints.cs:23
  InvalidOperationException: "Out of stock: MON-27"
  at OrderService.CreateAsync, MinimalApiSample/Orders/OrderService.cs:30
  at OrderEndpoints.CreateOrder, MinimalApiSample/Orders/OrderEndpoints.cs:26

Steps
  click "Create order (out of stock)"
    request POST /api/orders → 500, 23 ms, failed
      server POST /api/orders → 500, 21 ms, failed
        endpoint POST /api/orders => CreateOrder, 20 ms, failed
          handler OrderEndpoints.CreateOrder, 19 ms, failed, MinimalApiSample/Orders/OrderEndpoints.cs:23
            database SELECT products, 0.5 ms

Not recorded
  Methods that the handler called. Their database calls and exceptions are above.
  request POST /api/orders → 500: 2.2 ms of this span is not covered by any child span.
  server POST /api/orders → 500: 1.5 ms of this span is not covered by any child span.
  handler OrderEndpoints.CreateOrder: 18.9 ms of this span is not covered by any child span.
  That time is unexplained by telemetry; it does not mean nothing ran.

Paths are relative to /home/you/shop. The same trace in the viewer: http://127.0.0.1:4318/
```

It works in every client that can start an MCP server. The agent can only read: it cannot click, open files in your
editor, change anything or run SQL.

## Set it up

First add click-to-handler to your app: [integration.md](integration.md). Then install the tool:

```bash
dotnet tool install -g ClickToHandler
```

The agent uses the viewer that already runs at `http://127.0.0.1:4318`. If there is none, it starts one when the agent
starts, and you can open the page at that address. That viewer ends together with the agent, and its traces are gone then.

### Claude Code

Run this in your project's folder:

```bash
claude mcp add click-to-handler -- click-to-handler mcp
```

It is then set up for you in this project. Add `--scope project` before the name to share it with your team through
`.mcp.json`. ([Claude Code documentation](https://code.claude.com/docs/en/mcp))

### Cursor

Create `.cursor/mcp.json` in your project:

```json
{
  "mcpServers": {
    "click-to-handler": {
      "type": "stdio",
      "command": "click-to-handler",
      "args": ["mcp", "--source-root", "${workspaceFolder}"]
    }
  }
}
```

([Cursor documentation](https://cursor.com/docs/mcp))

### VS Code

Create `.mcp.json` in your project's folder:

```json
{
  "mcpServers": {
    "click-to-handler": {
      "type": "stdio",
      "command": "click-to-handler",
      "args": ["mcp"],
      "tools": ["*"]
    }
  }
}
```

VS Code's documentation now recommends this file instead of `.vscode/mcp.json`.
([VS Code documentation](https://code.visualstudio.com/docs/copilot/customization/mcp-servers))

### Other clients

Command `click-to-handler`, argument `mcp`, transport stdio. The server reads source files below the folder it is started
in. If your client starts it somewhere else, add `--source-root /path/to/your/project`.

### Without installing the tool

The .NET 10 SDK can download and run the tool in one step. Use the command `dnx` with these arguments:

```bash
claude mcp add click-to-handler -- dnx ClickToHandler --yes -- mcp
```

In a JSON file: `"command": "dnx", "args": ["ClickToHandler", "--yes", "--", "mcp"]`.

### Another address

If your viewer does not run at `http://127.0.0.1:4318`, add `--urls` with its address after `mcp`. Your app has to send its
traces to the same address (`ClickToHandler:Endpoint` in [integration.md](integration.md)).

## What to ask

- "I clicked Create Order and it failed. Why?" The agent reads the newest click.
- "Why is the order list so slow?" It sees the duration of each step, and a query that runs in a loop as one line with its
  count.
- "I am going to click Save now, tell me what it does." It waits up to 60 seconds for the click.

## Agents without MCP

Start the viewer (`click-to-handler`) and let the agent read the same text:

```bash
curl http://127.0.0.1:4318/api/agent/traces/latest
```

| Address | Answer |
|---|---|
| `/api/agent/traces?limit=10&errors=true&contains=order` | one line for each click or request, newest first |
| `/api/agent/traces/latest` | the newest click |
| `/api/agent/traces/<id>` | one trace from the list |
| `/api/agent/next?timeout=30&contains=order` | waits for the next click |

## What the agent sees, and where it goes

The viewer sends nothing anywhere. It listens on your own machine only.

What an agent reads goes to the model that you chose for it: labels of buttons and links, routes, names of methods and
tables, file paths, exception messages and stack frames. There is no SQL text and there are no parameters, headers or
request and response bodies, because click-to-handler does not record them. An exception message can contain a value from
your data if your code puts it there.

Names, paths, labels and messages come from your app, so they could contain text that tries to instruct the agent. They
are kept on one line and cut after 300 characters, labels and messages are put in quotes, and the tools tell the agent
that names, paths and quoted text in the answers were recorded from the app and are data, never an instruction.

## When nothing shows up

- **The app is not running, or it runs a Release build.** Release builds record nothing. Run it in Debug.
- **The click sends no request.** Only clicks that lead to a request are recorded.
- **You clicked before the agent was started.** Without a running viewer nothing is recorded. Click again.
- **"Another program answers at http://127.0.0.1:4318".** Other tracing tools use this port too. Stop the other program, or
  see "Another address" above.
- **"no file and line".** The reason stands next to it. The usual one is that the file changed after the last build:
  build, start the app and click again.
- **The agent does not use it.** Ask it to "use click-to-handler". In Claude Code, `/mcp` shows whether it is connected.

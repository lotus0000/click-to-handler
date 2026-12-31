# click-to-handler

**Click a button in your React app. See the request, the ASP.NET Core handler and the database calls it ran. Open the source in your editor, or ask your coding agent why it failed.**

![A click on "Create Order" in a small shop shows the request, the endpoint, the handler, three database calls and the handler's source. A second click on "Create Order (out of stock)" shows the failing steps, the exception and the line that threw it, with the pointer resting on "Open in VS Code".](docs/images/demo.gif)

[![CI](https://github.com/lotus0000/click-to-handler/actions/workflows/ci.yml/badge.svg)](https://github.com/lotus0000/click-to-handler/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/ClickToHandler.AspNetCore?label=NuGet)](https://www.nuget.org/packages/ClickToHandler.AspNetCore)
[![npm](https://img.shields.io/npm/v/click-to-handler?label=npm)](https://www.npmjs.com/package/click-to-handler)
[![MIT license](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

English | [繁體中文](README.zh-TW.md)

It is a local development tool. Release builds of your app contain none of it.

## Quick start

You need the .NET 10 SDK or newer, a web project targeting .NET 10 or newer, and a frontend that uses Vite 6 or newer (with Node 20 or newer).

**1. Start the viewer** in the folder of your repository:

```bash
dotnet tool install -g ClickToHandler
click-to-handler
```

Leave the viewer running and use a second terminal for the next steps. Without installing, `dnx ClickToHandler --yes` runs it once (`dnx` comes with the .NET 10 SDK).

**2. Add the package to your web project**, for Debug builds only:

```xml
<ItemGroup>
  <PackageReference Include="ClickToHandler.AspNetCore" Version="0.3.0" Condition="'$(Configuration)' == 'Debug'" />
</ItemGroup>
```

(If your solution keeps versions in `Directory.Packages.props`, put `<PackageVersion Include="ClickToHandler.AspNetCore" Version="0.3.0" />` there and leave `Version` out here.)

Then switch it on in `Program.cs`, before `builder.Build()`:

```csharp
#if CLICK_TO_HANDLER
builder.AddClickToHandler();
#endif
```

**3. Add the plugin to Vite**, in the folder of your frontend:

```bash
npm install -D click-to-handler
```

```ts
// vite.config.ts
import react from '@vitejs/plugin-react'
import { clickToHandler } from 'click-to-handler/vite'
import { defineConfig } from 'vite'

export default defineConfig({
  plugins: [react(), clickToHandler()],
})
```

Now start your app as usual, open <http://127.0.0.1:4318> and click something. If nothing shows up, see [the usage guide](docs/usage.en.md#when-nothing-shows-up).

Does your page call the API on another address, without a Vite proxy? Name that address, so that both sides show as one: `clickToHandler({ propagateTo: ['https://localhost:7042'] })`. The API's CORS policy must allow the `traceparent` header.

<details>
<summary>Or let your coding agent do it</summary>

```text
Add click-to-handler to this project. Follow the quick start in
https://github.com/lotus0000/click-to-handler exactly, and change nothing
else: only the web project file (and Directory.Packages.props if versions
are kept there), Program.cs, the Vite config, and package.json with its lock
file. Then build the project, run its tests, and start the viewer and the
app. Tell me what the viewer shows after one click.
```

</details>

## Let your coding agent read it

```bash
claude mcp add click-to-handler -- click-to-handler mcp
```

Then click something in your app and ask: "My last click failed. Why?" The agent reads the same steps as you, with file and line. [Setup for Cursor, VS Code and others](docs/coding-agents.md)

## Try it with the sample shop

```bash
git clone https://github.com/lotus0000/click-to-handler
cd click-to-handler
node scripts/demo.mjs
```

This needs the .NET 10 SDK, Node 22.12 or newer, and Docker for the shop's PostgreSQL. It prints two addresses: the shop and the viewer.

## What you see

| Step | Where it comes from | Extra code |
|---|---|---|
| The click | the browser | none |
| The request | `fetch` and `XMLHttpRequest`, so Axios too | none |
| The endpoint, with your handler's source | ASP.NET Core, for Minimal APIs and controllers | none |
| The handler alone, without binding and filters | controllers: automatic. Minimal APIs: `.WithClickToHandlerSpan()` | [one call inside `#if`](docs/integration.md#optional-handler-spans-for-minimal-apis) |
| Database calls | PostgreSQL (Npgsql), SQL Server (SqlClient) and MySQL (MySqlConnector), also below EF Core and Dapper. SQLite and others: through EF Core. [Details](docs/integration.md#which-databases) | none |
| Calls to other services | `HttpClient` | none; beside your own OpenTelemetry, `AddHttpClientInstrumentation()` there |
| The exception, and your file at the line that threw it | the stack trace of .NET | none |

**Nothing is guessed.** The viewer shows only what was recorded, and says so where something is missing. One link rests on timing: a request that starts within a second after a click is joined to that click and marked "linked by timing". Use [`trackInteraction`](docs/integration.md) where you need certainty.

## Is it safe to add?

- **Release builds contain none of it.** A test publishes the sample apps in Release and fails if anything of click-to-handler is left. If your Dockerfile runs `dotnet restore` as a separate step, write `dotnet restore -p:Configuration=Release` there; the build warns you if you forget.
- **Nothing leaves your computer.** The viewer listens on 127.0.0.1 only and loads nothing from the internet. If you connect a coding agent, what it reads goes to the model you use.
- **No SQL text, parameters, headers or bodies are recorded.** A database call shows as `UPDATE products`. Exception messages and stack traces are shown.
- **It costs less than 0.1 ms per request** in [our benchmark](benchmarks/README.md). When the viewer is not running, your app works as before.
- **It works beside your own OpenTelemetry**, for example in Aspire apps. Your traces stay as they are. If they include ASP.NET Core requests, your sampler decides which ones you see here too.
- **It is quick to remove.** Undo the three edits, then run `npm uninstall click-to-handler` and `dotnet tool uninstall -g ClickToHandler`. If you connected Claude Code, also `claude mcp remove click-to-handler`.

## What it does not do yet

- SQLite, Oracle and other databases without EF Core. PostgreSQL, SQL Server and MySQL need no EF Core.
- Steps for the services and repositories that your handler calls. Their database calls and exceptions do show.
- Opening files in Visual Studio. VS Code, Cursor, Rider, code-server and other VS Code-based editors (`--editor <command>`) work; for others there is "Copy path:line".
- Apps below .NET 10.

[All known limits](docs/limitations.md)

## Which tool when?

| You want to | Use |
|---|---|
| open the React component behind an element | [click-to-component](https://github.com/ericclemmons/click-to-component), [LocatorJS](https://github.com/infi-pc/locatorjs) |
| follow requests through many services | [Aspire dashboard](https://aspire.dev/dashboard/standalone/), [Jaeger](https://www.jaegertracing.io/) |
| see SQL text and timings on the page itself | [MiniProfiler](https://github.com/MiniProfiler/dotnet) |
| get from a click to the server code it ran | click-to-handler |

## More

[Usage guide](docs/usage.en.md) · [Integration details](docs/integration.md) · [Coding agents](docs/coding-agents.md) · [Prompts](docs/ai-prompts.en.md) · [Contributing](CONTRIBUTING.md) · [MIT license](LICENSE)

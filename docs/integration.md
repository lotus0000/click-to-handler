# Integrating click-to-handler into your app

click-to-handler runs only in Debug builds and, by default, only in Development. Release builds contain none of it
(`scripts/verify-release.sh` proves this on every change).

## Quick start

Requires the .NET 10 SDK or newer, an ASP.NET Core web project targeting .NET 10 or newer, and a frontend that uses Vite 6 or newer (or the manual frontend setup below).

1. Install and start the viewer in your app's folder:

```bash
dotnet tool install -g ClickToHandler
click-to-handler
```

Leave the viewer running and use a second terminal for the next steps. To try it once without installing, run `dnx ClickToHandler --yes` (`dnx` comes with the .NET 10 SDK).

When it starts, it prints two lines: the viewer address (`http://127.0.0.1:4318/` by default) and the source folder (the current directory).

2. Backend: add one Debug-only package reference to your ASP.NET Core `.csproj` and one call in `Program.cs` before `builder.Build()`:

```xml
<ItemGroup>
  <PackageReference Include="ClickToHandler.AspNetCore" Version="0.2.0" Condition="'$(Configuration)' == 'Debug'" />
</ItemGroup>
```

If your solution keeps package versions in `Directory.Packages.props`, put `<PackageVersion Include="ClickToHandler.AspNetCore" Version="0.2.0" />`
there and leave `Version` out of the line above.

```csharp
// after your own service registrations
#if CLICK_TO_HANDLER
builder.AddClickToHandler();
#endif
```

The NuGet package ships MSBuild targets (`buildTransitive/ClickToHandler.AspNetCore.targets`) that automatically define
`CLICK_TO_HANDLER` in Debug (or when `ClickToHandlerEnabled` is `true`) and add `global using ClickToHandler.AspNetCore;`
when `ImplicitUsings` is enabled. If your project disables `ImplicitUsings`, also add `#if CLICK_TO_HANDLER` /
`using ClickToHandler.AspNetCore;` / `#endif`.

3. Frontend (Vite): in its folder, install the package and add the plugin in `vite.config.ts`:

```bash
npm install -D click-to-handler
```

```ts
import react from '@vitejs/plugin-react'
import { clickToHandler } from 'click-to-handler/vite'
import { defineConfig } from 'vite'

export default defineConfig({
  plugins: [react(), clickToHandler()],
})
```

Start your backend and Vite dev server as usual, open <http://127.0.0.1:4318>, and click in your app.

If the page calls the API on another origin, without a Vite proxy, see [An API on another origin](#an-api-on-another-origin).

---

## Backend details

### Dockerfiles and `--no-restore`

If your Dockerfile runs `dotnet restore` followed by `dotnet publish -c Release --no-restore`, `dotnet restore` runs in
Debug by default and restores `ClickToHandler.AspNetCore`. In that case, `ClickToHandler.AspNetCore.targets` does not
define `CLICK_TO_HANDLER`, strips the compile reference so no tracing code is compiled into your assembly, and prints
build warning **`CTH001`** telling you to fix the restore step:

```dockerfile
RUN dotnet restore -p:Configuration=Release
RUN dotnet publish -c Release --no-restore -o /app/publish
```

With `-p:Configuration=Release`, the publish output contains no click-to-handler files and no warning is emitted.

To opt in outside Debug (for example a custom `Local` configuration), set `<ClickToHandlerEnabled>true</ClickToHandlerEnabled>`.

### Optional: handler spans for Minimal APIs

Controllers get an action span automatically. Minimal APIs get an endpoint span automatically (which already carries the
handler's method name and source location); for an extra span around the handler body itself, add one line after the
endpoint's own filters:

```csharp
group.MapPost("/", Create).WithValidation<ProductRequest>()
#if CLICK_TO_HANDLER
    .WithClickToHandlerSpan()
#endif
    .RequirePermission(ProductPermissions.Create);
```

This does not change what your endpoints answer, with one exception for error pages in
[Known limitations](limitations.md).

### What you get

| Span | Code change | Evidence |
|---|---|---|
| `POST /api/products/` (server) | none | executed |
| `endpoint …` (binding + filters + handler + result) | none | executed; its method is *routing metadata* |
| `action Controller.Method` | none | executed |
| `handler Type.Method` | the optional line above | executed |
| `SELECT products` ([which databases](#which-databases)) | none | executed |
| `GET https://…` (HttpClient) | none; beside your own OpenTelemetry tracing, `AddHttpClientInstrumentation()` there | executed |

### Which databases

| Database | Recorded |
|---|---|
| PostgreSQL | every command of `Npgsql`, also below EF Core and Dapper |
| SQL Server | every command of `Microsoft.Data.SqlClient` and `System.Data.SqlClient` in a request, also below EF Core and Dapper |
| MySQL, MariaDB | every command of `MySqlConnector`, also below EF Core and Dapper |
| SQLite, Oracle, Firebird, `MySql.Data` and other relational databases | the commands that EF Core runs in a request |

There is nothing to set up. One command is one step. [Known limitations](limitations.md#databases) names what a driver
does not report.

### Options

| Option | Default | Config key |
|---|---|---|
| `Endpoint` | `http://127.0.0.1:4318/v1/traces` (a URL without a path uses `/v1/traces` below it) | `ClickToHandler:Endpoint` |
| `EnableOutsideDevelopment` | `false` | `ClickToHandler:Enabled` (`true` turns it on anywhere, `false` turns it off even in Development) |
| `ServiceName` | application name | none |
| `KeepDbStatements` | `false` (SQL replaced by "operation + tables") | none |
| `QueueCapacity` / `ExportTimeout` | 2048 / 2 s | none |

### Invalid settings

Settings never stop your app:

| Setting | When invalid |
|---|---|
| `ClickToHandler:Enabled` not `true`/`false` | ignored (warning); the Development default applies |
| `Endpoint` not an absolute `http(s)` URL | click-to-handler disables itself (warning); the app runs normally |
| `QueueCapacity` < 1, `ExportTimeout` <= 0 | replaced by 2048 / 2 s (warning) |
| `AddClickToHandler()` called more than once | only the first call counts (warning); no duplicate spans |

Warnings are logged once at start-up under the `click-to-handler` prefix.

### If your app already uses OpenTelemetry tracing

There is nothing to set up. You see the same steps as in any other app, and your own tracing stays as it is: its sampling,
exporters, processors and callbacks are not touched, your app sends the same `traceparent`, and the steps of
click-to-handler never appear in it. This includes every app made from an Aspire template, a provider that you build by
hand, and an app that registers its own `ActivitySource`.

- **If your tracing includes ASP.NET Core requests, your sampler decides which ones you see.** A line at start-up and
  **Explain -> Visibility** in the viewer say so. To see every request, sample everything in Development, for example with
  `AlwaysOnSampler`.
- **If your tracing leaves them out, you see all of them.** click-to-handler then records them for itself. It needs the log
  category `Microsoft.AspNetCore.Hosting.Diagnostics` for that. If that is switched off, the viewer stays empty, and a
  warning at start-up tells you to add `AddAspNetCoreInstrumentation()`.
- **Database calls are shown even if you do not trace them.** click-to-handler then records them for itself, except the
  opening of a connection. If you do trace `Npgsql` or `MySqlConnector`, your sampler decides about its calls too.
- **Calls to other services are shown if your app traces them**, with `AddHttpClientInstrumentation()`. The Aspire templates
  include it.

[Known limitations](limitations.md) names three rare side effects.

### Privacy

Never sent: SQL text and parameters (SQL becomes "operation + tables"; if the text cannot be read reliably, only the
operation), connection strings, database user names, URL query strings, request/response bodies, header values
(including `user_agent.original` and any `http.*.header.*` tags), client addresses, `enduser.*` tags and method
arguments. Sent: exception messages and stack traces (Development only). If your own instrumentation adds other tags
to request activities (for example through an enrichment callback), those tags are sent too.

### If the collector is not running

Nothing happens to your app: spans go to a bounded background queue and are dropped when it is full.

### Known behavior in Development

The framework's developer exception page handles exceptions inside the pipeline, so a failing request's server span is
an error with status 500, and the exception itself is recorded on the endpoint, action or handler span.

---

## Frontend details (`click-to-handler`)

### Vite plugin options

`clickToHandler(options)` runs only in the Vite dev server (never in production builds, `vite preview`, or Vitest). It
loads and starts the browser runtime before your app's code, pre-bundles `click-to-handler/runtime` to avoid a first-load
reload, forwards **only** `POST <base>click-to-handler/v1/traces` to the collector (keeping the collector's session and
open-file endpoints unreachable from your app's origin), respects Vite's `base`, and stays quiet when no collector is
running (printing one line the first time).

| Option | Default | Purpose |
|---|---|---|
| `collector` | `CLICK_TO_HANDLER_COLLECTOR` or `http://127.0.0.1:4318` | Collector base URL. |
| `serviceName` | `name` in your app's `package.json` (or `web`) | Service name attached to browser spans. |
| `windowMs` | `1000` | How long after a click (ms) a request is still joined to it. |
| `textLabels` | `true` | Use button/link text as interaction labels. |
| `propagateTo` | `[]` | URL prefixes on other origins that get a `traceparent` header, so that the API's steps join the click. |

`samples/MinimalApiSample.Web/vite.config.ts` shows the plugin working behind a path proxy (`DEV_PUBLIC_URL`).

### Manual setup (without Vite)

If you do not use Vite, load the runtime in development only so production builds contain none of it:

```ts
if (import.meta.env.DEV)
  void import('click-to-handler/runtime').then(m =>
    m.initClickToHandler({ collectorUrl: `${import.meta.env.BASE_URL}click-to-handler/v1/traces`, serviceName: 'my-app-web' }))
```

Forward **only** `<base>click-to-handler/v1/traces` from your dev server to `http://127.0.0.1:4318/v1/traces`, so the
browser never talks to another origin and pages cannot reach the collector's other endpoints (the session token, opening
files).

### Linking requests to a click

A `fetch` or `XMLHttpRequest` that starts shortly after a click is linked by timing with no code at all, and this
includes a plain Axios instance. The viewer marks such a link "linked by timing". Labels come from markup
(`data-click-to-handler`, `aria-label`, button text), never from what a user typed.

`trackInteraction` with `ix.fetch` or `ix.axiosConfig()` makes the link exact, for example when two clicks follow each
other quickly or requests run across multiple awaits. `instrumentAxios(api)` is only needed when you use
`ix.axiosConfig()`:

```ts
import { trackInteraction, instrumentAxios } from 'click-to-handler'

// Explicit fetch: every request made through ix belongs to "Create order", across any number of awaits.
await trackInteraction('Create order', async ix => {
  await ix.fetch('/api/orders', { method: 'POST', body })
})

// Explicit Axios: instrument the instance once and pass ix.axiosConfig() on requests that need an exact link.
// The type-only import lets TypeScript accept ix.axiosConfig() as an Axios config.
import type {} from 'click-to-handler/axios'
instrumentAxios(api)
await trackInteraction('Create order', ix => api.post('/orders', body, ix.axiosConfig()))
```

`samples/MinimalApiSample.Web` shows all three styles.

### An API on another origin

With a Vite proxy there is nothing to do. Without one, the browser may only add a header if the API allows it, so
click-to-handler leaves such a request exactly as it is. You then see two entries: the click with its request, and the
API's steps. This is limited to addresses on your own computer; requests to other servers, such as maps or analytics,
are not recorded.

To see both as one, name the API's address, and allow the header in its CORS policy (`AllowAnyHeader()` includes it):

```ts
clickToHandler({ propagateTo: ['https://localhost:7042'] })
```

```csharp
policy.WithOrigins("http://localhost:5173").WithHeaders("content-type", "traceparent")
```

---

## The collector (`click-to-handler`)

Run `click-to-handler` inside your app's folder with no options, or pass flags as needed (for coding agent MCP mode, see [coding-agents.md](coding-agents.md)):

| Flag | Default | Purpose |
|---|---|---|
| `--urls` | `http://127.0.0.1:4318` | Where it listens; loopback only (it refuses anything else). |
| `--source-root` | current folder | Folders whose source may be shown and opened (comma-separated). |
| `--public-url` | none | The address your browser uses when the collector sits behind a path proxy, e.g. `https://code.example.com/absproxy/4318/`. |
| `--allowed-origin` | `http://localhost:5173,http://127.0.0.1:5173` | Origins whose browser spans may be sent directly (not needed with the Vite plugin or dev-server proxy). |
| `--editor` | `auto` | `auto` (first of `code-server`, `code`, `cursor`, `rider` found on `PATH`), `code-server`, `vscode`, `cursor`, `rider`, `none`, or the command name of another VS Code-based editor on `PATH` (such as `codium`). |
| `--editor-command` | found on `PATH` | Full path or command name of the editor launcher. When `--editor` is `auto`, the kind is inferred from the command name (`code` -> `vscode`, `rider*` -> `rider`, otherwise the command's file stem). |
| `-h`, `--help` | none | Show usage and exit. |
| `--version` | none | Print the version and exit. |

- **Port already in use:** if port 4318 is taken (for example by another viewer started by a coding agent, or another OpenTelemetry collector), `click-to-handler`
  exits with code 2, says whether it is another viewer, and tells you to pass `--urls http://127.0.0.1:<port>`. Set `ClickToHandler:Endpoint` on the
  backend and `CLICK_TO_HANDLER_COLLECTOR` (or `collector` in `clickToHandler(...)`) on the frontend to match.
- **Per-user .NET install** (`~/.dotnet`): the `click-to-handler` tool needs `DOTNET_ROOT=$HOME/.dotnet` to find the runtime.
- **Windows:** `.cmd` / `.bat` launchers run through `cmd.exe`, so click-to-handler refuses to launch them when a source
  path contains `& | < > ^ % " !` or a line break and tells you to copy the path instead. Prefer `.exe` launchers with
  `--editor-command` (e.g. `Code.exe`, `rider64.exe`) if your workspace paths contain those characters. Source-root
  matching is case-insensitive on Windows and case-sensitive on Linux and macOS (see [limitations.md](limitations.md)).
- **"Open in …"** launches the detected (or `--editor`-selected) editor on the collector's machine (`rider` receives `--line line file`; `code-server`, `vscode`, `cursor`, and any other VS Code-based command receive `-r -g file:line`). When using `code-server`, start the collector
  from a code-server terminal so it reaches your code-server window.

### Using local or GitHub Release packages instead of nuget.org / npmjs.com

Download the `.nupkg` and `.tgz` files of a [release](https://github.com/lotus0000/click-to-handler/releases) into one
folder, or make them yourself: `scripts/pack-local.sh` in this repository writes them to `artifacts/nuget` and
`artifacts/npm`. Then use that folder instead of the registries:

```bash
# the viewer
dotnet tool install -g ClickToHandler --add-source /path/to/the/nupkg-files

# the backend package: NuGet looks into this folder too from now on
dotnet nuget add source /path/to/the/nupkg-files --name click-to-handler-local

# in the folder of your frontend
npm install -D /path/to/the/click-to-handler-0.2.0.tgz
```

The line in your `.csproj` stays as in the quick start. `dotnet nuget remove source click-to-handler-local` undoes the second step.

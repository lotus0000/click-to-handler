# Integrating click-to-handler into your app

click-to-handler runs only in Debug builds and, by default, only in Development. Release builds contain none of it
(`scripts/verify-release.sh` proves this on every change).

## Quick start (3 commands, 2 lines)

1. Install the collector and viewer tool once:

```bash
dotnet tool install -g ClickToHandler
```

2. Backend — add one Debug-only package reference to your ASP.NET Core `.csproj` and one call in `Program.cs`:

```xml
<PackageReference Include="ClickToHandler.AspNetCore" Version="0.2.0" Condition="'$(Configuration)' == 'Debug'" />
```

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

3. Frontend (Vite) — install the package and add the plugin in `vite.config.ts`:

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

4. Start the collector in your app's folder:

```bash
click-to-handler
```

It prints two lines — the viewer address (`http://127.0.0.1:4318/` by default) and the source folder (the current
directory). Start your backend and Vite dev server as usual, click in your app, and watch the viewer.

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

### What you get

| Span | Code change | Evidence |
|---|---|---|
| `POST /api/products/` (server) | none | executed |
| `endpoint …` (binding + filters + handler + result) | none | executed; its method is *routing metadata* |
| `action Controller.Method` | none | executed |
| `handler Type.Method` | the optional line above | executed |
| `SELECT products` (Npgsql) | none | executed |
| `GET https://…` (HttpClient) | none | executed |

### Options

| Option | Default | Config key |
|---|---|---|
| `Endpoint` | `http://127.0.0.1:4318/v1/traces` (a URL without a path uses `/v1/traces` below it) | `ClickToHandler:Endpoint` |
| `EnableOutsideDevelopment` | `false` | `ClickToHandler:Enabled` (`true` turns it on anywhere, `false` turns it off even in Development) |
| `ServiceName` | application name | — |
| `KeepDbStatements` | `false` (SQL replaced by "operation + tables") | — |
| `WrapperSpansBesideAppTracing` | `false` | — |
| `QueueCapacity` / `ExportTimeout` | 2048 / 2 s | — |

### Invalid settings

Settings never stop your app:

| Setting | When invalid |
|---|---|
| `ClickToHandler:Enabled` not `true`/`false` | ignored (warning); the Development default applies |
| `Endpoint` not an absolute `http(s)` URL | click-to-handler disables itself (warning); the app runs normally |
| `QueueCapacity` < 1, `ExportTimeout` ≤ 0 | replaced by 2048 / 2 s (warning) |
| `AddClickToHandler()` called more than once | only the first call counts (warning); no duplicate spans |

Warnings are logged once at start-up under the `click-to-handler` prefix.

### If your app already uses OpenTelemetry tracing

click-to-handler is then a pure observer: it follows **your** sampling. It shows only the requests your sampler records, and
never changes your sampler's decisions, exporters, enrichment callbacks, processors, the activities they see, or the
`traceparent` sent downstream. Its own export traffic never shows up in your traces or HTTP client metrics.
A warning at start-up says so, and the viewer shows a banner. To see every request in Development, sample everything
there (for example `AlwaysOnSampler` in `appsettings.Development.json`-driven configuration).

Endpoint/action/handler spans would become parents your own tool never receives, so they are **off** in that case.
`WrapperSpansBesideAppTracing = true` turns them on (inside sampled requests only) and accepts those broken parent
links in your own tool. You always get server, database and HttpClient spans.

### Privacy

Never sent: SQL text and parameters (SQL becomes "operation + tables"; if the text cannot be read reliably, only the
operation), connection strings, URL query strings, request/response bodies, header values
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
| `serviceName` | `name` in your app's `package.json` | Service name attached to browser spans. |
| `windowMs` | `1000` | Timing window (ms) for heuristic click correlation. |
| `textLabels` | `true` | Use button/link text as interaction labels. |
| `propagateTo` | `[]` | Cross-origin URL prefixes allowed to receive `traceparent`. |

`samples/MinimalApiSample.Web/vite.config.ts` shows the plugin working behind a path proxy (`DEV_PUBLIC_URL`).

### Manual setup (without Vite)

If you do not use Vite, load the runtime in development only — production builds then contain none of it:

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
includes a plain Axios instance. The viewer marks timing-based links as "heuristic". Labels come from markup
(`data-click-to-handler`, `aria-label`, button text), never from what a user typed. Cross-origin requests get a
`traceparent` only when allowed with `propagateTo`.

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

---

## The collector (`click-to-handler`)

Run `click-to-handler` inside your app's folder with no options, or pass flags as needed:

| Flag | Default | Purpose |
|---|---|---|
| `--urls` | `http://127.0.0.1:4318` | Where it listens; loopback only (it refuses anything else). |
| `--source-root` | current folder | Folders whose source may be shown and opened (comma-separated). |
| `--public-url` | — | The address your browser uses when the collector sits behind a path proxy, e.g. `https://code.example.com/absproxy/4318/`. |
| `--allowed-origin` | `http://localhost:5173,http://127.0.0.1:5173` | Origins whose browser spans may be sent directly (not needed with the Vite plugin or dev-server proxy). |
| `--editor` | `auto` | `auto` (first of `code-server`, `code`, `cursor`, `rider` found on `PATH`), `code-server`, `vscode`, `cursor`, `rider` or `none`. |
| `--editor-command` | found on `PATH` | Full path to the editor's command-line launcher. When `--editor` is `auto`, the kind is inferred from the command name. |
| `-h`, `--help` | — | Show usage and exit. |
| `--version` | — | Print the version and exit. |

- **Port already in use:** if port 4318 is taken (for example by another OpenTelemetry collector), `click-to-handler`
  exits with code 2 and prints a message showing `--urls http://127.0.0.1:<port>`. Set `ClickToHandler:Endpoint` on the
  backend and `CLICK_TO_HANDLER_COLLECTOR` (or `collector` in `clickToHandler(...)`) on the frontend to match.
- **Per-user .NET install** (`~/.dotnet`): the `click-to-handler` tool needs `DOTNET_ROOT=$HOME/.dotnet` to find the runtime.
- **Windows:** `.cmd` / `.bat` launchers run through `cmd.exe`, so click-to-handler refuses to launch them when a source
  path contains `& | < > ^ % " !` or a line break and tells you to copy the path instead. Prefer `.exe` launchers with
  `--editor-command` (e.g. `Code.exe`, `rider64.exe`) if your workspace paths contain those characters. Source-root
  matching is case-insensitive on Windows and case-sensitive on Linux and macOS (see [limitations.md](limitations.md)).
- **"Open in …"** launches the detected (or `--editor`-selected) editor on the collector's machine (`code-server` / `code`
  / `cursor` with `-r -g file:line`, or `rider` with `--line line file`). When using `code-server`, start the collector
  from a code-server terminal so it reaches your code-server window.

### Using local or GitHub Release packages instead of nuget.org / npmjs.com

If you prefer offline packages or a local checkout:

```bash
# in the click-to-handler repo
scripts/pack-local.sh
```

Add `artifacts/nuget` to your `nuget.config`, install the tool with `--add-source /path/to/click-to-handler/artifacts/nuget`,
and install the frontend tarball with `npm install -D /path/to/click-to-handler/artifacts/npm/click-to-handler-<version>.tgz`.

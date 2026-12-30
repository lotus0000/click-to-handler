# Integrating click-to-handler into an ASP.NET Core app

click-to-handler runs only in Debug builds and, by default, only in Development. Release builds contain none of it
(`scripts/verify-release.sh` proves this on every change).

## 1. Make the packages available

```bash
# in the click-to-handler repo
scripts/pack-local.sh
```

Add a `nuget.config` next to your solution (or extend yours):

```xml
<configuration>
  <packageSources>
    <add key="click-to-handler-local" value="/path/to/click-to-handler/artifacts/nuget" />
  </packageSources>
</configuration>
```

## 2. Reference it in Debug only

```xml
<ItemGroup Condition="'$(Configuration)' == 'Debug'">
  <PackageReference Include="ClickToHandler.AspNetCore" Version="0.2.0" />
</ItemGroup>
<PropertyGroup Condition="'$(Configuration)' == 'Debug'">
  <DefineConstants>$(DefineConstants);CLICK_TO_HANDLER</DefineConstants>
</PropertyGroup>
```

## 3. Turn it on

```csharp
#if CLICK_TO_HANDLER
using ClickToHandler.AspNetCore;
#endif

// after your own service registrations
#if CLICK_TO_HANDLER
builder.AddClickToHandler();
#endif
```

## 4. Optional: handler spans for Minimal APIs

Controllers get an action span automatically. Minimal APIs get an endpoint span automatically; for a span around the
handler itself add one line after the endpoint's own filters:

```csharp
group.MapPost("/", Create).WithValidation<ProductRequest>()
#if CLICK_TO_HANDLER
    .WithClickToHandlerSpan()
#endif
    .RequirePermission(ProductPermissions.Create);
```

## What you get

| Span | Code change | Evidence |
|---|---|---|
| `POST /api/products/` (server) | none | executed |
| `endpoint …` (binding + filters + handler + result) | none | executed; its method is *routing metadata* |
| `action Controller.Method` | none | executed |
| `handler Type.Method` | the optional line above | executed |
| `SELECT products` (Npgsql) | none | executed |
| `GET https://…` (HttpClient) | none | executed |

## Options

| Option | Default | Config key |
|---|---|---|
| `Endpoint` | `http://127.0.0.1:4318/v1/traces` (a URL without a path uses `/v1/traces` below it) | `ClickToHandler:Endpoint` |
| `EnableOutsideDevelopment` | `false` | `ClickToHandler:Enabled` (`true` turns it on anywhere, `false` turns it off even in Development) |
| `ServiceName` | application name | — |
| `KeepDbStatements` | `false` (SQL replaced by "operation + tables") | — |
| `WrapperSpansBesideAppTracing` | `false` | — |
| `QueueCapacity` / `ExportTimeout` | 2048 / 2 s | — |

## Invalid settings

Settings never stop your app:

| Setting | When invalid |
|---|---|
| `ClickToHandler:Enabled` not `true`/`false` | ignored (warning); the Development default applies |
| `Endpoint` not an absolute `http(s)` URL | click-to-handler disables itself (warning); the app runs normally |
| `QueueCapacity` < 1, `ExportTimeout` ≤ 0 | replaced by 2048 / 2 s (warning) |
| `AddClickToHandler()` called more than once | only the first call counts (warning); no duplicate spans |

Warnings are logged once at start-up under the `click-to-handler` prefix.

## If your app already uses OpenTelemetry tracing

click-to-handler is then a pure observer: it follows **your** sampling. It shows only the requests your sampler records, and
never changes your sampler's decisions, exporters, enrichment callbacks, processors, the activities they see, or the
`traceparent` sent downstream. Its own export traffic never shows up in your traces or HTTP client metrics.
A warning at start-up says so, and the viewer shows a banner. To see every request in Development, sample everything
there (for example `AlwaysOnSampler` in `appsettings.Development.json`-driven configuration).

Endpoint/action/handler spans would become parents your own tool never receives, so they are **off** in that case.
`WrapperSpansBesideAppTracing = true` turns them on (inside sampled requests only) and accepts those broken parent
links in your own tool. You always get server, database and HttpClient spans.

## Privacy

Never sent: SQL text and parameters (SQL becomes "operation + tables"; if the text cannot be read reliably, only the
operation), connection strings, URL query strings, request/response bodies, header values
(including `user_agent.original` and any `http.*.header.*` tags), client addresses, `enduser.*` tags and method
arguments. Sent: exception messages and stack traces (Development only). If your own instrumentation adds other tags
to request activities (for example through an enrichment callback), those tags are sent too.

## If the collector is not running

Nothing happens to your app: spans go to a bounded background queue and are dropped when it is full.

## Known behavior in Development

The framework's developer exception page handles exceptions inside the pipeline, so a failing request's server span is
an error with status 500, and the exception itself is recorded on the endpoint, action or handler span.

## Browser: `click-to-handler`

`scripts/pack-local.sh` writes `artifacts/npm/click-to-handler-0.2.0.tgz`. Add it to your app:

```bash
npm install /path/to/click-to-handler/artifacts/npm/click-to-handler-0.2.0.tgz
```

Load the runtime in development only — production builds then contain none of it:

```ts
if (import.meta.env.DEV)
  void import('click-to-handler/runtime').then(m =>
    m.initClickToHandler({ collectorUrl: `${import.meta.env.BASE_URL}click-to-handler/v1/traces`, serviceName: 'my-app-web' }))
```

and let the dev server forward **only that path** to the collector, so the browser never talks to another origin and
pages cannot reach the collector's other endpoints (the session token, opening files):

```ts
// vite.config.ts
const base = '/' // behind code-server use the path the browser sees, e.g. '/absproxy/5173/'
export default defineConfig({
  base,
  server: {
    // Behind code-server also set allowedHosts: ['code.example.com'] and hmr: { clientPort: 443 }.
    proxy: {
      [`${base}click-to-handler/v1/traces`]: {
        target: 'http://127.0.0.1:4318',
        rewrite: url => url.slice(`${base}click-to-handler`.length),
      },
    },
  },
})
```

The proxy key must include `base`: the runtime posts to `${import.meta.env.BASE_URL}click-to-handler/v1/traces`.
`samples/MinimalApiSample.Web/vite.config.ts` is a complete example that derives `base`, `allowedHosts` and `hmr` from
one `DEV_PUBLIC_URL` setting.

Link requests to a click:

```ts
import { trackInteraction, instrumentAxios } from 'click-to-handler'

// Explicit: every request made through ix belongs to "Create order", across any number of awaits.
await trackInteraction('Create order', async ix => {
  await ix.fetch('/api/orders', { method: 'POST', body })
})

// Axios: instrument the instance once; pass ix.axiosConfig() on the requests that belong to the interaction.
// The type-only import lets TypeScript accept ix.axiosConfig() as an Axios config.
import type {} from 'click-to-handler/axios'
instrumentAxios(api)
await trackInteraction('Create order', ix => api.post('/orders', body, ix.axiosConfig()))
```

Without `trackInteraction`, a request that starts within 1 s of a click or submit is linked to it **by timing**; the
viewer marks those links "heuristic". Labels come from markup (`data-click-to-handler`, `aria-label`, button text), never
from what a user typed. Cross-origin requests get a `traceparent` only when allowed with `propagateTo`.

`samples/MinimalApiSample.Web` shows all three styles.

## The collector

```bash
dotnet run --project src/ClickToHandler.Collector -- --source-root /path/to/your/app
# or: dotnet tool install ClickToHandler --tool-path ~/.click-to-handler --add-source artifacts/nuget && ~/.click-to-handler/click-to-handler --source-root …
```

| Flag | Default | Purpose |
|---|---|---|
| `--urls` | `http://127.0.0.1:4318` | Where it listens; loopback only (it refuses anything else). |
| `--source-root` | current folder | Folders whose source may be shown and opened (comma-separated). |
| `--public-url` | — | The address your browser uses when the collector sits behind a path proxy, e.g. `https://code.example.com/absproxy/4318/`. |
| `--allowed-origin` | `http://localhost:5173,http://127.0.0.1:5173` | Origins whose browser spans may be sent directly (not needed with the dev-server proxy above). |
| `--editor` | `auto` | `auto` (first of `code-server`, `code`, `rider` found on `PATH`), `code-server`, `vscode`, `rider` or `none`. |
| `--editor-command` | found on `PATH` | Full path to the editor's command-line launcher. |

- **Per-user .NET install** (`~/.dotnet`): the `click-to-handler` tool needs `DOTNET_ROOT=$HOME/.dotnet` to find the runtime.
- **Windows:** prefer the editors' `.exe` launchers with `--editor-command` (e.g. `Code.exe`, `rider64.exe`); `.cmd`
  launchers run through `cmd.exe`, which interprets `&` and `%` in file names. Source-root matching is case-sensitive in
  this version (see `docs/limitations.md`).
- **"Open in …"** launches the detected (or `--editor`-selected) editor on the collector's machine (`code-server` / `code`
  with `-r -g file:line`, or `rider` with `--line line file`). When using `code-server`, start the collector from a
  code-server terminal so it reaches your code-server window.

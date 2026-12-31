# click-to-handler usage guide

[繁體中文版本](usage.zh-TW.md)

## Packages and installation

Packages are published to **nuget.org** and **npmjs.com**, and the same `.nupkg` and `.tgz` files are attached to each
GitHub Release on [`lotus0000/click-to-handler`](https://github.com/lotus0000/click-to-handler/releases):

| Package | Registry | Purpose |
| --- | --- | --- |
| `ClickToHandler` | nuget.org (.NET tool) | Local collector and viewer (`click-to-handler`) |
| `ClickToHandler.AspNetCore` | nuget.org | Backend integration for ASP.NET Core (Debug only) |
| `ClickToHandler.Otlp` | nuget.org | Internal OTLP protobuf helper (installed automatically by the other two) |
| `click-to-handler` | npmjs.com | Browser integration and `click-to-handler/vite` dev-server plugin |

Requirements:
- Your ASP.NET Core web project must target **.NET 10 or newer**, built with the .NET 10 SDK (or newer; the `click-to-handler` tool rolls forward across major versions).
- Frontend: Node 20+ and Vite 6+ for the Vite plugin (the sample shop needs Node 22.12 or newer, and Docker for PostgreSQL).
- Installing packages does not start any services automatically.

For offline or pre-release packages from a GitHub Release, download the `.nupkg` and `.tgz` assets with `gh release download`
or build them locally with `scripts/pack-local.sh`.

## Run the demo first

From the click-to-handler repository:

```bash
node scripts/demo.mjs
```

Open the application and viewer URLs printed in the terminal. Click **Create Order**, then inspect the interaction, HTTP
request, endpoint/handler, and database operations in the viewer. Select the handler to inspect its source; **Open in …**
opens the file in your editor. Try the out-of-stock button to inspect a failed request. Press Ctrl+C to stop the demo.

For remote code-server access:

```bash
CLICK_TO_HANDLER_PUBLIC_BASE=https://code.example.com/absproxy scripts/demo.sh
```

Replace the example hostname with your code-server address. Keep authentication enabled; do not expose the collector
publicly.

## Add it to your own app

Your web project must target .NET 10 or newer. See [integration.md](integration.md) for full details and options.

1. Install and start the viewer in your app's folder:

   ```bash
   dotnet tool install -g ClickToHandler
   click-to-handler
   ```

   Leave the viewer running and use a second terminal for the next steps. Without installing, `dnx ClickToHandler --yes`
   runs it once (`dnx` comes with the .NET 10 SDK).

2. Backend: add the Debug-only package to your `.csproj` and call `builder.AddClickToHandler()` in `Program.cs` before `builder.Build()`:

   ```xml
   <ItemGroup>
     <PackageReference Include="ClickToHandler.AspNetCore" Version="0.2.0" Condition="'$(Configuration)' == 'Debug'" />
   </ItemGroup>
   ```

   If your solution keeps versions in `Directory.Packages.props`, put `<PackageVersion Include="ClickToHandler.AspNetCore" Version="0.2.0" />`
   there and leave `Version` out of the line above.

   ```csharp
   #if CLICK_TO_HANDLER
   builder.AddClickToHandler();
   #endif
   ```

3. Frontend (Vite): in its folder, install the package and add `clickToHandler()` to `vite.config.ts`:

   ```bash
   npm install -D click-to-handler
   ```

   ```ts
   import react from '@vitejs/plugin-react'
   import { clickToHandler } from 'click-to-handler/vite'
   import { defineConfig } from 'vite'

   export default defineConfig({ plugins: [react(), clickToHandler()] })
   ```

   Plain `fetch` and `XMLHttpRequest` calls (including a plain Axios instance) are linked to clicks automatically by
   timing; `instrumentAxios` is only needed when you use `trackInteraction` with `ix.axiosConfig()` for an exact link.

4. Start your API and Vite dev server as usual, open the printed viewer URL (`http://127.0.0.1:4318/` by default), and click in your app.

If the tool is already installed, update it with `dotnet tool update -g ClickToHandler`. To let a coding agent read the
same traces through MCP, see [coding-agents.md](coding-agents.md).

## Opening files in your editor

By default (`--editor auto`), the viewer looks on `PATH` for `code-server`, `code` (VS Code), `cursor`, and `rider` in
that order. You can also pass `--editor` with `code-server`, `vscode`, `cursor`, `rider`, `none`, or the command name of
another VS Code-based editor on `PATH` (such as `codium`). Anything other than `rider` is invoked with `-r -g file:line`;
`rider` is invoked with `--line line file`.

## When nothing shows up

- **The build stops with NU1008:** your solution keeps package versions in `Directory.Packages.props`. Add `<PackageVersion Include="ClickToHandler.AspNetCore" Version="0.2.0" />` there and leave `Version` out of the `.csproj` line.
- **The viewer/collector is not running:** the viewer page will not open and the Vite dev server logs one line saying the collector is unreachable. Start `click-to-handler` in your app's folder.
- **The app runs in Release or outside Development:** click-to-handler is compiled out of Release builds and defaults to Development only, so no backend spans appear. Run in Debug with `ASPNETCORE_ENVIRONMENT=Development` (or set `ClickToHandler:Enabled=true` in Debug).
- **Port 4318 is already taken:** `click-to-handler` exits with code 2, and says so if another viewer holds the port. Start it with `--urls http://127.0.0.1:<port>` and set `ClickToHandler:Endpoint` plus `CLICK_TO_HANDLER_COLLECTOR` (or the Vite plugin's `collector` option) to match.
- **The app has its own OpenTelemetry sampler:** a line at start-up and **Explain -> Visibility** in the viewer say so, and only the requests it samples appear. Enable `AlwaysOnSampler` in Development to see every request.
- **A database call is missing:** SQLite, Oracle and other databases are recorded only through EF Core. PostgreSQL, SQL Server and MySQL need no EF Core. See [Which databases](integration.md#which-databases).
- **The request started more than a second after the click:** the request appears under "No interaction" instead of under the click. Raise `windowMs` in `clickToHandler({ windowMs })` or wrap the flow in `trackInteraction`.
- **The page calls the API on another origin:** the click with its request and the API's steps appear as two entries. Proxy the API through Vite, or join them with `clickToHandler({ propagateTo: ['https://localhost:7042'] })`; the API's CORS policy must then allow the `traceparent` header (`AllowAnyHeader()` does). Without `propagateTo`, requests to servers on other computers are not recorded.

## Interpret results and verify integration

Only recorded spans are execution evidence. Routing metadata, links made by timing, and stack traces are not a
complete method execution tree. Unrecorded steps are shown as unknown. This version does not automatically record every
service or repository method called inside a handler.

SQL defaults to operation and table names, but exception messages, stack traces, and custom tags can still contain
sensitive information.

- Run your application's tests and a Release build; if your Dockerfile runs `dotnet restore` before `dotnet publish -c Release --no-restore`, pass `-p:Configuration=Release` to `dotnet restore` to avoid warning `CTH001`.
- Click the actual UI and verify new traces, success/failure status, and opening handler source files.
- Run `scripts/test-all.sh` in the click-to-handler repository for automated checks. See [manual-checks.md](manual-checks.md)
  for manual acceptance.

## Remove it

Undo the three edits (the package line, the `#if CLICK_TO_HANDLER` blocks, the Vite plugin), then:

```bash
npm uninstall click-to-handler
dotnet tool uninstall -g ClickToHandler
```

If you connected a coding agent, remove it there too, for example with `claude mcp remove click-to-handler`.

## Maintain releases

Package versions live in `Directory.Build.props`, `src/web/package.json`, and `src/ClickToHandler.Collector/.mcp/server.json`
(`scripts/check-version.sh` checks that they match). Pushing a `v*` tag triggers `.github/workflows/release.yml`, which
runs CI on Linux and Windows, verifies the tag matches the version, packs the NuGet and npm packages once, publishes via
OIDC trusted publishing when `NUGET_USER` and `NPM_TRUSTED=true` are configured, and creates a GitHub Release with the
packed files attached.

Copy-ready AI instructions are in [ai-prompts.en.md](ai-prompts.en.md).

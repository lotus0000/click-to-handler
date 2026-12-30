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

Requirements: .NET 10 SDK (or .NET 11+; the tool rolls forward across major versions) and Node 20+ (Node 24 recommended;
the sample demo also needs Docker for Postgres). Installing packages does not start any services automatically.

For offline or pre-release packages from a GitHub Release, download the `.nupkg` and `.tgz` assets with `gh release download`
or build them locally with `scripts/pack-local.sh`.

## Run the demo first

From the click-to-handler repository:

```bash
scripts/demo.sh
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

See [integration.md](integration.md) for full details and options. The short setup is three commands and two lines:

1. Install the collector tool once:

   ```bash
   dotnet tool install -g ClickToHandler
   ```

2. Backend — add the Debug-only package to your `.csproj` and call `builder.AddClickToHandler()` in `Program.cs`:

   ```xml
   <PackageReference Include="ClickToHandler.AspNetCore" Version="0.2.0" Condition="'$(Configuration)' == 'Debug'" />
   ```

   ```csharp
   #if CLICK_TO_HANDLER
   builder.AddClickToHandler();
   #endif
   ```

3. Frontend (Vite) — install the package and add `clickToHandler()` to `vite.config.ts`:

   ```bash
   npm install -D click-to-handler
   ```

   ```ts
   import { clickToHandler } from 'click-to-handler/vite'

   export default defineConfig({ plugins: [react(), clickToHandler()] })
   ```

   Plain `fetch` and `XMLHttpRequest` calls (including a plain Axios instance) are linked to clicks automatically by
   timing; `instrumentAxios` is only needed when you use `trackInteraction` with `ix.axiosConfig()` for an exact link.

4. Start the collector from your app's folder:

   ```bash
   click-to-handler
   ```

   Open the printed viewer URL (`http://127.0.0.1:4318/` by default), start your API and Vite dev server, and click in
   your app.

If the tool is already installed, update it with `dotnet tool update -g ClickToHandler`.

## When nothing shows up

- **The viewer/collector is not running:** the viewer page will not open and the Vite dev server logs one line saying the collector is unreachable — start `click-to-handler` in your app's folder.
- **The app runs in Release or outside Development:** click-to-handler is compiled out of Release builds and defaults to Development only, so no backend spans appear — run in Debug with `ASPNETCORE_ENVIRONMENT=Development` (or set `ClickToHandler:Enabled=true` in Debug).
- **Port 4318 is already taken:** `click-to-handler` exits with code 2 and says the port is in use — start it with `--urls http://127.0.0.1:<port>` and set `ClickToHandler:Endpoint` plus `CLICK_TO_HANDLER_COLLECTOR` (or the Vite plugin's `collector` option) to match.
- **The app has its own OpenTelemetry sampler:** the viewer shows a banner and only sampled requests appear — enable `AlwaysOnSampler` in Development to see every request.
- **The request started more than a second after the click:** the request appears under "No interaction" instead of under the click — raise `windowMs` in `clickToHandler({ windowMs })` or wrap the flow in `trackInteraction`.
- **The request goes to another origin:** the browser span and backend span appear as separate traces without a shared link — proxy the API through Vite or allow the origin in `clickToHandler({ propagateTo: ['https://api.example'] })`.

## Interpret results and verify integration

Only recorded spans are execution evidence. Routing metadata, timing-based correlation, and stack traces are not a
complete method execution tree. Unrecorded steps are shown as unknown. This version does not automatically record every
service or repository method called inside a handler.

SQL defaults to operation and table names, but exception messages, stack traces, and custom tags can still contain
sensitive information.

- Run your application's tests and a Release build; if your Dockerfile runs `dotnet restore` before `dotnet publish -c Release --no-restore`, pass `-p:Configuration=Release` to `dotnet restore` to avoid warning `CTH001`.
- Click the actual UI and verify new traces, success/failure status, and opening handler source files.
- Run `scripts/test-all.sh` in the click-to-handler repository for automated checks. See [manual-checks.md](manual-checks.md)
  for manual acceptance.

## Maintain releases

Package versions live in `Directory.Build.props` and `src/web/package.json` (`scripts/check-version.sh` checks that they
match). Pushing a `v*` tag triggers `.github/workflows/release.yml`, which runs CI on Linux and Windows, verifies the
tag matches the version, packs the NuGet and npm packages once, publishes via OIDC trusted publishing when `NUGET_USER`
and `NPM_TRUSTED=true` are configured, and creates a GitHub Release with the packed files attached.

Copy-ready AI instructions are in [ai-prompts.en.md](ai-prompts.en.md).

# Known limitations

What click-to-handler leaves out by design, and the known small problems you might run into.

## By design

- **No spans for services or repositories inside a handler.** Only endpoint, controller action, Minimal API handler, ASP.NET Core, `HttpClient`, and database operations are recorded; inner service methods show up through their database calls and exception stack frames.
- **Minimal APIs need one call for a handler-only span.** Add `.WithClickToHandlerSpan()` to an endpoint or group if you want a span inside binding and filters; otherwise the endpoint span still links to your handler's source as routing metadata.
- **SQLite, Oracle and other databases are recorded only through EF Core.** Their drivers report nothing by themselves, so calls with Dapper or plain ADO.NET are missing. PostgreSQL (`Npgsql`), SQL Server (`Microsoft.Data.SqlClient`, `System.Data.SqlClient`) and MySQL (`MySqlConnector`) need no EF Core; see [Which databases](integration.md#which-databases).
- **Outside an HTTP request, calls to SQL Server, and calls that only EF Core reports, are not recorded.** Background and start-up work shows only its PostgreSQL and `MySqlConnector` calls.
- **.NET 10 and newer only.** Apps targeting .NET 9 and earlier cannot reference `ClickToHandler.AspNetCore`; upgrade the target framework to `net10.0` or newer.
- **If your app's own tracing includes ASP.NET Core requests, only the requests that its sampler records are shown.** Enable `AlwaysOnSampler` in Development to see every request.
- **In an app with its own tracing, outgoing HTTP calls are shown only if the app traces them.** The same goes for opening a database connection and for database calls outside a request, which are shown only if the app traces the database driver (`Npgsql` or `MySqlConnector`).
- **Two rare side effects on your own tracing, only if it does not trace Npgsql or MySqlConnector.** A log line that the driver writes during a query, and an activity that your code starts inside a callback of the driver during a query, carry the id of a step your own tool does not know; add the driver to your tracing and neither happens.
- **Your own observer of SqlClient or EF Core events can receive more of them.** .NET raises an event for every observer as soon as one asks for it. This matters only if you subscribe to these `DiagnosticListener`s yourself and rely on the filter of `Subscribe`; check the event name in `OnNext` too.
- **What your app traces is read once, at start-up.** Tracing or an `ActivityListener` that is added later is not noticed.
- **Exception messages, stack traces, and custom app tags are recorded locally.** SQL text, parameters, connection strings, URL query strings, headers, bodies, client addresses, and `enduser.*` tags are never sent, but exceptions and custom tags you add yourself are; keep click-to-handler in Debug and Development only.
- **Developer exception page catches unhandled exceptions in Development.** The server span gets status 500 without an unhandled flag; open the endpoint, action, or handler span to read the recorded exception.
- **Timing links can attach unrelated requests.** Without `trackInteraction`, any `fetch` or `XMLHttpRequest` (including plain Axios) started within 1 second of a click is joined to that click and marked "linked by timing"; use `trackInteraction` where you need certainty.
- **Interaction labels come from markup, never typed input.** Button or link text is used by default; pass `textLabels: false` to fall back to tag names, or set `data-click-to-handler`.
- **An API on another origin appears as its own entry** until you name its address in [`propagateTo`](integration.md#an-api-on-another-origin). Requests to servers on other computers are not recorded.
- **Background and start-up work has no click.** Operations outside an HTTP request appear as separate traces under "No interaction"; filter the activity list by interaction or route. Work that outlives its request keeps the record of that request in memory until it ends.
- **SignalR hub methods have no step.** ASP.NET Core starts a new trace for each call of one, so the database and HTTP calls in it appear as separate entries under "No interaction".
- **A handler step ends when the handler returns.** For an `IAsyncEnumerable` or server-sent events that is before the rows are read; the database calls for them appear below the endpoint.
- **Apps that wrap `window.fetch` get a hidden `<iframe>` in development.** The browser runtime uses it to obtain a native `fetch` for OTLP exports so your app's wrapper is bypassed; ignore the hidden element (it is excluded from production builds).

## Known small problems

### Setting up

- **`OpenTelemetry >= 1.15.3` is required in Debug.** It is the oldest version without a known vulnerability. Apps on an older version get the newer one in Debug only, and apps that pin an older version directly hit build error `NU1605`; update OpenTelemetry to 1.15.3 or newer.
- **Apps with all logging providers disabled and no tracing start sending `traceparent` on `HttpClient`.** Keeping any logging provider enabled avoids the change, or set `ClickToHandler:Enabled` to `false` when testing without trace headers.
- **An error page that is run again with status 400 is skipped if it has `.WithClickToHandlerSpan()`.** ASP.NET Core cannot tell it from a failed binding. Leave the call off that endpoint; pages for every other status work.
- **Several apps in one process, as in some integration tests, all record each other's database and outgoing HTTP calls.** Requests are recorded only by the app that answers them; set `ClickToHandler:Enabled` to `false` in tests.
- **In manual browser setup (without the Vite plugin), calling `shutdown()` on an older handle after re-initialization stops the newer runtime.** Use the Vite plugin, or reload the page if HMR re-initializes the runtime.

### Databases

- **MySqlConnector 2.6.0 to 2.6.2 does not report that a command failed.** The step looks successful, and the handler above it shows the exception. Version 3 reports only the name of the error, such as `NoSuchTable`; the handler shows the full message.
- **An error that SQL Server sends while rows are read comes after the command has ended.** The step looks successful, and the handler above it shows the exception. This includes a violated key or constraint when EF Core saves changes.
- **A failed `ExecuteScalarAsync` on SQL Server can be missing.** SqlClient does not report the end of such a command when the error or the cancellation comes after the first row. The handler above it shows the exception.
- **A command that is wrapped by a profiler, such as MiniProfiler, can appear twice when it runs through EF Core.** Leave the profiler out in Development.
- **SQL that cannot be read reliably shows only its operation, or just `SQL`.** An example is a backslash directly before a quote in MySQL, whose meaning depends on a server setting. Nothing of the text is shown then.

### Clicking around

- **Clicks on non-interactive elements (such as `<tr onClick>` or `<div onClick>`) neither start nor clear a link by timing.** A request triggered within `windowMs` of an earlier button click attaches to that earlier button; add `data-click-to-handler="..."` to the element or use `trackInteraction`.
- **On a form submit with a submitter button, the form's own `data-click-to-handler`, `name`, and `id` are ignored.** Put `data-click-to-handler` or `aria-label` on the submit button instead.
- **Relative URLs resolve against `location.href`, not `document.baseURI`.** In apps that use `<base href>`, pass absolute paths or configure `propagateTo` against the resolved URLs.

### Reading a trace

- **An exception thrown after a response has started (for example during streaming) still marks the server span with status 500.** Check the exception event and the browser request span for the status the client actually received.
- **A stack trace in the message of an inner exception is read as part of that exception.** Some libraries put the answer of another server there. If it names files in your source folder, they are listed too; the full message is shown with the exception.
- **After restarting the viewer, traces from the previous run stay in the activity list until you refresh.** Reload the viewer tab after restarting `click-to-handler`.
- **The error banner clears only after a successful list reload, and a failed trace load leaves "Loading trace…" visible.** Reload the viewer page to clear the stale state.
- **Switching away from an evicted trace briefly flashes the eviction message.** Wait a moment or click the target trace again.
- **In multi-service traces, "It ran inside …" picks the nearest executed ancestor even across a service boundary.** Check the span's Service field in the inspector before assuming the database call ran in the calling service.
- **The execution tree has no arrow-key navigation, jumps from Explain or Parent do not scroll the row into view, and switching tabs resets collapsed nodes.** Scroll the tree manually or use your browser's find (`Ctrl+F` / `Cmd+F`).

### Opening the source

- **After a hot reload (`dotnet watch`, Visual Studio) a file that you edited is not shown.** Hot reload changes the running app, not the build on disk, so the recorded lines no longer fit the file. Restart the app (Ctrl+R in `dotnet watch`) and repeat the request.
- **On macOS case-insensitive APFS volumes, source-root matching is still case-sensitive.** A casing mismatch between the PDB path and `--source-root` is rejected as outside the roots; pass `--source-root` with the exact on-disk folder casing.
- **Deterministic builds with `PathMap` (such as `/_/…`) are refused as "outside the configured source roots".** Turn off `Deterministic` or `PathMap` in Debug builds so PDBs keep local file paths.
- **On Windows, `.cmd` and `.bat` editor launchers (such as `code.cmd`) are refused when a source path contains `& | < > ^ % " !` or a newline.** Pass an `.exe` launcher with `--editor-command` (for example `Code.exe` or `rider64.exe`), or use "Copy path:line".
- **A file from a class library without a PDB file beside its DLL (for example with an embedded PDB) is checked by its date only.** If you edited it after the last build and then started the app without building, the marked line can be wrong; rebuild, restart the app and repeat the request.
- **The blue executable-line dots in the source gutter have no hover tooltip.** Monaco's hover module is not bundled to keep the viewer small; each dot marks a line with PDB sequence points.

### Running the sample

- **The sample shop needs Docker for PostgreSQL and discards its container on stop (`--rm`).** click-to-handler itself needs no Docker; re-run `node scripts/demo.mjs` when you want a clean sample database.
- **On a cold NuGet cache or slow machine, the first parallel builds can exceed the demo's 3-minute start wait.** Run `node scripts/demo.mjs` a second time once packages are cached.

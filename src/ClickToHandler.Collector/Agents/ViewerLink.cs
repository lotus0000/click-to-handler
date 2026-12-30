using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClickToHandler.Collector.Agents;

/// <summary>What the agent can be told instead of an answer: one sentence that says what to do.</summary>
internal sealed class ViewerProblem(string message) : Exception(message);

/// <summary>
/// The viewer that the MCP server reads: the one that already runs at the address, or else one started in this process.
/// Checked again before each call, because the other viewer may have been closed in the meantime.
/// </summary>
internal sealed class ViewerLink(string[] args) : IAsyncDisposable
{
    private static readonly TimeSpan ProbeTime = TimeSpan.FromSeconds(3);
    // Windows tries for about two seconds before it reports that nothing listens at a port.
    private static readonly TimeSpan ConnectTime = TimeSpan.FromSeconds(10);
    // No proxy: the viewer is on this machine. Any certificate is accepted because ViewerLink only talks to loopback addresses.
    private readonly HttpClient _client = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly SemaphoreSlim _one = new(1, 1);
    private WebApplication? _app;
    private Uri? _started;
    private bool _closed;

    /// <summary>The text at a path below /api/agent/, and whether it is an answer.</summary>
    public async Task<(string Text, bool Found)> ReadAsync(string path, TimeSpan time, CancellationToken cancel)
    {
        var (address, note) = await EnsureAsync(cancel);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(time);
        try
        {
            using var response = await _client.GetAsync(new Uri(address, "api/agent/" + path), limit.Token);
            var text = (await response.Content.ReadAsStringAsync(limit.Token)).TrimEnd();
            if (response.Content.Headers.ContentType?.MediaType != "text/plain")
                throw new ViewerProblem($"The click-to-handler viewer at {address} is too old for coding agents; ask the user to close it and run \"dotnet tool update -g ClickToHandler\".");
            return (text + note, response.IsSuccessStatusCode);
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            throw new ViewerProblem($"The viewer at {address} stopped answering; try again.");
        }
    }

    /// <summary>Makes sure that a viewer answers at the address, and starts one if nothing listens there.</summary>
    public async Task<(Uri Address, string Note)> EnsureAsync(CancellationToken cancel)
    {
        await _one.WaitAsync(cancel);
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _app ??= Create();
            var options = _app.Services.GetRequiredService<CollectorOptions>();
            for (var attempt = 0; ; attempt++)
            {
                var address = _started ?? options.Urls[0];
                // Port 0 means "any free port": there is no address to ask until it has started.
                if (address.Port != 0 && await ProbeAsync(address, cancel) is { } roots) return (address, NoteFor(roots, options.SourceRoots, address));
                // Started before, but it does not answer any more.
                if (_started is not null) await StopAsync();
                _app ??= Create();
                try
                {
                    // Not the caller's token: a call that is cancelled must not leave a half-started viewer behind.
                    await _app.StartAsync(CancellationToken.None);
                    _started = new Uri(_app.Urls.First());
                    return (_started, "");
                }
                catch (Exception e) when (CollectorCli.IsAddressInUse(e))
                {
                    // An app that failed to start cannot start again.
                    await StopAsync();
                    // Another agent's viewer may have been faster: then the second look finds it.
                    if (attempt > 0) throw Taken(address);
                }
            }
        }
        finally { _one.Release(); }
    }

    private WebApplication Create()
    {
        try
        {
            return CollectorApp.Create(args, builder =>
            {
                // stdout belongs to the protocol, and Ctrl+C to the MCP server.
                builder.Logging.ClearProviders();
                builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
                builder.Services.AddSingleton<IHostLifetime, NoLifetime>();
            });
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException)
        {
            throw new ViewerProblem($"The MCP server \"click-to-handler\" has a wrong setting: {e.Message}");
        }
    }

    /// <summary>The source roots of the viewer at the address; null if nothing listens there. Throws if it is another program.</summary>
    public async Task<IReadOnlyList<string>?> ProbeAsync(Uri address, CancellationToken cancel)
    {
        if (!await ListensAsync(address, cancel)) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(ProbeTime);
        try
        {
            using var response = await _client.GetAsync(new Uri(address, "api/info"), limit.Token);
            if (response.IsSuccessStatusCode)
            {
                var info = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(limit.Token));
                if (info.ValueKind == JsonValueKind.Object && info.TryGetProperty("version", out _) && info.TryGetProperty("sourceRoots", out var roots) && roots.ValueKind == JsonValueKind.Array)
                    return [.. roots.EnumerateArray().Select(r => r.ToString())];
            }
        }
        catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.ConnectionError) { return null; }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException || (e is OperationCanceledException && !cancel.IsCancellationRequested)) { }
        throw Taken(address);
    }

    private static async Task<bool> ListensAsync(Uri address, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(ConnectTime);
        using var client = new TcpClient();
        try { await client.ConnectAsync(address.DnsSafeHost, address.Port, limit.Token); }
        catch (SocketException) { return false; }
        // Too busy to take the connection, but there.
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { }
        return true;
    }

    private static ViewerProblem Taken(Uri address) => new(
        $"Another program answers at {address}, so click-to-handler cannot record there; ask the user to stop that program, or to add \"--urls http://127.0.0.1:<port>\" to this MCP server and send the app's traces to the same address.");

    private static string NoteFor(IReadOnlyList<string> theirs, IReadOnlyList<string> ours, Uri address)
    {
        if (theirs.Any(t => ours.Any(o => Inside(t, o) || Inside(o, t)))) return "";
        return $"\nThis viewer reads source files from {string.Join(", ", theirs)}, not from {string.Join(", ", ours)}. If that is another project, ask the user to close the viewer at {address}.";

        static bool Inside(string path, string folder)
        {
            path = Real(path);
            folder = Real(folder);
            return (Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar).StartsWith(
                Path.TrimEndingDirectorySeparator(folder) + (Path.EndsInDirectorySeparator(folder) && Path.TrimEndingDirectorySeparator(folder) == folder ? "" : Path.DirectorySeparatorChar),
                OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }

        static string Real(string path)
        {
            try { return string.IsNullOrEmpty(path) ? path : Source.PdbSourceMap.RealPath(path); }
            catch (Exception) { return path; }
        }
    }

    private async Task StopAsync()
    {
        if (_app is null) return;
        var app = _app;
        (_app, _started) = (null, null);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await app.StopAsync(limit.Token); }
        catch (OperationCanceledException) { }
        await app.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _one.WaitAsync();
        _closed = true;
        try { await StopAsync(); }
        finally { _one.Release(); }
        _client.Dispose();
    }

    private sealed class NoLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ClickToHandler.Collector.Tests.Support;

/// <summary>"click-to-handler mcp" as a real process, spoken to over stdin and stdout like an MCP client does.</summary>
internal sealed class McpProcess : IAsyncDisposable
{
    private readonly ConcurrentQueue<string> _output = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _answers = new();
    private readonly StringBuilder _errors = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly Task _reader;
    private int _id;

    public Process Process { get; }
    public string Errors { get { lock (_errors) return _errors.ToString(); } }

    private McpProcess(Process process)
    {
        Process = process;
        process.ErrorDataReceived += (_, e) => { lock (_errors) _errors.AppendLine(e.Data); };
        process.BeginErrorReadLine();
        _reader = Task.Run(async () =>
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                _output.Enqueue(line);
                try
                {
                    var message = JsonDocument.Parse(line).RootElement;
                    if (message.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && _answers.TryRemove(id.GetInt32(), out var answer)) answer.TrySetResult(message);
                }
                catch (JsonException) { /* AssertOnlyProtocol reports it */ }
            }
        });
    }

    public static McpProcess Start(params string[] args)
    {
        var name = OperatingSystem.IsWindows() ? "ClickToHandler.Collector.exe" : "ClickToHandler.Collector";
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, name))
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = AppContext.BaseDirectory,
        };
        start.ArgumentList.Add("mcp");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return new McpProcess(Process.Start(start)!);
    }

    /// <summary>Starts it and does the handshake.</summary>
    public static async Task<McpProcess> ConnectAsync(params string[] args)
    {
        var mcp = Start(args);
        await mcp.InitializeAsync();
        return mcp;
    }

    public async Task<JsonElement> InitializeAsync()
    {
        var result = await RequestAsync("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "test", version = "1" } });
        await SendAsync(new { jsonrpc = "2.0", method = "notifications/initialized" });
        return result;
    }

    public async Task<JsonElement> RequestAsync(string method, object? parameters = null)
    {
        var id = Interlocked.Increment(ref _id);
        var answer = _answers[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } });
        var message = await answer.Task.WaitAsync(TimeSpan.FromSeconds(45));
        return message.TryGetProperty("result", out var result) ? result : throw new InvalidOperationException(message.ToString());
    }

    public async Task<(string Text, bool IsError)> CallAsync(string tool, object? arguments = null)
    {
        var result = await RequestAsync("tools/call", new { name = tool, arguments = arguments ?? new { } });
        return (result.GetProperty("content")[0].GetProperty("text").GetString()!, result.TryGetProperty("isError", out var error) && error.GetBoolean());
    }

    private async Task SendAsync(object message)
    {
        await _writing.WaitAsync();
        try
        {
            await Process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message));
            await Process.StandardInput.FlushAsync();
        }
        finally { _writing.Release(); }
    }

    /// <summary>Closes stdin after the last message is written, and returns how long the process took to end.</summary>
    public async Task<TimeSpan> CloseAsync()
    {
        await _writing.WaitAsync();
        var watch = Stopwatch.StartNew();
        try { Process.StandardInput.Close(); }
        finally { _writing.Release(); }
        await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        return watch.Elapsed;
    }

    public async Task AssertOnlyProtocolAsync()
    {
        if (!Process.HasExited) await CloseAsync();
        await _reader;
        Assert.NotEmpty(_output);
        foreach (var line in _output)
        {
            var message = JsonDocument.Parse(line).RootElement;
            Assert.Equal("2.0", message.GetProperty("jsonrpc").GetString());
        }
    }

    public static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public static void AssertPortFree(int port)
    {
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
    }

    public async ValueTask DisposeAsync()
    {
        if (!Process.HasExited) Process.Kill(entireProcessTree: true);
        await Process.WaitForExitAsync();
        Process.Dispose();
    }
}

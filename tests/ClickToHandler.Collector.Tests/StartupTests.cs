using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClickToHandler.Collector.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClickToHandler.Collector.Tests;

public class StartupTests
{
    [Theory]
    [InlineData("http://0.0.0.0:4318")]
    [InlineData("http://192.168.1.10:4318")]
    [InlineData("http://example.com:4318")]
    public void Refuses_to_listen_anywhere_but_loopback(string url)
    {
        var error = Assert.Throws<InvalidOperationException>(() => CollectorApp.Create([$"--urls={url}"]));
        Assert.Contains("loopback", error.Message);
    }

    [Theory]
    [InlineData("", "at least one")]
    [InlineData("ftp://127.0.0.1:4318", "http(s)")]
    public void Refuses_empty_or_non_http_urls(string url, string expected)
    {
        var error = Assert.Throws<InvalidOperationException>(() => CollectorApp.Create([$"--urls={url}"]));
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public async Task Answers_info_on_loopback()
    {
        var tempRoot = Path.GetFullPath(Path.GetTempPath());
        await using var host = await CollectorHost.StartAsync($"--source-root={tempRoot}");

        var info = await host.Client.GetFromJsonAsync<JsonElement>("api/info");

        Assert.Equal(CollectorApp.Version, info.GetProperty("version").GetString());
        Assert.Equal([tempRoot], info.GetProperty("sourceRoots").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Rejects_requests_for_other_host_names()
    {
        await using var host = await CollectorHost.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/info");
        request.Headers.Host = "evil.example";

        using var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_public_url_adds_its_host_and_path_base()
    {
        await using var host = await CollectorHost.StartAsync("--public-url=https://code.example/absproxy/4318/");
        using var request = new HttpRequestMessage(HttpMethod.Get, "absproxy/4318/api/info");
        request.Headers.Host = "code.example";

        using var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Serves_the_viewer_folder()
    {
        await using var host = await CollectorHost.StartAsync();

        var html = await host.Client.GetStringAsync("");

        Assert.Contains("click-to-handler", html);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public void Help_flag_prints_usage_and_exits_zero(string flag)
    {
        using var output = new StringWriter();

        var handled = CollectorCli.TryHandleMetaArgs([flag], output, out var exitCode);

        Assert.True(handled);
        Assert.Equal(0, exitCode);
        Assert.Contains("--urls", output.ToString());
        Assert.Contains("--source-root", output.ToString());
        Assert.Contains("https://code.example.com/absproxy/4318/", output.ToString());
    }

    [Fact]
    public void Version_flag_prints_version_and_exits_zero()
    {
        using var output = new StringWriter();

        var handled = CollectorCli.TryHandleMetaArgs(["--version"], output, out var exitCode);

        Assert.True(handled);
        Assert.Equal(0, exitCode);
        Assert.Contains(CollectorApp.Version, output.ToString());
    }

    [Fact]
    public async Task Port_in_use_is_detected_and_formatted_as_a_single_sentence()
    {
        await using var first = await CollectorHost.StartAsync();
        await using var second = CollectorApp.Create([$"--urls={first.BaseUrl}"], b => b.Logging.ClearProviders());

        var error = await Assert.ThrowsAnyAsync<Exception>(() => second.StartAsync());

        Assert.True(CollectorCli.IsAddressInUse(error), $"Expected address-in-use, got: {error}");
        var message = CollectorCli.FormatPortInUseMessage(
            CollectorOptions.From(new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["urls"] = first.BaseUrl })
                .Build(), "/tmp"));
        Assert.Contains("already in use", message);
        Assert.Contains("--urls", message);
        Assert.DoesNotContain('\n', message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Port_in_use_says_whether_another_viewer_has_it(bool viewer)
    {
        var folder = Directory.CreateTempSubdirectory("cth-first-").FullName;
        await using var first = await CollectorHost.StartAsync($"--source-root={folder}");
        using var other = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var address = viewer ? first.BaseUrl : $"http://{other.LocalEndpoint}";
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ClickToHandler.Collector.exe" : "ClickToHandler.Collector"))
        {
            RedirectStandardError = true, ArgumentList = { "--urls", address },
        };
        using var second = System.Diagnostics.Process.Start(start)!;
        var message = await second.StandardError.ReadToEndAsync();
        await second.WaitForExitAsync();
        Directory.Delete(folder);

        Assert.Equal(2, second.ExitCode);
        Assert.StartsWith($"click-to-handler: {address} is already in use", message);
        Assert.Equal(viewer, message.Contains($"another click-to-handler viewer, which reads source files from {folder}"));
        Assert.Single(message.TrimEnd().Split('\n'));
    }

    [Theory]
    [InlineData(new[] { "--port", "5000" }, "--port")]
    [InlineData(new[] { "--port=5000" }, "--port")]
    [InlineData(new[] { "./src" }, "./src")]
    [InlineData(new[] { "-p", "5000" }, "-p")]
    public void Unknown_options_and_stray_words_are_rejected(string[] args, string bad)
    {
        var error = Assert.Throws<InvalidOperationException>(() => CollectorApp.Create(args));

        Assert.Equal($"unknown option '{bad}'. Run click-to-handler --help to see the options.", error.Message);
    }

    [Theory]
    [InlineData("--urls", "http://127.0.0.1:0")]
    [InlineData("--environment=Development")]
    [InlineData("--ClickToHandler:MaxTraces=100")]
    [InlineData("--ClickToHandler:MaxTraces", "100")]
    public void Known_options_and_colon_settings_are_accepted(params string[] args)
    {
        CollectorCli.ValidateOptions(args);
    }

    [Fact]
    public void SplitCommand_separates_a_known_leading_command_from_options()
    {
        var (command, optionArgs) = CollectorCli.SplitCommand(
            ["mcp", "--urls", "http://127.0.0.1:4318"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "mcp" });

        Assert.Equal("mcp", command);
        Assert.Equal(["--urls", "http://127.0.0.1:4318"], optionArgs);
        CollectorCli.ValidateOptions(optionArgs);
    }

    [Fact]
    public async Task Failing_background_service_after_start_leaves_a_log_message()
    {
        var logs = new ConcurrentQueue<(string Category, LogLevel Level, string Message)>();
        var trigger = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var app = CollectorApp.Create(["--urls=http://127.0.0.1:0"], builder =>
        {
            builder.Logging.AddProvider(new CapturingLoggerProvider(logs));
            builder.Services.AddHostedService(_ => new FailingAfterStartService(trigger.Task));
        });

        await app.StartAsync();
        trigger.SetResult();
        await app.WaitForShutdownAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains(logs, entry =>
            entry.Category == "Microsoft.Extensions.Hosting.Internal.Host" &&
            entry.Level >= LogLevel.Error &&
            entry.Message.Contains("boom-after-start", StringComparison.Ordinal));
    }

    private sealed class FailingAfterStartService(Task trigger) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await trigger.WaitAsync(stoppingToken);
            throw new InvalidOperationException("boom-after-start");
        }
    }

    private sealed class CapturingLoggerProvider(ConcurrentQueue<(string Category, LogLevel Level, string Message)> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, logs);
        public void Dispose() { }

        private sealed class CapturingLogger(string category, ConcurrentQueue<(string Category, LogLevel Level, string Message)> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var text = formatter(state, exception);
                if (exception is not null) text += "\n" + exception;
                logs.Enqueue((category, logLevel, text));
            }
        }
    }
}

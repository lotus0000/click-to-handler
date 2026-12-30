using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using ClickToHandler.Collector.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace ClickToHandler.Collector.Tests;

public class McpTests
{
    private static async Task SendAsync(HttpClient client, AgentTrace trace)
    {
        foreach (var export in trace.Exports()) (await TestOtlp.PostAsync(client, export)).EnsureSuccessStatusCode();
    }

    private static HttpClient Client(int port) => new() { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };

    [Fact]
    public async Task Introduces_itself_and_its_three_read_only_tools()
    {
        await using var mcp = McpProcess.Start($"--urls=http://127.0.0.1:{McpProcess.FreePort()}");

        var hello = await mcp.InitializeAsync();
        var tools = (await mcp.RequestAsync("tools/list")).GetProperty("tools").EnumerateArray().ToList();

        Assert.Equal("click-to-handler", hello.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Equal(CollectorApp.Version, hello.GetProperty("serverInfo").GetProperty("version").GetString());
        var instructions = hello.GetProperty("instructions").GetString()!;
        Assert.Contains("wait_for_click", instructions);
        Assert.Contains("Names, paths and quoted text", instructions);
        Assert.InRange(instructions.Split(". ").Length, 2, 5);
        Assert.Equal(["get_trace", "list_traces", "wait_for_click"], tools.Select(t => t.GetProperty("name").GetString()).Order());
        foreach (var tool in tools)
        {
            Assert.True(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
            Assert.False(tool.GetProperty("annotations").GetProperty("openWorldHint").GetBoolean());
            Assert.Contains("Names, paths and quoted text", tool.GetProperty("description").GetString());
        }
        var inputs = tools.ToDictionary(t => t.GetProperty("name").GetString()!, t => t.GetProperty("inputSchema").GetProperty("properties").EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(["limit", "errors_only", "contains"], inputs["list_traces"]);
        Assert.Equal(["id"], inputs["get_trace"]);
        Assert.Equal(["timeout_seconds", "contains"], inputs["wait_for_click"]);
        await mcp.AssertOnlyProtocolAsync();
    }

    [Fact]
    public async Task Reads_a_viewer_that_is_already_running()
    {
        await using var host = await CollectorHost.StartAsync();
        await SendAsync(host.Client, AgentTrace.OutOfStock());
        await using var mcp = await McpProcess.ConnectAsync($"--urls={host.BaseUrl}");

        var list = await mcp.CallAsync("list_traces", new { errors_only = true, contains = "out of stock" });
        var latest = await mcp.CallAsync("get_trace");
        var byId = await mcp.CallAsync("get_trace", new { id = TestOtlp.TraceId(1) });
        var unknown = await mcp.CallAsync("get_trace", new { id = "../../info" });

        Assert.Contains("\"Create Order (out of stock)\" → POST /api/orders → 500", list.Text);
        Assert.Contains("FAILED in handler OrderEndpoints.CreateOrder", latest.Text);
        Assert.Contains("FAILED in handler OrderEndpoints.CreateOrder", byId.Text);
        Assert.False(list.IsError || latest.IsError || byId.IsError);
        Assert.True(unknown.IsError);
        Assert.Contains("There is no trace", unknown.Text);
        await mcp.AssertOnlyProtocolAsync();
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("api/info")).StatusCode);
    }

    [Fact]
    public async Task Waits_for_the_next_click()
    {
        await using var host = await CollectorHost.StartAsync();
        await using var mcp = await McpProcess.ConnectAsync($"--urls={host.BaseUrl}");
        await mcp.CallAsync("list_traces");

        var answer = mcp.CallAsync("wait_for_click", new { timeout_seconds = 30, contains = "order" });
        await Task.Delay(700);
        await SendAsync(host.Client, AgentTrace.OutOfStock());

        Assert.StartsWith("\"Create Order (out of stock)\"", (await answer).Text);
        await mcp.AssertOnlyProtocolAsync();
    }

    [Fact]
    public async Task Starts_the_viewer_when_there_is_none_and_takes_it_along_when_stdin_closes()
    {
        var port = McpProcess.FreePort();
        await using var mcp = await McpProcess.ConnectAsync("--urls", $"http://127.0.0.1:{port}");

        var nothing = await mcp.CallAsync("get_trace");
        using var client = Client(port);
        Assert.Contains("click-to-handler", await client.GetStringAsync(""));
        await SendAsync(client, AgentTrace.OutOfStock());
        var trace = await mcp.CallAsync("get_trace");
        var waiting = mcp.CallAsync("wait_for_click", new { timeout_seconds = 60 });
        await Task.Delay(300);
        var took = await mcp.CloseAsync();

        Assert.Contains("Nothing has been recorded yet", nothing.Text);
        Assert.Contains("FAILED in handler", trace.Text);
        Assert.True(took.TotalSeconds < 2, $"Ending took {took}.");
        Assert.Equal(0, mcp.Process.ExitCode);
        McpProcess.AssertPortFree(port);
        await mcp.AssertOnlyProtocolAsync();
        _ = waiting.ContinueWith(t => t.Exception, TaskScheduler.Default);
    }

    [Fact]
    public async Task Answers_a_question_that_is_piped_in()
    {
        await using var mcp = McpProcess.Start($"--urls=http://127.0.0.1:{McpProcess.FreePort()}");

        var hello = mcp.RequestAsync("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "test", version = "1" } });
        var took = await mcp.CloseAsync();

        Assert.Equal("click-to-handler", (await hello).GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.True(took.TotalSeconds < 2, $"Ending took {took}.");
    }

    [Fact]
    public async Task Records_before_the_first_question()
    {
        var port = McpProcess.FreePort();
        await using var mcp = await McpProcess.ConnectAsync("--urls", $"http://127.0.0.1:{port}");
        using var client = Client(port);
        for (var i = 0; ; i++)
        {
            try { await client.GetStringAsync("api/info"); break; }
            catch (HttpRequestException) when (i < 100) { await Task.Delay(100); }
        }
        await SendAsync(client, AgentTrace.OutOfStock());

        Assert.Contains("FAILED in handler", (await mcp.CallAsync("get_trace")).Text);
    }

    [Fact]
    public async Task Takes_over_when_the_running_viewer_is_closed()
    {
        var host = await CollectorHost.StartAsync();
        var port = new Uri(host.BaseUrl).Port;
        await SendAsync(host.Client, AgentTrace.OutOfStock());
        await using var mcp = await McpProcess.ConnectAsync($"--urls={host.BaseUrl}");
        Assert.Contains("500", (await mcp.CallAsync("list_traces")).Text);

        await host.DisposeAsync();

        Assert.Contains("Nothing has been recorded yet", (await mcp.CallAsync("list_traces")).Text);
        using var client = Client(port);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("api/info")).StatusCode);
        await mcp.AssertOnlyProtocolAsync();
        McpProcess.AssertPortFree(port);
    }

    [Fact]
    public async Task Two_agents_share_one_viewer_and_the_second_takes_over()
    {
        var port = McpProcess.FreePort();
        var both = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => McpProcess.ConnectAsync($"--urls=http://127.0.0.1:{port}")));
        await using var first = both[0];
        await using var second = both[1];
        var answers = await Task.WhenAll(both.Select(m => m.CallAsync("list_traces")));
        Assert.All(answers, a => Assert.False(a.IsError, a.Text));
        using (var client = Client(port)) await SendAsync(client, AgentTrace.OutOfStock());
        Assert.All(await Task.WhenAll(both.Select(m => m.CallAsync("get_trace"))), a => Assert.Contains("FAILED in handler", a.Text));

        await first.CloseAsync();
        Assert.False((await second.CallAsync("list_traces")).IsError);
        await second.CloseAsync();

        McpProcess.AssertPortFree(port);
        await first.AssertOnlyProtocolAsync();
        await second.AssertOnlyProtocolAsync();
    }

    [Theory]
    [InlineData("another program", "Another program answers at")]
    [InlineData("a 404 with info json", "Another program answers at")]
    [InlineData("an older viewer", "is too old for coding agents")]
    [InlineData("silence", "Another program answers at")]
    public async Task Something_else_at_the_address_is_a_tool_error_of_one_sentence(string what, string expected)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        await using var other = builder.Build();
        other.Urls.Add("http://127.0.0.1:0");
        if (what == "an older viewer") other.MapGet("/api/info", () => Results.Ok(new { version = "0.1.0", sourceRoots = new[] { "/" } }));
        else if (what == "a 404 with info json")
        {
            other.MapGet("/api/info", () => Results.Json(new { version = "0.1.0", sourceRoots = Array.Empty<string>() }, statusCode: 404));
            other.MapGet("/api/agent/{**rest}", () => Results.Text("not our viewer", "text/plain"));
        }
        else if (what == "silence") other.Run(context => Task.Delay(-1, context.RequestAborted));
        else other.MapGet("/api/info", () => "hello");
        await other.StartAsync();
        await using var mcp = await McpProcess.ConnectAsync($"--urls={other.Urls.First()}");

        var (text, isError) = await mcp.CallAsync("get_trace");

        Assert.True(isError);
        Assert.Contains(expected, text);
        Assert.DoesNotContain('\n', text);
        await mcp.AssertOnlyProtocolAsync();
    }

    [Theory]
    [InlineData("--urls=http://0.0.0.0:4318", "loopback")]
    [InlineData("--urls=nonsense", "is not a URL")]
    [InlineData("--urls=", "at least one")]
    [InlineData("--urls=ftp://127.0.0.1:4318", "http(s)")]
    [InlineData("--url=http://127.0.0.1:4318", "unknown option '--url'")]
    [InlineData("--source-root", "option '--source-root' requires a value")]
    [InlineData("stray", "unknown option 'stray'")]
    public async Task A_wrong_option_is_a_tool_error_and_a_line_on_stderr(string option, string expected)
    {
        await using var mcp = await McpProcess.ConnectAsync(option);

        var (text, isError) = await mcp.CallAsync("list_traces");

        Assert.True(isError);
        Assert.Contains(expected, text);
        await mcp.AssertOnlyProtocolAsync();
        Assert.Equal(0, mcp.Process.ExitCode);
        Assert.Contains(expected, mcp.Errors);
        Assert.DoesNotContain("   at ", mcp.Errors);
    }

    [Theory]
    [InlineData("INT")]
    [InlineData("TERM")]
    public async Task Ctrl_C_ends_it_with_its_viewer(string signal)
    {
        Assert.SkipWhen(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Signals cannot be sent to one process on Windows.");
        var port = McpProcess.FreePort();
        await using var mcp = await McpProcess.ConnectAsync("--urls", $"http://127.0.0.1:{port}");
        await mcp.CallAsync("list_traces");
        using var client = Client(port);
        var openPage = client.GetAsync("api/agent/next?timeout=60");
        await Task.Delay(200);

        var watch = Stopwatch.StartNew();
        using (var kill = Process.Start("kill", [$"-{signal}", mcp.Process.Id.ToString()])) await kill.WaitForExitAsync();
        await mcp.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));

        Assert.True(watch.Elapsed.TotalSeconds < 2, $"Ending took {watch.Elapsed}.");
        McpProcess.AssertPortFree(port);
        try { (await openPage).Dispose(); } catch (HttpRequestException) { }
    }

    [Fact]
    public async Task Says_when_the_viewer_belongs_to_another_project()
    {
        var folder = Directory.CreateTempSubdirectory("cth-other-").FullName;
        await using var host = await CollectorHost.StartAsync($"--source-root={folder}");
        await using var mcp = await McpProcess.ConnectAsync($"--urls={host.BaseUrl}", $"--source-root={AppContext.BaseDirectory}");

        Assert.Contains($"This viewer reads source files from {folder}", (await mcp.CallAsync("get_trace")).Text);
        Directory.Delete(folder);
    }

    [Fact]
    public async Task Recognizes_the_same_project_through_a_symlink()
    {
        Assert.SkipWhen(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Symlink creation needs elevation on Windows.");
        var parent = Directory.CreateTempSubdirectory("cth-sym-").FullName;
        var real = Directory.CreateDirectory(Path.Combine(parent, "real")).FullName;
        var link = Path.Combine(parent, "link");
        Directory.CreateSymbolicLink(link, real);
        try
        {
            await using var host = await CollectorHost.StartAsync($"--source-root={real}");
            await using var mcp = await McpProcess.ConnectAsync($"--urls={host.BaseUrl}", $"--source-root={link}");

            Assert.DoesNotContain("This viewer reads source files from", (await mcp.CallAsync("get_trace")).Text);
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    [Fact]
    public async Task Talks_to_a_loopback_viewer_with_a_self_signed_certificate()
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var req = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=localhost", key, System.Security.Cryptography.HashAlgorithmName.SHA256);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var loaded = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), null);
        await using var https = CollectorApp.Create(["--urls=https://127.0.0.1:0"], b =>
        {
            b.Logging.ClearProviders();
            b.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h => h.ServerCertificate = loaded));
        });
        await https.StartAsync();
        await using var mcp = await McpProcess.ConnectAsync($"--urls={https.Urls.First()}");

        var (text, isError) = await mcp.CallAsync("get_trace");

        Assert.False(isError, text);
        Assert.Contains("Nothing has been recorded yet", text);
    }
}

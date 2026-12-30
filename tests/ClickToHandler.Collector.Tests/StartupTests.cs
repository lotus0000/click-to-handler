using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClickToHandler.Collector.Tests.Support;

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
}

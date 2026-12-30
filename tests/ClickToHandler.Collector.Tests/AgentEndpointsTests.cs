using System.Diagnostics;
using System.Net;
using ClickToHandler.Collector.Tests.Support;
using SpanKind = OpenTelemetry.Proto.Trace.V1.Span.Types.SpanKind;

namespace ClickToHandler.Collector.Tests;

public class AgentEndpointsTests
{
    private static async Task SendAsync(CollectorHost host, AgentTrace trace)
    {
        foreach (var export in trace.Exports()) (await TestOtlp.PostAsync(host.Client, export)).EnsureSuccessStatusCode();
    }

    private static AgentTrace Order(int id, double startMs = 0, string label = "Create Order")
    {
        var t = new AgentTrace(id, startMs);
        t.Handler(t.Endpoint(t.Server(t.Request(t.Click(label)))));
        return t;
    }

    private static AgentTrace PageLoad(int id, double startMs = 0, string route = "/api/products")
    {
        var t = new AgentTrace(id, startMs);
        t.Server(null, 200, route: route);
        return t;
    }

    private static string FirstLine(string text) => text.Split('\n')[0];

    [Theory]
    [InlineData("api/agent/traces")]
    [InlineData("api/agent/traces/latest")]
    [InlineData("api/agent/next?timeout=1")]
    public async Task Refuses_foreign_hosts_and_sends_no_cors_header(string path)
    {
        await using var host = await CollectorHost.StartAsync();
        using var foreign = new HttpRequestMessage(HttpMethod.Get, path);
        foreign.Headers.Host = "evil.example";
        using var refused = await host.Client.SendAsync(foreign);
        using var crossOrigin = new HttpRequestMessage(HttpMethod.Get, path);
        crossOrigin.Headers.Add("Origin", "http://localhost:5173");
        using var answer = await host.Client.SendAsync(crossOrigin);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal("text/plain; charset=utf-8", answer.Content.Headers.ContentType!.ToString());
        Assert.False(answer.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Without_traces_the_answers_say_what_to_do()
    {
        await using var host = await CollectorHost.StartAsync();

        foreach (var path in (string[])["api/agent/traces", "api/agent/traces/latest"])
            Assert.Contains("Nothing has been recorded yet", await host.Client.GetStringAsync(path));
        using var unknown = await host.Client.GetAsync("api/agent/traces/abc");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Contains("There is no trace \"abc\"", await unknown.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(204, false)]
    [InlineData(403, true)]
    public async Task An_accepted_preflight_is_never_the_latest(int status, bool latest)
    {
        await using var host = await CollectorHost.StartAsync();
        var preflight = new AgentTrace(2, 2000);
        preflight.Add("shop", "Microsoft.AspNetCore", null, "OPTIONS", SpanKind.Server, 0, 1,
            ("http.request.method", "OPTIONS"), ("url.path", "/api/products"), ("http.response.status_code", status));
        await SendAsync(host, preflight);
        Assert.Equal(!latest, (await host.Client.GetStringAsync("api/agent/traces/latest")).Contains("Nothing has been recorded yet"));

        await SendAsync(host, PageLoad(1, 1000));

        Assert.Contains(latest ? "OPTIONS /api/products → 403" : "POST /api/products → 200", await host.Client.GetStringAsync("api/agent/traces/latest"));
        Assert.Contains($"OPTIONS /api/products → {status}", await host.Client.GetStringAsync("api/agent/traces"));
    }

    [Fact]
    public async Task The_list_is_newest_first_and_can_be_filtered()
    {
        await using var host = await CollectorHost.StartAsync();
        await SendAsync(host, Order(3, 3000, "Save"));
        await SendAsync(host, AgentTrace.OutOfStock(1, 1000));
        await SendAsync(host, PageLoad(2, 2000));

        async Task<string[]> Ids(string query) =>
            [.. (await host.Client.GetStringAsync("api/agent/traces" + query)).TrimEnd().Split('\n').Select(l => l[^1..])];

        Assert.Equal(["3", "2", "1"], await Ids(""));
        Assert.Equal(["3"], await Ids("?limit=1"));
        Assert.Equal(["1"], await Ids("?errors=true"));
        Assert.Equal(["3", "1"], await Ids("?contains=ORDER"));
        Assert.Contains("No recorded trace matches", await host.Client.GetStringAsync("api/agent/traces?contains=nothing"));
    }

    [Fact]
    public async Task Errors_filter_and_list_include_a_second_request_with_status_500()
    {
        await using var host = await CollectorHost.StartAsync();
        var t = new AgentTrace(1, 1000);
        var click = t.Click("Checkout");
        t.Server(t.Request(click, 200, path: "/api/cart"), 200, route: "/api/cart");
        t.Server(t.Request(click, 500, path: "/api/orders"), 500, route: "/api/orders");
        await SendAsync(host, t);

        var list = await host.Client.GetStringAsync("api/agent/traces?errors=true");
        Assert.Contains("\"Checkout\"", list);
        Assert.Contains(", failed,", list);
    }

    [Fact]
    public async Task Latest_is_the_newest_click_even_when_requests_came_later()
    {
        await using var host = await CollectorHost.StartAsync();
        await SendAsync(host, Order(1, 1000, "Old"));
        await SendAsync(host, Order(2, 2000, "New"));
        await SendAsync(host, PageLoad(3, 3000));

        Assert.StartsWith("\"New\" → POST /api/orders", await host.Client.GetStringAsync("api/agent/traces/latest"));
        Assert.StartsWith("\"Old\" → POST /api/orders", await host.Client.GetStringAsync($"api/agent/traces/{TestOtlp.TraceId(1)}"));
    }

    [Fact]
    public async Task Latest_without_a_click_is_the_newest_request_and_says_so()
    {
        await using var host = await CollectorHost.StartAsync();
        await SendAsync(host, PageLoad(1, 1000));
        await SendAsync(host, PageLoad(2, 2000, "/api/newer"));

        var lines = (await host.Client.GetStringAsync("api/agent/traces/latest")).Split('\n');

        Assert.Equal("No click has been recorded. This is the newest request.", lines[0]);
        Assert.StartsWith("POST /api/newer → 200", lines[1]);
    }

    [Fact]
    public async Task Latest_drops_the_no_click_note_if_the_click_arrives_during_the_quiet_wait()
    {
        await using var host = await CollectorHost.StartAsync();
        var trace = Order(1);
        var exports = trace.Exports().ToList();
        foreach (var ex in exports.Where(e => e.ResourceSpans[0].ScopeSpans[0].Scope.Name != "click-to-handler-web"))
            (await TestOtlp.PostAsync(host.Client, ex)).EnsureSuccessStatusCode();

        var answer = host.Client.GetStringAsync("api/agent/traces/latest");
        await Task.Delay(300);
        foreach (var ex in exports.Where(e => e.ResourceSpans[0].ScopeSpans[0].Scope.Name == "click-to-handler-web"))
            (await TestOtlp.PostAsync(host.Client, ex)).EnsureSuccessStatusCode();

        var text = await answer;
        Assert.DoesNotContain("No click has been recorded", text);
        Assert.StartsWith("\"Create Order\" → POST /api/orders", text);
    }

    [Fact]
    public async Task Latest_waits_until_the_trace_is_quiet()
    {
        await using var host = await CollectorHost.StartAsync();
        var trace = Order(1);
        var exports = trace.Exports().ToList();
        await TestOtlp.PostAsync(host.Client, exports[0]);

        var answer = host.Client.GetStringAsync("api/agent/traces/latest");
        await Task.Delay(400);
        foreach (var export in exports.Skip(1)) await TestOtlp.PostAsync(host.Client, export);

        Assert.Contains("handler OrderEndpoints.CreateOrder", await answer);
        var again = Stopwatch.StartNew();
        await host.Client.GetStringAsync("api/agent/traces/latest");
        Assert.True(again.ElapsedMilliseconds < 600, $"A quiet trace took {again.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public async Task Latest_waits_at_most_five_seconds()
    {
        await using var host = await CollectorHost.StartAsync();
        var trace = Order(1);
        await SendAsync(host, trace);
        using var stop = new CancellationTokenSource();
        var busy = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                trace.Database(null);
                await SendAsync(host, trace);
                await Task.Delay(200);
            }
        });

        var watch = Stopwatch.StartNew();
        await host.Client.GetStringAsync("api/agent/traces/latest");
        await stop.CancelAsync();
        await busy;

        Assert.InRange(watch.Elapsed.TotalSeconds, 4, 6.5);
    }

    [Fact]
    public async Task Next_answers_with_the_first_click_after_the_call()
    {
        await using var host = await CollectorHost.StartAsync();
        await SendAsync(host, Order(1, label: "Before"));

        var answer = host.Client.GetStringAsync("api/agent/next?timeout=20");
        await Task.Delay(300);
        Assert.False(answer.IsCompleted);
        await SendAsync(host, PageLoad(2));
        await SendAsync(host, Order(3, label: "After"));

        Assert.StartsWith("\"After\" → POST /api/orders", await answer);
    }

    [Fact]
    public async Task Next_waits_for_the_click_that_contains_the_text()
    {
        await using var host = await CollectorHost.StartAsync();

        var answer = host.Client.GetStringAsync("api/agent/next?timeout=20&contains=invoice");
        await Task.Delay(300);
        await SendAsync(host, Order(1));
        await SendAsync(host, Order(2, label: "Send Invoice"));

        Assert.StartsWith("\"Send Invoice\"", await answer);
    }

    [Fact]
    public async Task Next_names_what_else_arrived_when_there_was_no_click()
    {
        await using var host = await CollectorHost.StartAsync();

        var answer = host.Client.GetStringAsync("api/agent/next?timeout=1");
        await Task.Delay(300);
        for (var i = 1; i <= 7; i++) await SendAsync(host, PageLoad(i, i));
        var lines = (await answer).Split('\n');

        Assert.Equal("No click was recorded within 1 s. 7 other traces arrived:", FirstLine(await answer));
        Assert.Equal(5, lines.Count(l => l.Contains("POST /api/products → 200")));
    }

    [Fact]
    public async Task Next_names_the_usual_reasons_when_nothing_arrived()
    {
        await using var host = await CollectorHost.StartAsync();
        await SendAsync(host, Order(1));

        var text = await host.Client.GetStringAsync("api/agent/next?timeout=1");

        Assert.StartsWith("Nothing was recorded within 1 s.", text);
        foreach (var reason in (string[])["not running", "Release build", "sends no request"]) Assert.Contains(reason, text);
    }

    [Fact]
    public async Task A_waiting_call_does_not_hold_up_the_shutdown()
    {
        var host = await CollectorHost.StartAsync();
        var waiting = host.Client.GetAsync("api/agent/next?timeout=60");
        await Task.Delay(300);

        var watch = Stopwatch.StartNew();
        await host.App.StopAsync();

        Assert.True(watch.Elapsed.TotalSeconds < 2, $"Stopping took {watch.Elapsed}.");
        try { (await waiting).Dispose(); } catch (HttpRequestException) { }
        await host.App.DisposeAsync();
        host.Client.Dispose();
    }

    [Fact]
    public async Task The_handler_has_the_file_and_line_from_the_real_build()
    {
        var folder = Directory.CreateTempSubdirectory("cth-agent-").FullName;
        try
        {
            var fixture = FixtureAssembly.Build(folder, "namespace Shop;\npublic static class Orders\n{\n    public static int Create()\n    {\n        return 1;\n    }\n}\n", "Orders.cs");
            await using var host = await CollectorHost.StartAsync($"--source-root={folder}");
            var t = new AgentTrace();
            var handler = t.Handler(t.Server(t.Request(t.Click())), function: "Shop.Orders.Create");
            var span = t.Find(handler);
            span.Attributes.Remove(span.Attributes.Single(a => a.Key == "click_to_handler.code.token"));
            span.Attributes.Add([TestOtlp.Kv("click_to_handler.code.token", fixture.Token("Shop.Orders", "Create")),
                TestOtlp.Kv("click_to_handler.code.mvid", fixture.Mvid.ToString()), TestOtlp.Kv("click_to_handler.code.assembly_path", fixture.DllPath)]);
            await SendAsync(host, t);

            Assert.Contains("handler Orders.Create, 52 ms, Orders.cs:4", await host.Client.GetStringAsync("api/agent/traces/latest"));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}

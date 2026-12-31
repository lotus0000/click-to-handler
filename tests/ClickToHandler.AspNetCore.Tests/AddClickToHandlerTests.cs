using ClickToHandler.AspNetCore.Tests.Support;
using ClickToHandler.AspNetCore.Tracing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;
using OpenTelemetry.Proto.Trace.V1;
using OpenTelemetry.Trace;

namespace ClickToHandler.AspNetCore.Tests;

public class AddClickToHandlerTests
{
    private static void Map(WebApplication app)
    {
        app.MapGet("/orders/{id:int}", (int id) => id);
        app.MapGet("/boom", (Func<string>)(() => throw new InvalidOperationException("boom")));
    }

    [Fact]
    public async Task Does_nothing_outside_Development()
    {
        await using var app = await TestApp.StartAsync(Map, environment: "Production");

        await app.SendAsync(HttpMethod.Get, "/orders/1");
        await Task.Delay(300);

        Assert.Null(app.App.Services.GetService<ClickToHandlerRuntime>());
        Assert.Empty(app.Sink.Spans);
    }

    [Fact]
    public async Task Config_switch_enables_it_outside_Development()
    {
        await using var app = await TestApp.StartAsync(Map, b => b.Configuration["ClickToHandler:Enabled"] = "true", environment: "Production");

        var (_, traceId) = await app.SendAsync(HttpMethod.Get, "/orders/1");

        Assert.NotEmpty(await app.Sink.WaitForTraceAsync(traceId));
    }

    [Fact]
    public async Task Records_the_server_span_with_route_method_status_and_resource()
    {
        await using var app = await TestApp.StartAsync(Map);

        var (_, traceId) = await app.SendAsync(HttpMethod.Get, "/orders/7");

        var server = (await app.Sink.WaitForTraceAsync(traceId)).Single(s => s.Span.Kind == Span.Types.SpanKind.Server);
        Assert.Equal("Microsoft.AspNetCore", server.Scope);
        Assert.Equal("GET /orders/{id:int}", server.Name);
        Assert.Equal("/orders/{id:int}", server.Attr("http.route"));
        Assert.Equal(200L, server.Attr("http.response.status_code"));
        Assert.Equal("ClickToHandler.AspNetCore.Tests", server.Resource.Attributes.Single(a => a.Key == "service.name").Value.StringValue);
        Assert.False(server.Resource.Attributes.Single(a => a.Key == "click_to_handler.app_has_tracing").Value.BoolValue);
        // Which build of the app this is, and since when it runs.
        var assembly = typeof(AddClickToHandlerTests).Assembly;
        Assert.Equal(assembly.Location, server.Resource.Attributes.Single(a => a.Key == "click_to_handler.app.assembly_path").Value.StringValue);
        Assert.Equal(assembly.ManifestModule.ModuleVersionId.ToString(), server.Resource.Attributes.Single(a => a.Key == "click_to_handler.app.mvid").Value.StringValue);
        var started = DateTimeOffset.Parse(server.Resource.Attributes.Single(a => a.Key == "click_to_handler.app.started").Value.StringValue, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(started, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Continues_the_incoming_traceparent()
    {
        await using var app = await TestApp.StartAsync(Map);

        var (_, traceId) = await app.SendAsync(HttpMethod.Get, "/orders/1");

        var server = (await app.Sink.WaitForTraceAsync(traceId)).Single(s => s.Span.Kind == Span.Types.SpanKind.Server);
        Assert.Equal(traceId, server.TraceId);
        Assert.Equal(16, server.ParentSpanId.Length);
    }

    // In Development the framework's developer exception page turns the exception into a 500 response inside the
    // pipeline, so the exception never escapes it: the server span is an error, but not "unhandled".
    [Fact]
    public async Task Exceptions_caught_by_the_developer_page_mark_the_server_span_as_a_500_error()
    {
        await using var app = await TestApp.StartAsync(Map);

        var (_, traceId) = await app.SendAsync(HttpMethod.Get, "/boom");

        var server = (await app.Sink.WaitForTraceAsync(traceId)).Single(s => s.Span.Kind == Span.Types.SpanKind.Server);
        Assert.True(server.IsError);
        Assert.Equal(500L, server.Attr("http.response.status_code"));
        Assert.Null(server.Attr("click_to_handler.http.unhandled_exception"));
    }

    [Fact]
    public async Task Exceptions_escaping_the_whole_pipeline_are_marked_unhandled()
    {
        await using var app = await TestApp.StartAsync(Map, b => b.Configuration["ClickToHandler:Enabled"] = "true", environment: "Production");

        var (_, traceId) = await app.SendAsync(HttpMethod.Get, "/boom");

        var server = (await app.Sink.WaitForTraceAsync(traceId)).Single(s => s.Span.Kind == Span.Types.SpanKind.Server);
        Assert.True(server.IsError);
        Assert.Equal(true, server.Attr("click_to_handler.http.unhandled_exception"));
        Assert.Equal(500L, server.Attr("http.response.status_code"));
    }

    [Fact]
    public async Task Parallel_requests_get_their_own_http_facts()
    {
        await using var app = await TestApp.StartAsync(a => a.MapGet("/items/{i:int}", (int i) => i % 2 == 0 ? Results.Ok(i) : Results.NotFound()));

        var sent = await Task.WhenAll(Enumerable.Range(0, 50).Select(i => app.SendAsync(HttpMethod.Get, $"/items/{i}")));

        await app.Sink.WaitForAsync(s => s.Count(x => x.Span.Kind == Span.Types.SpanKind.Server) >= 50);
        for (var i = 0; i < 50; i++)
        {
            var server = app.Sink.Spans.Single(s => s.TraceId == sent[i].TraceId && s.Span.Kind == Span.Types.SpanKind.Server);
            Assert.Equal("/items/{i:int}", server.Attr("http.route"));
            Assert.Equal(i % 2 == 0 ? 200L : 404L, server.Attr("http.response.status_code"));
        }
    }

    [Fact]
    public async Task Metrics_only_OpenTelemetry_is_not_app_tracing()
    {
        await using var app = await TestApp.StartAsync(Map, b => b.Services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("App")));

        var tracing = app.App.Services.GetServices<IHostedService>().OfType<ClickToHandlerTracing>().Single();
        Assert.False(tracing.AppHasTracing);
    }

    [Fact]
    public async Task Detects_app_tracing_even_when_AddClickToHandler_comes_first()
    {
        await using var app = await TestApp.StartAsync(Map, b => b.Services.AddOpenTelemetry().WithTracing(t => t.AddSource("App")), clickToHandlerFirst: true);

        var tracing = app.App.Services.GetServices<IHostedService>().OfType<ClickToHandlerTracing>().Single();
        Assert.True(tracing.AppHasTracing);
    }

    [Fact]
    public async Task Enabled_false_turns_it_off_even_in_Development()
    {
        await using var app = await TestApp.StartAsync(Map, b => b.Configuration["ClickToHandler:Enabled"] = "false");

        await app.SendAsync(HttpMethod.Get, "/orders/1");
        await Task.Delay(300);

        Assert.Null(app.App.Services.GetService<ClickToHandlerRuntime>());
        Assert.Empty(app.Sink.Spans);
    }

    [Fact]
    public async Task Calling_AddClickToHandler_twice_registers_it_once_and_warns()
    {
        var sink = new RecordingSink();
        var logs = new AlwaysOnLoggerProvider();
        await using var app = await TestApp.StartAsync(
            Map,
            b =>
            {
                b.Logging.AddProvider(logs);
                b.AddClickToHandler(o => { o.SinkFactory = _ => sink; o.BatchDelay = TimeSpan.FromMilliseconds(10); });
            },
            sink: sink);

        var (_, traceId) = await app.SendAsync(HttpMethod.Get, "/orders/1");
        await sink.WaitForTraceAsync(traceId);
        await Task.Delay(300);

        Assert.Single(app.App.Services.GetServices<IHostedService>().OfType<ClickToHandlerTracing>());
        Assert.Single(sink.Spans, s => s.TraceId == traceId && s.Span.Kind == Span.Types.SpanKind.Server);
        Assert.Single(sink.Spans, s => s.TraceId == traceId && (string?)s.Attr("click_to_handler.component") == "endpoint");
        Assert.Contains(logs.Messages, m => m.StartsWith("Warning") && m.Contains("AddClickToHandler was called more than once"));
    }

    [Fact]
    public async Task An_unreadable_Enabled_value_is_ignored_with_a_warning()
    {
        var logs = new AlwaysOnLoggerProvider();
        await using var app = await TestApp.StartAsync(Map, b =>
        {
            b.Logging.AddProvider(logs);
            b.Configuration["ClickToHandler:Enabled"] = "yes please";
        });

        var (response, traceId) = await app.SendAsync(HttpMethod.Get, "/orders/1");

        Assert.Equal(200, (int)response.StatusCode);
        Assert.NotEmpty(await app.Sink.WaitForTraceAsync(traceId)); // Development default still applies
        Assert.Contains(logs.Messages, m => m.StartsWith("Warning") && m.Contains("ClickToHandler:Enabled"));
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://127.0.0.1/v1/traces")]
    public async Task An_invalid_endpoint_disables_ClickToHandler_instead_of_crashing_the_app(string endpoint)
    {
        var logs = new AlwaysOnLoggerProvider();
        await using var app = await TestApp.StartAsync(Map, b =>
        {
            b.Logging.AddProvider(logs);
            b.Configuration["ClickToHandler:Endpoint"] = endpoint;
        }, realHttpSink: true);

        var (response, _) = await app.SendAsync(HttpMethod.Get, "/orders/1");

        Assert.Equal(200, (int)response.StatusCode);
        Assert.Null(app.App.Services.GetServices<IHostedService>().OfType<ClickToHandlerTracing>().Single().Processor);
        Assert.Contains(logs.Messages, m => m.StartsWith("Warning") && m.Contains("click-to-handler is disabled") && m.Contains(endpoint));
    }

    [Theory]
    [InlineData("", "/v1/traces")]
    [InlineData("/", "/v1/traces")]
    [InlineData("/custom/traces", "/custom/traces")]
    public async Task An_endpoint_without_a_path_uses_v1_traces_and_an_explicit_path_stays(string suffix, string expectedPath)
    {
        using var collector = new FakeCollector();
        await using var app = await TestApp.StartAsync(Map, b =>
            b.Configuration["ClickToHandler:Endpoint"] = $"http://127.0.0.1:{collector.Port}{suffix}", realHttpSink: true);

        await app.SendAsync(HttpMethod.Get, "/orders/1");
        for (var i = 0; i < 100 && collector.Paths.IsEmpty; i++) await Task.Delay(25);

        Assert.Contains(expectedPath, collector.Paths);
    }

    [Fact]
    public async Task Invalid_queue_and_timeout_settings_fall_back_to_defaults()
    {
        var logs = new AlwaysOnLoggerProvider();
        await using var app = await TestApp.StartAsync(Map, b => b.Logging.AddProvider(logs), o =>
        {
            o.QueueCapacity = 0;
            o.ExportTimeout = TimeSpan.FromSeconds(-1);
        });

        var (_, traceId) = await app.SendAsync(HttpMethod.Get, "/orders/1");

        Assert.NotEmpty(await app.Sink.WaitForTraceAsync(traceId));
        Assert.Contains(logs.Messages, m => m.Contains("QueueCapacity"));
        Assert.Contains(logs.Messages, m => m.Contains("ExportTimeout"));
    }
}

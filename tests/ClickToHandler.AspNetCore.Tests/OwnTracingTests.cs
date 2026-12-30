using System.Collections.Concurrent;
using System.Diagnostics;
using ClickToHandler.AspNetCore.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Proto.Trace.V1;
using OpenTelemetry.Trace;

namespace ClickToHandler.AspNetCore.Tests;

[ApiController]
public class StockController(NpgsqlDataSource db) : ControllerBase
{
    [HttpGet("/controller")]
    public async Task<IActionResult> Get()
    {
        await OwnTracingTests.QueryAsync(db);
        return Ok();
    }
}

/// <summary>An app with its own OpenTelemetry tracing shows the same steps as one without.</summary>
[Collection(PostgresCollection.Name)]
public class OwnTracingTests(PostgresFixture db)
{
    internal static readonly ActivitySource AppSource = new("App.Work");

    internal static async Task QueryAsync(NpgsqlDataSource data)
    {
        await using var command = data.CreateCommand("SELECT name FROM products");
        await command.ExecuteScalarAsync();
    }

    private async Task<TestApp> StartAsync(StubServer stub, Action<TracerProviderBuilder>? tracing, Action<WebApplication>? map = null)
    {
        var app = await TestApp.StartAsync(
            a =>
            {
                a.MapControllers();
                a.MapGet("/db", async (NpgsqlDataSource data) => { await QueryAsync(data); return "ok"; }).WithClickToHandlerSpan();
                a.MapGet("/http", async (IHttpClientFactory http) => (await http.CreateClient().GetAsync($"{stub.Url}/x")).Dispose()).WithClickToHandlerSpan();
                a.MapGet("/between", async (NpgsqlDataSource data, IHttpClientFactory http) =>
                {
                    using var own = AppSource.StartActivity("own");
                    await QueryAsync(data);
                    (await http.CreateClient().GetAsync($"{stub.Url}/x")).Dispose();
                }).WithClickToHandlerSpan();
                a.MapGet("/fail", async (NpgsqlDataSource data) =>
                {
                    await QueryAsync(data);
                    throw new InvalidOperationException("Out of stock");
                }).WithClickToHandlerSpan();
                a.MapGet("/parallel", (NpgsqlDataSource data, IHttpClientFactory http) => Task.WhenAll(
                    QueryAsync(data), QueryAsync(data), QueryAsync(data), http.CreateClient().GetAsync($"{stub.Url}/x"))).WithClickToHandlerSpan();
                map?.Invoke(a);
            },
            b =>
            {
                b.Logging.AddProvider(new AlwaysOnLoggerProvider());
                b.Services.AddHttpClient();
                b.Services.AddControllers();
                b.Services.AddSingleton(NpgsqlDataSource.Create(db.ConnectionString));
                if (tracing is not null) b.Services.AddOpenTelemetry().WithTracing(tracing);
            });
        await QueryAsync(app.App.Services.GetRequiredService<NpgsqlDataSource>()); // opens the pooled connection outside any request
        return app;
    }

    internal static void AspireDefaults(TracerProviderBuilder t) =>
        t.AddSource("App.Work", "System.Net.Http").AddAspNetCoreInstrumentation();

    // Without CONNECT: how many connections the pool opens for parallel calls is a matter of timing.
    private static List<string> Tree(IReadOnlyList<RecordedSpan> spans) => spans.Where(s => !s.Name.StartsWith("CONNECT")).Select(s =>
    {
        var parent = spans.FirstOrDefault(p => p.SpanId == s.ParentSpanId)?.Name
            ?? (s.Span.Kind == Span.Types.SpanKind.Server ? "caller" : "MISSING");
        var error = s.Span.Events.FirstOrDefault(e => e.Name == "exception")?.Attributes.Single(a => a.Key == "exception.message").Value.StringValue;
        return $"{s.Name} < {parent}{(error is null ? "" : $" ! {error}")}";
    }).Order(StringComparer.Ordinal).ToList();

    public static TheoryData<string, string[]> Requests => new()
    {
        { "/db", ["GET /db < caller", "SELECT products < handler", "endpoint < GET /db", "handler < endpoint"] },
        { "/controller", ["GET controller < caller", "SELECT products < action", "action < endpoint", "endpoint < GET controller"] },
        { "/http", ["GET /http < caller", "GET < handler", "endpoint < GET /http", "handler < endpoint"] },
        { "/between", ["GET /between < caller", "GET < handler", "SELECT products < handler", "endpoint < GET /between", "handler < endpoint"] },
        { "/fail", ["GET /fail < caller", "SELECT products < handler", "endpoint < GET /fail ! Out of stock", "handler < endpoint ! Out of stock"] },
        {
            "/parallel",
            ["GET /parallel < caller", "GET < handler", "SELECT products < handler", "SELECT products < handler", "SELECT products < handler", "endpoint < GET /parallel", "handler < endpoint"]
        },
    };

    // "handler OwnTracingTests.StartAsync (lambda)" → "handler"
    private static string Short(string line)
    {
        foreach (var component in new[] { "endpoint", "handler", "action" })
            line = System.Text.RegularExpressions.Regex.Replace(line, $@"\b{component} .*?(?= < | ! |$)", component);
        return line;
    }

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task The_same_request_gives_the_same_tree_with_and_without_the_apps_own_tracing(string path, string[] expected)
    {
        using var stub = new StubServer();
        var trees = new List<List<string>>();
        foreach (var tracing in new Action<TracerProviderBuilder>?[] { null, AspireDefaults })
        {
            await using var app = await StartAsync(stub, tracing);
            var (_, traceId) = await app.SendAsync(HttpMethod.Get, path);
            trees.Add(Tree(await app.Sink.WaitForTraceAsync(traceId)));
        }

        Assert.Equal(expected.Order(StringComparer.Ordinal), trees[0].Select(Short).Order(StringComparer.Ordinal));
        Assert.Equal(trees[0], trees[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Work_that_outlives_the_handler_stays_below_it(bool ownTracing)
    {
        using var stub = new StubServer();
        var responded = new TaskCompletionSource();
        var finished = new TaskCompletionSource();
        await using var app = await StartAsync(stub, ownTracing ? AspireDefaults : null, a =>
            a.MapGet("/later", (NpgsqlDataSource data) =>
            {
                _ = Task.Run(async () =>
                {
                    await responded.Task;
                    await QueryAsync(data);
                    finished.SetResult();
                });
                return "ok";
            }).WithClickToHandlerSpan());

        var (_, traceId) = await app.SendAsync(HttpMethod.Get, "/later");
        await app.Sink.WaitForTraceAsync(traceId);
        responded.SetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var spans = await app.Sink.WaitForAsync(s => s.Any(x => x.Scope == "Npgsql" && x.TraceId == traceId));
        var handler = spans.Single(s => (string?)s.Attr("click_to_handler.component") == "handler");
        Assert.Equal(handler.SpanId, spans.Single(s => s.Scope == "Npgsql" && s.TraceId == traceId).ParentSpanId);
    }

    // The caller's traceparent says "sampled" and the app's sampler still drops the request.
    [Fact]
    public async Task A_request_the_sampler_drops_has_no_steps_and_no_database_calls()
    {
        using var stub = new StubServer();
        await using var app = await StartAsync(stub, t => { AspireDefaults(t); t.SetSampler(new AlwaysOffSampler()); });

        foreach (var path in new[] { "/db", "/controller", "/between", "/fail" }) await app.SendAsync(HttpMethod.Get, path);
        await Task.Delay(300);

        Assert.Empty(app.Sink.Spans);
    }

    // Aspire's health check filter: the request's activity exists, but is switched off before the pipeline runs.
    [Fact]
    public async Task A_request_the_instrumentation_filters_out_has_no_steps_and_no_database_calls()
    {
        using var stub = new StubServer();
        await using var app = await StartAsync(stub, t => t.AddAspNetCoreInstrumentation(o => o.Filter = c => c.Request.Path != "/db"));

        await app.SendAsync(HttpMethod.Get, "/db");
        await Task.Delay(300);

        Assert.Empty(app.Sink.Spans);
    }

    // Opening a connection runs code of the app (here a password provider, which usually asks a server for a token).
    [Fact]
    public async Task The_apps_activities_inside_the_opening_of_a_connection_are_unchanged()
    {
        async Task<List<string>> RunAsync(bool withClickToHandler)
        {
            var password = new NpgsqlConnectionStringBuilder(db.ConnectionString).Password!;
            var builder = new NpgsqlDataSourceBuilder(db.ConnectionString) { ConnectionStringBuilder = { Password = null } };
            string GetPassword()
            {
                using var own = AppSource.StartActivity("get token");
                return password;
            }
            builder.UsePasswordProvider(_ => GetPassword(), (_, _) => new(GetPassword()));
            return await OwnTracingWithoutDatabaseTests.ExportedByTheAppAsync(withClickToHandler, a => a.MapGet("/", QueryAsync), builder.Build());
        }

        var without = await RunAsync(withClickToHandler: false);
        Assert.Contains("get token Recorded < GET /", without);
        Assert.Equal(without, await RunAsync(withClickToHandler: true));
    }
}

/// <summary>The part that needs no database, with a source that only has the name of Npgsql.</summary>
public class OwnTracingWithoutDatabaseTests
{
    private sealed class DropDatabaseCalls : Sampler
    {
        public override SamplingResult ShouldSample(in SamplingParameters p) =>
            new(p.Kind == ActivityKind.Client ? SamplingDecision.Drop : SamplingDecision.RecordAndSample);
    }

    private sealed class SeenBy(ConcurrentQueue<string> seen) : BaseProcessor<Activity>
    {
        public override void OnStart(Activity data) => seen.Enqueue($"start {data.Source.Name}");
        public override void OnEnd(Activity data) => seen.Enqueue($"end {data.Source.Name}");
    }

    [Theory]
    [InlineData(false)] // the source exists before the app starts
    [InlineData(true)] // the source is created while the app runs
    public async Task An_app_that_traces_Npgsql_itself_decides_alone_which_calls_are_recorded(bool sourceCreatedLater)
    {
        async Task<(List<string> Seen, TestApp App)> RunAsync(bool withClickToHandler)
        {
            var seen = new ConcurrentQueue<string>();
            ActivitySource? npgsql = sourceCreatedLater ? null : new ActivitySource("Npgsql");
            var app = await TestApp.StartAsync(
                a => a.MapGet("/", () => { using (npgsql!.StartActivity("query", ActivityKind.Client)) { } }).WithClickToHandlerSpan(),
                b => b.Services.AddOpenTelemetry().WithTracing(t => t
                    .AddAspNetCoreInstrumentation().AddSource("Npgsql").SetSampler(new DropDatabaseCalls()).AddProcessor(new SeenBy(seen))),
                addClickToHandler: withClickToHandler);
            npgsql ??= new ActivitySource("Npgsql");
            await app.SendAsync(HttpMethod.Get, "/");
            await Task.Delay(200);
            npgsql.Dispose();
            return ([.. seen], app);
        }

        var without = await RunAsync(withClickToHandler: false);
        await without.App.DisposeAsync();
        var with = await RunAsync(withClickToHandler: true);
        await using var _ = with.App;

        Assert.Equal(["start Microsoft.AspNetCore", "end Microsoft.AspNetCore"], without.Seen);
        Assert.Equal(without.Seen, with.Seen);
        Assert.DoesNotContain(with.App.Sink.Spans, s => s.Scope == "Npgsql");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Database_calls_nobody_listens_to_are_recorded_whenever_their_source_was_created(bool sourceCreatedLater)
    {
        ActivitySource? npgsql = sourceCreatedLater ? null : new ActivitySource("Npgsql");
        await using var app = await TestApp.StartAsync(
            a => a.MapGet("/", () => { using (npgsql!.StartActivity("query", ActivityKind.Client)) { } }).WithClickToHandlerSpan(),
            b => b.Services.AddOpenTelemetry().WithTracing(t => t.AddAspNetCoreInstrumentation()));
        npgsql ??= new ActivitySource("Npgsql");
        using var _ = npgsql;

        var (_, traceId) = await app.SendAsync(HttpMethod.Get, "/");

        Assert.Single(await app.Sink.WaitForTraceAsync(traceId), s => s.Scope == "Npgsql");
    }

    internal static async Task<List<string>> ExportedByTheAppAsync(bool withClickToHandler, Action<WebApplication> map, NpgsqlDataSource? data = null)
    {
        var exported = new List<Activity>();
        await using var app = await TestApp.StartAsync(
            map,
            b =>
            {
                if (data is not null) b.Services.AddSingleton(_ => data);
                b.Services.AddOpenTelemetry().WithTracing(t => { OwnTracingTests.AspireDefaults(t); t.AddInMemoryExporter(exported); });
            },
            addClickToHandler: withClickToHandler);
        await app.SendAsync(HttpMethod.Get, "/");
        await Task.Delay(200);
        lock (exported)
            return [.. exported.Select(a =>
                $"{a.DisplayName} {a.ActivityTraceFlags} < {exported.FirstOrDefault(p => p.SpanId == a.ParentSpanId)?.DisplayName ?? "MISSING"}").Order()];
    }

    // Any other activity of the app that starts while a call is open cannot keep its parent, but is still sampled as before.
    [Fact]
    public async Task The_apps_activities_inside_an_untraced_database_call_are_sampled_as_before()
    {
        using var npgsql = new ActivitySource("Npgsql");
        void Map(WebApplication a) => a.MapGet("/", () =>
        {
            using var call = npgsql.StartActivity("query", ActivityKind.Client);
            using var own = OwnTracingTests.AppSource.StartActivity("own");
        });

        Assert.Contains("own Recorded < GET /", await ExportedByTheAppAsync(false, Map));
        Assert.Contains("own Recorded < MISSING", await ExportedByTheAppAsync(true, Map));
    }
}

using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using ClickToHandler.AspNetCore.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Proto.Trace.V1;
using OpenTelemetry.Trace;

namespace ClickToHandler.AspNetCore.Tests;

/// <summary>
/// GATE: beside an app with its own tracing, click-to-handler is a pure observer. The app's sampling
/// decisions, exports, enrich callbacks, processors, activity flags and parent links must be identical with and without
/// it, and click-to-handler shows exactly what the app samples. If any test here fails, stop and report to the maintainer.
/// </summary>
public class CoexistenceTests
{
    private static readonly ActivitySource AppSource = new("App.Work");
    private static readonly ActivitySource Npgsql = new("Npgsql"); // the app does not trace it
    private static readonly ActivitySource MySql = new("MySqlConnector"); // nor this

    public enum AppSampling { Everything, Nothing, ParentBased }

    // Fixed ids, so two runs can be compared request by request.
    private static readonly (string Path, string? TraceParent)[] Requests =
    [
        ("/work", "00-11111111111111111111111111111111-1111111111111111-01"),
        ("/work", "00-22222222222222222222222222222222-2222222222222222-00"),
        ("/work", null),
        ("/work", "00-33333333333333333333333333333333-3333333333333333-01"),
        ("/fail", "00-44444444444444444444444444444444-4444444444444444-01"),
    ];

    private sealed class Counters
    {
        public int Enrich;
        public int ProcessorStart;
        public int ProcessorEnd;
    }

    private sealed class CountingProcessor(Counters counters) : BaseProcessor<Activity>
    {
        public override void OnStart(Activity data) => Interlocked.Increment(ref counters.ProcessorStart);
        public override void OnEnd(Activity data) => Interlocked.Increment(ref counters.ProcessorEnd);
    }

    private sealed record Observation(
        List<string> Exported, List<string> InsideHandler, List<string> Downstream,
        (int Enrich, int Start, int End) Calls, TestApp App, AlwaysOnLoggerProvider Logs);

    private static Sampler SamplerFor(AppSampling sampling) => sampling switch
    {
        AppSampling.Everything => new AlwaysOnSampler(),
        AppSampling.Nothing => new AlwaysOffSampler(),
        _ => new ParentBasedSampler(new AlwaysOffSampler()),
    };

    // A command that fails before it reaches a server still raises the events of SqlClient.
    private static void FailOnSqlServer(DbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sales";
        Assert.Throws<InvalidOperationException>(() => command.ExecuteReader());
    }

    private static async Task<Observation> RunAsync(AppSampling sampling, bool withClickToHandler, bool tracesDatabases = false)
    {
        await using var sqlite = new SqliteConnection("Data Source=:memory:");
        sqlite.Open();
        var exported = new List<Activity>();
        var counters = new Counters();
        var inside = new ConcurrentQueue<string>();
        var stub = new StubServer();
        var logs = new AlwaysOnLoggerProvider();
        var app = await TestApp.StartAsync(
            a =>
            {
                void Observe()
                {
                    var current = Activity.Current;
                    inside.Enqueue(current is null
                        ? "none"
                        : $"{current.Source.Name}|{current.DisplayName}|recorded={current.Recorded}|alldata={current.IsAllDataRequested}|tags={current.TagObjects.Count()}");
                }
                a.MapGet("/work", async (IHttpClientFactory factory, Shop shop) =>
                {
                    using (AppSource.StartActivity("app-work")) { }
                    Observe();
                    using (AppSource.StartActivity("app-around"))
                    {
                        using (Npgsql.StartActivity("query", ActivityKind.Client)) { }
                        Observe();
                        await shop.Database.ExecuteSqlRawAsync("CREATE TABLE IF NOT EXISTS stock (id int)");
                        Observe();
                        await Assert.ThrowsAsync<SqliteException>(() => shop.Database.ExecuteSqlRawAsync("DELETE FROM missing"));
                        Observe();
                        FailOnSqlServer(new Microsoft.Data.SqlClient.SqlConnection());
                        Observe();
                        FailOnSqlServer(new System.Data.SqlClient.SqlConnection());
                        Observe();
                        using (MySql.StartActivity("Open", ActivityKind.Client)) Observe();
                        using (MySql.StartActivity("Execute", ActivityKind.Client)) { }
                        Observe();
                        using var response = await factory.CreateClient().GetAsync($"{stub.Url}/downstream");
                    }
                    return "ok";
                }).WithClickToHandlerSpan();
                a.MapGet("/fail", (Func<string>)(() => throw new InvalidOperationException("app failure")));
            },
            b =>
            {
                b.Logging.AddProvider(logs);
                b.Services.AddHttpClient();
                b.Services.AddDbContext<Shop>(o => o.UseSqlite(sqlite));
                b.Services.AddOpenTelemetry().WithTracing(t => (tracesDatabases
                        ? t.AddSqlClientInstrumentation(o =>
                            {
                                o.RecordException = true;
                                o.EnrichWithSqlCommand = (_, _) => Interlocked.Increment(ref counters.Enrich);
                            })
                            .AddEntityFrameworkCoreInstrumentation(o => o.EnrichWithIDbCommand = (_, _) => Interlocked.Increment(ref counters.Enrich))
                        : t)
                    .AddAspNetCoreInstrumentation(o =>
                    {
                        o.RecordException = true;
                        o.EnrichWithHttpRequest = (activity, _) =>
                        {
                            Interlocked.Increment(ref counters.Enrich);
                            activity.SetTag("app.custom", "x");
                        };
                    })
                    .AddSource("App.Work", "System.Net.Http")
                    .SetSampler(SamplerFor(sampling))
                    .AddProcessor(new CountingProcessor(counters))
                    .AddInMemoryExporter(exported));
            },
            addClickToHandler: withClickToHandler);
        app.App.Lifetime.ApplicationStopped.Register(stub.Dispose);

        foreach (var (path, traceParent) in Requests)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (traceParent is not null) request.Headers.Add("traceparent", traceParent);
            try { (await app.Client.SendAsync(request)).Dispose(); }
            catch (Exception) { }
        }
        await Task.Delay(300);

        lock (exported)
            return new Observation(Shape(exported, stub.Port), [.. inside], [.. stub.TraceParents.Select(Downstream)],
                (counters.Enrich, counters.ProcessorStart, counters.ProcessorEnd), app, logs);
    }

    // What the app's own tracing tool would show, without per-run span ids and timings.
    // The downstream stub listens on a new port each run; that port is normalized away.
    private static List<string> Shape(List<Activity> spans, int stubPort) => spans.Select(a =>
    {
        var parent = spans.FirstOrDefault(p => p.SpanId == a.ParentSpanId);
        var parentName = a.ParentSpanId == default ? "root" : parent?.DisplayName ?? "remote-or-MISSING";
        var tags = string.Join(",", a.TagObjects.Select(t => $"{t.Key}={t.Value}".Replace(stubPort.ToString(), "<stub>")).Order());
        var events = string.Join(",", a.Events.Select(e => e.Name));
        return $"{a.Source.Name}|{a.DisplayName}|{a.Kind}|{a.Status}|{a.StatusDescription}|flags={a.ActivityTraceFlags}" +
               $"|alldata={a.IsAllDataRequested}|trace={FixedTrace(a.TraceId.ToHexString())}|parent={parentName}|events={events}|{tags}";
    }).Order().ToList();

    private static string FixedTrace(string traceId) => traceId.Distinct().Count() == 1 ? traceId : "random";

    private static string Downstream(string traceParent)
    {
        if (traceParent.Length == 0) return "no traceparent";
        var parts = traceParent.Split('-');
        return $"trace={FixedTrace(parts[1])}|flags={parts[3]}";
    }

    [Theory]
    [InlineData(AppSampling.Everything, false)]
    [InlineData(AppSampling.Nothing, false)]
    [InlineData(AppSampling.ParentBased, false)]
    [InlineData(AppSampling.Everything, true)]
    [InlineData(AppSampling.Nothing, true)]
    [InlineData(AppSampling.ParentBased, true)]
    public async Task The_apps_own_tracing_behaves_identically_with_and_without_ClickToHandler(AppSampling sampling, bool tracesDatabases)
    {
        var without = await RunAsync(sampling, withClickToHandler: false, tracesDatabases);
        await without.App.DisposeAsync();
        var with = await RunAsync(sampling, withClickToHandler: true, tracesDatabases);
        await using var _ = with.App;

        Assert.Equal(without.Exported, with.Exported);
        Assert.Equal(without.InsideHandler, with.InsideHandler);
        Assert.Equal(without.Downstream, with.Downstream);
        Assert.Equal(without.Calls, with.Calls);

        // The scenario really exercises the app's pipeline.
        if (sampling == AppSampling.Everything) Assert.True(with.Calls.Enrich >= 5 && with.Exported.Count > 0);
        if (sampling == AppSampling.Nothing) Assert.Equal((0, 0, 0), with.Calls);
        if (sampling == AppSampling.ParentBased && !tracesDatabases) Assert.Equal(3, with.Calls.Enrich);
        if (sampling == AppSampling.Everything) Assert.Equal(tracesDatabases, with.Exported.Any(s => s.Contains("SqlClient")) && with.Exported.Any(s => s.Contains("EntityFrameworkCore")));

        // And the viewer has every command of the first request once, below the handler, whoever else traces it.
        if (sampling == AppSampling.Nothing) return;
        var spans = with.App.Sink.Spans.Where(s => s.TraceId == new string('1', 32)).ToList();
        var handler = spans.Single(s => (string?)s.Attr("click_to_handler.component") == "handler");
        Assert.Equal(
            ["DELETE missing", "Execute", "SELECT sales", "SELECT sales", "SQL", "query"],
            spans.Where(s => s.ParentSpanId == handler.SpanId && s.Scope != "System.Net.Http").Select(s => s.Name).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(AppSampling.Everything, 5)]
    [InlineData(AppSampling.Nothing, 0)]
    [InlineData(AppSampling.ParentBased, 3)] // the three requests that arrive with a sampled traceparent
    public async Task ClickToHandler_shows_exactly_what_the_app_samples_and_says_so(AppSampling sampling, int expectedRequests)
    {
        var run = await RunAsync(sampling, withClickToHandler: true);
        await using var _ = run.App;

        var servers = run.App.Sink.Spans.Where(s => s.Scope == "Microsoft.AspNetCore" && s.Span.Kind == Span.Types.SpanKind.Server).ToList();
        Assert.Equal(expectedRequests, servers.Count);
        Assert.All(servers, s => Assert.Equal("app", s.Resource.Attributes.Single(a => a.Key == "click_to_handler.sampling").Value.StringValue));
        Assert.Equal(expectedRequests, run.App.Sink.Spans.Count(s => (string?)s.Attr("click_to_handler.component") == "endpoint"));
        Assert.Contains(run.Logs.Messages, m => m.StartsWith("Information") && m.Contains("OpenTelemetry sampler records"));
    }

    [Fact]
    public async Task ClickToHandler_exports_never_appear_in_the_apps_own_traces()
    {
        using var collector = new FakeCollector();
        var exported = new List<Activity>();
        await using var app = await TestApp.StartAsync(
            a => a.MapGet("/ping", () => "pong"),
            b => b.Services.AddOpenTelemetry().WithTracing(t => t
                .AddAspNetCoreInstrumentation()
                .AddSource("System.Net.Http")
                .SetSampler(new AlwaysOnSampler())
                .AddInMemoryExporter(exported)),
            o => o.Endpoint = collector.TracesUrl,
            realHttpSink: true);

        for (var i = 0; i < 3; i++) await app.Client.GetStringAsync("/ping");
        var clock = Stopwatch.StartNew();
        while (collector.Received.IsEmpty && clock.ElapsedMilliseconds < 5000) await Task.Delay(50);
        await Task.Delay(300);

        Assert.False(collector.Received.IsEmpty);
        lock (exported)
            Assert.DoesNotContain(exported, a => a.TagObjects.Any(t =>
                t.Key is "server.port" or "url.full" && t.Value?.ToString()?.Contains(collector.Port.ToString()) == true));
    }
}

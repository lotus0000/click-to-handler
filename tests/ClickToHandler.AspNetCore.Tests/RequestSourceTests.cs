using System.Collections.Concurrent;
using System.Diagnostics;
using ClickToHandler.AspNetCore.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Proto.Trace.V1;
using OpenTelemetry.Trace;

namespace ClickToHandler.AspNetCore.Tests;

/// <summary>
/// Whoever else listens to a source decides about its activities; what nobody listens to is ours to record. In every
/// case the app itself, its own tracing and the services it calls must not notice a difference.
/// </summary>
public class RequestSourceTests
{
    private const string Caller = "00-11111111111111111111111111111111-1111111111111111-01";
    private const string UnsampledCaller = "00-11111111111111111111111111111111-1111111111111111-00";
    private static readonly ActivitySource AppSource = new("App.Work");
    private static readonly ActivitySource Npgsql = new("Npgsql");

    public enum App
    {
        HandBuiltProviderDropsAll, HandBuiltProviderRecordsAll,
        ProviderWithoutAspNetCore, ProviderWithHttpClientOnly,
        OwnActivitySource, OwnActivitySourceAndTracing,
    }

    private sealed record Observation(List<string> Exported, List<string> InHandler, List<string> Downstream, List<string> Steps, string? Sampling, List<string> Logs);

    private static void Trace(TracerProviderBuilder t, App kind, List<Activity> exported)
    {
        t.AddSource("App.Work").AddInMemoryExporter(exported);
        if (kind is App.HandBuiltProviderDropsAll) t.SetSampler(new AlwaysOffSampler());
        if (kind is App.HandBuiltProviderDropsAll or App.HandBuiltProviderRecordsAll or App.OwnActivitySourceAndTracing) t.AddAspNetCoreInstrumentation();
        if (kind is not App.ProviderWithoutAspNetCore) t.AddSource("System.Net.Http");
    }

    /// <summary>The client has its answer before the request's activity stops. ASP.NET Core clears the accessor after that.</summary>
    private sealed class RequestEnd : IHttpContextAccessor
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private HttpContext? _context;

        public Task Ended => _ended.Task;
        public HttpContext? HttpContext
        {
            get => _context;
            set
            {
                _context = value;
                if (value is null) _ended.TrySetResult();
            }
        }
    }

    private static async Task<Observation> RunAsync(App kind, bool withClickToHandler, string? traceParent, bool hostingLogs = true)
    {
        var exported = new List<Activity>();
        var inHandler = new ConcurrentQueue<string>();
        var logs = new AlwaysOnLoggerProvider();
        var request = new RequestEnd();
        using var stub = new StubServer();
        using var own = new ActivitySource("My.App");
        var handBuilt = kind is App.HandBuiltProviderDropsAll or App.HandBuiltProviderRecordsAll;
        var builder = Sdk.CreateTracerProviderBuilder();
        if (handBuilt) Trace(builder, kind, exported);
        using var provider = handBuilt ? builder.Build() : null;

        await using var app = await TestApp.StartAsync(
            a => a.MapGet("/", async (IHttpClientFactory http) =>
            {
                void Observe() => inHandler.Enqueue($"{Activity.Current?.OperationName} recorded={Activity.Current?.Recorded}");
                Observe();
                using (own.StartActivity("of the app's source")) Observe();
                using (AppSource.StartActivity("work"))
                {
                    Observe();
                    using (Npgsql.StartActivity("query", ActivityKind.Client)) { }
                    (await http.CreateClient().GetAsync($"{stub.Url}/x")).Dispose();
                }
            }).WithClickToHandlerSpan(),
            b =>
            {
                b.Logging.AddProvider(logs);
                if (!hostingLogs) b.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.None);
                b.Services.AddHttpClient();
                b.Services.AddSingleton<IHttpContextAccessor>(request);
                if (kind is App.OwnActivitySource or App.OwnActivitySourceAndTracing) b.Services.AddSingleton(own);
                if (!handBuilt && kind != App.OwnActivitySource) b.Services.AddOpenTelemetry().WithTracing(t => Trace(t, kind, exported));
            },
            addClickToHandler: withClickToHandler);

        using var message = new HttpRequestMessage(HttpMethod.Get, "/");
        if (traceParent is not null) message.Headers.Add("traceparent", traceParent);
        (await app.Client.SendAsync(message)).Dispose();
        await request.Ended.WaitAsync(TimeSpan.FromSeconds(10));
        await app.App.StopAsync(); // sends what is left

        var spans = app.Sink.Spans;
        string Parent(RecordedSpan s) => spans.FirstOrDefault(p => p.SpanId == s.ParentSpanId) is { } p ? Component(p) : s.ParentSpanId is "" or "1111111111111111" ? "caller" : "MISSING";
        lock (exported)
            return new Observation(
                [.. exported.Select(a => $"{a.OperationName} {a.ActivityTraceFlags} < {exported.FirstOrDefault(p => p.SpanId == a.ParentSpanId)?.OperationName ?? (a.ParentSpanId == default ? "root" : "not exported")}").Order()],
                [.. inHandler],
                [.. stub.TraceParents.Select(p => p.Length == 0 ? "none" : $"{(p.Contains("-1111") ? "caller's trace" : "new trace")} {p[^2..]}")],
                [.. spans.Select(s => $"{Component(s)} < {Parent(s)}").Order()],
                spans.FirstOrDefault()?.Resource.Attributes.Single(a => a.Key == "click_to_handler.sampling").Value.StringValue,
                [.. logs.Messages.Where(m => m.Contains("click-to-handler"))]);
    }

    private static string Component(RecordedSpan s) =>
        (string?)s.Attr("click_to_handler.component") ?? (s is { Scope: "Microsoft.AspNetCore", Span.Kind: Span.Types.SpanKind.Server } ? "request" : $"{s.Scope}/{s.Name}");

    public static TheoryData<App, string?> AllCases()
    {
        var cases = new TheoryData<App, string?>();
        foreach (var app in Enum.GetValues<App>())
            foreach (var caller in new[] { Caller, UnsampledCaller, null })
                cases.Add(app, caller);
        return cases;
    }

    [Theory]
    [MemberData(nameof(AllCases))]
    public async Task The_app_behaves_identically_with_and_without_ClickToHandler(App kind, string? traceParent)
    {
        var without = await RunAsync(kind, withClickToHandler: false, traceParent);
        var with = await RunAsync(kind, withClickToHandler: true, traceParent);

        Assert.Equal(without.InHandler, with.InHandler);
        Assert.Equal(without.Exported, with.Exported);
        Assert.Equal(without.Downstream, with.Downstream);
    }

    private static readonly string[] Steps = ["endpoint < request", "handler < endpoint", "Npgsql/query < handler", "request < caller"];

    [Theory]
    [InlineData(App.HandBuiltProviderDropsAll, Caller, null)]
    [InlineData(App.HandBuiltProviderRecordsAll, Caller, "app")]
    [InlineData(App.ProviderWithoutAspNetCore, Caller, "click-to-handler")]
    [InlineData(App.ProviderWithoutAspNetCore, UnsampledCaller, "click-to-handler")]
    [InlineData(App.ProviderWithoutAspNetCore, null, "click-to-handler")]
    [InlineData(App.OwnActivitySource, Caller, "click-to-handler")]
    [InlineData(App.OwnActivitySource, null, "click-to-handler")]
    [InlineData(App.OwnActivitySourceAndTracing, Caller, "app")]
    public async Task Every_request_that_the_app_does_not_drop_shows_its_steps(App kind, string? traceParent, string? sampling)
    {
        var run = await RunAsync(kind, withClickToHandler: true, traceParent);

        // Outgoing calls of an app with tracing are its own matter, so they are not in this list.
        Assert.Equal(sampling is null ? [] : Steps.Order(), run.Steps.Where(s => !s.StartsWith("System.Net.Http")));
        Assert.Equal(sampling, run.Sampling);
        var appDecides = kind is not (App.ProviderWithoutAspNetCore or App.OwnActivitySource);
        Assert.Equal(appDecides, run.Logs.Any(m => m.StartsWith("Information") && m.Contains("sampler records")));
        Assert.DoesNotContain(run.Logs, m => m.StartsWith("Warning"));
    }

    // Without us ASP.NET Core would create no activity for the request, and with one the app's own activities would change.
    [Theory]
    [InlineData(Caller)]
    [InlineData(null)]
    public async Task Requests_without_an_activity_stay_without_one_and_a_warning_says_what_to_add(string? traceParent)
    {
        var without = await RunAsync(App.ProviderWithoutAspNetCore, withClickToHandler: false, traceParent, hostingLogs: false);
        var with = await RunAsync(App.ProviderWithoutAspNetCore, withClickToHandler: true, traceParent, hostingLogs: false);

        Assert.StartsWith(" recorded=", without.InHandler[0]); // no activity
        Assert.Equal(without.InHandler, with.InHandler);
        Assert.Equal(without.Exported, with.Exported);
        Assert.Equal(without.Downstream, with.Downstream);
        Assert.Empty(with.Steps);
        Assert.Contains("AddAspNetCoreInstrumentation()", Assert.Single(with.Logs, m => m.StartsWith("Warning")));
    }

    private sealed class RecordOnly : Sampler
    {
        public override SamplingResult ShouldSample(in SamplingParameters p) => new(SamplingDecision.RecordOnly);
    }

    [Fact]
    public async Task A_request_the_sampler_only_records_shows_its_database_calls()
    {
        await using var app = await TestApp.StartAsync(
            a => a.MapGet("/", () => { using (Npgsql.StartActivity("query", ActivityKind.Client)) { } }).WithClickToHandlerSpan(),
            b => b.Services.AddOpenTelemetry().WithTracing(t => t.AddAspNetCoreInstrumentation().SetSampler(new RecordOnly())));

        var (_, traceId) = await app.SendAsync(HttpMethod.Get, "/");

        Assert.Single(await app.Sink.WaitForTraceAsync(traceId), s => s.Scope == "Npgsql");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_second_app_in_the_process_does_not_take_the_first_ones_ClickToHandler_for_other_tracing(bool sameActivitySource)
    {
        using var shared = new ActivitySource("My.App");
        void Configure(WebApplicationBuilder b)
        {
            if (sameActivitySource) b.Services.AddSingleton(shared);
        }
        static void Map(WebApplication a) => a.MapGet("/", () => { using (Npgsql.StartActivity("query", ActivityKind.Client)) { } });
        var first = await TestApp.StartAsync(Map, Configure);
        await using var second = await TestApp.StartAsync(Map, Configure);
        await first.DisposeAsync();

        var (_, traceId) = await second.SendAsync(HttpMethod.Get, "/");

        var spans = await second.Sink.WaitForTraceAsync(traceId);
        Assert.Contains(spans, s => s.Scope == "Npgsql");
        Assert.Equal("click-to-handler", spans[0].Resource.Attributes.Single(a => a.Key == "click_to_handler.sampling").Value.StringValue);
    }
}

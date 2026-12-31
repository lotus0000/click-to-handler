using System.Diagnostics;
using System.Reflection;
using System.Text;
using ClickToHandler.AspNetCore.Export;
using ClickToHandler.AspNetCore.Http;
using ClickToHandler.AspNetCore.Spans;
using ClickToHandler.AspNetCore.Tracing;
using ClickToHandler.Benchmarks;
using ClickToHandler.Collector;
using ClickToHandler.Collector.Analysis;
using ClickToHandler.Collector.Ingest;
using ClickToHandler.Collector.Source;
using ClickToHandler.Collector.Store;
using ClickToHandler.Otlp;
using Google.Protobuf;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Resource.V1;

var filter = GetArg(args, "--filter");
var jsonOnly = args.Contains("--json");
var bench = new BenchRunner(filter, jsonOnly);

if (!jsonOnly) Console.WriteLine("=== click-to-handler .NET Benchmarks ===");

// ── Stage 1: Recording & Exporting inside the app ─────────────────────────
var sampleSqls = new[]
{
    "SELECT p.id, p.name, p.stock FROM products AS p WHERE p.sku = $1 AND p.active = true",
    "UPDATE products SET stock = stock - $1 WHERE sku = $2 AND stock >= $1 -- decrement stock\n",
    "INSERT INTO \"audit_logs\" (action, note) VALUES ('create', 'from secret_table'); INSERT INTO orders (sku, qty) VALUES ($1, $2)",
    "WITH recent AS (SELECT id FROM orders WHERE created_at > $1) SELECT r.id FROM recent r JOIN customers c ON c.id = r.id /* comment */",
    "SELECT $$ from secret $$ FROM products WHERE id = $1",
};

bench.Run("app/sql-summary-5queries", () =>
{
    foreach (var sql in sampleSqls) _ = SqlSummary.Summarize(sql);
}, warmup: 50, samples: 15, iterationsPerSample: 200);

using var sampleSource = new ActivitySource("Bench.Source");
using var sampleListener = new ActivityListener
{
    ShouldListenTo = s => s.Name == "Bench.Source" || s.Name == SpanSerializer.AspNetCoreSource,
    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
};
ActivitySource.AddActivityListener(sampleListener);

var httpFactsStore = new HttpFactsStore();
var serializer = new SpanSerializer(keepDbStatements: false, httpFactsStore, new SpanParents());
var dbActivity = Fixtures.CreateSampleActivity(sampleSource, sampleSqls[0]);

using var aspNetSource = new ActivitySource(SpanSerializer.AspNetCoreSource);
var serverActivity = aspNetSource.StartActivity(SpanParents.RequestName, ActivityKind.Server)!;
serverActivity.SetTag("url.full", "http://127.0.0.1:5000/api/orders?secret=1");
serverActivity.SetTag("http.request.header.cookie", "sid=abc");
serverActivity.Stop();
httpFactsStore.Set(serverActivity, new HttpFacts("POST", "/api/orders", 201, false));

bench.Run("app/span-serialize-db", () =>
{
    _ = serializer.Serialize(dbActivity);
}, warmup: 50, samples: 15, iterationsPerSample: 200);

bench.Run("app/span-serialize-http-server", () =>
{
    _ = serializer.Serialize(serverActivity);
}, warmup: 50, samples: 15, iterationsPerSample: 200);

MethodInfo sampleMethod = typeof(Fixtures).GetMethod(nameof(Fixtures.DemoTraceRequest))!;
var request = aspNetSource.StartActivity(SpanParents.RequestName, ActivityKind.Server)!;
bench.Run("app/method-identity-tag", () =>
{
    using var step = Step.Start("endpoint POST /api/orders", _ => { })!;
    MethodIdentity.Tag(step, MethodIdentity.For(sampleMethod), Evidence.Routing);
}, warmup: 50, samples: 15, iterationsPerSample: 500);
request.Stop();

// One database command in an app without its own tracing, from its start to the queue: what the app waits for.
await CommandBenchmarks.RunAsync(bench);

// Export processor batching + protobuf wire serialization of 512 spans
var exportSink = new CountingSink();
var exportResource = new Resource { Attributes = { SpanSerializer.Kv("service.name", "bench-app") } };
await bench.RunAsync("app/export-batch-512spans", async () =>
{
    using var processor = new ClickToHandlerExportProcessor(serializer, exportSink, exportResource, 2048, TimeSpan.Zero, NullLogger.Instance);
    for (var i = 0; i < 512; i++) processor.OnEnd(dbActivity);
    processor.Shutdown(5000);
    await Task.CompletedTask;
}, warmup: 3, samples: 11, iterationsPerSample: 1);

// ── Stage 2: Reading OTLP (JSON & Protobuf) ───────────────────────────────
var demoReq = Fixtures.DemoTraceRequest(1);
var demoProtoBytes = demoReq.ToByteArray();
var demoGzipProtoBytes = Fixtures.Gzip(demoProtoBytes);
var demoJson = Fixtures.ToOtlpJson(demoReq);
var demoJsonBytes = Encoding.UTF8.GetBytes(demoJson);

var batch500Req = Fixtures.WideTraceRequest(2, 500);
var batch500ProtoBytes = batch500Req.ToByteArray();

var trace2kDeepReq = Fixtures.DeepTraceRequest(5, 2000);
var trace2kWideReq = Fixtures.WideTraceRequest(6, 2000);
var trace5kDeepReq = Fixtures.DeepTraceRequest(3, 5000);
var trace5kWideReq = Fixtures.WideTraceRequest(4, 5000);
var trace2kProtoBytes = trace2kWideReq.ToByteArray();
var trace5kProtoBytes = trace5kWideReq.ToByteArray();

await bench.RunAsync("otlp/reader-json-demo-8spans", async () =>
{
    var ctx = new DefaultHttpContext();
    ctx.Request.ContentType = "application/json";
    ctx.Request.Body = new MemoryStream(demoJsonBytes, writable: false);
    _ = await OtlpReader.ReadAsync(ctx.Request);
}, warmup: 10, samples: 15, iterationsPerSample: 20);

await bench.RunAsync("otlp/reader-protobuf-500spans", async () =>
{
    var ctx = new DefaultHttpContext();
    ctx.Request.ContentType = "application/x-protobuf";
    ctx.Request.Body = new MemoryStream(batch500ProtoBytes, writable: false);
    _ = await OtlpReader.ReadAsync(ctx.Request);
}, warmup: 10, samples: 15, iterationsPerSample: 10);

await bench.RunAsync("otlp/reader-gzip-protobuf-demo", async () =>
{
    var ctx = new DefaultHttpContext();
    ctx.Request.ContentType = "application/x-protobuf";
    ctx.Request.Headers.ContentEncoding = "gzip";
    ctx.Request.Body = new MemoryStream(demoGzipProtoBytes, writable: false);
    _ = await OtlpReader.ReadAsync(ctx.Request);
}, warmup: 10, samples: 15, iterationsPerSample: 20);

bench.Run("otlp/protobuf-parse-2000spans", () =>
{
    _ = ExportTraceServiceRequest.Parser.ParseFrom(trace2kProtoBytes);
}, warmup: 5, samples: 11, iterationsPerSample: 5);

bench.Run("otlp/protobuf-parse-5000spans", () =>
{
    _ = ExportTraceServiceRequest.Parser.ParseFrom(trace5kProtoBytes);
}, warmup: 5, samples: 11, iterationsPerSample: 3);

// ── Stage 3: Storing and Evicting ─────────────────────────────────────────
bench.Run("store/add-demo-8spans", () =>
{
    var s = new TraceStore(new StoreLimits());
    s.Add(demoReq);
}, warmup: 20, samples: 15, iterationsPerSample: 100);

bench.Run("store/add-2000spans-wide", () =>
{
    var s = new TraceStore(new StoreLimits(MaxTraces: 500, MaxSpansPerTrace: 2000));
    s.Add(trace2kWideReq);
}, warmup: 5, samples: 11, iterationsPerSample: 5);

bench.Run("store/add-5000spans-wide", () =>
{
    var s = new TraceStore(new StoreLimits(MaxTraces: 500, MaxSpansPerTrace: 5000));
    s.Add(trace5kWideReq);
}, warmup: 5, samples: 11, iterationsPerSample: 3);

// Full store (500 traces x 20 spans = 10,000 spans)
var fullStore = new TraceStore(new StoreLimits(MaxTraces: 500, MaxSpansPerTrace: 2000));
var extraRequests = new ExportTraceServiceRequest[600];
for (var t = 1; t <= 600; t++)
{
    var req = Fixtures.WideTraceRequest(t, 20);
    extraRequests[t - 1] = req;
    if (t <= 500) fullStore.Add(req);
}

var evictCursor = 500;
bench.Run("store/add-evict-full-500traces", () =>
{
    var req = extraRequests[evictCursor++ % extraRequests.Length];
    fullStore.Add(req);
}, warmup: 20, samples: 15, iterationsPerSample: 50);

// Full store listing summaries (GET /api/traces?limit=500 equivalent)
bench.Run("store/list-summaries-500x20", () =>
{
    _ = fullStore.RecentSummaries(500);
}, warmup: 5, samples: 11, iterationsPerSample: 3);

// Live updates: summarizing 200 changed traces from a full store (LiveNotifier batch)
var changedIds200 = fullStore.RecentTraceIds(200);
bench.Run("live/summarize-batch-200traces", () =>
{
    _ = fullStore.GetSummaries(changedIds200);
}, warmup: 5, samples: 11, iterationsPerSample: 5);

// ── Stage 4: Analysing a trace ────────────────────────────────────────────
var demoRecords = Fixtures.ToRecords(demoReq);
var deep2kRecords = Fixtures.ToRecords(trace2kDeepReq);
var wide2kRecords = Fixtures.ToRecords(trace2kWideReq);
var deep5kRecords = Fixtures.ToRecords(trace5kDeepReq);
var wide5kRecords = Fixtures.ToRecords(trace5kWideReq);
var later = DateTimeOffset.FromUnixTimeMilliseconds((long)(Fixtures.Epoch / 1_000_000) + 120_000);

bench.Run("analyze/demo-8spans", () =>
{
    _ = TraceAnalyzer.Analyze(demoRecords[0].TraceId, demoRecords, false, later);
}, warmup: 20, samples: 15, iterationsPerSample: 200);

bench.Run("analyze/summarize-2000spans", () =>
{
    _ = TraceAnalyzer.Summarize(wide2kRecords[0].TraceId, wide2kRecords);
}, warmup: 10, samples: 15, iterationsPerSample: 30);

bench.Run("analyze/wide-2000spans", () =>
{
    _ = TraceAnalyzer.Analyze(wide2kRecords[0].TraceId, wide2kRecords, false, later);
}, warmup: 5, samples: 11, iterationsPerSample: 3);

bench.Run("analyze/deep-2000spans", () =>
{
    _ = TraceAnalyzer.Analyze(deep2kRecords[0].TraceId, deep2kRecords, false, later);
}, warmup: 3, samples: 11, iterationsPerSample: 2);

bench.Run("analyze/summarize-5000spans", () =>
{
    _ = TraceAnalyzer.Summarize(wide5kRecords[0].TraceId, wide5kRecords);
}, warmup: 10, samples: 15, iterationsPerSample: 20);

bench.Run("analyze/wide-5000spans", () =>
{
    _ = TraceAnalyzer.Analyze(wide5kRecords[0].TraceId, wide5kRecords, false, later);
}, warmup: 3, samples: 11, iterationsPerSample: 1);

bench.Run("analyze/deep-5000spans", () =>
{
    _ = TraceAnalyzer.Analyze(deep5kRecords[0].TraceId, deep5kRecords, false, later);
}, warmup: 1, samples: 5, iterationsPerSample: 1);

// ── Stage 5: Finding the source of a span (5,000-line source file) ────────
if (bench.ShouldRun("source/"))
{
    using var largeSrc = Fixtures.BuildLargeSource(5000);
    using var sourceMap = new PdbSourceMap([largeSrc.RootDir]);
    // Prime PE/PDB load once for warm repeated lookup test
    var firstLoc = sourceMap.Resolve(largeSrc.DllPath, largeSrc.Mvid, largeSrc.MethodTokens[0]);
    if (!firstLoc.Found) throw new InvalidOperationException($"Source fixture failed to resolve: {firstLoc.Reason}");

    bench.Run("source/resolve-5000lines-cold", () =>
    {
        using var freshMap = new PdbSourceMap([largeSrc.RootDir]);
        var loc = freshMap.Resolve(largeSrc.DllPath, largeSrc.Mvid, largeSrc.MethodTokens[1]);
        if (!loc.Found) throw new InvalidOperationException(loc.Reason);
    }, warmup: 2, samples: 9, iterationsPerSample: 1);

    var tokenIdx = 0;
    bench.Run("source/resolve-5000lines-warm", () =>
    {
        var token = largeSrc.MethodTokens[tokenIdx++ % largeSrc.MethodTokens.Length];
        var loc = sourceMap.Resolve(largeSrc.DllPath, largeSrc.Mvid, token);
        if (!loc.Found) throw new InvalidOperationException(loc.Reason);
    }, warmup: 3, samples: 11, iterationsPerSample: 1);

    bench.Run("source/endpoint-5000lines-warm", () =>
    {
        var token = largeSrc.MethodTokens[tokenIdx++ % largeSrc.MethodTokens.Length];
        var (loc, text) = sourceMap.ResolveWithText(largeSrc.DllPath, largeSrc.Mvid, token);
        if (!loc.Found || text is null) throw new InvalidOperationException("missing text");
    }, warmup: 3, samples: 11, iterationsPerSample: 1);
}

bench.PrintSummary();
return 0;

static string? GetArg(string[] args, string name)
{
    var idx = Array.IndexOf(args, name);
    return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
}

internal sealed class CountingSink : ISpanSink
{
    public long Bytes;
    public Task SendAsync(ExportTraceServiceRequest request, CancellationToken cancellationToken)
    {
        Interlocked.Add(ref Bytes, request.ToByteArray().Length);
        return Task.CompletedTask;
    }
}

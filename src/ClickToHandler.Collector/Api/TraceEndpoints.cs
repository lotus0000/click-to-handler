using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace ClickToHandler.Collector.Api;

internal static class TraceEndpoints
{
    // System.Text.Json writes nested spans by recursion. A pool thread's stack (1.5 MB on Windows and macOS) runs out just
    // below 2,000 levels on Windows, and a stack overflow ends the process. Spans cannot be nested deeper than their count,
    // so a trace with fewer spans than this is safe on the calling thread.
    private const int DeepTraceSpans = 500;
    private const int DeepTraceStackBytes = 16 * 1024 * 1024;

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/info", (CollectorOptions options, Editor.EditorLauncher editor) => Results.Ok(new
        {
            version = CollectorApp.Version,
            sourceRoots = options.SourceRoots,
            editor = new { kind = editor.Kind, available = editor.Available },
        }));

        app.MapGet("/api/traces", (Store.TraceStore store, int? limit) =>
            store.RecentSummaries(Math.Clamp(limit ?? 50, 1, 500)));

        app.MapGet("/api/traces/{traceId}", (string traceId, Store.TraceStore store, Source.SourceLookup source, IOptions<JsonOptions> json) =>
        {
            if (!store.TryGet(traceId, out var spans, out var truncated)) return Results.NotFound();
            var view = Analysis.TraceAnalyzer.Analyze(traceId, spans, truncated, DateTimeOffset.UtcNow, source);
            try
            {
                return Results.Bytes(ToJson(view, spans.Count, json.Value.SerializerOptions), "application/json; charset=utf-8");
            }
            catch (JsonException)
            {
                return Results.Problem(
                    "This trace is nested more than 2,000 levels deep and cannot be shown.",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });
    }

    internal static byte[] ToJson(Analysis.TraceView view, int spanCount, JsonSerializerOptions options)
    {
        if (spanCount <= DeepTraceSpans) return JsonSerializer.SerializeToUtf8Bytes(view, options);
        byte[] json = [];
        ExceptionDispatchInfo? error = null;
        var writer = new Thread(() =>
        {
            try { json = JsonSerializer.SerializeToUtf8Bytes(view, options); }
            catch (Exception e) { error = ExceptionDispatchInfo.Capture(e); }
        }, DeepTraceStackBytes) { IsBackground = true, Name = "deep trace writer" };
        writer.Start();
        writer.Join();
        error?.Throw();
        return json;
    }
}

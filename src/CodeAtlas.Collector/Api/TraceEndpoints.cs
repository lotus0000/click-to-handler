using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace CodeAtlas.Collector.Api;

internal static class TraceEndpoints
{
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

        app.MapGet("/api/traces/{traceId}", (string traceId, Store.TraceStore store) =>
        {
            if (!store.TryGet(traceId, out var spans, out var truncated)) return Results.NotFound();
            return Results.Ok(Analysis.TraceAnalyzer.Analyze(traceId, spans, truncated, DateTimeOffset.UtcNow));
        });
    }
}

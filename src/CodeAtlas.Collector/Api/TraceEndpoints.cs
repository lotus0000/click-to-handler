using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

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

        app.MapGet("/api/traces/{traceId}", (string traceId, Store.TraceStore store, IOptions<JsonOptions> json) =>
        {
            if (!store.TryGet(traceId, out var spans, out var truncated)) return Results.NotFound();
            var view = Analysis.TraceAnalyzer.Analyze(traceId, spans, truncated, DateTimeOffset.UtcNow);
            try
            {
                return Results.Bytes(JsonSerializer.SerializeToUtf8Bytes(view, json.Value.SerializerOptions), "application/json; charset=utf-8");
            }
            catch (JsonException)
            {
                return Results.Problem(
                    "This trace is nested more than 2,000 levels deep and cannot be shown.",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });
    }
}

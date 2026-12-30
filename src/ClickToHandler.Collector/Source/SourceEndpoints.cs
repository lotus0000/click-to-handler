using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ClickToHandler.Collector.Source;

internal static class SourceEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        // Identity only: the file comes from a verified PDB inside a source root, never from the request.
        app.MapGet("/api/source", (PdbSourceMap map, string assembly, Guid mvid, int token) =>
        {
            var (location, text) = map.ResolveWithText(assembly, mvid, token);
            return Results.Ok(new { location, text });
        });

        // A recorded stack frame, named by its place in the record. The path is never in the request.
        app.MapGet("/api/source/frame", (SourceLookup source, string trace, string span, int exception, int frame) =>
        {
            var (location, text) = source.Frame(trace, span, exception, frame);
            return Results.Ok(new { location, text });
        });
    }
}

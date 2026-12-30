using ClickToHandler.Collector.Source;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ClickToHandler.Collector.Editor;

internal sealed record SessionToken(string Value);

public sealed record OpenRequest(string Assembly, Guid Mvid, int Token);

/// <summary>A recorded stack frame: the exception's number in its span and the frame's number in the exception.</summary>
public sealed record OpenFrameRequest(string Trace, string Span, int Exception, int Frame);

internal static class EditorEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        // No CORS on this route: only same-origin pages can read the token.
        app.MapGet("/api/session", (SessionToken session) => Results.Ok(new { token = session.Value }));

        // Only an identity comes in; file and line come from the verified PDB mapping or from the recorded stack trace.
        app.MapPost("/api/open", (HttpRequest request, OpenRequest body, SessionToken session, CollectorOptions options, PdbSourceMap map, EditorLauncher editor) =>
            OpenAsync(request, session, options, editor, () => map.Resolve(body.Assembly, body.Mvid, body.Token))).Accepts<OpenRequest>("application/json");
        app.MapPost("/api/open/frame", (HttpRequest request, OpenFrameRequest body, SessionToken session, CollectorOptions options, SourceLookup source, EditorLauncher editor) =>
            OpenAsync(request, session, options, editor, () => source.Frame(body.Trace, body.Span, body.Exception, body.Frame).Location)).Accepts<OpenFrameRequest>("application/json");

        static async Task<IResult> OpenAsync(HttpRequest request, SessionToken session, CollectorOptions options, EditorLauncher editor, Func<SourceLocation> resolve)
        {
            if (request.Headers["X-Click-To-Handler-Token"] != session.Value)
                return Results.Problem("Missing or wrong session token.", statusCode: StatusCodes.Status401Unauthorized);
            if (!OriginRule.Allowed(request, options))
                return Results.Problem("This page's origin may not open files.", statusCode: StatusCodes.Status403Forbidden);

            var location = resolve();
            if (!location.Found) return Results.Problem(location.Reason, statusCode: StatusCodes.Status422UnprocessableEntity);

            var (ok, message) = await editor.OpenAsync(location.File!, location.NavigationLine);
            return ok
                ? Results.Ok(new { message, file = location.File, line = location.NavigationLine })
                : Results.Problem(message, statusCode: StatusCodes.Status502BadGateway);
        }
    }
}

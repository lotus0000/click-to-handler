using System.Diagnostics;
using ClickToHandler.Collector.Analysis;
using ClickToHandler.Collector.Source;
using ClickToHandler.Collector.Store;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ClickToHandler.Collector.Agents;

/// <summary>The recorded traces as plain text, for coding agents: over MCP (<see cref="McpCommand"/>) or with curl.</summary>
internal static class AgentEndpoints
{
    public const string Reasons =
        "The usual reasons: the app is not running, it runs a Release build (which records nothing), or the click sends no request.";
    private const string NothingYet = "Nothing has been recorded yet. Ask the user to click in the running app, then try again. " + Reasons;
    private const int MaxOthers = 5;

    public static void Map(WebApplication app)
    {
        var store = app.Services.GetRequiredService<TraceStore>();
        var map = app.Services.GetRequiredService<PdbSourceMap>();
        var options = app.Services.GetRequiredService<CollectorOptions>();
        var stopping = app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        var arrivals = new Arrivals(store);
        var root = PdbSourceMap.RealPath(options.SourceRoots[0]).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        // Runs after the spans are stored and before the sender gets its answer.
        app.Use((context, next) =>
        {
            if (HttpMethods.IsPost(context.Request.Method) && context.Request.Path == "/v1/traces")
                context.Response.OnStarting(() =>
                {
                    arrivals.Stamp();
                    return Task.CompletedTask;
                });
            return next(context);
        });

        app.MapGet("/api/agent/traces", (HttpRequest request, int? limit, string? errors, string? contains) =>
        {
            var wanted = Math.Clamp(limit ?? 10, 1, 50);
            var errorsOnly = errors is "true" or "True" or "1";
            var all = Newest();
            if (all.Count == 0) return Text(NothingYet);
            var found = all.Where(t => !errorsOnly || t.HasError).Select(t => (Summary: t, Spans: SpansFor(t)))
                .Where(t => TraceText.Matches(t.Summary, t.Spans, contains)).Take(wanted).ToList();
            return Text(found.Count > 0
                ? TraceText.List(found, Context(request))
                : $"No recorded trace matches. {all.Count} other trace{(all.Count == 1 ? " is" : "s are")} recorded; ask again without a filter to see them.");
        });

        app.MapGet("/api/agent/traces/latest", (HttpRequest request) => Answer(request, async cancel =>
        {
            var all = Newest();
            if (all.Count == 0) return Text(NothingYet);
            if (all.Find(t => t.Interaction is not null) is { } click) return await TraceAsync(request, click.TraceId, noteIfNoClick: false, cancel);
            var newest = all.Find(t => t.Method is not null) ?? all[0];
            return await TraceAsync(request, newest.TraceId, noteIfNoClick: true, cancel);
        }));

        app.MapGet("/api/agent/traces/{traceId}", (HttpRequest request, string traceId) => OneTrace(request, traceId.ToLowerInvariant(), noteIfNoClick: false));

        app.MapGet("/api/agent/next", (HttpRequest request, int? timeout, string? contains) => Answer(request, async cancel =>
        {
            var seconds = Math.Clamp(timeout ?? 30, 1, 60);
            var started = Stopwatch.GetTimestamp();
            var next = arrivals.Next;
            var before = Newest();
            var known = before.Select(t => t.TraceId).ToHashSet();
            var clicked = before.Where(t => t.Interaction is not null).Select(t => t.TraceId).ToHashSet();
            while (true)
            {
                var clicks = Newest().Where(t => t.Interaction is not null && !clicked.Contains(t.TraceId) && TraceText.Matches(t, SpansFor(t), contains));
                if (clicks.LastOrDefault() is { } click) return await TraceAsync(request, click.TraceId, noteIfNoClick: false, cancel);
                var rest = TimeSpan.FromSeconds(seconds) - Stopwatch.GetElapsedTime(started);
                if (rest <= TimeSpan.Zero) break;
                await Arrivals.WaitAsync(next, rest, cancel);
                next = arrivals.Next;
            }

            var others = Newest().Where(t => !known.Contains(t.TraceId)).ToList();
            if (others.Count == 0) return Text($"Nothing was recorded within {seconds} s. {Reasons}");
            var what = string.IsNullOrWhiteSpace(contains) ? "No click" : $"No click that contains \"{TraceText.Clean(contains, 100)}\"";
            var list = TraceText.List([.. others.Take(MaxOthers).Select(t => (t, SpansFor(t)))], Context(request));
            return Text($"{what} was recorded within {seconds} s. {others.Count} other trace{(others.Count == 1 ? "" : "s")} arrived:\n{list}");
        }));

        List<TraceSummary> Newest() => [.. store.RecentSummaries(int.MaxValue).OrderByDescending(t => t.StartUnixNano)];

        IReadOnlyList<SpanRecord> SpansFor(TraceSummary summary) => store.TryGet(summary.TraceId, out var spans, out _) ? spans : [];

        async Task<IResult> TraceAsync(HttpRequest request, string traceId, bool noteIfNoClick, CancellationToken cancel)
        {
            await arrivals.QuietAsync(traceId, cancel);
            return OneTrace(request, traceId, noteIfNoClick);
        }

        IResult OneTrace(HttpRequest request, string traceId, bool noteIfNoClick)
        {
            if (!store.TryGet(traceId, out var spans, out var truncated))
                return Text($"There is no trace \"{TraceText.Clean(traceId, 40)}\". It may be too old, or the viewer was restarted; list the traces to see what is recorded.", StatusCodes.Status404NotFound);
            var view = TraceAnalyzer.Analyze(traceId, spans, truncated, DateTimeOffset.UtcNow);
            var note = noteIfNoClick && view.Summary.Interaction is null ? "No click has been recorded. This is the newest request." : null;
            return Text(TraceText.Trace(view, Context(request), note));
        }

        TextContext Context(HttpRequest request) => new(Locate, PathOf, DateTimeOffset.UtcNow,
            options.PublicUrl?.ToString() ?? $"{request.Scheme}://{request.Host}/", options.SourceRoots[0]);

        SourceLocation Locate(CodeRef code)
        {
            try { return map.Resolve(code.Assembly, Guid.TryParse(code.Mvid, out var mvid) ? mvid : Guid.Empty, unchecked((int)code.Token)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
            {
                return SourceLocation.Refused("The source could not be read; a build may be running.");
            }
        }

        string? PathOf(string file)
        {
            if (!Path.IsPathFullyQualified(file) || !map.IsAllowed(file)) return null;
            var real = PdbSourceMap.RealPath(file);
            return real.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                ? real[root.Length..].Replace('\\', '/')
                : file;
        }

        // An answer that waits ends when the caller hangs up or the viewer stops.
        async Task<IResult> Answer(HttpRequest request, Func<CancellationToken, Task<IResult>> answer)
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(request.HttpContext.RequestAborted, stopping);
            try { return await answer(cancel.Token); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                return Text("The viewer is closing.", StatusCodes.Status503ServiceUnavailable);
            }
        }
    }

    private static IResult Text(string text, int status = StatusCodes.Status200OK) =>
        Results.Text(text + "\n", "text/plain; charset=utf-8", statusCode: status);
}

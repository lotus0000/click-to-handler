using System.Globalization;
using ClickToHandler.Collector.Source;
using ClickToHandler.Collector.Store;

namespace ClickToHandler.Collector.Analysis;

/// <summary>
/// Turns stored spans into what the viewer shows. Everything here is derived from span data only; anything that cannot
/// be shown from evidence becomes a <see cref="Gap"/> worded as unknown.
/// </summary>
public static class TraceAnalyzer
{
    public const string MissingParent = "Parent span not received yet: it may still be in an export batch, sampled out, or its export failed.";
    public const string NoServerSpan = "No server span received for this request. The backend may not be instrumented, the span may be sampled out, or its export was delayed or failed.";
    public const string ParentCycle = "This span's parent links form a cycle, so where it belongs in the tree is unknown.";
    public const string HandlerNotRecorded = "The method has no step of its own. Add `.WithClickToHandlerSpan()` to the endpoint to see it; a filter such as validation may also have answered first.";
    /// <summary>Set by the browser on a request to another origin that it left unchanged, so the server could not join it.</summary>
    internal const string OriginAttribute = "click_to_handler.request.origin";
    private const ulong ServerSpanGraceNanos = 5_000_000_000UL;

    internal static TraceView Analyze(string traceId, IReadOnlyList<SpanRecord> spans, bool truncated, DateTimeOffset now, SourceLookup? source = null)
    {
        var count = spans.Count;
        var summary = Summarize(traceId, spans);

        var idToIndex = new Dictionary<string, int>(count, StringComparer.Ordinal);
        for (var i = 0; i < count; i++) idToIndex.Add(spans[i].SpanId, i);

        var parentIndex = new int[count];
        for (var i = 0; i < count; i++)
        {
            var parentId = spans[i].ParentSpanId;
            parentIndex[i] = parentId is not null && idToIndex.TryGetValue(parentId, out var p) ? p : -1;
        }

        // Three-state cycle detection in O(N):
        // 0 = unvisited, 1 = on current path, 2 = acyclic (including spans merely below a cycle), 3 = on a cycle.
        var state = new byte[count];
        var path = new List<int>();
        for (var i = 0; i < count; i++)
        {
            if (state[i] != 0) continue;
            path.Clear();
            var cur = i;
            while (cur >= 0 && state[cur] == 0)
            {
                state[cur] = 1;
                path.Add(cur);
                cur = parentIndex[cur];
            }

            if (cur >= 0 && state[cur] == 1)
            {
                var cycleStart = path.IndexOf(cur);
                for (var k = 0; k < cycleStart; k++) state[path[k]] = 2;
                for (var k = cycleStart; k < path.Count; k++) state[path[k]] = 3;
            }
            else
            {
                for (var k = 0; k < path.Count; k++) state[path[k]] = 2;
            }
        }

        var childLists = new List<int>?[count];
        var rootIndices = new List<int>();
        for (var i = 0; i < count; i++)
        {
            var p = parentIndex[i];
            if (p >= 0 && state[i] != 3)
            {
                (childLists[p] ??= []).Add(i);
            }
            else
            {
                rootIndices.Add(i);
            }
        }

        int CompareByStartStable(int a, int b)
        {
            var cmp = spans[a].StartUnixNano.CompareTo(spans[b].StartUnixNano);
            return cmp != 0 ? cmp : a.CompareTo(b);
        }

        if (rootIndices.Count > 1) rootIndices.Sort(CompareByStartStable);
        for (var i = 0; i < count; i++)
        {
            if (childLists[i] is { Count: > 1 } list) list.Sort(CompareByStartStable);
        }

        // Build iterative traversal order (parents before children) so we can construct NodeViews bottom-up
        // without recursion depth limits and propagate descendant flags in O(1) per node.
        var order = new int[count];
        var orderPos = 0;
        var stack = new Stack<int>(Math.Min(count, 64));
        for (var i = rootIndices.Count - 1; i >= 0; i--) stack.Push(rootIndices[i]);
        while (stack.Count > 0)
        {
            var idx = stack.Pop();
            order[orderPos++] = idx;
            if (childLists[idx] is { } kids)
            {
                for (var i = kids.Count - 1; i >= 0; i--) stack.Push(kids[i]);
            }
        }

        var nowNanos = (ulong)now.ToUnixTimeMilliseconds() * 1_000_000;
        var places = new Dictionary<CodeRef, SourceLocation>();
        var frames = source is null ? null : OwnFrames(spans, source);
        var named = frames is null ? null : NamedByStack(spans, parentIndex, state, frames, source!, places);
        var nodes = new NodeView[count];
        var hasServerDesc = new bool[count];
        var hasHandlerOrActionDesc = new bool[count];

        for (var pos = orderPos - 1; pos >= 0; pos--)
        {
            var idx = order[pos];
            var span = spans[idx];
            var kidIndices = childLists[idx];
            NodeView[] kids;
            var childHasServer = false;
            var childHasHandlerOrAction = false;

            if (kidIndices is { Count: > 0 })
            {
                kids = new NodeView[kidIndices.Count];
                for (var k = 0; k < kidIndices.Count; k++)
                {
                    var kidIdx = kidIndices[k];
                    var kidView = nodes[kidIdx];
                    kids[k] = kidView;
                    if (kidView.Kind == "server" || hasServerDesc[kidIdx]) childHasServer = true;
                    if (kidView.Kind is "handler" or "action" || hasHandlerOrActionDesc[kidIdx]) childHasHandlerOrAction = true;
                }
            }
            else
            {
                kids = [];
            }

            hasServerDesc[idx] = childHasServer;
            hasHandlerOrActionDesc[idx] = childHasHandlerOrAction;

            var kind = KindOf(span);
            var code = CodeOf(span);
            IReadOnlyList<ExceptionView> exceptions = [];
            if (source is not null)
            {
                exceptions = ExceptionsOf(frames![idx], code, source, places);
                if (named!.Contains(idx) && !childHasHandlerOrAction && code is not null) code = code with { Evidence = "stack" };
                if (code?.Function == StackFrames.InlineLambda && Locate(code, source, places) is { Found: true, File: { } file } place)
                    code = code with { Place = $"{Path.GetFileName(file)}:{place.NavigationLine}" };
            }
            List<Gap>? gaps = null;

            if (span.ParentSpanId is not null && parentIndex[idx] < 0)
                (gaps ??= []).Add(new("missing-parent", MissingParent));
            if (state[idx] == 3)
                (gaps ??= []).Add(new("parent-cycle", ParentCycle));
            if (kind == "browser-request" && !childHasServer && span.Attributes.GetValueOrDefault(OriginAttribute) is string origin)
                (gaps ??= []).Add(new("other-origin", OtherOrigin(origin, answered: span.Attributes.ContainsKey("http.response.status_code"))));
            else if (kind is "browser-request" or "http-client" && !childHasServer && nowNanos > span.EndUnixNano + ServerSpanGraceNanos)
                (gaps ??= []).Add(new("no-server-span", NoServerSpan));
            if (kids.Length > 0 && UncoveredSorted(span, kids) is var ms and >= 1)
                (gaps ??= []).Add(new("uncovered-time", UncoveredTime(ms), ms));
            if (kind == "endpoint" && code?.Evidence == "routing" && !childHasHandlerOrAction)
                (gaps ??= []).Add(new("handler-not-recorded", HandlerNotRecorded));

            span.Attributes.TryGetValue("click_to_handler.correlation", out var correlationObj);
            nodes[idx] = new NodeView(span, kind, "executed", correlationObj as string, code, gaps is null ? [] : gaps, kids) { Exceptions = exceptions };
        }

        var rootViews = new NodeView[rootIndices.Count];
        for (var i = 0; i < rootIndices.Count; i++) rootViews[i] = nodes[rootIndices[i]];
        return new TraceView(summary, rootViews, truncated, Explainer.Explain(summary, rootViews));
    }

    internal static string UncoveredTime(double ms) =>
        $"{ms.ToString("0.0", CultureInfo.InvariantCulture)} ms were spent in this step itself or in calls that are not recorded, such as your own services.";

    // Without an answer nobody knows whether the request arrived.
    internal static string OtherOrigin(string origin, bool answered) =>
        $"This request went to {origin}, another origin{(answered ? ", so its server steps are" : ". If it arrived, its server steps are")} a separate entry. "
        + $"To join them, set `clickToHandler({{ propagateTo: ['{origin}'] }})` in the Vite config. The API's CORS policy must allow the `traceparent` header; `AllowAnyHeader()` does.";

    /// <summary>The name to show for a step: an inline endpoint is named by its place.</summary>
    internal static string NameOf(NodeView node) =>
        node.Code?.Place is { } place ? node.Span.Name.Replace(StackFrames.InlineLambda, place) : node.Span.Name;

    private static SourceLocation Locate(CodeRef code, SourceLookup source, Dictionary<CodeRef, SourceLocation> places) =>
        places.TryGetValue(code with { Evidence = "" }, out var place) ? place : places[code with { Evidence = "" }] = source.Locate(code);

    /// <summary>Per span, the app's own frames of each recorded exception; null for a span without one.</summary>
    private static List<StackFrame>[]?[] OwnFrames(IReadOnlyList<SpanRecord> spans, SourceLookup source)
    {
        var paths = new Dictionary<string, string?>(StringComparer.Ordinal);
        var frames = new List<StackFrame>[]?[spans.Count];
        for (var i = 0; i < spans.Count; i++)
            if (spans[i].Events.Any(e => e.Name == "exception"))
                frames[i] = [.. spans[i].Events.Where(e => e.Name == "exception").Select(e => StackFrames.Own(e, PathOf, int.MaxValue))];
        return frames;

        string? PathOf(string file) => paths.TryGetValue(file, out var path) ? path : paths[file] = source.PathOf(file);
    }

    /// <summary>
    /// The endpoints whose method a recorded stack trace names, so it did run. The exception may stand on a step inside the
    /// endpoint or on one around it, up to the request the server received: another request may have come to the same method.
    /// </summary>
    private static HashSet<int> NamedByStack(IReadOnlyList<SpanRecord> spans, int[] parents, byte[] state, List<StackFrame>[]?[] frames,
        SourceLookup source, Dictionary<CodeRef, SourceLocation> places)
    {
        var named = new HashSet<int>();
        for (var i = 0; i < spans.Count; i++)
        {
            var routed = Routed(i);
            if (frames[i] is null && !routed) continue;
            for (var up = i; up >= 0 && state[up] != 3 && spans[up].Service == spans[i].Service; up = parents[up])
            {
                if (frames[i] is not null && Routed(up)) Check(up, frames[i]!);
                if (routed && frames[up] is not null) Check(i, frames[up]!);
                if (spans[up].Kind == "server") break;
            }
        }
        return named;

        bool Routed(int index) => KindOf(spans[index]) == "endpoint" && CodeOf(spans[index])?.Evidence == "routing";

        void Check(int endpoint, List<StackFrame>[] exceptions)
        {
            if (named.Contains(endpoint) || exceptions.All(e => e.Count == 0)) return;
            var method = Locate(CodeOf(spans[endpoint])!, source, places);
            if (exceptions.Any(e => e.Any(f => StackFrames.IsIn(f, method)))) named.Add(endpoint);
        }
    }

    private static IReadOnlyList<ExceptionView> ExceptionsOf(List<StackFrame>[]? exceptions, CodeRef? code, SourceLookup source, Dictionary<CodeRef, SourceLocation> places)
    {
        if (exceptions is null) return [];
        var method = code is null || exceptions.All(e => e.Count == 0) ? null : Locate(code, source, places);
        return [.. exceptions.Select(frames => new ExceptionView([.. frames.Take(StackFrames.MaxShown)
            .Select(f => new FrameView(f.Function, f.Path, f.Line, f.Thrown, method is not null && StackFrames.IsIn(f, method)))]))];
    }

    public static TraceSummary Summarize(string traceId, IReadOnlyList<SpanRecord> spans)
    {
        if (spans.Count == 0) throw new InvalidOperationException("Sequence contains no elements.");
        return Summarize(traceId, spans, spans.Count);
    }

    internal static TraceSummary Summarize(string traceId, IEnumerable<SpanRecord> spans, int count)
    {
        SpanRecord? interaction = null;
        SpanRecord? server = null;
        SpanRecord? otherOrigin = null;
        var minStart = ulong.MaxValue;
        var maxEnd = 0UL;
        string? sampling = null;
        var hasError = false;
        var seenAny = false;

        foreach (var s in spans)
        {
            seenAny = true;
            if (interaction is null && s.Attributes.ContainsKey("click_to_handler.interaction.name"))
                interaction = s;
            if (s.Kind == "server" && (server is null || s.StartUnixNano < server.StartUnixNano))
                server = s;
            if (s.Attributes.ContainsKey(OriginAttribute) && KindOf(s) == "browser-request" && (otherOrigin is null || s.StartUnixNano < otherOrigin.StartUnixNano))
                otherOrigin = s;
            if (s.StartUnixNano < minStart) minStart = s.StartUnixNano;
            if (s.EndUnixNano > maxEnd) maxEnd = s.EndUnixNano;
            if (sampling is null && s.Resource.TryGetValue("click_to_handler.sampling", out var sampObj) && sampObj is string sampStr)
                sampling = sampStr;
            if (IsFailed(s)) hasError = true;
        }

        if (!seenAny) throw new InvalidOperationException("Sequence contains no elements.");

        return new TraceSummary(
            traceId, minStart, (maxEnd - minStart) / 1_000_000.0,
            interaction?.Attributes["click_to_handler.interaction.name"] as string,
            interaction?.Attributes.GetValueOrDefault("click_to_handler.correlation") as string,
            server?.Attributes.GetValueOrDefault("http.request.method") as string,
            server?.Attributes.GetValueOrDefault("http.route") as string,
            server?.Attributes.GetValueOrDefault("http.response.status_code") as long?,
            hasError,
            count,
            sampling ?? "unknown",
            server is null && otherOrigin?.Attributes[OriginAttribute] is string origin
                ? new(origin, otherOrigin.Attributes.GetValueOrDefault("http.request.method") as string,
                    otherOrigin.Attributes.GetValueOrDefault("url.path") as string, otherOrigin.Attributes.GetValueOrDefault("http.response.status_code") as long?)
                : null);
    }

    /// <summary>True when the span status is error or its HTTP status is 5xx. An exception event alone is not a failure.</summary>
    public static bool IsFailed(SpanRecord span) =>
        span.Status == "error" || (span.Attributes.GetValueOrDefault("http.response.status_code") as long?) >= 500;

    /// <summary>A browser's question whether a request to another origin is allowed. One that was refused explains a failed click, so it does not count.</summary>
    internal static bool IsAcceptedPreflight(TraceSummary summary) => summary is { Method: "OPTIONS", StatusCode: < 400 };

    internal static string KindOf(SpanRecord span)
    {
        var a = span.Attributes;
        if (a.ContainsKey("click_to_handler.interaction.name")) return "interaction";
        if (a.TryGetValue("click_to_handler.component", out var comp) && comp is "endpoint" or "action" or "handler")
            return (string)comp;
        if (a.ContainsKey("db.system.name") || a.ContainsKey("db.system")) return "database";
        if (span.Kind == "server") return "server";
        if (span.Kind == "client" && a.ContainsKey("http.request.method"))
            return span.Scope == "click-to-handler-web" ? "browser-request" : "http-client";
        return "internal";
    }

    internal static CodeRef? CodeOf(SpanRecord span)
    {
        var a = span.Attributes;
        if (!a.TryGetValue("click_to_handler.code.token", out var tokenObj) || tokenObj is not long token) return null;
        return new CodeRef(
            a.GetValueOrDefault("click_to_handler.code.assembly_path") as string ?? "",
            a.GetValueOrDefault("click_to_handler.code.mvid") as string ?? "",
            token,
            a.GetValueOrDefault("click_to_handler.code.function") as string ?? "",
            a.GetValueOrDefault("click_to_handler.code.evidence") as string ?? "executed");
    }

    // Children are already sorted by StartUnixNano.
    private static double UncoveredSorted(SpanRecord span, NodeView[] children)
    {
        ulong covered = 0, curStart = 0, curEnd = 0;
        var started = false;
        var spanStart = span.StartUnixNano;
        var spanEnd = span.EndUnixNano;
        for (var i = 0; i < children.Length; i++)
        {
            var childSpan = children[i].Span;
            var s = Math.Max(childSpan.StartUnixNano, spanStart);
            var e = Math.Min(childSpan.EndUnixNano, spanEnd);
            if (e <= s) continue;
            if (!started || s > curEnd)
            {
                if (started) covered += curEnd - curStart;
                (curStart, curEnd, started) = (s, e, true);
            }
            else if (e > curEnd) curEnd = e;
        }
        if (started) covered += curEnd - curStart;
        return (spanEnd - spanStart - covered) / 1_000_000.0;
    }
}

using System.Globalization;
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
    public const string HandlerNotRecorded = "The handler's execution was not recorded: there is no handler or action span. A filter such as validation may have ended the request first, or WithClickToHandlerSpan is not enabled for this endpoint.";
    private const ulong ServerSpanGraceNanos = 5_000_000_000UL;

    public static TraceView Analyze(string traceId, IReadOnlyList<SpanRecord> spans, bool truncated, DateTimeOffset now)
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
            List<Gap>? gaps = null;

            if (span.ParentSpanId is not null && parentIndex[idx] < 0)
                (gaps ??= []).Add(new("missing-parent", MissingParent));
            if (state[idx] == 3)
                (gaps ??= []).Add(new("parent-cycle", ParentCycle));
            if (kind is "browser-request" or "http-client" && !childHasServer && nowNanos > span.EndUnixNano + ServerSpanGraceNanos)
                (gaps ??= []).Add(new("no-server-span", NoServerSpan));
            if (kids.Length > 0 && UncoveredSorted(span, kids) is var ms and >= 1)
                (gaps ??= []).Add(new("uncovered-time", $"{ms.ToString("0.0", CultureInfo.InvariantCulture)} ms of this span is not covered by any child span. That time is unexplained by telemetry; it does not mean nothing ran.", ms));
            if (kind == "endpoint" && code?.Evidence == "routing" && !childHasHandlerOrAction)
                (gaps ??= []).Add(new("handler-not-recorded", HandlerNotRecorded));

            span.Attributes.TryGetValue("click_to_handler.correlation", out var correlationObj);
            nodes[idx] = new NodeView(span, kind, "executed", correlationObj as string, code, gaps is null ? [] : gaps, kids);
        }

        var rootViews = new NodeView[rootIndices.Count];
        for (var i = 0; i < rootIndices.Count; i++) rootViews[i] = nodes[rootIndices[i]];
        return new TraceView(summary, rootViews, truncated, Explainer.Explain(summary, rootViews));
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
            sampling ?? "unknown");
    }

    /// <summary>True when the span status is error or its HTTP status is 5xx. An exception event alone is not a failure.</summary>
    public static bool IsFailed(SpanRecord span) =>
        span.Status == "error" || (span.Attributes.GetValueOrDefault("http.response.status_code") as long?) >= 500;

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

    private static CodeRef? CodeOf(SpanRecord span)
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

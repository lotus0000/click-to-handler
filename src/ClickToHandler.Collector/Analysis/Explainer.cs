using System.Globalization;

namespace ClickToHandler.Collector.Analysis;

/// <summary>
/// Deterministic explanation built only from recorded spans. Each line lists the spans it is based on.
/// Routing metadata and timing-based links are worded as such; nothing unrecorded is stated as fact.
/// </summary>
public static class Explainer
{
    private static string Ms(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
    private static string Sentence(string? text) => text is not null && text.EndsWith('.') ? text : text + ".";

    public static IReadOnlyList<ExplainLine> Explain(TraceSummary summary, IReadOnlyList<NodeView> roots)
    {
        // Iterative pre-order flatten: safe on deep chains (5,000+ spans) and O(N).
        var nodes = new List<NodeView>(Math.Max(summary.SpanCount, roots.Count));
        var parentOf = new List<int>(Math.Max(summary.SpanCount, roots.Count));
        var stack = new Stack<(NodeView Node, int ParentIdx)>(Math.Min(Math.Max(roots.Count, 16), 64));
        for (var i = roots.Count - 1; i >= 0; i--) stack.Push((roots[i], -1));
        while (stack.Count > 0)
        {
            var (node, pIdx) = stack.Pop();
            var idx = nodes.Count;
            nodes.Add(node);
            parentOf.Add(pIdx);
            var kids = node.Children;
            for (var i = kids.Count - 1; i >= 0; i--) stack.Push((kids[i], idx));
        }

        // Propagate whether each node has any descendant with Code.Evidence == "executed" in O(N) bottom-up.
        var hasExecutedDescendant = new bool[nodes.Count];
        for (var i = nodes.Count - 1; i >= 0; i--)
        {
            var p = parentOf[i];
            if (p >= 0 && (hasExecutedDescendant[i] || nodes[i].Code?.Evidence == "executed"))
                hasExecutedDescendant[p] = true;
        }

        var lines = new List<ExplainLine>();
        NodeView? interaction = null;
        List<NodeView>? database = null;
        List<NodeView>? calls = null;
        NodeView? top0 = null, top1 = null, top2 = null;

        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (interaction is null && node.Kind == "interaction") interaction = node;
            if (node.Kind == "database") (database ??= []).Add(node);
            else if (node.Kind == "http-client") (calls ??= []).Add(node);

            if (node.Kind != "interaction")
            {
                var dur = node.Span.DurationMs;
                if (top0 is null || dur > top0.Span.DurationMs)
                {
                    top2 = top1; top1 = top0; top0 = node;
                }
                else if (top1 is null || dur > top1.Span.DurationMs)
                {
                    top2 = top1; top1 = node;
                }
                else if (top2 is null || dur > top2.Span.DurationMs)
                {
                    top2 = node;
                }
            }
        }

        lines.Add(interaction is null
            ? new("entry", "No browser interaction was captured for this trace.", [])
            : new("entry", interaction.Correlation switch
            {
                "explicit" => $"The interaction \"{summary.Interaction}\" triggered this request (explicit link).",
                "heuristic" => $"The interaction \"{summary.Interaction}\" likely triggered this request (linked by timing, not proven).",
                _ => $"The interaction \"{summary.Interaction}\" is linked to this request (how it was linked is not recorded).",
            }, [interaction.Span.SpanId]));

        for (var i = 0; i < nodes.Count; i++)
        {
            var server = nodes[i];
            if (server.Kind != "server") continue;
            var a = server.Span.Attributes;
            var subject = a.GetValueOrDefault("http.request.method") is string method
                ? $"{method} {a.GetValueOrDefault("http.route") ?? server.Span.Name}"
                : $"Request {a.GetValueOrDefault("http.route") ?? server.Span.Name}";
            lines.Add(new("request", a.GetValueOrDefault("http.response.status_code") is { } status
                ? $"{subject} returned {status} in {Ms(server.Span.DurationMs)} ms."
                : $"{subject} finished in {Ms(server.Span.DurationMs)} ms (status not recorded).",
                [server.Span.SpanId]));
        }

        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.Code?.Evidence == "executed")
                lines.Add(new("executed", $"Executed {node.Code.Place ?? node.Code.Function} ({node.Kind}).", [node.Span.SpanId]));
            else if (node.Code?.Evidence == "stack")
                lines.Add(new("executed", $"{node.Code.Place ?? node.Code.Function} ran: the stack trace names it.", [node.Span.SpanId]));
        }

        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.Code?.Evidence == "routing" && !hasExecutedDescendant[i])
                lines.Add(new("routing", $"Routed to {node.Code.Place ?? node.Code.Function}; whether it ran is not recorded.", [node.Span.SpanId]));
        }

        if (database is { Count: > 0 })
        {
            var groupIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            var groupNames = new List<string>();
            var groupCounts = new List<int>();
            var dbIds = new string[database.Count];
            for (var i = 0; i < database.Count; i++)
            {
                var db = database[i];
                dbIds[i] = db.Span.SpanId;
                var name = db.Span.Name;
                if (groupIndex.TryGetValue(name, out var gi)) groupCounts[gi]++;
                else
                {
                    groupIndex[name] = groupNames.Count;
                    groupNames.Add(name);
                    groupCounts.Add(1);
                }
            }
            var parts = new string[groupNames.Count];
            for (var i = 0; i < groupNames.Count; i++) parts[i] = $"{groupNames[i]} ×{groupCounts[i]}";
            lines.Add(new("database",
                $"{database.Count} database operation{(database.Count == 1 ? "" : "s")}: {string.Join(", ", parts)}.",
                dbIds));
        }

        if (calls is { Count: > 0 })
        {
            var described = new string[calls.Count];
            var callIds = new string[calls.Count];
            for (var i = 0; i < calls.Count; i++)
            {
                var n = calls[i];
                callIds[i] = n.Span.SpanId;
                described[i] = $"{n.Span.Attributes.GetValueOrDefault("http.request.method")} {n.Span.Attributes.GetValueOrDefault("url.full") ?? n.Span.Name} → {n.Span.Attributes.GetValueOrDefault("http.response.status_code") ?? "no status"}";
            }
            lines.Add(new("http",
                $"{calls.Count} outgoing HTTP call{(calls.Count == 1 ? "" : "s")}: {string.Join(", ", described)}.",
                callIds));
        }

        if (top0 is not null)
        {
            NodeView[] slowest = top2 is not null ? [top0, top1!, top2] : top1 is not null ? [top0, top1] : [top0];
            var slowestText = new string[slowest.Length];
            var slowestIds = new string[slowest.Length];
            for (var i = 0; i < slowest.Length; i++)
            {
                slowestText[i] = $"{TraceAnalyzer.NameOf(slowest[i])} ({Ms(slowest[i].Span.DurationMs)} ms)";
                slowestIds[i] = slowest[i].Span.SpanId;
            }
            lines.Add(new("slowest", $"Slowest recorded operations: {string.Join(", ", slowestText)}.", slowestIds));
        }

        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            var events = node.Span.Events;
            for (var j = 0; j < events.Count; j++)
            {
                var ev = events[j];
                if (ev.Name == "exception")
                    lines.Add(new("exception",
                        $"{TraceAnalyzer.NameOf(node)} recorded {ev.Attributes.GetValueOrDefault("exception.type")}: {Sentence(ev.Attributes.GetValueOrDefault("exception.message") as string)}",
                        [node.Span.SpanId]));
            }
        }

        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            var gaps = node.Gaps;
            for (var j = 0; j < gaps.Count; j++)
                lines.Add(new("visibility", $"{TraceAnalyzer.NameOf(node)}: {gaps[j].Message}", [node.Span.SpanId]));
        }

        if (summary.Sampling == "app")
            lines.Add(new("sampling", "Only requests that your app's own sampler records are visible.", []));

        return lines;
    }
}

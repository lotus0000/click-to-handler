using System.Globalization;
using System.Text;
using System.Text.Json;
using ClickToHandler.Collector.Analysis;
using ClickToHandler.Collector.Api;
using ClickToHandler.Collector.Store;
using ClickToHandler.Collector.Tests.Support;
using SpanKind = OpenTelemetry.Proto.Trace.V1.Span.Types.SpanKind;

namespace ClickToHandler.Collector.Tests;

public class AnalyzerTests
{
    private static readonly string T = TestOtlp.TraceId(1);
    private static readonly DateTimeOffset Later = DateTimeOffset.FromUnixTimeMilliseconds((long)(TestOtlp.Epoch / 1_000_000) + 60_000);

    private static IReadOnlyList<SpanRecord> Spans(params (string Service, string Scope, OpenTelemetry.Proto.Trace.V1.Span Span)[] spans)
    {
        var store = new TraceStore(new StoreLimits());
        foreach (var (service, scope, span) in spans) store.Add(TestOtlp.Request(service, scope, [span]));
        return store.Get(T)!;
    }

    private static IEnumerable<NodeView> All(IEnumerable<NodeView> nodes) => nodes.SelectMany(n => All(n.Children).Prepend(n));

    // A browser interaction → fetch → server → endpoint (routing) → handler (executed) → database.
    private static IReadOnlyList<SpanRecord> CreateOrder(bool withHandler = true) => Spans(
        ("web", "click-to-handler-web", TestOtlp.Span(T, TestOtlp.SpanId(1), null, "interaction: Create order", SpanKind.Internal, 0, 0,
            ("click_to_handler.interaction.name", "Create order"), ("click_to_handler.correlation", "explicit"))),
        ("web", "click-to-handler-web", TestOtlp.Span(T, TestOtlp.SpanId(2), TestOtlp.SpanId(1), "POST /api/orders", SpanKind.Client, 1, 50,
            ("http.request.method", "POST"), ("click_to_handler.correlation", "explicit"), ("http.response.status_code", 201))),
        ("api", "Microsoft.AspNetCore", TestOtlp.Span(T, TestOtlp.SpanId(3), TestOtlp.SpanId(2), "POST /api/orders", SpanKind.Server, 2, 48,
            ("http.request.method", "POST"), ("http.route", "/api/orders"), ("http.response.status_code", 201))),
        ("api", "ClickToHandler.Components", TestOtlp.Span(T, TestOtlp.SpanId(4), TestOtlp.SpanId(3), "endpoint POST /api/orders", SpanKind.Internal, 3, 47,
            ("click_to_handler.component", "endpoint"), ("click_to_handler.code.function", "Shop.OrderEndpoints.Create"), ("click_to_handler.code.mvid", "m"),
            ("click_to_handler.code.token", 100663300), ("click_to_handler.code.assembly_path", "/app/Shop.dll"), ("click_to_handler.code.evidence", "routing"))),
        withHandler
            ? ("api", "ClickToHandler.Components", TestOtlp.Span(T, TestOtlp.SpanId(5), TestOtlp.SpanId(4), "handler OrderEndpoints.Create", SpanKind.Internal, 4, 46,
                ("click_to_handler.component", "handler"), ("click_to_handler.code.function", "Shop.OrderEndpoints.Create"), ("click_to_handler.code.mvid", "m"),
                ("click_to_handler.code.token", 100663300), ("click_to_handler.code.assembly_path", "/app/Shop.dll"), ("click_to_handler.code.evidence", "executed")))
            : ("api", "Microsoft.AspNetCore", TestOtlp.Span(T, TestOtlp.SpanId(9), TestOtlp.SpanId(4), "unused", SpanKind.Internal, 4, 4)),
        ("api", "Npgsql", TestOtlp.Span(T, TestOtlp.SpanId(6), withHandler ? TestOtlp.SpanId(5) : TestOtlp.SpanId(4), "INSERT orders", SpanKind.Client, 10, 30,
            ("db.system.name", "postgresql"), ("db.query.summary", "INSERT orders"))));

    [Fact]
    public void Builds_the_tree_from_span_ids_with_kinds()
    {
        var view = TraceAnalyzer.Analyze(T, CreateOrder(), truncated: false, Later);

        var root = Assert.Single(view.Roots);
        Assert.Equal("interaction", root.Kind);
        Assert.Equal(["interaction", "browser-request", "server", "endpoint", "handler", "database"],
            All(view.Roots).Select(n => n.Kind));
        Assert.All(All(view.Roots), n => Assert.Equal("executed", n.Evidence));
    }

    [Fact]
    public void Method_identity_keeps_its_evidence_kind_and_correlation_is_exposed()
    {
        var nodes = All(TraceAnalyzer.Analyze(T, CreateOrder(), false, Later).Roots).ToList();

        Assert.Equal("routing", nodes.Single(n => n.Kind == "endpoint").Code!.Evidence);
        Assert.Equal("executed", nodes.Single(n => n.Kind == "handler").Code!.Evidence);
        Assert.Equal(100663300, nodes.Single(n => n.Kind == "handler").Code!.Token);
        Assert.Equal("explicit", nodes.Single(n => n.Kind == "browser-request").Correlation);
        Assert.Null(nodes.Single(n => n.Kind == "database").Code);
    }

    [Fact]
    public void Summary_names_the_interaction_request_and_sampling()
    {
        var summary = TraceAnalyzer.Summarize(T, CreateOrder());

        Assert.Equal("Create order", summary.Interaction);
        Assert.Equal("explicit", summary.Correlation);
        Assert.Equal(("POST", "/api/orders", 201L), (summary.Method, summary.Route, summary.StatusCode));
        Assert.Equal(50, summary.DurationMs);
        Assert.False(summary.HasError);
        Assert.Equal(6, summary.SpanCount);
        Assert.Equal("unknown", summary.Sampling); // these test spans carry no click_to_handler.sampling resource attribute
    }

    [Fact]
    public void A_missing_parent_is_a_root_with_a_gap()
    {
        var view = TraceAnalyzer.Analyze(T, Spans(("api", "s", TestOtlp.Span(T, TestOtlp.SpanId(2), TestOtlp.SpanId(1), "orphan"))), false, Later);

        var gap = Assert.Single(Assert.Single(view.Roots).Gaps);
        Assert.Equal("missing-parent", gap.Kind);
        Assert.Equal("Parent span not received yet: it may still be in an export batch, sampled out, or its export failed.", gap.Message);
        Assert.Null(gap.Ms);
    }

    [Fact]
    public void Uncovered_time_is_reported_with_honest_wording()
    {
        var view = TraceAnalyzer.Analyze(T, CreateOrder(), false, Later);

        var handler = All(view.Roots).Single(n => n.Kind == "handler");
        var gap = Assert.Single(handler.Gaps);
        Assert.Equal("uncovered-time", gap.Kind);
        Assert.Equal(22.0, gap.Ms);
        Assert.Equal("22.0 ms of this span is not covered by any child span. That time is unexplained by telemetry; it does not mean nothing ran.", gap.Message);
    }

    [Fact]
    public void An_http_client_span_without_a_server_child_gets_a_gap_only_after_five_seconds()
    {
        var spans = Spans(("web", "click-to-handler-web", TestOtlp.Span(T, TestOtlp.SpanId(1), null, "GET /x", SpanKind.Client, 0, 10, ("http.request.method", "GET"))));
        var justEnded = DateTimeOffset.FromUnixTimeMilliseconds((long)(TestOtlp.Epoch / 1_000_000) + 1_000);

        Assert.Empty(TraceAnalyzer.Analyze(T, spans, false, justEnded).Roots[0].Gaps);
        var gap = Assert.Single(TraceAnalyzer.Analyze(T, spans, false, Later).Roots[0].Gaps);
        Assert.Equal("No server span received for this request. The backend may not be instrumented, the span may be sampled out, or its export was delayed or failed.", gap.Message);
        Assert.Null(gap.Ms);
    }

    [Fact]
    public void Database_client_spans_never_get_the_no_server_span_gap()
    {
        var spans = Spans(("api", "Npgsql", TestOtlp.Span(T, TestOtlp.SpanId(1), null, "SELECT t", SpanKind.Client, 0, 1, ("db.system.name", "postgresql"))));

        Assert.Empty(TraceAnalyzer.Analyze(T, spans, false, Later).Roots[0].Gaps);
    }

    [Fact]
    public void An_endpoint_without_a_handler_or_action_says_the_handler_was_not_recorded()
    {
        var view = TraceAnalyzer.Analyze(T, CreateOrder(withHandler: false), false, Later);

        var endpoint = All(view.Roots).Single(n => n.Kind == "endpoint");
        Assert.Contains(endpoint.Gaps, g => g.Kind == "handler-not-recorded" && g.Ms is null && g.Message.StartsWith("The handler's execution was not recorded"));
    }

    [Fact]
    public void Parent_cycles_terminate_and_are_reported()
    {
        var spans = Spans(
            ("api", "s", TestOtlp.Span(T, TestOtlp.SpanId(1), TestOtlp.SpanId(1), "self")),
            ("api", "s", TestOtlp.Span(T, TestOtlp.SpanId(2), TestOtlp.SpanId(3), "a")),
            ("api", "s", TestOtlp.Span(T, TestOtlp.SpanId(3), TestOtlp.SpanId(2), "b")),
            ("api", "s", TestOtlp.Span(T, TestOtlp.SpanId(4), TestOtlp.SpanId(2), "below a")));

        var view = TraceAnalyzer.Analyze(T, spans, false, Later);

        Assert.Equal(["self", "a", "b"], view.Roots.Select(r => r.Span.Name).Order().ToList().OrderBy(n => n == "self" ? 0 : n == "a" ? 1 : 2));
        Assert.All(view.Roots, r => Assert.Contains(r.Gaps, g => g.Kind == "parent-cycle"
            && g.Ms is null
            && g.Message == "This span's parent links form a cycle, so where it belongs in the tree is unknown."));
        var below = Assert.Single(view.Roots.Single(r => r.Span.Name == "a").Children);
        Assert.Equal("below a", below.Span.Name);
        Assert.Empty(below.Gaps);
    }

    [Fact]
    public void App_sampling_is_reported_from_the_resource()
    {
        var spans = Spans(("api", "Microsoft.AspNetCore", TestOtlp.Span(T, TestOtlp.SpanId(1), null, "GET /", SpanKind.Server)));
        var withSampling = new TraceStore(new StoreLimits());
        withSampling.Add(TestOtlp.Request("api", "Microsoft.AspNetCore", [TestOtlp.Span(T, TestOtlp.SpanId(1), null, "GET /", SpanKind.Server)], ("click_to_handler.sampling", "app")));

        Assert.Equal("app", TraceAnalyzer.Summarize(T, withSampling.Get(T)!).Sampling);
        Assert.Equal("unknown", TraceAnalyzer.Summarize(T, spans).Sampling);
    }

    [Fact]
    public void IsFailed_uses_status_error_or_5xx_only()
    {
        var ok500 = Spans(("api", "Microsoft.AspNetCore", TestOtlp.Span(T, TestOtlp.SpanId(1), null, "GET /", SpanKind.Server, 0, 1, ("http.response.status_code", 500L))));
        Assert.True(TraceAnalyzer.IsFailed(ok500[0]));
        Assert.True(TraceAnalyzer.Summarize(T, ok500).HasError);

        var exOnlySpan = TestOtlp.Span(T, TestOtlp.SpanId(1), null, "handler H", SpanKind.Internal, 0, 1);
        exOnlySpan.Events.Add(new OpenTelemetry.Proto.Trace.V1.Span.Types.Event { Name = "exception" });
        var exOnly = Spans(("api", "ClickToHandler.Components", exOnlySpan));
        Assert.False(TraceAnalyzer.IsFailed(exOnly[0]));
        Assert.False(TraceAnalyzer.Summarize(T, exOnly).HasError);
    }

    /// <summary>
    /// A Windows pool thread has 1.5 MB of stack, too little to write 2,000 nested levels. This one has less on every
    /// system, so a missing fix ends the test run with "Stack overflow" everywhere and not only on Windows.
    /// </summary>
    [Fact]
    public void A_2000_level_trace_is_written_on_a_thread_with_a_small_stack()
    {
        var store = new TraceStore(new StoreLimits());
        store.Add(TestOtlp.Request("api", "s", Enumerable.Range(1, 2000).Select(i =>
            TestOtlp.Span(T, TestOtlp.SpanId(i), i == 1 ? null : TestOtlp.SpanId(i - 1), $"s{i}", SpanKind.Internal, i, 3000))));
        var view = TraceAnalyzer.Analyze(T, store.Get(T)!, false, Later);
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 2000 * 2 + 64 };
        byte[] json = [];

        var small = new Thread(() => json = TraceEndpoints.ToJson(view, 2000, options), maxStackSize: 512 * 1024);
        small.Start();
        small.Join();

        Assert.Contains("\"s2000\"", Encoding.UTF8.GetString(json));
    }

    [Fact]
    public void Optimized_analyzer_and_explainer_match_reference_on_3000_generated_traces()
    {
        var rng = new Random(99);
        var jsonOpts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 512 };

        for (var t = 0; t < 3000; t++)
        {
            var spanCount = rng.Next(1, 25);
            var traceId = TestOtlp.TraceId(t + 1);
            var records = new List<SpanRecord>(spanCount);
            var hasCycle = rng.Next(5) == 0 && spanCount >= 3;

            for (var i = 0; i < spanCount; i++)
            {
                var spanId = TestOtlp.SpanId(i + 1);
                string? parentId;
                if (hasCycle && i == 0) parentId = TestOtlp.SpanId(2);
                else if (hasCycle && i == 1) parentId = TestOtlp.SpanId(1);
                else if (hasCycle && i == 2) parentId = TestOtlp.SpanId(3); // self-cycle
                else if (i == 0 || rng.Next(6) == 0) parentId = rng.Next(2) == 0 ? null : TestOtlp.SpanId(9999);
                else parentId = TestOtlp.SpanId(rng.Next(1, i + 1));

                var startMs = rng.Next(0, 100);
                var durMs = rng.Next(0, 50);
                var startNano = TestOtlp.Epoch + (ulong)startMs * 1_000_000UL;
                var endNano = startNano + (ulong)durMs * 1_000_000UL;
                var attrs = new Dictionary<string, object?>();
                var events = new List<SpanEventRecord>();
                var resource = new Dictionary<string, object?> { ["service.name"] = "svc" };
                if (rng.Next(3) == 0) resource["click_to_handler.sampling"] = rng.Next(2) == 0 ? "app" : "click-to-handler";

                string kind = "internal", scope = "ClickToHandler.Components", name = $"s{i}";
                switch (rng.Next(7))
                {
                    case 0:
                        attrs["click_to_handler.interaction.name"] = $"Click {i}";
                        if (rng.Next(3) != 0) attrs["click_to_handler.correlation"] = rng.Next(2) == 0 ? "explicit" : "heuristic";
                        scope = "click-to-handler-web";
                        break;
                    case 1:
                        kind = "server";
                        scope = "Microsoft.AspNetCore";
                        attrs["http.request.method"] = "POST";
                        attrs["http.route"] = "/api/x";
                        if (rng.Next(3) != 0) attrs["http.response.status_code"] = rng.Next(4) == 0 ? 500L : 200L;
                        break;
                    case 2:
                        attrs["click_to_handler.component"] = "endpoint";
                        attrs["click_to_handler.code.token"] = (long)(100 + i);
                        attrs["click_to_handler.code.function"] = $"App.Ep{i}";
                        attrs["click_to_handler.code.evidence"] = "routing";
                        break;
                    case 3:
                        attrs["click_to_handler.component"] = rng.Next(2) == 0 ? "handler" : "action";
                        attrs["click_to_handler.code.token"] = (long)(200 + i);
                        attrs["click_to_handler.code.function"] = $"App.H{i}";
                        attrs["click_to_handler.code.evidence"] = "executed";
                        break;
                    case 4:
                        kind = "client";
                        scope = "Npgsql";
                        name = rng.Next(2) == 0 ? "SELECT products" : "INSERT orders";
                        attrs["db.system.name"] = "postgresql";
                        break;
                    case 5:
                        kind = "client";
                        scope = rng.Next(2) == 0 ? "click-to-handler-web" : "System.Net.Http";
                        attrs["http.request.method"] = "GET";
                        if (rng.Next(2) == 0) attrs["url.full"] = "http://downstream/a";
                        if (rng.Next(2) == 0) attrs["http.response.status_code"] = 200L;
                        break;
                }

                var status = rng.Next(8) == 0 ? "error" : "ok";
                if (status == "error")
                    events.Add(new SpanEventRecord("exception", endNano, new Dictionary<string, object?> { ["exception.type"] = "Boom", ["exception.message"] = "bad" }));

                records.Add(new SpanRecord(traceId, spanId, parentId, name, kind, "svc", scope, startNano, endNano, status, null, attrs, events, resource));
            }

            var expected = ReferenceAnalyze(traceId, records, false, Later);
            var actual = TraceAnalyzer.Analyze(traceId, records, false, Later);
            Assert.Equal(JsonSerializer.Serialize(expected, jsonOpts), JsonSerializer.Serialize(actual, jsonOpts));
        }
    }

    private static TraceView ReferenceAnalyze(string traceId, IReadOnlyList<SpanRecord> spans, bool truncated, DateTimeOffset now)
    {
        var byId = spans.ToDictionary(s => s.SpanId);
        bool OnCycle(SpanRecord span)
        {
            var seen = new HashSet<string>();
            for (var current = span; current.ParentSpanId is { } parent && byId.TryGetValue(parent, out var next); current = next)
            {
                if (next.SpanId == span.SpanId) return true;
                if (!seen.Add(next.SpanId)) return false;
            }
            return false;
        }
        IEnumerable<NodeView> Descendants(IEnumerable<NodeView> nodes) => nodes.SelectMany(n => Descendants(n.Children).Prepend(n));
        double Uncovered(SpanRecord span, IReadOnlyList<NodeView> kids)
        {
            ulong covered = 0, curStart = 0, curEnd = 0;
            var started = false;
            foreach (var child in kids.OrderBy(c => c.Span.StartUnixNano))
            {
                var s = Math.Max(child.Span.StartUnixNano, span.StartUnixNano);
                var e = Math.Min(child.Span.EndUnixNano, span.EndUnixNano);
                if (e <= s) continue;
                if (!started || s > curEnd)
                {
                    if (started) covered += curEnd - curStart;
                    (curStart, curEnd, started) = (s, e, true);
                }
                else curEnd = Math.Max(curEnd, e);
            }
            if (started) covered += curEnd - curStart;
            return (span.EndUnixNano - span.StartUnixNano - covered) / 1_000_000.0;
        }

        var children = spans
            .Where(s => s.ParentSpanId is { } p && byId.ContainsKey(p) && !OnCycle(s))
            .GroupBy(s => s.ParentSpanId!)
            .ToDictionary(g => g.Key, g => g.OrderBy(s => s.StartUnixNano).ToList());
        var roots = spans.Where(s => s.ParentSpanId is not { } p || !byId.ContainsKey(p) || OnCycle(s)).OrderBy(s => s.StartUnixNano);
        var nowNanos = (ulong)now.ToUnixTimeMilliseconds() * 1_000_000;

        NodeView Build(SpanRecord span)
        {
            var kids = children.GetValueOrDefault(span.SpanId)?.Select(Build).ToList() ?? [];
            var kind = TraceAnalyzer.KindOf(span);
            var gaps = new List<Gap>();
            if (span.ParentSpanId is { } parent && !byId.ContainsKey(parent)) gaps.Add(new("missing-parent", TraceAnalyzer.MissingParent));
            if (OnCycle(span)) gaps.Add(new("parent-cycle", TraceAnalyzer.ParentCycle));
            if (kind is "browser-request" or "http-client" && !Descendants(kids).Any(k => k.Kind == "server") && nowNanos > span.EndUnixNano + 5_000_000_000UL)
                gaps.Add(new("no-server-span", TraceAnalyzer.NoServerSpan));
            if (kids.Count > 0 && Uncovered(span, kids) is var ms and >= 1)
                gaps.Add(new("uncovered-time", $"{ms.ToString("0.0", CultureInfo.InvariantCulture)} ms of this span is not covered by any child span. That time is unexplained by telemetry; it does not mean nothing ran.", ms));
            var a = span.Attributes;
            CodeRef? code = a.GetValueOrDefault("click_to_handler.code.token") is long token
                ? new CodeRef(a.GetValueOrDefault("click_to_handler.code.assembly_path") as string ?? "", a.GetValueOrDefault("click_to_handler.code.mvid") as string ?? "", token, a.GetValueOrDefault("click_to_handler.code.function") as string ?? "", a.GetValueOrDefault("click_to_handler.code.evidence") as string ?? "executed")
                : null;
            if (kind == "endpoint" && code?.Evidence == "routing" && !Descendants(kids).Any(k => k.Kind is "handler" or "action"))
                gaps.Add(new("handler-not-recorded", TraceAnalyzer.HandlerNotRecorded));
            return new NodeView(span, kind, "executed", span.Attributes.GetValueOrDefault("click_to_handler.correlation") as string, code, gaps, kids);
        }

        var interaction = spans.FirstOrDefault(s => s.Attributes.ContainsKey("click_to_handler.interaction.name"));
        var server = spans.Where(s => s.Kind == "server").OrderBy(s => s.StartUnixNano).FirstOrDefault();
        var start = spans.Min(s => s.StartUnixNano);
        var end = spans.Max(s => s.EndUnixNano);
        var sampling = spans.Select(s => s.Resource.GetValueOrDefault("click_to_handler.sampling") as string).FirstOrDefault(s => s is not null) ?? "unknown";
        var summary = new TraceSummary(traceId, start, (end - start) / 1_000_000.0,
            interaction?.Attributes["click_to_handler.interaction.name"] as string,
            interaction?.Attributes.GetValueOrDefault("click_to_handler.correlation") as string,
            server?.Attributes.GetValueOrDefault("http.request.method") as string,
            server?.Attributes.GetValueOrDefault("http.route") as string,
            server?.Attributes.GetValueOrDefault("http.response.status_code") as long?,
            spans.Any(TraceAnalyzer.IsFailed), spans.Count, sampling);

        var rootViews = roots.Select(Build).ToList();
        var flatNodes = Descendants(rootViews).ToList();
        var lines = new List<ExplainLine>();
        static string Ms(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
        var ixNode = flatNodes.FirstOrDefault(n => n.Kind == "interaction");
        lines.Add(ixNode is null
            ? new("entry", "No browser interaction was captured for this trace.", [])
            : new("entry", ixNode.Correlation switch
            {
                "explicit" => $"The interaction \"{summary.Interaction}\" triggered this request (explicit link).",
                "heuristic" => $"The interaction \"{summary.Interaction}\" likely triggered this request (linked by timing, not proven).",
                _ => $"The interaction \"{summary.Interaction}\" is linked to this request (how it was linked is not recorded).",
            }, [ixNode.Span.SpanId]));
        foreach (var srv in flatNodes.Where(n => n.Kind == "server"))
        {
            var a = srv.Span.Attributes;
            var subject = a.GetValueOrDefault("http.request.method") is string method ? $"{method} {a.GetValueOrDefault("http.route") ?? srv.Span.Name}" : $"Request {a.GetValueOrDefault("http.route") ?? srv.Span.Name}";
            lines.Add(new("request", a.GetValueOrDefault("http.response.status_code") is { } st ? $"{subject} returned {st} in {Ms(srv.Span.DurationMs)} ms." : $"{subject} finished in {Ms(srv.Span.DurationMs)} ms (status not recorded).", [srv.Span.SpanId]));
        }
        foreach (var node in flatNodes.Where(n => n.Code?.Evidence == "executed"))
            lines.Add(new("executed", $"Executed {node.Code!.Function} ({node.Kind}).", [node.Span.SpanId]));
        foreach (var node in flatNodes.Where(n => n.Code?.Evidence == "routing" && !Descendants(n.Children).Any(c => c.Code?.Evidence == "executed")))
            lines.Add(new("routing", $"Routed to {node.Code!.Function}; whether it ran is not recorded.", [node.Span.SpanId]));
        var db = flatNodes.Where(n => n.Kind == "database").ToList();
        if (db.Count > 0)
            lines.Add(new("database", $"{db.Count} database operation{(db.Count == 1 ? "" : "s")}: {string.Join(", ", db.GroupBy(n => n.Span.Name).Select(g => $"{g.Key} ×{g.Count()}"))}.", db.Select(n => n.Span.SpanId).ToList()));
        var httpCalls = flatNodes.Where(n => n.Kind == "http-client").ToList();
        if (httpCalls.Count > 0)
            lines.Add(new("http", $"{httpCalls.Count} outgoing HTTP call{(httpCalls.Count == 1 ? "" : "s")}: {string.Join(", ", httpCalls.Select(n => $"{n.Span.Attributes.GetValueOrDefault("http.request.method")} {n.Span.Attributes.GetValueOrDefault("url.full") ?? n.Span.Name} → {n.Span.Attributes.GetValueOrDefault("http.response.status_code") ?? "no status"}"))}.", httpCalls.Select(n => n.Span.SpanId).ToList()));
        var slowest = flatNodes.Where(n => n.Kind != "interaction").OrderByDescending(n => n.Span.DurationMs).Take(3).ToList();
        if (slowest.Count > 0)
            lines.Add(new("slowest", $"Slowest recorded operations: {string.Join(", ", slowest.Select(n => $"{n.Span.Name} ({Ms(n.Span.DurationMs)} ms)"))}.", slowest.Select(n => n.Span.SpanId).ToList()));
        foreach (var node in flatNodes) foreach (var ev in node.Span.Events.Where(e => e.Name == "exception"))
            lines.Add(new("exception", $"{node.Span.Name} recorded {ev.Attributes.GetValueOrDefault("exception.type")}: {ev.Attributes.GetValueOrDefault("exception.message")}.", [node.Span.SpanId]));
        foreach (var node in flatNodes) foreach (var gap in node.Gaps)
            lines.Add(new("visibility", $"{node.Span.Name}: {gap.Message}", [node.Span.SpanId]));
        if (summary.Sampling == "app") lines.Add(new("sampling", "Only requests that your app's own sampler records are visible.", []));

        return new TraceView(summary, rootViews, truncated, lines);
    }
}

using ClickToHandler.Collector.Agents;
using ClickToHandler.Collector.Analysis;
using ClickToHandler.Collector.Source;
using ClickToHandler.Collector.Store;
using OpenTelemetry.Proto.Trace.V1;
using SpanKind = OpenTelemetry.Proto.Trace.V1.Span.Types.SpanKind;

namespace ClickToHandler.Collector.Tests.Support;

/// <summary>Recorded traces for the agent texts. The shape is the one the samples produce; the names are made up.</summary>
internal sealed class AgentTrace(int id = 1, double startMs = 0)
{
    public string Id { get; } = TestOtlp.TraceId(id);
    private readonly List<(string Service, string Scope, Span Span)> _spans = [];
    private int _next = 1;

    public string Click(string label = "Create Order", string? correlation = "explicit") => Add("web", "click-to-handler-web", null, "interaction: " + label, SpanKind.Internal, 0, 60,
        correlation is null ? [("click_to_handler.interaction.name", label)] : [("click_to_handler.interaction.name", label), ("click_to_handler.correlation", correlation)]);

    public string Request(string? parent, int? status = 201, double end = 60, string path = "/api/orders") => Add("web", "click-to-handler-web", parent, "POST " + path, SpanKind.Client, 1, end,
        status is { } s ? [("http.request.method", "POST"), ("url.path", path), ("http.response.status_code", s)] : [("http.request.method", "POST"), ("url.path", path)]);

    /// <summary>A request that the browser sent to another origin without a header, so no server step can join it.</summary>
    public string OtherOrigin(string? parent, string origin = "https://localhost:7042") => Add("web", "click-to-handler-web", parent, "POST /api/orders", SpanKind.Client, 1, 60,
        ("http.request.method", "POST"), ("url.path", "/api/orders"), ("click_to_handler.request.origin", origin), ("http.response.status_code", 201));

    public string Server(string? parent, int status = 201, string service = "shop", string route = "/api/orders") => Add(service, "Microsoft.AspNetCore", parent, "POST " + route, SpanKind.Server, 2, 58,
        ("http.request.method", "POST"), ("http.route", route), ("http.response.status_code", status));

    public string Endpoint(string? parent, string service = "shop", string function = "Shop.OrderEndpoints.CreateOrder") => Add(service, "ClickToHandler.Components", parent, "endpoint HTTP: POST /api/orders", SpanKind.Internal, 3, 57,
        ("click_to_handler.component", "endpoint"), ("click_to_handler.code.function", function), ("click_to_handler.code.token", 1), ("click_to_handler.code.evidence", "routing"));

    public string Handler(string? parent, string service = "shop", string function = "Shop.OrderEndpoints.CreateOrder") => Add(service, "ClickToHandler.Components", parent, "handler OrderEndpoints.CreateOrder", SpanKind.Internal, 4, 56,
        ("click_to_handler.component", "handler"), ("click_to_handler.code.function", function), ("click_to_handler.code.token", 1), ("click_to_handler.code.evidence", "executed"));

    public string Database(string? parent, string name = "SELECT products", double start = 5, double end = 8) =>
        Add("shop", "Npgsql", parent, name, SpanKind.Client, start, end, ("db.system.name", "postgresql"));

    public string Outgoing(string? parent, int status = 200) => Add("shop", "System.Net.Http", parent, "GET", SpanKind.Client, 10, 50,
        ("http.request.method", "GET"), ("url.full", "http://stock.test/api/check"), ("http.response.status_code", status));

    public string Add(string service, string scope, string? parent, string name, SpanKind kind, double start, double end, params (string, object)[] attributes)
    {
        var spanId = TestOtlp.SpanId(_next++);
        _spans.Add((service, scope, TestOtlp.Span(Id, spanId, parent, name, kind, startMs + start, startMs + end, attributes)));
        return spanId;
    }

    public AgentTrace Fail(string spanId, string? type = null, string? message = null, string? stack = null)
    {
        var span = Find(spanId);
        span.Status = new Status { Code = Status.Types.StatusCode.Error, Message = message ?? "" };
        if (type is null) return this;
        var exception = new Span.Types.Event { Name = "exception", Attributes = { TestOtlp.Kv("exception.type", type), TestOtlp.Kv("exception.message", message ?? "") } };
        if (stack is not null) exception.Attributes.Add(TestOtlp.Kv("exception.stacktrace", stack));
        span.Events.Add(exception);
        return this;
    }

    public Span Find(string spanId) => _spans.Single(s => Convert.ToHexStringLower(s.Span.SpanId.Span) == spanId).Span;

    public IEnumerable<OpenTelemetry.Proto.Collector.Trace.V1.ExportTraceServiceRequest> Exports() =>
        _spans.GroupBy(s => (s.Service, s.Scope)).Select(g => TestOtlp.Request(g.Key.Service, g.Key.Scope, g.Select(s => s.Span)));

    public TraceView View(StoreLimits? limits = null)
    {
        var store = new TraceStore(limits ?? new StoreLimits(MaxSpansPerTrace: 5000));
        foreach (var export in Exports()) store.Add(export);
        store.TryGet(Id, out var spans, out var truncated);
        return TraceAnalyzer.Analyze(Id, spans, truncated, Now);
    }

    public IReadOnlyList<SpanRecord> Records()
    {
        var store = new TraceStore(new StoreLimits(MaxSpansPerTrace: 5000));
        foreach (var export in Exports()) store.Add(export);
        return store.Get(Id)!;
    }

    public static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds((long)(TestOtlp.Epoch / 1_000_000) + 12_060);

    public static readonly TextContext Context = new(
        code => code.Function.StartsWith("Lost.", StringComparison.Ordinal)
            ? SourceLocation.Refused("The source file changed after the build.")
            : new SourceLocation(true, null, code.Function.Contains("Stock") ? "/other/Stock.cs" : "/repo/src/Shop/OrderEndpoints.cs", null, 42, 60, 42, [42], "method", false, "pdb"),
        file => file.StartsWith("/repo/", StringComparison.Ordinal) ? file[6..] : file.StartsWith("/other/", StringComparison.Ordinal) ? file : null,
        Now, "http://127.0.0.1:4318/", "/repo");

    public const string Stack = """
        System.InvalidOperationException: Out of stock: MON-27
           at Shop.OrderService.CreateAsync(String sku, Int32 quantity) in /repo/src/Shop/OrderService.cs:line 30
           at Shop.OrderService.CreateAsync(String sku, Int32 quantity) in /repo/src/Shop/OrderService.cs:line 49
           at Shop.OrderEndpoints.CreateOrder(CreateOrderRequest request) in /repo/src/Shop/OrderEndpoints.cs:line 61
           at Microsoft.AspNetCore.Http.RequestDelegateFactory.ExecuteAwaited[T](Task`1 task)
           at Vendor.Lib.Wrap() in /_/vendor/Lib.cs:line 7
           at ClickToHandler.AspNetCore.HandlerSpanExtensions.Run() in /repo/click/HandlerSpanExtensions.cs:line 32
        """;

    /// <summary>The failing order: click, request, server, endpoint, handler and one database call.</summary>
    public static AgentTrace OutOfStock(int id = 1, double startMs = 0)
    {
        var t = new AgentTrace(id, startMs);
        var server = t.Server(t.Request(t.Click("Create Order (out of stock)"), 500), 500);
        var endpoint = t.Endpoint(server);
        var handler = t.Handler(endpoint);
        t.Database(handler);
        foreach (var failed in (string[])[endpoint, handler]) t.Fail(failed, "System.InvalidOperationException", "Out of stock: MON-27", Stack);
        return t.Fail(server, message: "HTTP 500");
    }
}

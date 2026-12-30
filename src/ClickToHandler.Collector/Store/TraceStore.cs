using ClickToHandler.Collector.Analysis;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using ProtoSpan = OpenTelemetry.Proto.Trace.V1.Span;

namespace ClickToHandler.Collector.Store;

/// <summary>
/// Bounded in-memory store. Spans are upserted by id, so batching, retries and out-of-order arrival are normal.
/// Thread-safe; all public members take the same lock.
/// </summary>
internal sealed class TraceStore(StoreLimits limits)
{
    private static readonly IReadOnlyDictionary<string, object?> EmptyAttributes = new Dictionary<string, object?>(0);

    private sealed class TraceEntry
    {
        public Dictionary<string, SpanRecord> Spans { get; } = new(8);
        public LinkedListNode<string> OrderNode { get; set; } = null!;
        public bool Truncated { get; set; }
        public TraceSummary? CachedSummary { get; set; }
    }

    private readonly Dictionary<string, TraceEntry> _traces = new();
    private readonly LinkedList<string> _order = new();
    private readonly Lock _lock = new();

    /// <summary>Adds every span of the request; returns the ids of the traces it touched.</summary>
    public IReadOnlyList<string> Add(ExportTraceServiceRequest request)
    {
        var totalSpans = 0;
        var resourceSpansList = request.ResourceSpans;
        for (var i = 0; i < resourceSpansList.Count; i++)
        {
            var scopes = resourceSpansList[i].ScopeSpans;
            for (var j = 0; j < scopes.Count; j++) totalSpans += scopes[j].Spans.Count;
        }
        if (totalSpans == 0) return [];

        var records = new SpanRecord[totalSpans];
        var recordIndex = 0;
        ByteString? lastTraceBytes = null;
        string lastTraceHex = "";
        for (var i = 0; i < resourceSpansList.Count; i++)
        {
            var resourceSpans = resourceSpansList[i];
            var resource = Attributes(resourceSpans.Resource?.Attributes);
            var service = resource.GetValueOrDefault("service.name") as string ?? "unknown";
            var scopes = resourceSpans.ScopeSpans;
            for (var j = 0; j < scopes.Count; j++)
            {
                var scopeSpans = scopes[j];
                var scopeName = scopeSpans.Scope?.Name ?? "";
                var spans = scopeSpans.Spans;
                for (var k = 0; k < spans.Count; k++)
                {
                    var span = spans[k];
                    string traceHex;
                    if (lastTraceBytes is not null && span.TraceId.Span.SequenceEqual(lastTraceBytes.Span))
                    {
                        traceHex = lastTraceHex;
                    }
                    else
                    {
                        lastTraceBytes = span.TraceId;
                        traceHex = lastTraceHex = Hex(span.TraceId);
                    }
                    records[recordIndex++] = ToRecord(span, traceHex, service, scopeName, resource);
                }
            }
        }

        lock (_lock)
        {
            var touched = new List<string>(1);
            HashSet<string>? touchedSet = null;
            string? singleTraceId = null;
            string? lastTraceId = null;
            TraceEntry? lastEntry = null;

            for (var i = 0; i < records.Length; i++)
            {
                var record = records[i];
                var traceId = record.TraceId;
                TraceEntry entry;
                if (ReferenceEquals(traceId, lastTraceId) && lastEntry is not null)
                {
                    entry = lastEntry;
                }
                else
                {
                    if (!_traces.TryGetValue(traceId, out entry!))
                    {
                        entry = new TraceEntry { OrderNode = _order.AddFirst(traceId) };
                        _traces[traceId] = entry;
                        while (_order.Count > limits.MaxTraces) Evict(_order.Last!.Value);
                    }
                    lastTraceId = traceId;
                    lastEntry = entry;
                }

                var spans = entry.Spans;
                if (spans.TryGetValue(record.SpanId, out var existing))
                {
                    // Several hosts in one process may export the same span; keep the most detailed copy.
                    if (record.Attributes.Count >= existing.Attributes.Count)
                    {
                        spans[record.SpanId] = record;
                        entry.CachedSummary = null;
                    }
                }
                else if (spans.Count >= limits.MaxSpansPerTrace)
                {
                    entry.Truncated = true;
                }
                else
                {
                    spans[record.SpanId] = record;
                    entry.CachedSummary = null;
                }

                if (singleTraceId is null)
                {
                    singleTraceId = traceId;
                    touched.Add(traceId);
                }
                else if (traceId != singleTraceId)
                {
                    if (touchedSet is null)
                    {
                        touchedSet = new HashSet<string> { singleTraceId };
                    }
                    if (touchedSet.Add(traceId)) touched.Add(traceId);
                }
            }
            return touched;
        }
    }

    public IReadOnlyList<SpanRecord>? Get(string traceId)
    {
        lock (_lock) return _traces.TryGetValue(traceId, out var entry) ? new List<SpanRecord>(entry.Spans.Values) : null;
    }

    public bool TryGet(string traceId, out IReadOnlyList<SpanRecord> spans, out bool truncated)
    {
        lock (_lock)
        {
            if (_traces.TryGetValue(traceId, out var entry) && entry.Spans.Count > 0)
            {
                spans = new List<SpanRecord>(entry.Spans.Values);
                truncated = entry.Truncated;
                return true;
            }
            spans = [];
            truncated = false;
            return false;
        }
    }

    public IReadOnlyList<string> RecentTraceIds(int limit)
    {
        lock (_lock)
        {
            var count = Math.Min(limit, _order.Count);
            var result = new List<string>(count);
            for (var node = _order.First; node is not null && result.Count < count; node = node.Next)
                result.Add(node.Value);
            return result;
        }
    }

    public IReadOnlyList<TraceSummary> RecentSummaries(int limit)
    {
        lock (_lock)
        {
            var count = Math.Min(limit, _order.Count);
            var result = new List<TraceSummary>(count);
            for (var node = _order.First; node is not null && result.Count < count; node = node.Next)
            {
                var traceId = node.Value;
                if (_traces.TryGetValue(traceId, out var entry) && entry.Spans.Count > 0)
                    result.Add(SummaryOf(traceId, entry));
            }
            return result;
        }
    }

    public TraceSummary[] GetSummaries(IEnumerable<string> traceIds)
    {
        lock (_lock)
        {
            var result = new List<TraceSummary>();
            foreach (var traceId in traceIds)
            {
                if (_traces.TryGetValue(traceId, out var entry) && entry.Spans.Count > 0)
                    result.Add(SummaryOf(traceId, entry));
            }
            return result.ToArray();
        }
    }

    public bool IsTruncated(string traceId)
    {
        lock (_lock) return _traces.TryGetValue(traceId, out var entry) && entry.Truncated;
    }

    private static TraceSummary SummaryOf(string traceId, TraceEntry entry) =>
        entry.CachedSummary ??= TraceAnalyzer.Summarize(traceId, entry.Spans.Values, entry.Spans.Count);

    private void Evict(string traceId)
    {
        if (_traces.Remove(traceId, out var entry))
            _order.Remove(entry.OrderNode);
    }

    private SpanRecord ToRecord(ProtoSpan span, string traceId, string service, string scope, IReadOnlyDictionary<string, object?> resource)
    {
        IReadOnlyList<SpanEventRecord> events;
        var protoEvents = span.Events;
        if (protoEvents.Count == 0)
        {
            events = [];
        }
        else
        {
            var arr = new SpanEventRecord[protoEvents.Count];
            for (var i = 0; i < protoEvents.Count; i++)
            {
                var e = protoEvents[i];
                arr[i] = new SpanEventRecord(e.Name, e.TimeUnixNano, Attributes(e.Attributes));
            }
            events = arr;
        }

        return new SpanRecord(
            traceId,
            Hex(span.SpanId),
            span.ParentSpanId.IsEmpty ? null : Hex(span.ParentSpanId),
            span.Name,
            span.Kind switch
            {
                ProtoSpan.Types.SpanKind.Server => "server",
                ProtoSpan.Types.SpanKind.Client => "client",
                ProtoSpan.Types.SpanKind.Internal => "internal",
                ProtoSpan.Types.SpanKind.Producer => "producer",
                ProtoSpan.Types.SpanKind.Consumer => "consumer",
                _ => "unspecified",
            },
            service,
            scope,
            span.StartTimeUnixNano,
            Math.Max(span.EndTimeUnixNano, span.StartTimeUnixNano),
            span.Status?.Code switch
            {
                OpenTelemetry.Proto.Trace.V1.Status.Types.StatusCode.Error => "error",
                OpenTelemetry.Proto.Trace.V1.Status.Types.StatusCode.Ok => "ok",
                _ => "unset",
            },
            string.IsNullOrEmpty(span.Status?.Message) ? null : span.Status.Message,
            Attributes(span.Attributes),
            events,
            resource);
    }

    private IReadOnlyDictionary<string, object?> Attributes(Google.Protobuf.Collections.RepeatedField<KeyValue>? values)
    {
        if (values is null || values.Count == 0) return EmptyAttributes;
        var result = new Dictionary<string, object?>(values.Count);
        for (var i = 0; i < values.Count; i++)
        {
            var kv = values[i];
            result[kv.Key] = Value(kv.Value);
        }
        return result;
    }

    private object? Value(AnyValue? value) => value?.ValueCase switch
    {
        AnyValue.ValueOneofCase.StringValue => Cut(value.StringValue),
        AnyValue.ValueOneofCase.IntValue => value.IntValue,
        AnyValue.ValueOneofCase.DoubleValue => FiniteOrText(value.DoubleValue),
        AnyValue.ValueOneofCase.BoolValue => value.BoolValue,
        AnyValue.ValueOneofCase.ArrayValue => ArrayValues(value.ArrayValue),
        AnyValue.ValueOneofCase.BytesValue => Convert.ToBase64String(value.BytesValue.Span),
        _ => null,
    };

    private static object FiniteOrText(double value) =>
        double.IsFinite(value) ? value
        : double.IsNaN(value) ? "NaN"
        : double.IsPositiveInfinity(value) ? "Infinity"
        : "-Infinity";

    private List<object?> ArrayValues(ArrayValue array)
    {
        var items = array.Values;
        var list = new List<object?>(items.Count);
        for (var i = 0; i < items.Count; i++) list.Add(Value(items[i]));
        return list;
    }

    private string Cut(string s) => s.Length <= limits.MaxAttributeLength ? s : s[..limits.MaxAttributeLength] + "…";

    private static string Hex(ByteString bytes) => Convert.ToHexStringLower(bytes.Span);
}

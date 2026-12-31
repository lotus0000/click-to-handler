using System.Buffers;
using System.Diagnostics;
using ClickToHandler.AspNetCore.Http;
using ClickToHandler.AspNetCore.Tracing;
using Google.Protobuf;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Trace.V1;
using ProtoSpan = OpenTelemetry.Proto.Trace.V1.Span;

namespace ClickToHandler.AspNetCore.Export;

internal sealed record SerializedSpan(string Scope, ProtoSpan Span);

/// <summary>
/// Copies a finished Activity into an OTLP span and applies the click-to-handler privacy rules during the copy.
/// The Activity is never modified, so any other tracing pipeline in the app sees it exactly as before.
/// </summary>
internal sealed class SpanSerializer(bool keepDbStatements, HttpFactsStore facts, SpanParents parents)
{
    public const string AspNetCoreSource = "Microsoft.AspNetCore";

    private const int MaxArrayItems = 128;
    private static readonly SearchValues<char> QueryOrFragment = SearchValues.Create("?#");

    public SerializedSpan Serialize(Activity activity)
    {
        var parent = parents.Get(activity);
        var span = new ProtoSpan
        {
            TraceId = Id(activity.TraceId),
            SpanId = Id(activity.SpanId),
            ParentSpanId = parent == default ? ByteString.Empty : Id(parent),
            Name = activity.DisplayName,
            Kind = Kind(activity.Kind),
            StartTimeUnixNano = Nanos(activity.StartTimeUtc),
            EndTimeUnixNano = Nanos(activity.StartTimeUtc + activity.Duration),
        };

        var isRequest = SpanParents.IsRequest(activity);
        bool hasMethod = false, hasRoute = false, hasStatus = false;

        foreach (var tag in activity.EnumerateTagObjects())
        {
            var key = tag.Key;
            var value = tag.Value;
            if (value is null || IsDropped(key)) continue;
            if (key is "db.statement" or "db.query.text" && value is string sql)
            {
                var summary = activity.Source.Name == SpanParents.MySqlSource ? SqlSummary.Summarize(sql, SqlDialect.MySql) : SqlSummary.Summarize(sql);
                span.Name = summary;
                span.Attributes.Add(Kv("db.query.summary", summary));
                if (keepDbStatements) span.Attributes.Add(Kv(key, sql));
                continue;
            }
            if (key == "db.stored_procedure.name" && value is string procedure && activity.Source.Name == SpanParents.MySqlSource)
            {
                span.Name = SqlSummary.SummarizeProcedure(procedure, SqlDialect.MySql); // MySqlConnector 3 sends no text for it
                span.Attributes.Add(Kv("db.query.summary", span.Name));
            }
            if (isRequest)
            {
                if (key == "http.request.method") hasMethod = true;
                else if (key == "http.route") hasRoute = true;
                else if (key == "http.response.status_code") hasStatus = true;
            }
            TryAdd(span.Attributes, key, key == "url.full" && value is string url ? StripQuery(url) : value);
        }

        foreach (var e in activity.EnumerateEvents())
        {
            var ev = new ProtoSpan.Types.Event { Name = e.Name, TimeUnixNano = Nanos(e.Timestamp.UtcDateTime) };
            foreach (var tag in e.EnumerateTagObjects())
                if (tag.Value is not null) TryAdd(ev.Attributes, tag.Key, tag.Value);
            span.Events.Add(ev);
        }

        span.Status = activity.Status switch
        {
            ActivityStatusCode.Error => new Status { Code = Status.Types.StatusCode.Error, Message = activity.StatusDescription ?? "" },
            ActivityStatusCode.Ok => new Status { Code = Status.Types.StatusCode.Ok },
            _ => new Status(),
        };

        if (isRequest && facts.Get(activity) is { } http) ApplyHttpFacts(span, http, hasMethod, hasRoute, hasStatus);
        return new SerializedSpan(isRequest ? AspNetCoreSource : activity.Source.Name, span);
    }

    public static SerializedSpan Serialize(Step step)
    {
        var span = new ProtoSpan
        {
            TraceId = Id(step.TraceId),
            SpanId = Id(step.SpanId),
            ParentSpanId = Id(step.ParentSpanId),
            Name = step.Name,
            Kind = step.IsLeaf ? ProtoSpan.Types.SpanKind.Client : ProtoSpan.Types.SpanKind.Internal,
            StartTimeUnixNano = Nanos(step.StartTimeUtc),
            EndTimeUnixNano = Nanos(step.EndTimeUtc),
            Status = new Status(),
        };
        foreach (var tag in step.Tags) span.Attributes.Add(Kv(tag.Key, tag.Value));
        if (step.Exception is { } exception)
        {
            span.Status = new Status { Code = Status.Types.StatusCode.Error, Message = exception.Message };
            span.Events.Add(new ProtoSpan.Types.Event
            {
                Name = "exception",
                TimeUnixNano = Nanos(exception.TimeUtc),
                Attributes =
                {
                    Kv("exception.message", exception.Message),
                    Kv("exception.stacktrace", exception.StackTrace),
                    Kv("exception.type", exception.Type),
                },
            });
        }
        return new SerializedSpan(step.Scope, span);
    }

    private static bool IsDropped(string key) => key switch
    {
        "db.npgsql.data_source" or "db.connection_string" or "db.user" or "url.query" or "user_agent.original" or "client.address" => true,
        _ => key.StartsWith("http.request.header.", StringComparison.Ordinal)
          || key.StartsWith("http.response.header.", StringComparison.Ordinal)
          || key.StartsWith("enduser.", StringComparison.Ordinal),
    };

    public static KeyValue Kv(string key, object value) => new() { Key = key, Value = Any(value) };

    // One bad value (e.g. a ToString() that throws) costs that attribute, never the span.
    private static void TryAdd(Google.Protobuf.Collections.RepeatedField<KeyValue> attributes, string key, object value)
    {
        try { attributes.Add(Kv(key, value)); }
        catch (Exception) { }
    }

    private static void ApplyHttpFacts(ProtoSpan span, HttpFacts http, bool hasMethod, bool hasRoute, bool hasStatus)
    {
        if (!hasMethod) span.Attributes.Add(Kv("http.request.method", http.Method));
        if (!hasStatus) span.Attributes.Add(Kv("http.response.status_code", http.StatusCode));
        if (http.Route is not null)
        {
            if (!hasRoute) span.Attributes.Add(Kv("http.route", http.Route));
            span.Name = $"{http.Method} {http.Route}";
        }
        if (http.UnhandledException)
        {
            span.Attributes.Add(Kv("click_to_handler.http.unhandled_exception", true));
            span.Status = new Status { Code = Status.Types.StatusCode.Error, Message = "Unhandled exception" };
        }
        else if (http.StatusCode >= 500 && span.Status.Code == Status.Types.StatusCode.Unset)
        {
            span.Status = new Status { Code = Status.Types.StatusCode.Error, Message = $"HTTP {http.StatusCode}" };
        }
    }

    private static AnyValue Any(object value) => value switch
    {
        string s => new AnyValue { StringValue = s },
        bool b => new AnyValue { BoolValue = b },
        int i => new AnyValue { IntValue = i },
        long l => new AnyValue { IntValue = l },
        short s => new AnyValue { IntValue = s },
        byte b => new AnyValue { IntValue = b },
        sbyte sb => new AnyValue { IntValue = sb },
        ushort us => new AnyValue { IntValue = us },
        uint ui => new AnyValue { IntValue = ui },
        double d => new AnyValue { DoubleValue = d },
        float f => new AnyValue { DoubleValue = f },
        decimal m => new AnyValue { DoubleValue = (double)m },
        // Only real arrays: any other sequence may be lazy (a query, an iterator) and must never be enumerated here.
        Array items => ArrayOf(items),
        _ => new AnyValue { StringValue = value.ToString() ?? "" },
    };

    private static AnyValue ArrayOf(Array items)
    {
        var array = new ArrayValue();
        foreach (var item in items)
        {
            if (array.Values.Count == MaxArrayItems) break;
            if (item is not null) array.Values.Add(Any(item));
        }
        return new AnyValue { ArrayValue = array };
    }

    private static string StripQuery(string url)
    {
        var cut = url.AsSpan().IndexOfAny(QueryOrFragment);
        return cut < 0 ? url : url[..cut];
    }

    private static ByteString Id(ActivityTraceId id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.CopyTo(bytes);
        return ByteString.CopyFrom(bytes);
    }

    private static ByteString Id(ActivitySpanId id)
    {
        Span<byte> bytes = stackalloc byte[8];
        id.CopyTo(bytes);
        return ByteString.CopyFrom(bytes);
    }

    private static ulong Nanos(DateTime utc) => (ulong)(utc - DateTime.UnixEpoch).Ticks * 100;

    private static ProtoSpan.Types.SpanKind Kind(ActivityKind kind) => kind switch
    {
        ActivityKind.Server => ProtoSpan.Types.SpanKind.Server,
        ActivityKind.Client => ProtoSpan.Types.SpanKind.Client,
        ActivityKind.Producer => ProtoSpan.Types.SpanKind.Producer,
        ActivityKind.Consumer => ProtoSpan.Types.SpanKind.Consumer,
        _ => ProtoSpan.Types.SpanKind.Internal,
    };
}

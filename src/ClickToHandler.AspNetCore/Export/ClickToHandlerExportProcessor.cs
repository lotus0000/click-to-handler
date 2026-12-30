using System.Diagnostics;
using System.Threading.Channels;
using ClickToHandler.AspNetCore.Tracing;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Resource.V1;
using OpenTelemetry.Proto.Trace.V1;

namespace ClickToHandler.AspNetCore.Export;

/// <summary>
/// Serializes each finished activity and step immediately (a snapshot, so later changes by others cannot leak in), queues it in
/// a bounded channel that drops the oldest entry when full, and sends batches from a background task.
/// Nothing here can block or fail a request.
/// </summary>
internal sealed class ClickToHandlerExportProcessor : BaseProcessor<Activity>
{
    private const int MaxBatch = 512;

    private readonly SpanSerializer _serializer;
    private readonly ISpanSink _sink;
    private readonly Resource _resource;
    private readonly TimeSpan _batchDelay;
    private readonly ILogger _logger;
    private readonly Channel<SerializedSpan> _queue;
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _flushNow = new();
    private readonly Task _loop;
    private long _dropped;
    private long _sendFailures;
    private long _lastWarning;

    public ClickToHandlerExportProcessor(SpanSerializer serializer, ISpanSink sink, Resource resource, int capacity, TimeSpan batchDelay, ILogger logger)
    {
        _serializer = serializer;
        _sink = sink;
        _resource = resource;
        _batchDelay = batchDelay;
        _logger = logger;
        _queue = Channel.CreateBounded<SerializedSpan>(
            new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            _ => Interlocked.Increment(ref _dropped));
        _loop = Task.Run(RunAsync);
    }

    public long Dropped => Interlocked.Read(ref _dropped);
    public long SendFailures => Interlocked.Read(ref _sendFailures);

    public override void OnEnd(Activity activity)
    {
        try { _queue.Writer.TryWrite(_serializer.Serialize(activity)); }
        catch (Exception e) { Warn("serialization", e); }
    }

    public void OnEnd(Step step)
    {
        try { _queue.Writer.TryWrite(SpanSerializer.Serialize(step)); }
        catch (Exception e) { Warn("serialization", e); }
    }

    protected override bool OnShutdown(int timeoutMilliseconds)
    {
        _queue.Writer.TryComplete();
        _flushNow.Cancel(); // end a pending batch delay so queued spans go out now
        var finished = _loop.Wait(timeoutMilliseconds < 0 ? Timeout.Infinite : timeoutMilliseconds);
        _stopping.Cancel();
        return finished;
    }

    private async Task RunAsync()
    {
        // Our own HTTP export must never be traced (it would feed itself).
        using var suppress = SuppressInstrumentationScope.Begin();
        Activity.Current = null;
        var reader = _queue.Reader;
        var batch = new List<SerializedSpan>(MaxBatch);
        var byScope = new Dictionary<string, ScopeSpans>(4, StringComparer.Ordinal);
        try
        {
            while (await reader.WaitToReadAsync(_stopping.Token))
            {
                try { await Task.Delay(_batchDelay, _flushNow.Token); }
                catch (OperationCanceledException) when (_flushNow.IsCancellationRequested) { }
                batch.Clear();
                while (batch.Count < MaxBatch && reader.TryRead(out var span)) batch.Add(span);
                if (batch.Count > 0) await SendAsync(batch, byScope);
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
    }

    private async Task SendAsync(List<SerializedSpan> batch, Dictionary<string, ScopeSpans> byScope)
    {
        byScope.Clear();
        var resourceSpans = new ResourceSpans { Resource = _resource };
        for (var i = 0; i < batch.Count; i++)
        {
            var item = batch[i];
            if (!byScope.TryGetValue(item.Scope, out var scope))
            {
                scope = new ScopeSpans { Scope = new InstrumentationScope { Name = item.Scope } };
                byScope[item.Scope] = scope;
                resourceSpans.ScopeSpans.Add(scope);
            }
            scope.Spans.Add(item.Span);
        }
        try
        {
            await _sink.SendAsync(new ExportTraceServiceRequest { ResourceSpans = { resourceSpans } }, _stopping.Token);
        }
        catch (Exception e) when (!_stopping.IsCancellationRequested)
        {
            Interlocked.Increment(ref _sendFailures);
            Warn("export", e);
        }
    }

    // At most one log line a minute, at Debug: an offline collector is normal and must not spam the app's logs.
    private void Warn(string stage, Exception e)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastWarning);
        if (last != 0 && now - last < 60_000) return;
        Interlocked.Exchange(ref _lastWarning, now);
        _logger.LogDebug(e, "click-to-handler {Stage} failed; click-to-handler telemetry is being dropped. The application is not affected.", stage);
    }
}

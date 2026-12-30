using System.Collections.Concurrent;
using System.Diagnostics;
using ClickToHandler.AspNetCore.Export;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Proto.Resource.V1;

namespace ClickToHandler.AspNetCore.Tracing;

/// <summary>
/// Observes activities with a plain <see cref="ActivityListener"/>, not an OpenTelemetry provider, because only a plain
/// listener can decline to take part in sampling (<see cref="ActivitySamplingResult.None"/>):
/// - the app has its own tracing: click-to-handler never influences whether or how an activity is created; it exports what the
///   app's sampler records. The one exception is a database call that nobody else listens to;
/// - the app has none: click-to-handler records everything and inherits the parent's sampled flag, exactly as ASP.NET Core's
///   own activities do when nobody listens.
/// Nothing of it is registered in, or shared with, the app's DI.
/// </summary>
internal sealed class ClickToHandlerTracing(
    ClickToHandlerRuntime runtime, SpanSerializer serializer, SpanParents parents, ISpanSink sink, IServiceProvider services,
    IHostEnvironment environment, ILogger<ClickToHandlerTracing> logger) : IHostedService, IDisposable
{
    // Npgsql sources of an app with tracing that its tracing does not listen to.
    private readonly ConcurrentDictionary<ActivitySource, bool> _untraced = new();
    private ActivityListener? _listener;

    public ClickToHandlerExportProcessor? Processor { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        runtime.Initialize(services, logger);
        if (runtime.DisabledReason is { } reason)
        {
            logger.LogWarning("click-to-handler is disabled: {Reason}. The application runs normally without it.", reason);
            return Task.CompletedTask;
        }

        var resource = new Resource
        {
            Attributes =
            {
                SpanSerializer.Kv("service.name", runtime.Options.ServiceName ?? environment.ApplicationName),
                SpanSerializer.Kv("click_to_handler.app_has_tracing", runtime.AppHasTracing),
                // Tells the viewer whether what it sees is limited by the app's own sampler.
                SpanSerializer.Kv("click_to_handler.sampling", runtime.AppHasTracing ? "app" : "click-to-handler"),
            },
        };
        var processor = new ClickToHandlerExportProcessor(serializer, sink, resource, runtime.Options.QueueCapacity, runtime.Options.BatchDelay, logger);
        Processor = processor;
        runtime.ExportStepsTo(processor);
        _listener = new ActivityListener
        {
            ShouldListenTo = ShouldListenTo,
            Sample = Sample,
            ActivityStarted = activity =>
            {
                if (activity.IsAllDataRequested) parents.Note(activity);
            },
            ActivityStopped = activity =>
            {
                if (activity.IsAllDataRequested) processor.OnEnd(activity);
            },
        };
        ActivitySource.AddActivityListener(_listener);
        return Task.CompletedTask;
    }

    // Runs for every source before our listener is added to it. The app's provider is built by then (Initialize), so a
    // source without listeners is one the app does not trace.
    private bool ShouldListenTo(ActivitySource source)
    {
        if (!SpanParents.IsObserved(source)) return false;
        if (runtime.AppHasTracing && source.Name == SpanParents.NpgsqlSource && !source.HasListeners()) _untraced[source] = true;
        return true;
    }

    private ActivitySamplingResult Sample(ref ActivityCreationOptions<ActivityContext> options)
    {
        if (Sdk.SuppressInstrumentation) return ActivitySamplingResult.None; // own export calls
        var parentSampled = options.Parent.TraceFlags.HasFlag(ActivityTraceFlags.Recorded);
        if (runtime.AppHasTracing)
            return parentSampled && _untraced.ContainsKey(options.Source) && !OpensConnection(options.Name)
                ? ActivitySamplingResult.AllData
                : ActivitySamplingResult.None;
        return parentSampled ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.AllData;
    }

    // Opening a connection runs code of the app, such as a password provider that calls a server. That code's activities
    // and the traceparent it sends would get a parent that the app's tracing never receives.
    private static bool OpensConnection(string name) => name.StartsWith("CONNECT", StringComparison.Ordinal);

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _listener?.Dispose();
        Processor?.Shutdown(5000);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _listener?.Dispose();
        Processor?.Dispose();
    }
}

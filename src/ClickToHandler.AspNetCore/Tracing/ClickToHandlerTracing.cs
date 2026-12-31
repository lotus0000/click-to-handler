using System.Collections.Concurrent;
using System.Diagnostics;
using ClickToHandler.AspNetCore.Export;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Proto.Resource.V1;
using OpenTelemetry.Trace;

namespace ClickToHandler.AspNetCore.Tracing;

/// <summary>
/// Observes activities with a plain <see cref="ActivityListener"/>, not an OpenTelemetry provider, because only a plain
/// listener can decline to take part in sampling (<see cref="ActivitySamplingResult.None"/>):
/// - a source that somebody else listens to is theirs: click-to-handler never influences whether or how its activities are
///   created and exports what the app's sampler records;
/// - a source that nobody else listens to, in an app with tracing: click-to-handler records what the app cannot notice, which
///   is requests and the database calls in them;
/// - the app has none: click-to-handler records everything and inherits the parent's sampled flag, exactly as ASP.NET Core's
///   own activities do when nobody listens.
/// Nothing of it is registered in, or shared with, the app's DI.
/// </summary>
internal sealed class ClickToHandlerTracing(
    ClickToHandlerRuntime runtime, SpanSerializer serializer, SpanParents parents, ISpanSink sink, IServiceProvider services,
    IHostEnvironment environment, ILoggerFactory loggers, ILogger<ClickToHandlerTracing> logger) : IHostedService, IDisposable
{
    private static readonly ConcurrentDictionary<ClickToHandlerTracing, bool> Running = new();

    private readonly ConcurrentDictionary<ActivitySource, bool> _nobodyElseListens = new();
    private ActivitySource? _requests;
    private bool _recordRequests;
    private ActivityListener? _listener;
    private DatabaseCommands? _databaseCommands;

    public ClickToHandlerExportProcessor? Processor { get; private set; }
    public bool AppHasTracing { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        runtime.LogProblems(logger);
        if (runtime.DisabledReason is { } reason)
        {
            logger.LogWarning("click-to-handler is disabled: {Reason}. The application runs normally without it.", reason);
            return Task.CompletedTask;
        }

        // Builds the app's provider, so that it listens before we ask who does. We register none in DI: it is the app's.
        var provider = services.GetService<TracerProvider>();
        _requests = services.GetService<ActivitySource>(); // the one that ASP.NET Core uses
        var appDecides = _requests is not null && !NobodyElseListensTo(_requests);
        AppHasTracing = provider is not null || appDecides;
        // With a logger ASP.NET Core creates an activity for each request anyway. Without one ours would be an extra parent
        // for the app's own activities.
        _recordRequests = !AppHasTracing || loggers.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics").IsEnabled(LogLevel.Critical);
        if (appDecides)
            logger.LogInformation("click-to-handler shows only the requests that this app's own OpenTelemetry sampler records, and does not change its tracing.");
        else if (!_recordRequests)
            logger.LogWarning("click-to-handler shows nothing: this app's OpenTelemetry tracing leaves out ASP.NET Core requests. Add AddAspNetCoreInstrumentation() to it.");

        var resource = new Resource
        {
            Attributes =
            {
                SpanSerializer.Kv("service.name", runtime.Options.ServiceName ?? environment.ApplicationName),
                SpanSerializer.Kv("click_to_handler.app_has_tracing", AppHasTracing),
                // Tells the viewer whether what it sees is limited by the app's own sampler.
                SpanSerializer.Kv("click_to_handler.sampling", appDecides ? "app" : "click-to-handler"),
                // With these the viewer can tell that the files on disk are newer than what this app runs.
                SpanSerializer.Kv("click_to_handler.app.started", DateTime.UtcNow.ToString("O")),
            },
        };
        if (AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => !a.IsDynamic && a.GetName().Name == environment.ApplicationName) is { Location.Length: > 0 } app)
        {
            resource.Attributes.Add(SpanSerializer.Kv("click_to_handler.app.assembly_path", app.Location));
            resource.Attributes.Add(SpanSerializer.Kv("click_to_handler.app.mvid", app.ManifestModule.ModuleVersionId.ToString()));
        }
        var processor = new ClickToHandlerExportProcessor(serializer, sink, resource, runtime.Options.QueueCapacity, runtime.Options.BatchDelay, logger);
        Processor = processor;
        runtime.ExportStepsTo(processor);
        _listener = new ActivityListener
        {
            ShouldListenTo = ShouldListenTo,
            Sample = Sample,
            ActivityStarted = activity =>
            {
                if (SpanParents.IsExported(activity) || SpanParents.OpensMySqlConnection(activity)) parents.Note(activity);
            },
            ActivityStopped = activity =>
            {
                if (SpanParents.IsExported(activity) || SpanParents.IsFailedOpening(activity)) processor.OnEnd(activity);
            },
        };
        ActivitySource.AddActivityListener(_listener);
        Running[this] = true;
        _databaseCommands = new DatabaseCommands(runtime, logger);
        _databaseCommands.Start();
        return Task.CompletedTask;
    }

    // Runs for every source before our listener is added to it. The app's provider is built by then, so a source without
    // listeners is one that the app does not trace.
    private bool ShouldListenTo(ActivitySource source)
    {
        if (source != _requests && source.Name is not (SpanParents.NpgsqlSource or SpanParents.MySqlSource or SpanParents.HttpClientSource)) return false;
        if (NobodyElseListensTo(source)) _nobodyElseListens[source] = true;
        return true;
    }

    // Apps in one process share sources, so a listener can also be the click-to-handler of another app.
    private static bool NobodyElseListensTo(ActivitySource source) =>
        !source.HasListeners() || Running.Keys.Any(other => other._nobodyElseListens.ContainsKey(source));

    private ActivitySamplingResult Sample(ref ActivityCreationOptions<ActivityContext> options)
    {
        if (Sdk.SuppressInstrumentation) return ActivitySamplingResult.None; // own export calls
        if (!_nobodyElseListens.ContainsKey(options.Source)) return ActivitySamplingResult.None;
        var record = options.Source.Name switch
        {
            SpanParents.HttpClientSource => !AppHasTracing, // one more activity would change the traceparent that goes out
            // Opening a connection runs code of the app, such as a password provider that calls a server. That code's activities
            // and the traceparent it sends would get a parent that the app's tracing never receives.
            SpanParents.NpgsqlSource or SpanParents.MySqlSource => !AppHasTracing || !SpanParents.OpensConnection(options.Source.Name, options.Name) && SpanParents.NearestExported(Activity.Current) is not null,
            _ => _recordRequests && options.Name == SpanParents.RequestName, // the app can use the same source for its own activities
        };
        if (!record) return ActivitySamplingResult.None;
        // The flag stays the caller's, as in the activity that ASP.NET Core creates when nobody listens.
        return options.Parent.TraceFlags.HasFlag(ActivityTraceFlags.Recorded)
            ? ActivitySamplingResult.AllDataAndRecorded
            : ActivitySamplingResult.AllData;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Running.TryRemove(this, out _);
        _listener?.Dispose();
        _databaseCommands?.Dispose();
        Processor?.Shutdown(5000);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        Running.TryRemove(this, out _);
        _listener?.Dispose();
        _databaseCommands?.Dispose();
        Processor?.Dispose();
    }
}

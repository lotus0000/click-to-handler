using ClickToHandler.AspNetCore.Export;
using ClickToHandler.AspNetCore.Spans;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Trace;

namespace ClickToHandler.AspNetCore.Tracing;

/// <summary>Decided once at start-up, when every registration (whatever its order) is known.</summary>
internal sealed class ClickToHandlerRuntime(ClickToHandlerOptions options, List<string> problems, string? disabledReason)
{
    private Action<Step>? _export;

    public ClickToHandlerOptions Options { get; } = options;
    public string? DisabledReason { get; } = disabledReason;
    public bool AppHasTracing { get; private set; }

    public void AddProblem(string problem)
    {
        lock (problems) problems.Add(problem);
    }

    public void Initialize(IServiceProvider services, ILogger logger)
    {
        lock (problems)
            foreach (var problem in problems) logger.LogWarning("click-to-handler: {Problem}", problem);
        if (DisabledReason is not null) return;

        // click-to-handler registers no TracerProvider in DI, so any TracerProvider here belongs to the app.
        AppHasTracing = services.GetService<TracerProvider>() is not null;
        if (AppHasTracing)
            logger.LogInformation("click-to-handler shows only the requests that this app's own OpenTelemetry sampler records, and does not change its tracing.");
    }

    public void ExportStepsTo(ClickToHandlerExportProcessor processor) => _export = processor.OnEnd;

    public Step? StartStep(string name, string component, CachedMethodIdentity? identity, Evidence evidence)
    {
        if (_export is null || Step.Start(name, _export) is not { } step) return null;
        step.SetTag("click_to_handler.component", component);
        MethodIdentity.Tag(step, identity, evidence);
        return step;
    }
}

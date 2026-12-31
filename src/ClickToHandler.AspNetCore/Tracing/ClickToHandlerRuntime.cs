using ClickToHandler.AspNetCore.Export;
using ClickToHandler.AspNetCore.Spans;
using Microsoft.Extensions.Logging;

namespace ClickToHandler.AspNetCore.Tracing;

internal sealed class ClickToHandlerRuntime(ClickToHandlerOptions options, List<string> problems, string? disabledReason)
{
    private Action<Step>? _export;

    public ClickToHandlerOptions Options { get; } = options;
    public string? DisabledReason { get; } = disabledReason;

    public void AddProblem(string problem)
    {
        lock (problems) problems.Add(problem);
    }

    public void LogProblems(ILogger logger)
    {
        lock (problems)
            foreach (var problem in problems) logger.LogWarning("click-to-handler: {Problem}", problem);
    }

    public void ExportStepsTo(ClickToHandlerExportProcessor processor) => _export = processor.OnEnd;

    public Step? StartStep(string name, string component, CachedMethodIdentity? identity, Evidence evidence)
    {
        if (_export is null || Step.Start(name, _export) is not { } step) return null;
        step.SetTag("click_to_handler.component", component);
        MethodIdentity.Tag(step, identity, evidence);
        return step;
    }

    public Step? StartDatabaseStep(string name, string scope) => _export is null ? null : Step.StartLeaf(name, scope, _export);
}

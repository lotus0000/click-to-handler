using OpenTelemetry.Proto.Collector.Trace.V1;

namespace ClickToHandler.AspNetCore.Export;

/// <summary>Used when click-to-handler is disabled by invalid configuration; never receives anything.</summary>
internal sealed class NoopSpanSink : ISpanSink
{
    public Task SendAsync(ExportTraceServiceRequest request, CancellationToken cancellationToken) => Task.CompletedTask;
}

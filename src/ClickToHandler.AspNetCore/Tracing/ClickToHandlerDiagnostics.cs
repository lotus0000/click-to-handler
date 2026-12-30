using System.Diagnostics;

namespace ClickToHandler.AspNetCore.Tracing;

internal static class ClickToHandlerDiagnostics
{
    public const string SourceName = "ClickToHandler.Components";

    public static readonly ActivitySource Source = new(SourceName, "0.2.0");

    public static void Fail(Activity? activity, Exception exception)
    {
        activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
        activity?.AddException(exception);
    }
}

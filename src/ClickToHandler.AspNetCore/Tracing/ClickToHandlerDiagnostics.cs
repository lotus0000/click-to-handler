using System.Diagnostics;
using System.Reflection;

namespace ClickToHandler.AspNetCore.Tracing;

internal static class ClickToHandlerDiagnostics
{
    public const string SourceName = "ClickToHandler.Components";

    public static readonly ActivitySource Source = new(SourceName, ReadVersion());

    private static string ReadVersion()
    {
        var raw = typeof(ClickToHandlerDiagnostics).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(ClickToHandlerDiagnostics).Assembly.GetName().Version?.ToString(3)
            ?? "0.0.0";
        var plus = raw.IndexOf('+');
        return plus >= 0 ? raw[..plus] : raw;
    }

    public static void Fail(Activity? activity, Exception exception)
    {
        activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
        activity?.AddException(exception);
    }
}

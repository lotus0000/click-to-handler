using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;

namespace ClickToHandler.Collector;

internal static class CollectorCli
{
    public static bool TryHandleMetaArgs(string[] args, TextWriter output, out int exitCode)
    {
        foreach (var arg in args)
        {
            if (arg is "--help" or "-h")
            {
                output.WriteLine(HelpText());
                exitCode = 0;
                return true;
            }
            if (arg is "--version")
            {
                output.WriteLine($"click-to-handler {CollectorApp.Version}");
                exitCode = 0;
                return true;
            }
        }

        exitCode = 0;
        return false;
    }

    public static string HelpText() =>
        $"""
        click-to-handler {CollectorApp.Version} - local collector and viewer for click-to-handler

        Usage:
          click-to-handler [options]

        Options:
          --urls <url>                Listening address (loopback only; default: http://127.0.0.1:4318)
          --source-root <paths>       Comma-separated source folders (default: current directory)
          --public-url <url>          Public address when behind a path proxy (e.g. /absproxy/4318/)
          --allowed-origin <origins>  Comma-separated browser origins allowed for direct OTLP posts
          --editor <kind>             Editor launcher: code-server, vscode, rider, or none
          --editor-command <path>     Full path to the editor command-line launcher
          -h, --help                  Show this help and exit
          --version                   Show version and exit
        """;

    public static bool IsAddressInUse(Exception exception)
    {
        var queue = new Queue<Exception>();
        queue.Enqueue(exception);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current is AddressInUseException) return true;
            if (current is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse }) return true;
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions) queue.Enqueue(inner);
            }
            else if (current.InnerException is { } inner)
            {
                queue.Enqueue(inner);
            }
        }
        return false;
    }

    public static string FormatPortInUseMessage(CollectorOptions options)
    {
        var address = string.Join(", ", options.Urls.Select(u => u.GetLeftPart(UriPartial.Authority)));
        return $"click-to-handler: {address} is already in use; pass --urls http://127.0.0.1:<port> to listen on another port.";
    }
}

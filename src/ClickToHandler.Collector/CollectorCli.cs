using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;

namespace ClickToHandler.Collector;

internal static class CollectorCli
{
    private static readonly HashSet<string> KnownOptions = new(
        CollectorApp.Switches.Keys.Concat(["--urls", "--environment"]),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Splits an optional leading subcommand (e.g. "mcp") from the remaining option arguments.</summary>
    public static (string? Command, string[] OptionArgs) SplitCommand(string[] args, IReadOnlySet<string> knownCommands)
    {
        if (args.Length > 0 && knownCommands.Contains(args[0]))
            return (args[0], args[1..]);
        return (null, args);
    }

    /// <summary>Rejects unknown options and stray positional words; allows known flags and colon-scoped config keys.</summary>
    public static void ValidateOptions(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal) || arg.Length <= 2)
                throw new InvalidOperationException($"unknown option '{arg}'. Run click-to-handler --help to see the options.");

            var eq = arg.IndexOf('=');
            var name = eq >= 0 ? arg[..eq] : arg;
            if (!IsAllowedOption(name))
                throw new InvalidOperationException($"unknown option '{name}'. Run click-to-handler --help to see the options.");

            if (eq < 0)
            {
                if (i + 1 >= args.Length)
                    throw new InvalidOperationException($"option '{name}' requires a value. Run click-to-handler --help to see the options.");
                i++;
            }
        }
    }

    private static bool IsAllowedOption(string name) =>
        KnownOptions.Contains(name) || name.AsSpan(2).Contains(':');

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
          click-to-handler mcp [options]   (for coding agents: they read the traces over stdin and stdout, MCP;
                                           starts the viewer if none is running)

        Options:
          --urls <url>                Listening address (loopback only; default: http://127.0.0.1:4318)
          --source-root <paths>       Comma-separated source folders (default: current directory)
          --public-url <url>          Public address when behind a path proxy (e.g. https://code.example.com/absproxy/4318/)
          --allowed-origin <origins>  Comma-separated browser origins allowed for direct OTLP posts
          --editor <kind>             Editor launcher: auto (default), code-server, vscode, cursor, rider, or none;
                                     also the command of another VS Code-based editor, such as codium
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

    /// <param name="viewerRoots">The source folders of the viewer that answers there; null if it is another program.</param>
    public static string FormatPortInUseMessage(CollectorOptions options, IReadOnlyList<string>? viewerRoots = null)
    {
        var address = string.Join(", ", options.Urls.Select(u => u.GetLeftPart(UriPartial.Authority)));
        return viewerRoots is null
            ? $"click-to-handler: {address} is already in use; pass --urls http://127.0.0.1:<port> to listen on another port."
            : $"click-to-handler: {address} is already in use by another click-to-handler viewer, which reads source files from {string.Join(", ", viewerRoots)}. Open that page (a coding agent may have started it), or pass --urls http://127.0.0.1:<port> to listen on another port.";
    }
}

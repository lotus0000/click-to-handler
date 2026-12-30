using ClickToHandler.Collector;
using ClickToHandler.Collector.Agents;
using ClickToHandler.Collector.Editor;
using Microsoft.Extensions.DependencyInjection;

if (CollectorCli.SplitCommand(args, McpCommand.Names) is { Command: not null } mcp)
    return await McpCommand.RunAsync(mcp.OptionArgs);

if (CollectorCli.TryHandleMetaArgs(args, Console.Out, out var exitCode))
    return exitCode;

Microsoft.AspNetCore.Builder.WebApplication app;
try
{
    app = CollectorApp.Create(args);
}
catch (InvalidOperationException e)
{
    // Invalid settings (e.g. a non-loopback address) are a message for the user, not a crash.
    Console.Error.WriteLine($"click-to-handler: {e.Message}");
    return 2;
}

try
{
    await app.StartAsync();
}
catch (Exception e) when (CollectorCli.IsAddressInUse(e))
{
    var options = app.Services.GetRequiredService<CollectorOptions>();
    IReadOnlyList<string>? viewerRoots = null;
    await using (var link = new ViewerLink(args))
    {
        try { viewerRoots = await link.ProbeAsync(options.Urls[0], CancellationToken.None); }
        catch (ViewerProblem) { /* Another program has the port. */ }
    }
    Console.Error.WriteLine(CollectorCli.FormatPortInUseMessage(options, viewerRoots));
    return 2;
}

var startedOptions = app.Services.GetRequiredService<CollectorOptions>();
var viewerUrl = startedOptions.PublicUrl?.ToString() ?? app.Urls.FirstOrDefault() ?? startedOptions.Urls[0].ToString();
if (!viewerUrl.EndsWith('/')) viewerUrl += "/";
Console.WriteLine($"Viewer: {viewerUrl}");
Console.WriteLine($"Source: {string.Join(", ", startedOptions.SourceRoots)}");
if (EditorLauncher.Warning(startedOptions, app.Services.GetRequiredService<EditorLauncher>()) is { } editorWarning) Console.WriteLine(editorWarning);

await app.WaitForShutdownAsync();
return 0;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;

namespace ClickToHandler.Collector;

/// <summary>The page at "/" until the viewer has been built into wwwroot (a fresh clone has no build output).</summary>
internal static class ViewerFallback
{
    public const string Html = """
        <!doctype html>
        <html lang="en">
        <head><meta charset="utf-8"><title>click-to-handler</title></head>
        <body style="font-family: system-ui, sans-serif; margin: 3rem; line-height: 1.5;">
        <h1>click-to-handler collector is running</h1>
        <p>The viewer has not been built into this collector yet. In the click-to-handler repository run
        <code>scripts/build-viewer.sh</code>, then reload this page.</p>
        </body>
        </html>
        """;

    public static bool Applies(PathString path, IFileProvider webRoot) =>
        path == "/" && !webRoot.GetFileInfo("index.html").Exists;
}

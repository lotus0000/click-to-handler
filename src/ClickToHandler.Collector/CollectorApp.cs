using System.Reflection;
using ClickToHandler.Collector.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClickToHandler.Collector;

public static class CollectorApp
{
    public static readonly string Version = ReadVersion();
    public const string IngestCors = "otlp-ingest";

    private static string ReadVersion()
    {
        var raw = typeof(CollectorApp).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(CollectorApp).Assembly.GetName().Version?.ToString(3)
            ?? "0.0.0";
        var plus = raw.IndexOf('+');
        return plus >= 0 ? raw[..plus] : raw;
    }

    public static readonly IReadOnlyDictionary<string, string> Switches = new Dictionary<string, string>
    {
        ["--source-root"] = "ClickToHandler:SourceRoots",
        ["--public-url"] = "ClickToHandler:PublicUrl",
        ["--allowed-origin"] = "ClickToHandler:AllowedOrigins",
        ["--editor"] = "ClickToHandler:Editor:Kind",
        ["--editor-command"] = "ClickToHandler:Editor:Command",
    };

    public static WebApplication Create(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        CollectorCli.ValidateOptions(args);
        var started = false;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
        });
        builder.Configuration.AddCommandLine(args, Switches.ToDictionary());
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        // Suppress Host's startup bind-failure stack trace while starting; once running, let Host log failing services.
        builder.Logging.AddFilter("Microsoft.Extensions.Hosting.Internal.Host", level => started && level >= LogLevel.Warning);
        builder.Services.Configure<ConsoleLifetimeOptions>(o => o.SuppressStatusMessages = true);
        configure?.Invoke(builder);

        var options = CollectorOptions.From(builder.Configuration, Directory.GetCurrentDirectory());
        builder.WebHost.UseUrls(options.Urls.Select(u => u.ToString()).ToArray());
        // Host filtering (on by default in WebApplication) blocks DNS-rebinding pages that resolve to 127.0.0.1.
        builder.Configuration["AllowedHosts"] = string.Join(';', options.AllowedHosts);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(new Store.TraceStore(options.Limits));
        builder.Services.AddSingleton(new Source.PdbSourceMap(options.SourceRoots));
        builder.Services.AddSingleton<Source.SourceLookup>();
        builder.Services.AddSingleton(Editor.EditorLauncher.From(options, builder.Configuration.GetValue("ClickToHandler:Editor:TimeoutSeconds", 10)));
        builder.Services.AddSingleton(new Editor.SessionToken(Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))));
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<Live.LiveNotifier>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Live.LiveNotifier>());
        builder.Services.AddCors(cors => cors.AddPolicy(IngestCors, policy => policy
            .WithOrigins([.. options.AllowedOrigins]).WithMethods("POST").WithHeaders("content-type", "content-encoding")));
        builder.Services.ConfigureHttpJsonOptions(json =>
        {
            json.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
            // A trace view nests two JSON levels per span level; cap at 2,000 levels so deeper chains fail cleanly
            // instead of overflowing the stack during JSON serialization.
            json.SerializerOptions.MaxDepth = Math.Min(options.Limits.MaxSpansPerTrace, 2000) * 2 + 64;
        });

        var app = builder.Build();
        app.Lifetime.ApplicationStarted.Register(() => Volatile.Write(ref started, true));
        if (options.PathBase is { } pathBase) app.UsePathBase(pathBase);
        // WebApplication adds routing at the very start unless it is added explicitly; it must run after the path base.
        app.UseRouting();
        app.UseCors();
        // WebSockets are not covered by CORS: refuse live connections from other sites explicitly.
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/live") && !OriginRule.Allowed(context.Request, options))
            {
                context.Response.StatusCode = Microsoft.AspNetCore.Http.StatusCodes.Status403Forbidden;
                return;
            }
            await next();
        });
        app.UseDefaultFiles();
        app.UseStaticFiles();
        // Until scripts/build-viewer.sh has run, "/" explains how to build the viewer instead of returning 404.
        app.Use(async (context, next) =>
        {
            if (ViewerFallback.Applies(context.Request.Path, app.Environment.WebRootFileProvider))
            {
                context.Response.ContentType = "text/html; charset=utf-8";
                await context.Response.WriteAsync(ViewerFallback.Html);
                return;
            }
            await next();
        });
        TraceEndpoints.Map(app);
        Ingest.IngestEndpoints.Map(app);
        Source.SourceEndpoints.Map(app);
        Editor.EditorEndpoints.Map(app);
        Agents.AgentEndpoints.Map(app);
        app.MapHub<Live.LiveHub>("/live");
        return app;
    }
}

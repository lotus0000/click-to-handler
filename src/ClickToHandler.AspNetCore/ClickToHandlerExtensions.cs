using ClickToHandler.AspNetCore.Export;
using ClickToHandler.AspNetCore.Http;
using ClickToHandler.AspNetCore.Spans;
using ClickToHandler.AspNetCore.Tracing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ClickToHandler.AspNetCore;

public static class ClickToHandlerExtensions
{
    private static readonly TimeSpan DefaultExportTimeout = TimeSpan.FromSeconds(2);
    private const int DefaultQueueCapacity = 2048;

    /// <summary>
    /// Adds click-to-handler tracing. Call it inside <c>#if CLICK_TO_HANDLER</c> with a Debug-only package reference.
    /// On in Development, off elsewhere; <c>ClickToHandler:Enabled</c> (true/false) overrides both.
    /// Invalid settings never stop the app: they are logged at start-up and replaced by defaults, or disable click-to-handler.
    /// Only the first call counts; later calls are ignored with a warning.
    /// </summary>
    public static WebApplicationBuilder AddClickToHandler(this WebApplicationBuilder builder, Action<ClickToHandlerOptions>? configure = null)
    {
        var services = builder.Services;
        if (services.FirstOrDefault(d => d.ServiceType == typeof(ClickToHandlerRuntime))?.ImplementationInstance is ClickToHandlerRuntime existing)
        {
            existing.AddProblem("AddClickToHandler was called more than once; only the first call's settings are used.");
            return builder;
        }

        var problems = new List<string>();
        var options = new ClickToHandlerOptions();
        configure?.Invoke(options);

        var section = builder.Configuration.GetSection("ClickToHandler");
        bool? enabled = null;
        if (section["Enabled"] is { Length: > 0 } rawEnabled)
        {
            if (bool.TryParse(rawEnabled, out var parsed)) enabled = parsed;
            else problems.Add($"ClickToHandler:Enabled '{rawEnabled}' is not true or false and was ignored.");
        }
        if (enabled == false) return builder;
        if (enabled == true) options.EnableOutsideDevelopment = true;
        if (!builder.Environment.IsDevelopment() && !options.EnableOutsideDevelopment) return builder;

        if (section["Endpoint"] is { Length: > 0 } configured) options.Endpoint = configured;
        string? disabledReason = null;
        if (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
        {
            disabledReason = $"the collector endpoint '{options.Endpoint}' is not an absolute http(s) URL";
            endpoint = null;
        }
        else if (endpoint.AbsolutePath == "/")
        {
            endpoint = new Uri(endpoint, "/v1/traces");
            options.Endpoint = endpoint.ToString();
        }
        if (options.QueueCapacity < 1)
        {
            problems.Add($"QueueCapacity {options.QueueCapacity} is invalid; using {DefaultQueueCapacity}.");
            options.QueueCapacity = DefaultQueueCapacity;
        }
        if (options.ExportTimeout <= TimeSpan.Zero)
        {
            problems.Add($"ExportTimeout {options.ExportTimeout} is invalid; using {DefaultExportTimeout.TotalSeconds} s.");
            options.ExportTimeout = DefaultExportTimeout;
        }

        services.AddSingleton(new ClickToHandlerRuntime(options, problems, disabledReason));
        services.AddSingleton<HttpFactsStore>();
        services.AddSingleton<SpanParents>();
        services.AddSingleton(sp => new SpanSerializer(options.KeepDbStatements, sp.GetRequiredService<HttpFactsStore>(), sp.GetRequiredService<SpanParents>()));
        services.AddSingleton<ISpanSink>(sp => options.SinkFactory?.Invoke(sp)
            ?? (endpoint is null ? new NoopSpanSink() : new HttpSpanSink(endpoint, options.ExportTimeout)));
        services.AddSingleton<IStartupFilter, HttpFactsStartupFilter>();
        services.AddHostedService<ClickToHandlerTracing>();
        services.AddSingleton<MatcherPolicy, EndpointSpanPolicy>();
        services.Configure<MvcOptions>(mvc => mvc.Filters.Add<ActionSpanFilter>(int.MaxValue));
        return builder;
    }
}

using ClickToHandler.AspNetCore.Spans;
using ClickToHandler.AspNetCore.Tracing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace ClickToHandler.AspNetCore;

public static class HandlerSpanExtensions
{
    /// <summary>
    /// Opt-in Minimal API handler span. Placed after an endpoint's own filters (e.g. after <c>WithValidation</c>) it covers
    /// the handler only; on a group it is the outermost filter and also covers the endpoints' filters.
    /// Wrap the call in <c>#if CLICK_TO_HANDLER</c>.
    /// </summary>
    public static TBuilder WithClickToHandlerSpan<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilterFactory((factory, next) =>
        {
            var runtime = factory.ApplicationServices?.GetService<ClickToHandlerRuntime>();
            if (runtime is null) return next;
            var method = factory.MethodInfo;
            var identity = MethodIdentity.For(method);
            var spanName = identity?.HandlerSpanName ?? $"handler {MethodIdentity.ReadableNames(method.DeclaringType?.FullName ?? method.DeclaringType?.Name, method.Name).Short}";
            return async context =>
            {
                if (!runtime.WrapperSpansEnabled) return await next(context);
                using var activity = ClickToHandlerDiagnostics.Source.StartActivity(spanName);
                activity?.SetTag("click_to_handler.component", "handler");
                MethodIdentity.Tag(activity, identity, Evidence.Executed);
                try
                {
                    return await next(context);
                }
                catch (Exception e)
                {
                    ClickToHandlerDiagnostics.Fail(activity, e);
                    throw;
                }
            };
        });
}

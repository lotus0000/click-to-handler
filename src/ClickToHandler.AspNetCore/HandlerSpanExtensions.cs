using System.Reflection;
using ClickToHandler.AspNetCore.Spans;
using ClickToHandler.AspNetCore.Tracing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using FilterFactory = System.Func<Microsoft.AspNetCore.Http.EndpointFilterFactoryContext, Microsoft.AspNetCore.Http.EndpointFilterDelegate, Microsoft.AspNetCore.Http.EndpointFilterDelegate>;

namespace ClickToHandler.AspNetCore;

public static class HandlerSpanExtensions
{
    /// <summary>
    /// Opt-in Minimal API handler span. Placed after an endpoint's own filters (e.g. after <c>WithValidation</c>) it covers
    /// the handler only; on a group it is the outermost filter and also covers the endpoints' filters.
    /// Wrap the call in <c>#if CLICK_TO_HANDLER</c>.
    /// </summary>
    public static TBuilder WithClickToHandlerSpan<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
    {
        builder.Add(endpoint => endpoint.FilterFactories.Add((factory, next) => AddStep(endpoint, factory, next)));
        return builder;
    }

    private static EndpointFilterDelegate AddStep(EndpointBuilder endpoint, EndpointFilterFactoryContext factory, EndpointFilterDelegate next)
    {
        var runtime = factory.ApplicationServices?.GetService<ClickToHandlerRuntime>();
        if (runtime is null) return next;
        var method = factory.MethodInfo;
        var identity = MethodIdentity.For(method);
        var spanName = identity?.HandlerSpanName ?? $"handler {MethodIdentity.ReadableNames(method.DeclaringType?.FullName ?? method.DeclaringType?.Name, method.Name).Short}";
        var onlyOurs = !endpoint.FilterFactories.Any(other => IsFilterOfTheApp(other, factory, next));
        var isController = endpoint.Metadata.OfType<ControllerActionDescriptor>().Any();
        var isRouteHandler = endpoint.Metadata.OfType<MethodInfo>().Any();

        // The handler of a plain RequestDelegate would get the context that we pass on, and it has no arguments to bind:
        // EndpointSpanPolicy puts the step around it, and the endpoint needs no filter.
        if (onlyOurs && !isController && !isRouteHandler)
        {
            endpoint.Metadata.Add(new RequestDelegateStep(spanName, identity));
            return next;
        }

        return async context =>
        {
            // Because the endpoint has a filter, ASP.NET Core skips a Minimal API handler when the response already has an
            // error status. That is meant for a failed binding (400), but an error page that is run again starts with one too.
            var status = context.HttpContext.Response.StatusCode;
            if (status >= 400 && !isController)
            {
                if (!onlyOurs || status == StatusCodes.Status400BadRequest) return await next(context);
                context = new WithoutErrorStatus(context);
            }
            using var step = runtime.StartStep(spanName, "handler", identity, Evidence.Executed);
            try
            {
                return await next(context);
            }
            catch (Exception e)
            {
                step?.Fail(e);
                throw;
            }
        };
    }

    // ASP.NET Core puts its validation factory on every endpoint. It returns "next" itself where there is nothing to
    // validate, so it can be asked; a factory of the app may do more than that and is not called a second time.
    private static bool IsFilterOfTheApp(FilterFactory other, EndpointFilterFactoryContext factory, EndpointFilterDelegate next)
    {
        var assembly = other.Method.DeclaringType?.Assembly;
        if (assembly == typeof(HandlerSpanExtensions).Assembly) return false;
        return assembly != typeof(EndpointFilterExtensions).Assembly || other(factory, next) != next;
    }

    /// <summary>
    /// For route handlers only: there ASP.NET Core reads nothing but the status from this context, and a handler that wants
    /// the <see cref="HttpContext"/> gets the real one from the arguments.
    /// </summary>
    private sealed class WithoutErrorStatus(EndpointFilterInvocationContext original) : EndpointFilterInvocationContext
    {
        public override HttpContext HttpContext { get; } = new DefaultHttpContext();
        public override IList<object?> Arguments => original.Arguments;
        public override T GetArgument<T>(int index) => original.GetArgument<T>(index);
    }
}

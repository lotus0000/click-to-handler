using System.Runtime.CompilerServices;
using ClickToHandler.AspNetCore.Tracing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;

namespace ClickToHandler.AspNetCore.Spans;

/// <summary>
/// Zero-change endpoint span for Minimal APIs and controllers: the matched endpoint is swapped for a copy (same pattern,
/// order and metadata) whose delegate is wrapped. The span covers binding, filters, handler and result writing; its
/// method identity is routing metadata, because a filter may stop the request before the handler runs.
/// </summary>
internal sealed class EndpointSpanPolicy(ClickToHandlerRuntime runtime) : MatcherPolicy, IEndpointSelectorPolicy
{
    private readonly ConditionalWeakTable<RouteEndpoint, RouteEndpoint> _wrapped = new();

    public override int Order => int.MaxValue;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) => true;

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        if (runtime.DisabledReason is not null) return Task.CompletedTask;
        for (var i = 0; i < candidates.Count; i++)
        {
            if (!candidates.IsValidCandidate(i) || candidates[i].Endpoint is not RouteEndpoint { RequestDelegate: not null } endpoint) continue;
            candidates.ReplaceEndpoint(i, _wrapped.GetValue(endpoint, Wrap), candidates[i].Values);
        }
        return Task.CompletedTask;
    }

    private RouteEndpoint Wrap(RouteEndpoint endpoint)
    {
        var run = endpoint.RequestDelegate!;
        if (endpoint.Metadata.GetMetadata<RequestDelegateStep>() is { } handler)
            run = InStep(run, handler.Name, "handler", handler.Identity, Evidence.Executed);
        run = InStep(run, $"endpoint {endpoint.DisplayName}", "endpoint", MethodIdentity.For(MethodIdentity.HandlerOf(endpoint)), Evidence.Routing);
        return new RouteEndpoint(run, endpoint.RoutePattern, endpoint.Order, endpoint.Metadata, endpoint.DisplayName);
    }

    private RequestDelegate InStep(RequestDelegate inner, string name, string component, CachedMethodIdentity? identity, Evidence evidence) => async context =>
    {
        using var step = runtime.StartStep(name, component, identity, evidence);
        try
        {
            await inner(context);
        }
        catch (Exception e)
        {
            step?.Fail(e);
            throw;
        }
    };
}

/// <summary>On an endpoint with <c>WithClickToHandlerSpan</c> whose handler is a plain <see cref="RequestDelegate"/>.</summary>
internal sealed record RequestDelegateStep(string Name, CachedMethodIdentity? Identity);

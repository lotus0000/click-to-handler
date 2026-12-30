using ClickToHandler.AspNetCore.Tracing;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ClickToHandler.AspNetCore.Spans;

/// <summary>Zero-change MVC action span. Registered with the highest order, so it is the innermost filter around the action method.</summary>
internal sealed class ActionSpanFilter(ClickToHandlerRuntime runtime) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var method = (context.ActionDescriptor as ControllerActionDescriptor)?.MethodInfo;
        var identity = MethodIdentity.For(method);
        var spanName = identity?.ActionSpanName ?? $"action {MethodIdentity.ReadableNames(method?.DeclaringType?.FullName ?? method?.DeclaringType?.Name, method?.Name).Short}";
        using var step = runtime.StartStep(spanName, "action", identity, Evidence.Executed);
        var executed = await next();
        if (executed.Exception is { } exception && !executed.ExceptionHandled) step?.Fail(exception);
    }
}

using ClickToHandler.AspNetCore.Tracing;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ClickToHandler.AspNetCore.Spans;

/// <summary>Zero-change MVC action span. Registered with the highest order, so it is the innermost filter around the action method.</summary>
internal sealed class ActionSpanFilter(ClickToHandlerRuntime runtime) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!runtime.WrapperSpansEnabled)
        {
            await next();
            return;
        }
        var method = (context.ActionDescriptor as ControllerActionDescriptor)?.MethodInfo;
        var identity = MethodIdentity.For(method);
        var spanName = identity?.ActionSpanName ?? $"action {MethodIdentity.ReadableNames(method?.DeclaringType?.FullName ?? method?.DeclaringType?.Name, method?.Name).Short}";
        using var activity = ClickToHandlerDiagnostics.Source.StartActivity(spanName);
        activity?.SetTag("click_to_handler.component", "action");
        MethodIdentity.Tag(activity, identity, Evidence.Executed);
        var executed = await next();
        if (executed.Exception is { } exception && !executed.ExceptionHandled) ClickToHandlerDiagnostics.Fail(activity, exception);
    }
}

using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;

namespace ClickToHandler.AspNetCore.Spans;

internal enum Evidence { Executed, Routing }

internal sealed record CachedMethodIdentity(
    string Function,
    string Mvid,
    object Token,
    string AssemblyPath,
    string HandlerSpanName,
    string ActionSpanName);

/// <summary>MVID + metadata token identify the exact method (overloads, lambdas) for PDB lookup in the collector.</summary>
internal static class MethodIdentity
{
    private static readonly ConditionalWeakTable<MethodInfo, CachedMethodIdentity?> Cache = new();

    public static CachedMethodIdentity? For(MethodInfo? method) =>
        method is null ? null : Cache.GetValue(method, Build);

    public static void Tag(Activity? activity, MethodInfo? method, Evidence evidence) =>
        Tag(activity, For(method), evidence);

    public static void Tag(Activity? activity, CachedMethodIdentity? identity, Evidence evidence)
    {
        if (activity is null || identity is null) return;
        activity.SetTag("click_to_handler.code.function", identity.Function);
        activity.SetTag("click_to_handler.code.mvid", identity.Mvid);
        activity.SetTag("click_to_handler.code.token", identity.Token);
        activity.SetTag("click_to_handler.code.assembly_path", identity.AssemblyPath);
        activity.SetTag("click_to_handler.code.evidence", evidence == Evidence.Executed ? "executed" : "routing");
    }

    public static MethodInfo? HandlerOf(Endpoint endpoint) =>
        endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()?.MethodInfo ?? endpoint.Metadata.GetMetadata<MethodInfo>();

    private static CachedMethodIdentity? Build(MethodInfo method)
    {
        var declaring = method.DeclaringType;
        if (declaring is null) return null;
        return new CachedMethodIdentity(
            $"{declaring.FullName}.{method.Name}",
            method.Module.ModuleVersionId.ToString(),
            method.MetadataToken,
            method.Module.Assembly.Location,
            $"handler {declaring.Name}.{method.Name}",
            $"action {declaring.Name}.{method.Name}");
    }
}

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

    /// <summary>People-facing full and short names. Identity still comes from MVID, token and assembly path.</summary>
    internal static (string Full, string Short) ReadableNames(string? declaringTypeFullName, string? methodName)
    {
        var rawType = declaringTypeFullName ?? "";
        var rawMethod = methodName ?? "";
        var original = (Full: $"{rawType}.{rawMethod}", Short: $"{MetadataTypeName(rawType)}.{rawMethod}");

        if (rawMethod.StartsWith('<'))
        {
            if (!TryParseCompilerMethod(rawMethod, out var outer, out var kind, out var rest))
                return original;

            ReadableType(rawType, stripCompilerTypes: true, out var fullType, out var shortType);
            if (kind == 'g')
            {
                var local = LocalFunctionName(rest);
                if (local.Length == 0) return original;
                return ($"{fullType}.{local}", $"{shortType}.{local}");
            }

            var prefixFull = OuterPrefix(fullType, outer);
            var prefixShort = OuterPrefix(shortType, outer);
            return ($"{prefixFull} (lambda)", $"{prefixShort} (lambda)");
        }

        ReadableType(rawType, stripCompilerTypes: false, out var readableFull, out var readableShort);
        return ($"{readableFull}.{rawMethod}", $"{readableShort}.{rawMethod}");
    }

    private static CachedMethodIdentity? Build(MethodInfo method)
    {
        var declaring = method.DeclaringType;
        if (declaring is null) return null;
        var names = ReadableNames(declaring.FullName ?? declaring.Name, method.Name);
        return new CachedMethodIdentity(
            names.Full,
            method.Module.ModuleVersionId.ToString(),
            method.MetadataToken,
            method.Module.Assembly.Location,
            $"handler {names.Short}",
            $"action {names.Short}");
    }

    private static string OuterPrefix(string type, string outer) =>
        outer.StartsWith('<') ? type : $"{type}.{outer}";

    private static string LocalFunctionName(string rest)
    {
        var bar = rest.IndexOf('|');
        return bar < 0 ? rest : rest[..bar];
    }

    /// <summary>Compiler shape is <c>&lt;outer&gt;k__rest</c>; <c>outer</c> may itself contain <c>&lt;</c> and <c>&gt;</c>.</summary>
    private static bool TryParseCompilerMethod(string name, out string outer, out char kind, out string rest)
    {
        outer = "";
        kind = '\0';
        rest = "";
        if (name.Length < 5 || name[0] != '<') return false;

        var depth = 0;
        var close = -1;
        for (var i = 0; i < name.Length; i++)
        {
            if (name[i] == '<') depth++;
            else if (name[i] == '>')
            {
                depth--;
                if (depth == 0)
                {
                    close = i;
                    break;
                }
                if (depth < 0) return false;
            }
        }

        if (close < 0 || close + 3 >= name.Length) return false;
        kind = name[close + 1];
        if (kind is not ('b' or 'g')) return false;
        if (name[close + 2] != '_' || name[close + 3] != '_') return false;
        outer = name[1..close];
        rest = name[(close + 4)..];
        return outer.Length > 0 && rest.Length > 0;
    }

    private static void ReadableType(string rawType, bool stripCompilerTypes, out string full, out string shortName)
    {
        var withoutArgs = StripGenericArguments(rawType);
        var parts = withoutArgs.Split('+', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            var simple = StripArity(part);
            if (stripCompilerTypes && IsCompilerGeneratedType(simple)) continue;
            kept.Add(simple);
        }

        if (kept.Count == 0)
        {
            full = StripArity(withoutArgs.Replace('+', '.'));
            shortName = MetadataTypeName(rawType);
            return;
        }

        full = string.Join('.', kept);
        shortName = kept[^1];
        var lastDot = shortName.LastIndexOf('.');
        if (lastDot >= 0) shortName = shortName[(lastDot + 1)..];
    }

    private static string MetadataTypeName(string fullName)
    {
        if (fullName.Length == 0) return "";
        var nested = fullName.LastIndexOf('+');
        var start = nested >= 0 ? nested + 1 : fullName.LastIndexOf('.') + 1;
        var name = fullName[start..];
        var bracket = name.IndexOf('[');
        return bracket >= 0 ? name[..bracket] : name;
    }

    private static string StripGenericArguments(string name)
    {
        var cut = name.IndexOf('[');
        return cut < 0 ? name : StripGenericArgumentsSlow(name);
    }

    private static string StripGenericArgumentsSlow(string name)
    {
        var chars = new char[name.Length];
        var n = 0;
        var depth = 0;
        foreach (var c in name)
        {
            if (c == '[') { depth++; continue; }
            if (c == ']') { if (depth > 0) depth--; continue; }
            if (depth == 0) chars[n++] = c;
        }
        return new string(chars, 0, n);
    }

    private static string StripArity(string name)
    {
        var tick = name.IndexOf('`');
        return tick < 0 ? name : name[..tick];
    }

    private static bool IsCompilerGeneratedType(string name) =>
        name.Contains("<>", StringComparison.Ordinal);
}

using System.Globalization;
using System.Text.RegularExpressions;
using ClickToHandler.Collector.Source;
using ClickToHandler.Collector.Store;

namespace ClickToHandler.Collector.Analysis;

/// <param name="Function">Short name of the method; empty for an inline lambda of Program.cs, where only the place says something.</param>
/// <param name="File">The path as recorded.</param>
/// <param name="Path">The path to show.</param>
/// <param name="Thrown">True when no other frame lies between this one and the throw.</param>
/// <param name="Raw">The method as .NET writes it, with its parameters.</param>
internal sealed record StackFrame(string Function, string File, string Path, int Line, bool Thrown, string Raw);

/// <summary>Reads recorded .NET stack traces. The viewer, the agents' text and the source endpoints all use this one reader.</summary>
internal static partial class StackFrames
{
    public const int MaxShown = 5;
    public const string InlineLambda = "Program (lambda)";

    [GeneratedRegex(@"^\s*---> (?:\(Inner Exception #\d+\) )?(?<type>[^\s:(]+)(?: \([^)]*\))?(?:: (?<message>.*))?$")]
    private static partial Regex CauseLine();

    [GeneratedRegex(@"^\s+at (?<method>.+?) in (?<file>.+):line (?<line>\d+)\s*$")]
    private static partial Regex FrameLine();

    [GeneratedRegex(@"^\s+at ")]
    private static partial Regex AnyFrameLine();

    public static string Text(SpanEventRecord e, string key) => e.Attributes.GetValueOrDefault(key) as string ?? "";

    /// <summary>
    /// The frames inside the source roots, innermost first (the order .NET writes them in). An async method appears again for
    /// each place that passes the exception on; only its innermost line is kept.
    /// </summary>
    /// <param name="pathOf">The path to show; null for a file outside every source root.</param>
    public static List<StackFrame> Own(SpanEventRecord exception, Func<string, string?> pathOf, int max = MaxShown)
    {
        var frames = new List<StackFrame>();
        string? previous = null;
        var first = true;
        foreach (var line in Lines(exception))
        {
            if (frames.Count == max) break;
            if (!AnyFrameLine().IsMatch(line))
            {
                // A cause and the exception around it each begin with the frame that threw them. One method can be in both.
                if (CauseLine().IsMatch(line) || line.Contains("--- End of inner exception", StringComparison.Ordinal)) (first, previous) = (true, null);
                continue;
            }
            var thrown = first;
            first = false;
            if (FrameLine().Match(line) is not { Success: true } m) continue;
            var method = m.Groups["method"].Value;
            if (method == previous || method.StartsWith("ClickToHandler.AspNetCore.", StringComparison.Ordinal)) continue;
            if (!int.TryParse(m.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1) continue;
            if (pathOf(m.Groups["file"].Value) is not { } path) continue;
            previous = method;
            var name = MethodName(method);
            frames.Add(new(name == InlineLambda ? "" : name, m.Groups["file"].Value, path, number, thrown, method));
        }
        return frames;
    }

    /// <summary>The exceptions that caused this one, outermost first.</summary>
    public static IEnumerable<(string Type, string Message)> Causes(SpanEventRecord exception)
    {
        foreach (var line in Lines(exception))
            if (CauseLine().Match(line) is { Success: true } m)
                yield return (m.Groups["type"].Value, m.Groups["message"].Value);
    }

    // An AggregateException ends each further cause with "<---", on the line of its last frame or of its message.
    private static IEnumerable<string> Lines(SpanEventRecord exception) =>
        Body(exception).Split('\n').Select(line => line.TrimEnd('\r')).Select(line => line.EndsWith("<---", StringComparison.Ordinal) ? line[..^4] : line);

    /// <summary>Skips the leading "Type: message" header of the outer exception so a multi-line message cannot look like frames or causes.</summary>
    public static string Body(SpanEventRecord e)
    {
        var stack = Text(e, "exception.stacktrace");
        if (stack.Length == 0) return "";
        var type = Text(e, "exception.type");
        if (type.Length == 0) return stack;
        var normalized = stack.Replace("\r\n", "\n");
        if (!normalized.StartsWith(type, StringComparison.Ordinal)) return stack;
        var pos = type.Length;
        if (pos + 2 < normalized.Length && normalized[pos] == ' ' && normalized[pos + 1] == '(')
        {
            var close = normalized.IndexOf(')', pos + 2);
            if (close < 0) return stack;
            pos = close + 1;
        }
        var message = Text(e, "exception.message").Replace("\r\n", "\n");
        if (normalized[pos..].StartsWith(": ", StringComparison.Ordinal))
        {
            pos += 2;
            if (!normalized[pos..].StartsWith(message, StringComparison.Ordinal)) return stack;
            pos += message.Length;
        }
        else if (message.Length > 0) return stack;
        if (pos < normalized.Length && normalized[pos] == '\n') pos++;
        return normalized[pos..];
    }

    /// <summary>
    /// True when the frame lies in this method: the same file, a line of its declaration, and the method's own name in the
    /// build. The name matters because a filter's lambda can stand on the same line as the handler's.
    /// </summary>
    public static bool IsIn(StackFrame frame, SourceLocation method) =>
        method is { Found: true } && frame.File == method.File
        && frame.Line >= method.DisplayStart && frame.Line <= method.DisplayEnd
        && (method.MethodName is not { Length: > 0 } name || Names(frame.Raw, name));

    // "Orders.Create(String sku)", "Orders.<Create>d__3.MoveNext()" and "<>c.<Create>b__0(…)" name Create; "Orders.CreateAll()" does not.
    private static bool Names(string raw, string name)
    {
        for (var at = raw.IndexOf(name, StringComparison.Ordinal); at >= 0; at = raw.IndexOf(name, at + 1, StringComparison.Ordinal))
        {
            var end = at + name.Length;
            if (at > 0 && raw[at - 1] is '.' or '<' && end < raw.Length && raw[end] is '(' or '[' or '>') return true;
        }
        return false;
    }

    [GeneratedRegex(@"(?<=\.)<(?!>)(.+)>d(?:__\d+)?(?:`\d+)?\.MoveNext$")]
    private static partial Regex StateMachine();

    [GeneratedRegex(@"<[^.]*>g__(\w+)\|\w+")]
    private static partial Regex LocalFunction();

    [GeneratedRegex(@"\.<>c(__DisplayClass\w+)?(?=\.)")]
    private static partial Regex ClosureType();

    [GeneratedRegex(@"\.<<Main>\$>b__\w+")]
    private static partial Regex TopLevelLambda();

    [GeneratedRegex(@"<([^<>.]+)>b__\w+")]
    private static partial Regex Lambda();

    /// <summary>
    /// "Shop.Orders.OrderService.CreateAsync(String sku)" → "OrderService.CreateAsync". Lambdas and local functions get the
    /// names that the app's own spans use: "OrderEndpoints.Map (lambda)", "Program.Greet".
    /// </summary>
    internal static string MethodName(string method)
    {
        // A parameter list follows the name directly; " (lambda)" is a part of the name.
        var parenthesis = method.IndexOf('(');
        var name = parenthesis > 0 && method[parenthesis - 1] != ' ' ? method[..parenthesis] : method;
        // What the compiler makes of async lambdas, local functions and lambdas: "<<<Main>$>b__0_2>d.MoveNext", "<<Main>$>g__Greet|0_0", "<>c.<Map>b__0".
        name = StateMachine().Replace(name, "$1");
        name = ClosureType().Replace(LocalFunction().Replace(name, "$1"), "");
        name = Lambda().Replace(TopLevelLambda().Replace(name, " (lambda)"), "$1 (lambda)");
        var constructor = name.EndsWith("..ctor", StringComparison.Ordinal) ? "..ctor" : "";
        var parts = name[..^constructor.Length].Split('.');
        var take = constructor.Length > 0 ? 1 : 2;
        return string.Join('.', parts[Math.Max(0, parts.Length - take)..]) + constructor;
    }
}

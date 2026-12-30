using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ClickToHandler.Collector.Analysis;
using ClickToHandler.Collector.Source;
using ClickToHandler.Collector.Store;

namespace ClickToHandler.Collector.Agents;

/// <param name="Locate">File and line of a method, or the reason why there is none.</param>
/// <param name="PathOf">A path an agent can open; null for a file outside every source root.</param>
/// <param name="Viewer">Address of the viewer, for what the text leaves out.</param>
/// <param name="Root">The folder that relative paths start at.</param>
internal sealed record TextContext(Func<CodeRef, SourceLocation> Locate, Func<string, string?> PathOf, DateTimeOffset Now, string Viewer, string? Root = null);

/// <summary>
/// A trace as short plain text for coding agents: the answer first, then the steps, then what was not recorded. States only
/// what <see cref="TraceAnalyzer"/> and <see cref="Explainer"/> state. Everything that comes from the app is data: it is
/// cleaned, cut, and (labels and messages) quoted.
/// </summary>
internal static partial class TraceText
{
    public const int MaxStepLines = 120;
    private const int MaxFrames = 5;
    private const int MaxFailures = 5;
    private const int MaxCauses = 3;
    private const int MaxGapsOfAKind = 5;
    private const int MaxIndent = 30;

    public static string List(IReadOnlyList<(TraceSummary Summary, IReadOnlyList<SpanRecord> Spans)> traces, TextContext context)
    {
        var lines = new List<string>(traces.Count);
        foreach (var (summary, spans) in traces)
            lines.Add(Headline(summary, spans, context)
                + (summary.HasError ? ", failed" : "")
                + (summary.Correlation == "heuristic" ? ", linked by timing" : "")
                + $", trace {summary.TraceId}");
        return string.Join('\n', lines);
    }

    /// <summary>What was asked for, e.g. "POST /api/orders". Also what the "contains" filter looks at, next to the label.</summary>
    public static string Subject(TraceSummary summary, IReadOnlyList<SpanRecord> spans)
    {
        if (summary.Method is not null && summary.Route is not null) return $"{summary.Method} {summary.Route}";
        if (First(spans, "server") is { } server) return RequestName(server);
        if (First(spans, "browser-request") is { } request) return RequestName(request);
        if (summary.Method is not null) return $"{summary.Method} (route not recorded)";
        SpanRecord? first = null;
        foreach (var span in spans)
            if (first is null || span.StartUnixNano < first.StartUnixNano) first = span;
        return $"Not a request: {first?.Name}";
    }

    public static bool Matches(TraceSummary summary, IReadOnlyList<SpanRecord> spans, string? contains) =>
        string.IsNullOrWhiteSpace(contains)
        || summary.Interaction?.Contains(contains, StringComparison.OrdinalIgnoreCase) == true
        || Subject(summary, spans).Contains(contains, StringComparison.OrdinalIgnoreCase)
        || spans.Any(s => TraceAnalyzer.KindOf(s) is "server" or "browser-request"
            && RequestName(s).Contains(contains, StringComparison.OrdinalIgnoreCase));

    public static string Trace(TraceView view, TextContext context, string? note = null)
    {
        var summary = view.Summary;
        var tree = new Tree(view, context);
        var text = new List<string>();
        if (note is not null) text.Add(note);
        text.Add(Headline(summary, tree.Spans, context));

        // The explainer's own wording for how the click and the request belong together.
        var interaction = tree.Nodes.Find(n => n.Kind == "interaction");
        var entry = Explainer.Explain(summary with { Interaction = Escape(Clean(summary.Interaction)) }, interaction is null ? [] : [interaction with { Children = [] }])[0];
        text.Add($"Trace {summary.TraceId}. {entry.Text}");
        if (tree.Count("browser-request") > 1)
            text.AddRange(view.Explanation.Where(l => l.Kind == "request").Take(MaxFailures).Select(l => "  " + Clean(l.Text)));

        text.Add("");
        AddFailures(text, tree);
        text.Add("");
        AddSteps(text, tree, view, context);
        AddNotRecorded(text, tree, view);
        text.Add("");
        text.Add($"{(context.Root is null ? "" : $"Paths are relative to {context.Root}. ")}The same trace in the viewer: {context.Viewer}");
        return string.Join('\n', text);
    }

    // ---- first line

    private static string Headline(TraceSummary summary, IReadOnlyList<SpanRecord> spans, TextContext context)
    {
        var line = new StringBuilder();
        if (summary.Interaction is not null) line.Append(Quote(summary.Interaction)).Append(" → ");
        line.Append(Clean(Subject(summary, spans)));
        var requests = spans.Count(s => TraceAnalyzer.KindOf(s) == "browser-request");
        var server = First(spans, "server");
        if (server is not null || requests > 0)
        {
            var status = summary.StatusCode ?? Status(server ?? First(spans, "browser-request")!);
            line.Append(" → ").Append(status is null ? "status not recorded" : status.Value.ToString(CultureInfo.InvariantCulture));
            if (server is null) line.Append(", no server step recorded");
            if (requests > 1) line.Append($", and {requests - 1} more request{(requests == 2 ? "" : "s")}");
        }
        return line.Append($", {Duration(summary.DurationMs)}, {Age(summary, context.Now)}").ToString();
    }

    private static string Age(TraceSummary summary, DateTimeOffset now)
    {
        var seconds = Math.Max(0, (now.ToUnixTimeMilliseconds() - (long)(summary.StartUnixNano / 1_000_000)) / 1000);
        return seconds < 120 ? $"{seconds} s ago" : seconds < 7200 ? $"{seconds / 60} min ago" : $"{seconds / 3600} h ago";
    }

    private static string Duration(double ms) =>
        ms >= 10_000 ? (ms / 1000).ToString("0.0", CultureInfo.InvariantCulture) + " s"
        : ms >= 10 ? ms.ToString("0", CultureInfo.InvariantCulture) + " ms"
        : ms.ToString("0.#", CultureInfo.InvariantCulture) + " ms";

    // ---- failures

    private readonly record struct Failure(int Index, int Place, SpanEventRecord? Exception);

    private static void AddFailures(List<string> text, Tree tree)
    {
        var failures = Failures(tree);
        if (failures.Count == 0)
        {
            text.Add("No recorded step failed.");
            return;
        }

        var previousGroup = (Place: -2, Failed: false);
        foreach (var (index, place, exception) in failures.Take(MaxFailures))
        {
            var group = (place, tree.Failed[index]);
            if (group != previousGroup || place < 0)
            {
                if (previousGroup.Place != -2) text.Add("");
                text.Add(FailureTitle(tree, index, place));
            }
            previousGroup = group;
            if (place >= 0 && index != place)
                text.Add(tree.Failed[index] ? $"  {tree.Labels[index]} failed" : $"  {tree.Labels[index]} recorded an exception");

            if (exception is not null)
            {
                text.Add($"  {TypeName(Text(exception, "exception.type"))}: {Quote(Text(exception, "exception.message"))}");
                AddCausesAndFrames(text, tree, index, KeyOf(exception));
            }
            else
            {
                var message = OwnMessage(tree.Nodes[index].Span);
                text.Add(message is null ? "  No exception was recorded." : $"  {Quote(message)}");
            }
            if (tree.Failed[index] && tree.FirstExecuted(index) is >= 0 and var handler && handler != place)
                text.Add($"  {tree.Labels[handler]}{tree.Place(handler)}, ran and did not fail.");
        }
        if (failures.Count > MaxFailures) text.Add($"  … {Count(failures.Count - MaxFailures)} more. The steps below show them.");
    }

    private static string FailureTitle(Tree tree, int index, int place)
    {
        var routing = place >= 0 && tree.Routing.TryGetValue(tree.Nodes[place].Span.SpanId, out var r) ? r : null;
        if (!tree.Failed[index])
        {
            var where = place < 0 ? tree.Labels[index] : tree.Labels[place] + tree.Place(place);
            return $"An exception was recorded in {where}. The step itself did not fail." + (routing is null ? "" : $" {routing}");
        }
        if (place < 0) return $"FAILED in {tree.Labels[index]}";
        var placeText = tree.Labels[place] + tree.Place(place);
        if (tree.Failed[place])
            return $"FAILED in {placeText}" + (routing is null ? "" : $". {routing}");
        return $"A step failed inside {placeText}. The {tree.Nodes[place].Kind} itself did not fail." + (routing is null ? "" : $" {routing}");
    }

    /// <summary>
    /// Every separate failure and recorded exception, causes before effects. An exception that travels up through several steps
    /// in the same service counts once, at the deepest step that recorded it; a failed step without an exception is left out
    /// only when one of its direct children failed and it has no message of its own.
    /// </summary>
    private static List<Failure> Failures(Tree tree)
    {
        var result = new List<Failure>();
        var known = new HashSet<string>?[tree.Nodes.Count];
        foreach (var index in tree.PostOrder())
        {
            var span = tree.Nodes[index].Span;
            var service = span.Service;
            var hasException = false;
            foreach (var exception in span.Events)
            {
                if (exception.Name != "exception") continue;
                hasException = true;
                var key = KeyOf(exception);
                if (!(known[index] ??= []).Add(key)) continue;
                for (var p = tree.Parents[index]; p >= 0 && tree.Nodes[p].Span.Service == service && (known[p] ??= []).Add(key); p = tree.Parents[p]) { }
                result.Add(new(index, tree.PlaceOf(index), exception));
            }
            if (hasException || !tree.Failed[index]) continue;
            if (tree.Children[index].Any(c => tree.Failed[c]) && OwnMessage(span) is null) continue;
            result.Add(new(index, tree.PlaceOf(index), null));
        }
        return result;
    }

    // "HTTP 500" or "500" repeats the status; anything else is a message from the app or its driver.
    private static string? OwnMessage(SpanRecord span)
    {
        var message = span.StatusMessage;
        if (string.IsNullOrEmpty(message) || message.StartsWith("HTTP ", StringComparison.Ordinal)) return null;
        if (Status(span) is { } code && message == code.ToString(CultureInfo.InvariantCulture)) return null;
        return message;
    }

    private static void AddCausesAndFrames(List<string> text, Tree tree, int index, string key)
    {
        // The driver's step may hold only the driver's own frames; the handler above it saw the same exception later.
        var service = tree.Nodes[index].Span.Service;
        List<string>? causes = null;
        for (var i = index; i >= 0 && tree.Nodes[i].Span.Service == service; i = tree.Parents[i])
        {
            if (tree.Nodes[i].Span.Events.LastOrDefault(e => e.Name == "exception" && KeyOf(e) == key) is not { } e) continue;
            var stack = StackBody(e);
            if (stack.Length == 0) continue;
            causes ??= Causes(stack);
            var frames = Frames(stack, tree.Context);
            if (frames.Count == 0) continue;
            text.AddRange(causes);
            text.AddRange(frames);
            return;
        }
        if (causes is not null) text.AddRange(causes);
    }

    /// <summary>Skips the leading "Type: message" header of the outer exception so a multi-line message cannot look like frames or causes.</summary>
    private static string StackBody(SpanEventRecord e)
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

    [GeneratedRegex(@"^\s*---> (?:\(Inner Exception #\d+\) )?(?<type>[^\s:(]+)(?: \([^)]*\))?(?:: (?<message>.*))?$")]
    private static partial Regex CauseLine();

    [GeneratedRegex(@"^\s+at (?<method>.+?) in (?<file>.+):line (?<line>\d+)\s*$")]
    private static partial Regex FrameLine();

    private static List<string> Causes(string stack)
    {
        var causes = new List<string>();
        foreach (var line in stack.Split('\n'))
        {
            if (causes.Count == MaxCauses) break;
            if (CauseLine().Match(line.TrimEnd('\r')) is { Success: true } m)
                causes.Add($"  caused by {TypeName(m.Groups["type"].Value)}: {Quote(m.Groups["message"].Value)}");
        }
        return causes;
    }

    /// <summary>
    /// The frames an agent can open, innermost first (the order .NET writes them in). An async method appears again for each
    /// place that passes the exception on; only its innermost line is kept.
    /// </summary>
    private static List<string> Frames(string stack, TextContext context)
    {
        var frames = new List<string>();
        string? previous = null;
        foreach (var line in stack.Split('\n'))
        {
            if (frames.Count == MaxFrames) break;
            if (FrameLine().Match(line.TrimEnd('\r')) is not { Success: true } m) continue;
            var method = m.Groups["method"].Value;
            if (method == previous || method.StartsWith("ClickToHandler.AspNetCore.", StringComparison.Ordinal)) continue;
            if (context.PathOf(m.Groups["file"].Value) is not { } path) continue;
            previous = method;
            frames.Add($"  at {Clean(MethodName(method))}, {Clean(path)}:{m.Groups["line"].Value}");
        }
        return frames;
    }

    // ---- steps

    private readonly record struct StepLine(int Depth, string Text, bool Keep, int Steps);

    private static void AddSteps(List<string> text, Tree tree, TraceView view, TextContext context)
    {
        var lines = new List<StepLine>();
        var notShown = 0;
        var stack = new Stack<(int Index, int Count, double TotalMs, int HiddenChildren, int Depth)>();
        PushRuns(tree.Roots, 0);
        while (stack.Count > 0)
        {
            var (index, count, totalMs, hiddenChildren, depth) = stack.Pop();
            var line = tree.Labels[index];
            if (count > 1)
            {
                line += $" ×{Count(count)}, {Duration(totalMs)} together";
                if (tree.Children[index].Count > 0) line += ", the first one in detail";
                notShown += hiddenChildren;
            }
            else if (tree.Nodes[index].Kind != "interaction")
            {
                line += $", {Duration(tree.Nodes[index].Span.DurationMs)}";
            }
            if (tree.Nodes[index].Kind == "server" && tree.Services > 1) line += $", service {Clean(tree.Nodes[index].Span.Service)}";
            if (tree.Failed[index]) line += ", failed";
            line += tree.StepPlace(index);
            lines.Add(new(depth, line, tree.HasFailure(index), count));
            PushRuns(tree.Children[index], depth + 1);
        }

        text.Add("Steps");
        notShown += EmitStepLines(text, lines);
        if (notShown > 0)
        {
            text.Add($"  … {Count(notShown)} more step{(notShown == 1 ? " is" : "s are")} not shown. All of them: {context.Viewer}");
            text.AddRange(view.Explanation.Where(l => l.Kind is "database" or "slowest").Select(l => "  " + Clean(l.Text)));
        }

        // Neighbours that are the same become one entry from the third on: either none has a failure, or all failed with no children.
        void PushRuns(List<int> siblings, int depth)
        {
            var end = siblings.Count;
            while (end > 0)
            {
                var start = end - 1;
                var last = siblings[start];
                if (!tree.HasFailure(last))
                    while (start > 0 && !tree.HasFailure(siblings[start - 1]) && tree.Same(siblings[start - 1], last)) start--;
                else if (tree.Failed[last] && tree.Children[last].Count == 0)
                    while (start > 0 && tree.Failed[siblings[start - 1]] && tree.Children[siblings[start - 1]].Count == 0 && tree.Same(siblings[start - 1], last)) start--;

                if (end - start >= 3)
                {
                    var total = 0.0;
                    var hiddenChildren = 0;
                    for (var i = start; i < end; i++)
                    {
                        total += tree.Nodes[siblings[i]].Span.DurationMs;
                        if (i > start) hiddenChildren += tree.Sizes[siblings[i]] - 1;
                    }
                    stack.Push((siblings[start], end - start, total, hiddenChildren, depth));
                }
                else
                {
                    for (var i = end - 1; i >= start; i--) stack.Push((siblings[i], 1, 0, 0, depth));
                }
                end = start;
            }
        }
    }

    private static int EmitStepLines(List<string> text, List<StepLine> lines)
    {
        var kept = lines.Count(l => l.Keep);
        var dropped = 0;
        if (kept <= MaxStepLines)
        {
            // Failed steps and the steps above them always stay; the rest fills up in order, so no step loses its parent.
            var free = MaxStepLines - kept;
            foreach (var line in lines)
            {
                if (line.Keep || free-- > 0) text.Add(Indent(line));
                else dropped += line.Steps;
            }
            return dropped;
        }

        // More lines have to stay than fit: the first and the last of them, with a mark between the two parts.
        var head = MaxStepLines / 2;
        var tailStart = kept - (MaxStepLines - head - 1);
        var seenKept = 0;
        foreach (var line in lines)
        {
            if (line.Keep && seenKept == head) text.Add("  …");
            if (line.Keep && (seenKept < head || seenKept >= tailStart)) text.Add(Indent(line));
            else dropped += line.Steps;
            if (line.Keep) seenKept++;
        }
        return dropped;

        static string Indent(StepLine line) => new string(' ', 2 + 2 * Math.Min(line.Depth, MaxIndent)) + line.Text;
    }

    // ---- what is missing

    private static void AddNotRecorded(List<string> text, Tree tree, TraceView view)
    {
        var lines = new List<string>();
        if (tree.Nodes.Any(n => n.Kind is "handler" or "action"))
            lines.Add("Methods that the handler called. Their database calls and exceptions are above.");
        if (view.Truncated) lines.Add("Some steps: this trace has more steps than the viewer keeps.");
        lines.AddRange(view.Explanation.Where(l => l.Kind == "sampling").Select(l => l.Text));

        // A gap's first sentence is about its step; the rest explains the kind of gap and is said once.
        var gaps = tree.Nodes.SelectMany((node, index) => node.Gaps.Select(gap => (index, node.Span.DurationMs, gap.Kind, Parts: Split(gap.Message))));
        foreach (var group in gaps.GroupBy(g => (g.Kind, g.Parts.Common)))
        {
            var members = group.OrderByDescending(g => g.DurationMs).ToList();
            lines.AddRange(members.Take(MaxGapsOfAKind).Select(g => $"{tree.Labels[g.index]}: {Clean(g.Parts.First)}"));
            if (members.Count > MaxGapsOfAKind) lines.Add($"… the same for {Count(members.Count - MaxGapsOfAKind)} more.");
            if (group.Key.Common.Length > 0) lines.Add(Clean(group.Key.Common));
        }

        if (lines.Count == 0) return;
        text.Add("");
        text.Add("Not recorded");
        text.AddRange(lines.Select(l => "  " + l));
    }

    private static (string First, string Common) Split(string message)
    {
        var end = message.IndexOf(". ", StringComparison.Ordinal);
        return end < 0 ? (message, "") : (message[..(end + 1)], message[(end + 2)..]);
    }

    // ---- names and text from the app

    /// <summary>
    /// One line of plain characters: line breaks, control characters and line separators become a space, invisible formatting
    /// characters (which can hide or reorder text) are dropped, and long text is cut.
    /// </summary>
    public static string Clean(string? text, int max = 300)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var clean = new StringBuilder(Math.Min(text.Length, max + 1));
        var length = 0;
        var gap = false;
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category == UnicodeCategory.Format) continue;
            if (category is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                gap = true;
                continue;
            }
            if (gap && length > 0)
            {
                clean.Append(' ');
                length++;
            }
            gap = false;
            if (length >= max) return clean.Append('…').ToString();
            clean.Append(rune.ToString());
            length++;
        }
        return clean.ToString();
    }

    // Backslashes and quotes inside the text must not look like its end.
    private static string Escape(string text) => text.Replace("\\", "\\\\").Replace("\"", "\\\"");
    private static string Quote(string? text) => $"\"{Escape(Clean(text))}\"";
    private static string Count(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
    private static string Text(SpanEventRecord e, string key) => e.Attributes.GetValueOrDefault(key) as string ?? "";
    private static string KeyOf(SpanEventRecord e) => $"{Text(e, "exception.type")}\0{Text(e, "exception.message")}";
    private static SpanRecord? First(IReadOnlyList<SpanRecord> spans, string kind) => spans.Where(s => TraceAnalyzer.KindOf(s) == kind).MinBy(s => s.StartUnixNano);
    private static long? Status(SpanRecord span) => span.Attributes.GetValueOrDefault("http.response.status_code") as long?;

    private static string RequestName(SpanRecord span) =>
        span.Attributes.GetValueOrDefault("http.request.method") is string method
            ? $"{method} {span.Attributes.GetValueOrDefault("http.route") ?? span.Attributes.GetValueOrDefault("url.path") ?? span.Attributes.GetValueOrDefault("url.full") ?? "(address not recorded)"}"
            : span.Name;

    private static string TypeName(string type) => type.Length == 0 ? "Exception" : Clean(type[(type.LastIndexOf('.') + 1)..]);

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
        // What the compiler makes of local functions and lambdas: "<<Main>$>g__Greet|0_0", "<>c.<Map>b__0".
        name = ClosureType().Replace(LocalFunction().Replace(name, "$1"), "");
        name = Lambda().Replace(TopLevelLambda().Replace(name, " (lambda)"), "$1 (lambda)");
        var constructor = name.EndsWith("..ctor", StringComparison.Ordinal) ? "..ctor" : "";
        var parts = name[..^constructor.Length].Split('.');
        var take = constructor.Length > 0 ? 1 : 2;
        return string.Join('.', parts[Math.Max(0, parts.Length - take)..]) + constructor;
    }

    /// <summary>The trace as flat arrays (pre-order), so that very deep traces need no recursion.</summary>
    private sealed class Tree
    {
        private readonly Dictionary<CodeRef, SourceLocation> _places = [];

        public TextContext Context { get; }
        public List<NodeView> Nodes { get; } = [];
        public List<int> Parents { get; } = [];
        public List<List<int>> Children { get; } = [];
        public List<int> Roots { get; } = [];
        public IReadOnlyList<SpanRecord> Spans { get; }
        public string[] Labels { get; }
        public bool[] Failed { get; }
        public bool[] FailedBelow { get; }
        public int[] Sizes { get; }
        public int Services { get; }
        /// <summary>The explainer's sentence for each step that was only routed to.</summary>
        public Dictionary<string, string> Routing { get; } = [];

        public Tree(TraceView view, TextContext context)
        {
            Context = context;
            var stack = new Stack<(NodeView Node, int Parent)>();
            for (var i = view.Roots.Count - 1; i >= 0; i--) stack.Push((view.Roots[i], -1));
            while (stack.Count > 0)
            {
                var (node, parent) = stack.Pop();
                var index = Nodes.Count;
                Nodes.Add(node);
                Parents.Add(parent);
                Children.Add([]);
                (parent < 0 ? Roots : Children[parent]).Add(index);
                for (var i = node.Children.Count - 1; i >= 0; i--) stack.Push((node.Children[i], index));
            }

            Spans = Nodes.ConvertAll(n => n.Span);
            Labels = [.. Nodes.Select(Label)];
            Failed = [.. Nodes.Select(n => TraceAnalyzer.IsFailed(n.Span))];
            FailedBelow = new bool[Nodes.Count];
            Sizes = new int[Nodes.Count];
            for (var i = Nodes.Count - 1; i >= 0; i--)
            {
                Sizes[i]++;
                if (Parents[i] is not (>= 0 and var parent)) continue;
                Sizes[parent] += Sizes[i];
                if (HasFailure(i)) FailedBelow[parent] = true;
            }
            Services = Nodes.Where(n => n.Kind == "server").Select(n => n.Span.Service).Distinct().Count();
            foreach (var line in view.Explanation)
                if (line.Kind == "routing") Routing[line.SpanIds[0]] = Clean(line.Text);
        }

        public bool HasFailure(int index) => Failed[index] || FailedBelow[index];
        public int Count(string kind) => Nodes.Count(n => n.Kind == kind);
        public bool Same(int a, int b) => Nodes[a].Kind == Nodes[b].Kind && Nodes[a].Span.Service == Nodes[b].Span.Service && Labels[a] == Labels[b] && Nodes[a].Code == Nodes[b].Code;

        /// <summary>The nearest step with a method, from this step upwards in the same service; -1 if there is none.</summary>
        public int PlaceOf(int index)
        {
            for (var i = index; i >= 0 && Nodes[i].Span.Service == Nodes[index].Span.Service; i = Parents[i])
                if (Nodes[i].Code is not null) return i;
            return -1;
        }

        /// <summary>The first step below this one in the same service whose method is recorded as executed; -1 if there is none.</summary>
        public int FirstExecuted(int index)
        {
            var service = Nodes[index].Span.Service;
            for (var i = index + 1; i < index + Sizes[index]; i++)
                if (Nodes[i].Span.Service == service && Nodes[i].Code?.Evidence == "executed" && !HasFailure(i)) return i;
            return -1;
        }

        /// <summary>Children before their parent, siblings in start order.</summary>
        public IEnumerable<int> PostOrder()
        {
            var order = new List<int>(Nodes.Count);
            var stack = new Stack<int>(Roots);
            while (stack.TryPop(out var index))
            {
                order.Add(index);
                foreach (var child in Children[index]) stack.Push(child);
            }
            order.Reverse();
            return order;
        }

        /// <summary>", file:line" of the step's method, or why there is none.</summary>
        public string Place(int index)
        {
            if (Nodes[index].Code is not { } code) return "";
            if (!_places.TryGetValue(code, out var location))
                _places[code] = location = Context.Locate(code);
            return location is { Found: true, File: { } file }
                ? $", {Clean(Context.PathOf(file) ?? file)}:{location.NavigationLine}"
                : $", no file and line ({Clean(location.Reason)})";
        }

        public string StepPlace(int index) =>
            Nodes[index].Code?.Evidence == "executed" ? Place(index)
            : Routing.TryGetValue(Nodes[index].Span.SpanId, out var routing) ? $"{Place(index)}. {routing}"
            : "";

        private static string Label(NodeView node)
        {
            var span = node.Span;
            return node.Kind switch
            {
                "interaction" => $"click {Quote(span.Attributes.GetValueOrDefault("click_to_handler.interaction.name") as string)}",
                "browser-request" => "request " + Clean(RequestName(span)) + Answer(span),
                "server" => "server " + Clean(RequestName(span)) + Answer(span),
                "http-client" => "outgoing " + Clean(RequestName(span)) + Answer(span),
                "endpoint" => "endpoint " + Clean(Without(Without(span.Name, "endpoint "), "HTTP: ")),
                "handler" or "action" => $"{node.Kind} " + Clean(node.Code is { Function.Length: > 0 } code ? MethodName(code.Function) : Without(span.Name, node.Kind + " ")),
                "database" => "database " + Clean(span.Name),
                _ => "step " + Clean(span.Name),
            };
        }

        private static string Answer(SpanRecord span) => Status(span) is { } status ? $" → {status}" : "";
        private static string Without(string text, string start) => text.StartsWith(start, StringComparison.Ordinal) ? text[start.Length..] : text;
    }
}

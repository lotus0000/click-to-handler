using System.Text.Json.Serialization;
using ClickToHandler.Collector.Store;

namespace ClickToHandler.Collector.Analysis;

/// <param name="Evidence">"executed" (a step of that method was recorded), "stack" (the route points to it and a recorded stack
/// trace names it) or "routing" (only the route points to it).</param>
/// <param name="Place">"Program.cs:30" for an inline endpoint, whose function name says nothing; otherwise null.</param>
public sealed record CodeRef(string Assembly, string Mvid, long Token, string Function, string Evidence, string? Place = null);

/// <param name="Thrown">True when no other frame lies between this one and the throw.</param>
/// <param name="InMethod">True when the frame lies in the method of its step.</param>
public sealed record FrameView(string Function, string Path, int Line, bool Thrown, bool InMethod);

/// <summary>The app's own frames of one recorded exception, innermost first.</summary>
public sealed record ExceptionView(IReadOnlyList<FrameView> Frames);

public sealed record Gap(string Kind, string Message, double? Ms = null);

public sealed record NodeView(
    SpanRecord Span, string Kind, string Evidence, string? Correlation, CodeRef? Code,
    IReadOnlyList<Gap> Gaps, IReadOnlyList<NodeView> Children)
{
    /// <summary>One entry for each "exception" event of the span, in the same order.</summary>
    public IReadOnlyList<ExceptionView> Exceptions { get; init; } = [];
}

/// <summary>A request from the page to another origin on this computer: its server steps are in a trace of their own.</summary>
public sealed record OtherOriginRequest(string Origin, string? Method, string? Path, long? StatusCode);

public sealed record TraceSummary(
    string TraceId,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] ulong StartUnixNano,
    double DurationMs, string? Interaction, string? Correlation, string? Method, string? Route, long? StatusCode,
    bool HasError, int SpanCount, string Sampling, OtherOriginRequest? OtherOrigin = null);

public sealed record ExplainLine(string Kind, string Text, IReadOnlyList<string> SpanIds);

public sealed record TraceView(TraceSummary Summary, IReadOnlyList<NodeView> Roots, bool Truncated, IReadOnlyList<ExplainLine> Explanation);

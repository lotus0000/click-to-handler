using System.Diagnostics;

namespace ClickToHandler.AspNetCore.Tracing;

/// <summary>
/// An endpoint, action, handler or database command that ran inside an exported request. Not an <see cref="Activity"/>, so that nothing
/// else in the process can see it: the app's own tracing, its logs and the calls it makes stay as they are.
/// </summary>
internal sealed class Step : IDisposable
{
    public const string ComponentScope = "ClickToHandler.Components";

    private static readonly AsyncLocal<Step?> CurrentStep = new();

    private readonly Action<Step> _finished;
    private readonly Step? _previous;
    private readonly List<KeyValuePair<string, object>> _tags = new(6);

    private Step(string name, string scope, bool isLeaf, Activity owner, Action<Step> finished)
    {
        IsLeaf = isLeaf;
        _finished = finished;
        _previous = CurrentStep.Value;
        Name = name;
        Scope = scope;
        Owner = owner;
        ParentSpanId = SpanParents.Of(owner, _previous);
        StartTimeUtc = DateTime.UtcNow;
    }

    public static Step? Current => CurrentStep.Value;

    public string Name { get; }
    public string Scope { get; }
    /// <summary>A call to a database. It never becomes the current step, because it can end in another async context than it started in.</summary>
    public bool IsLeaf { get; }
    /// <summary>The nearest exported activity when the step started.</summary>
    public Activity Owner { get; }
    public ActivityTraceId TraceId => Owner.TraceId;
    public ActivitySpanId SpanId { get; } = ActivitySpanId.CreateRandom();
    public ActivitySpanId ParentSpanId { get; }
    public DateTime StartTimeUtc { get; }
    public DateTime EndTimeUtc { get; private set; }
    public IReadOnlyList<KeyValuePair<string, object>> Tags => _tags;
    public StepException? Exception { get; private set; }

    /// <summary>Null outside a request that click-to-handler exports.</summary>
    public static Step? Start(string name, Action<Step> finished)
    {
        var step = Create(name, ComponentScope, isLeaf: false, finished);
        if (step is not null) CurrentStep.Value = step;
        return step;
    }

    /// <summary>The same for a call to a database. <paramref name="scope"/> names who reported it.</summary>
    public static Step? StartLeaf(string name, string scope, Action<Step> finished) => Create(name, scope, isLeaf: true, finished);

    private static Step? Create(string name, string scope, bool isLeaf, Action<Step> finished) =>
        SpanParents.NearestExported(Activity.Current) is { } owner ? new Step(name, scope, isLeaf, owner, finished) : null;

    public void SetTag(string key, object value) => _tags.Add(new(key, value));

    public void Fail(Exception exception)
    {
        try { Exception = new(exception.GetType().ToString(), exception.Message, exception.ToString(), DateTime.UtcNow); }
        catch (Exception) { Exception = new(exception.GetType().ToString(), "", "", DateTime.UtcNow); } // its Message or ToString() throws
    }

    public void Dispose()
    {
        EndTimeUtc = DateTime.UtcNow;
        if (!IsLeaf) CurrentStep.Value = _previous;
        _finished(this);
    }
}

internal sealed record StepException(string Type, string Message, string StackTrace, DateTime TimeUtc);

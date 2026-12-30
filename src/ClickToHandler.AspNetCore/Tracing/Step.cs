using System.Diagnostics;

namespace ClickToHandler.AspNetCore.Tracing;

/// <summary>
/// An endpoint, action or handler that ran inside an exported request. Not an <see cref="Activity"/>, so that nothing
/// else in the process can see it: the app's own tracing, its logs and the calls it makes stay as they are.
/// </summary>
internal sealed class Step : IDisposable
{
    public const string Scope = "ClickToHandler.Components";

    private static readonly AsyncLocal<Step?> CurrentStep = new();

    private readonly Action<Step> _finished;
    private readonly Step? _previous;
    private readonly List<KeyValuePair<string, object>> _tags = new(6);

    private Step(string name, Activity owner, Action<Step> finished)
    {
        _finished = finished;
        _previous = CurrentStep.Value;
        Name = name;
        Owner = owner;
        ParentSpanId = SpanParents.Of(owner, _previous);
        StartTimeUtc = DateTime.UtcNow;
    }

    public static Step? Current => CurrentStep.Value;

    public string Name { get; }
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
        if (SpanParents.NearestExported(Activity.Current) is not { } owner) return null;
        var step = new Step(name, owner, finished);
        CurrentStep.Value = step;
        return step;
    }

    public void SetTag(string key, object value) => _tags.Add(new(key, value));

    public void Fail(Exception exception)
    {
        try { Exception = new(exception.GetType().ToString(), exception.Message, exception.ToString(), DateTime.UtcNow); }
        catch (Exception) { Exception = new(exception.GetType().ToString(), "", "", DateTime.UtcNow); } // its Message or ToString() throws
    }

    public void Dispose()
    {
        EndTimeUtc = DateTime.UtcNow;
        CurrentStep.Value = _previous;
        _finished(this);
    }
}

internal sealed record StepException(string Type, string Message, string StackTrace, DateTime TimeUtc);

using System.Diagnostics;
using ClickToHandler.Collector.Analysis;
using ClickToHandler.Collector.Store;

namespace ClickToHandler.Collector.Agents;

/// <summary>
/// Knows when spans arrived, so that an answer can wait until a trace is complete. The store builds a new summary object
/// whenever a trace changes, so comparing references tells whether an arrival belonged to a trace.
/// </summary>
internal sealed class Arrivals(TraceStore store)
{
    private static readonly TimeSpan QuietTime = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(5);
    private long _last = Stopwatch.GetTimestamp() - 10 * Stopwatch.Frequency;
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes with the next arrival. Take it before reading the store, so that nothing is missed in between.</summary>
    public Task Next => Volatile.Read(ref _next).Task;

    public void Stamp()
    {
        Volatile.Write(ref _last, Stopwatch.GetTimestamp());
        Interlocked.Exchange(ref _next, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    /// <summary>Waits until nothing has arrived for the trace for one second, five seconds at most.</summary>
    public async Task QuietAsync(string traceId, CancellationToken cancel)
    {
        var started = Stopwatch.GetTimestamp();
        var next = Next;
        var seen = SummaryOf(traceId);
        // The last arrival may belong to another trace: then this waits up to a second too long, never too short.
        var changed = Volatile.Read(ref _last);
        while (true)
        {
            var quiet = QuietTime - Stopwatch.GetElapsedTime(changed);
            var rest = LongestWait - Stopwatch.GetElapsedTime(started);
            if (quiet <= TimeSpan.Zero || rest <= TimeSpan.Zero) return;
            await WaitAsync(next, quiet < rest ? quiet : rest, cancel);
            next = Next;
            if (SummaryOf(traceId) is var now && !ReferenceEquals(now, seen)) (seen, changed) = (now, Stopwatch.GetTimestamp());
        }
    }

    /// <summary>Returns when the task completes or the time is over; throws only when cancelled.</summary>
    public static async Task WaitAsync(Task task, TimeSpan time, CancellationToken cancel)
    {
        try { await task.WaitAsync(time < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : time, cancel); }
        catch (TimeoutException) { }
    }

    private TraceSummary? SummaryOf(string traceId) => store.GetSummaries([traceId]).FirstOrDefault();
}

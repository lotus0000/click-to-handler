using System.Diagnostics;
using System.Runtime.CompilerServices;
using ClickToHandler.AspNetCore.Export;

namespace ClickToHandler.AspNetCore.Tracing;

/// <summary>
/// Decides which exported span is the parent of another. Activities know nothing of our steps, and between two exported
/// activities there can be one of the app that we never export.
/// </summary>
internal sealed class SpanParents
{
    public const string NpgsqlSource = "Npgsql";

    private static readonly string[] Sources = [SpanSerializer.AspNetCoreSource, NpgsqlSource, "System.Net.Http"];

    // Beside the activity, like HttpFactsStore: other tracing in the app sees the activity too.
    private readonly ConditionalWeakTable<Activity, object> _parents = new();

    public static bool IsObserved(ActivitySource source) => Sources.Contains(source.Name);

    public static bool IsExported(Activity activity) => activity.IsAllDataRequested && IsObserved(activity.Source);

    public static Activity? NearestExported(Activity? activity)
    {
        while (activity is not null && !IsExported(activity)) activity = activity.Parent;
        return activity;
    }

    /// <summary>The parent of an exported activity that starts while <paramref name="current"/> is the current step.</summary>
    public static ActivitySpanId Of(Activity activity, Activity? exportedAncestor, Step? current)
    {
        if (activity.Kind == ActivityKind.Server) return activity.ParentSpanId;
        if (current is not null && current.TraceId == activity.TraceId && (exportedAncestor is null || exportedAncestor == current.Owner))
            return current.SpanId;
        return exportedAncestor?.SpanId ?? activity.ParentSpanId;
    }

    /// <summary>The parent of a step that starts below <paramref name="owner"/> while <paramref name="current"/> is the current step.</summary>
    public static ActivitySpanId Of(Activity owner, Step? current) =>
        current is not null && current.Owner == owner ? current.SpanId : owner.SpanId;

    /// <summary>Call it where the activity starts: only there the current step is the one that started it.</summary>
    public void Note(Activity activity)
    {
        var parent = Of(activity, NearestExported(activity.Parent), Step.Current);
        if (parent != activity.ParentSpanId) _parents.AddOrUpdate(activity, parent);
    }

    public ActivitySpanId Get(Activity activity) =>
        _parents.TryGetValue(activity, out var parent) ? (ActivitySpanId)parent : activity.ParentSpanId;
}

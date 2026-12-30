using ClickToHandler.Collector.Analysis;
using ClickToHandler.Collector.Store;

namespace ClickToHandler.Collector.Source;

/// <summary>Finds the source of what a trace recorded: the method of a step, and the frames of its exceptions.</summary>
internal sealed class SourceLookup(PdbSourceMap map, TraceStore store)
{
    private static readonly string[] SourceExtensions = [".cs", ".razor", ".cshtml", ".vb", ".fs"];

    public SourceLocation Locate(CodeRef code)
    {
        try { return map.Resolve(code.Assembly, Guid.TryParse(code.Mvid, out var mvid) ? mvid : Guid.Empty, unchecked((int)code.Token)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
        {
            return SourceLocation.Refused("The source could not be read; a build may be running.");
        }
    }

    /// <summary>The path relative to its source root; null for a file outside every root.</summary>
    public string? PathOf(string file) => map.TryResolve(file, out _, out var relative) ? relative : null;

    /// <summary>
    /// The file of a recorded stack frame. A caller names only the frame (by the numbers that the trace view gives it);
    /// the path comes from the record and has to pass the same checks as the source of a method.
    /// </summary>
    public (SourceLocation Location, string? Text) Frame(string traceId, string spanId, int exception, int frame)
    {
        if (exception < 0 || frame is < 0 or >= StackFrames.MaxShown || !store.TryGet(traceId, out var spans, out _)
            || spans.FirstOrDefault(s => s.SpanId == spanId) is not { } span
            || span.Events.Where(e => e.Name == "exception").ElementAtOrDefault(exception) is not { } recorded
            || StackFrames.Own(recorded, PathOf).ElementAtOrDefault(frame) is not { } found)
            return Refuse("This stack frame is not recorded, or its file is outside the configured source roots.");

        if (!map.TryResolve(found.File, out var real, out var relative)) return Refuse("The source file is outside the configured source roots.");
        if (!IsSource(found.File) || !IsSource(real)) return Refuse("This is not a source file, so it is not shown.");
        if (!File.Exists(real)) return Refuse($"The source file no longer exists: {relative}");

        byte[] bytes;
        DateTime written;
        try
        {
            written = File.GetLastWriteTimeUtc(real);
            bytes = File.ReadAllBytes(real);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Refuse("The source file could not be read.");
        }

        // The build knows the file's checksum. When no recorded step is from the same assembly, the time of the change has to do.
        bool? asBuilt = null;
        foreach (var assembly in spans.Select(s => TraceAnalyzer.CodeOf(s)?.Assembly).OfType<string>().Distinct())
            if ((asBuilt = map.IsAsBuilt(assembly, found.File, bytes)) is not null) break;
        var changed = asBuilt is { } same ? !same : written > DateTime.UnixEpoch.AddTicks((long)(recorded.TimeUnixNano / 100));
        using var reader = new StreamReader(new MemoryStream(bytes));
        var text = reader.ReadToEnd();
        if (changed || found.Line > text.Count(c => c == '\n') + 1)
            return Refuse("The source file changed after the build, so line numbers may be wrong. Rebuild and repeat the request.");
        return (new(true, null, found.File, relative, found.Line, found.Line, found.Line, [], "frame", false, "stack trace"), text);
    }

    private static bool IsSource(string path) => SourceExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static (SourceLocation, string?) Refuse(string reason) => (SourceLocation.Refused(reason), null);
}

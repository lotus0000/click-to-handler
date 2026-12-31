using System.Globalization;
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

        var build = CheckBuild(spans, span, found.File, bytes, written, DateTime.UnixEpoch.AddTicks((long)(recorded.TimeUnixNano / 100)));
        if (build == BuildState.Rebuilt) return (SourceLocation.FromOlderBuild, null);
        using var reader = new StreamReader(new MemoryStream(bytes));
        var text = reader.ReadToEnd();
        if (build == BuildState.Edited || found.Line > text.Count(c => c == '\n') + 1)
            return Refuse("The source file changed after the build, so line numbers may be wrong. Rebuild and repeat the request.");
        // The path that was checked, not the recorded one: for the system ".." behind a link leads somewhere else.
        return (new(true, null, Path.GetFullPath(found.File), relative, found.Line, found.Line, found.Line, [], "frame", false, "stack trace"), text);
    }

    private enum BuildState { Same, Edited, Rebuilt }

    /// <summary>
    /// Whether the file is still what the app that threw was built from. The build knows the file's checksum: the assemblies
    /// that the trace names, and the ones beside them (the app's class libraries). Only when none knows the file do the times
    /// decide.
    /// </summary>
    private BuildState CheckBuild(IReadOnlyList<SpanRecord> spans, SpanRecord thrower, string file, byte[] bytes, DateTime written, DateTime thrown)
    {
        // An app keeps what it loaded, so nothing that is newer than its start can be what it ran.
        var loaded = StartOf(thrower) ?? thrown;
        // The app that threw comes first: another app in the trace can have its own copy of a shared library.
        var named = spans.OrderBy(s => s.Service != thrower.Service).Prepend(thrower).SelectMany(AssembliesOf)
            .Where(a => Path.IsPathFullyQualified(a.Path) && map.IsAllowed(a.Path)).DistinctBy(a => a.Path);
        foreach (var folder in named.GroupBy(a => Path.GetDirectoryName(a.Path)!))
        {
            foreach (var (assembly, recorded) in folder)
                if (map.BuildOf(assembly, file, bytes) is { } build)
                    return !Guid.TryParse(recorded, out var mvid) || build.Mvid != mvid ? BuildState.Rebuilt : build.Same ? BuildState.Same : BuildState.Edited;

            // The trace has no identity of these, so another build shows only in the time.
            foreach (var (assembly, builtAt) in Beside(folder.Key, [.. folder.Select(a => a.Path)]))
                if (map.BuildOf(assembly, file, bytes) is { } build)
                    return builtAt > loaded ? BuildState.Rebuilt : build.Same ? BuildState.Same : BuildState.Edited;
        }
        return written > loaded ? BuildState.Edited : BuildState.Same;
    }

    /// <summary>The assembly of the step's method, and the one of the app itself, which is there even when no step is.</summary>
    private static IEnumerable<(string Path, string? Mvid)> AssembliesOf(SpanRecord span)
    {
        if (TraceAnalyzer.CodeOf(span) is { } code) yield return (code.Assembly, code.Mvid);
        if (span.Resource.GetValueOrDefault("click_to_handler.app.assembly_path") is string app)
            yield return (app, span.Resource.GetValueOrDefault("click_to_handler.app.mvid") as string);
    }

    /// <summary>Null when something else than our package recorded the span.</summary>
    private static DateTime? StartOf(SpanRecord span) =>
        DateTime.TryParse(span.Resource.GetValueOrDefault("click_to_handler.app.started") as string, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var started) ? started : null;

    /// <summary>The other assemblies of the folder that have a PDB, the newest first: a renamed project leaves its old one behind.</summary>
    private List<(string Path, DateTime BuiltAt)> Beside(string folder, HashSet<string> named)
    {
        try
        {
            return [.. Directory.EnumerateFiles(folder, "*.dll")
                .Where(dll => !named.Contains(dll) && File.Exists(Path.ChangeExtension(dll, ".pdb")) && map.IsAllowed(dll))
                .Select(dll => (dll, File.GetLastWriteTimeUtc(dll)))
                .OrderByDescending(dll => dll.Item2)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private static bool IsSource(string path) => SourceExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static (SourceLocation, string?) Refuse(string reason) => (SourceLocation.Refused(reason), null);
}

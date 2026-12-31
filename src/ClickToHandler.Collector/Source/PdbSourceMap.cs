using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace ClickToHandler.Collector.Source;

public sealed record SourceLocation(
    bool Found, string? Reason, string? File, string? RelativePath, int DisplayStart, int DisplayEnd, int NavigationLine,
    IReadOnlyList<int> ExecutableLines, string? Kind, bool StateMachine, string? Mapping)
{
    /// <summary>The method's name in the assembly, such as "CreateOrder" or "&lt;&lt;Main&gt;$&gt;b__0_2".</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? MethodName { get; init; }

    public static SourceLocation Refused(string reason) => new(false, reason, null, null, 0, 0, 0, [], null, false, null);

    /// <summary>For an old trace, and for an app that was not restarted after a build.</summary>
    internal static readonly SourceLocation FromOlderBuild = Refused(
        "This comes from an older build than the one on disk, so line numbers may be wrong. Restart the app if it still runs that build, and repeat the request.");
}

/// <summary>
/// Maps a runtime method identity (assembly path + MVID + metadata token) to source through the assembly's Portable PDB.
/// Roslyn only widens the PDB location to the enclosing declaration. Refuses, with a reason, whenever the assembly, the
/// PDB or the file does not match: it never guesses.
/// </summary>
public sealed class PdbSourceMap(IReadOnlyList<string> roots) : IDisposable
{
    private const int MaxCachedSyntaxTrees = 64;
    private static readonly Guid Sha256 = new("8829d00f-11b8-4213-878b-770e8597ac16");
    private static readonly Guid Sha1 = new("ff1816ec-aa5e-4d10-87f7-6f4963833460");
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly Dictionary<string, (DateTime WrittenAt, Loaded? Value)> _cache = new();
    private readonly Dictionary<string, ParsedSource> _syntaxCache = new(StringComparer.Ordinal);
    private readonly Queue<string> _syntaxOrder = new();
    private readonly Lock _lock = new();
    private readonly string[] _roots = roots.Select(r => RealPath(r).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).ToArray();

    private sealed record ParsedSource(SourceText Text, SyntaxNode Root, string DisplayText);

    private sealed record Loaded(Guid Mvid, int MethodCount, PEReader Pe, MetadataReaderProvider Pdb, Dictionary<int, MethodDefinitionHandle> MoveNextByKickoff) : IDisposable
    {
        public void Dispose()
        {
            Pdb.Dispose();
            Pe.Dispose();
        }
    }

    public bool IsAllowed(string path) => TryMatchRoot(path, out _, out _);

    /// <summary>The path with links resolved, and the same path relative to its source root; false outside every root.</summary>
    internal bool TryResolve(string path, out string realPath, out string relativePath)
    {
        relativePath = "";
        if (!Path.IsPathFullyQualified(path) || !TryMatchRoot(path, out realPath, out var root))
        {
            realPath = "";
            return false;
        }
        relativePath = Path.GetRelativePath(root, realPath).Replace('\\', '/');
        return true;
    }

    private bool TryMatchRoot(string path, out string realPath, out string matchedRoot)
    {
        try { realPath = RealPath(path); }
        catch (Exception)
        {
            realPath = "";
            matchedRoot = "";
            return false;
        }
        foreach (var root in _roots)
        {
            if (realPath.StartsWith(root, PathComparison))
            {
                matchedRoot = root;
                return true;
            }
        }
        matchedRoot = "";
        return false;
    }

    /// <summary>
    /// The path with every symbolic link resolved, component by component (like realpath): a link anywhere in the path,
    /// not only the last part, is followed. Components that do not exist are kept as written.
    /// </summary>
    internal static string RealPath(string path, int depth = 0)
    {
        if (depth > 40) throw new IOException("Too many levels of symbolic links.");
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            if (info.Exists && info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                next = RealPath(target.FullName, depth + 1);
            current = next;
        }
        return current;
    }

    public SourceLocation Resolve(string assemblyPath, Guid mvid, int token) =>
        ResolveCore(assemblyPath, mvid, token, includeText: false).Location;

    /// <summary>Resolves the method location and returns the exact verified file text read during checksum validation.</summary>
    public (SourceLocation Location, string? Text) ResolveWithText(string assemblyPath, Guid mvid, int token) =>
        ResolveCore(assemblyPath, mvid, token, includeText: true);

    private (SourceLocation Location, string? Text) ResolveCore(string assemblyPath, Guid mvid, int token, bool includeText)
    {
        if (!IsAllowed(assemblyPath)) return (SourceLocation.Refused("The assembly is outside the configured source roots."), null);
        if (!System.IO.File.Exists(assemblyPath)) return (SourceLocation.Refused("The assembly file no longer exists."), null);
        var loaded = Load(assemblyPath);
        if (loaded is null) return (SourceLocation.Refused("No Portable PDB matches this assembly (none found, or its PDB id differs)."), null);
        if (loaded.Mvid != mvid) return (SourceLocation.FromOlderBuild, null);
        if (MetadataTokens.EntityHandle(token) is not { Kind: HandleKind.MethodDefinition } entity)
            return (SourceLocation.Refused("The token is not a method definition."), null);
        var method = (MethodDefinitionHandle)entity;
        if (MetadataTokens.GetRowNumber(method) > loaded.MethodCount)
            return (SourceLocation.Refused("The token is out of range for this assembly."), null);

        var pdb = loaded.Pdb.GetMetadataReader();
        var points = Visible(pdb.GetMethodDebugInformation(method));
        var stateMachine = false;
        if (points.Count == 0 && loaded.MoveNextByKickoff.TryGetValue(MetadataTokens.GetRowNumber(method), out var moveNext))
        {
            points = Visible(pdb.GetMethodDebugInformation(moveNext));
            stateMachine = true;
        }
        if (points.Count == 0)
            return (SourceLocation.Refused("The PDB has no sequence points for this method (compiler-generated, abstract or extern)."), null);

        var firstDocument = points[0].Document;
        for (var i = 1; i < points.Count; i++)
        {
            if (points[i].Document != firstDocument)
                return (SourceLocation.Refused("The method's code spans several documents; refusing to pick one."), null);
        }

        var document = pdb.GetDocument(firstDocument);
        var file = pdb.GetString(document.Name);
        if (!TryMatchRoot(file, out var realFile, out var matchedRoot))
            return (SourceLocation.Refused("The source file is outside the configured source roots."), null);
        if (!System.IO.File.Exists(file))
            return (SourceLocation.Refused(file.Replace('\\', '/').Contains("/obj/")
                ? "This code was produced by a source generator; it has no file on disk."
                : $"The source file from the PDB no longer exists: {file}"), null);

        var bytes = System.IO.File.ReadAllBytes(file);
        var actual = Checksum(pdb.GetGuid(document.HashAlgorithm), bytes);
        if (actual is null) return (SourceLocation.Refused("Unknown checksum algorithm in the PDB; the file cannot be verified."), null);
        if (!actual.AsSpan().SequenceEqual(pdb.GetBlobBytes(document.Hash)))
            return (SourceLocation.Refused("The source file changed after the build, so line numbers may be wrong. Rebuild to refresh."), null);

        var executable = points.Select(p => p.StartLine).Distinct().Order().ToList();
        var relative = Path.GetRelativePath(matchedRoot, realFile).Replace('\\', '/');
        var parsed = GetOrParse(Convert.ToHexString(actual), bytes);
        var declaration = Enclosing(parsed, points);
        var location = declaration is { } d
            ? new SourceLocation(true, null, file, relative, d.Start, d.End, d.Start, executable, d.Kind, stateMachine, "pdb + roslyn")
            : new SourceLocation(true, null, file, relative, executable[0], executable[^1], executable[0], executable, "method", stateMachine, "pdb only");
        var metadata = loaded.Pe.GetMetadataReader();
        location = location with { MethodName = metadata.GetString(metadata.GetMethodDefinition(method).Name) };
        return (location, includeText ? parsed.DisplayText : null);
    }

    /// <summary>The assembly's identity, and whether these are the bytes it was built from; null when its PDB does not know the file.</summary>
    internal (Guid Mvid, bool Same)? BuildOf(string assemblyPath, string file, byte[] bytes)
    {
        if (!IsAllowed(assemblyPath) || !System.IO.File.Exists(assemblyPath)) return null;
        try
        {
            if (Load(assemblyPath) is not { } loaded) return null;
            var pdb = loaded.Pdb.GetMetadataReader();
            foreach (var handle in pdb.Documents)
            {
                var document = pdb.GetDocument(handle);
                if (pdb.GetString(document.Name) != file) continue;
                return Checksum(pdb.GetGuid(document.HashAlgorithm), bytes) is { } actual
                    ? (loaded.Mvid, actual.AsSpan().SequenceEqual(pdb.GetBlobBytes(document.Hash))) : null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException) { }
        return null;
    }

    private static byte[]? Checksum(Guid algorithm, byte[] bytes) =>
        algorithm == Sha256 ? SHA256.HashData(bytes) : algorithm == Sha1 ? SHA1.HashData(bytes) : null;

    private ParsedSource GetOrParse(string hashKey, byte[] bytes)
    {
        lock (_lock)
        {
            if (_syntaxCache.TryGetValue(hashKey, out var cached)) return cached;
        }
        var text = SourceText.From(bytes, bytes.Length, System.Text.Encoding.UTF8);
        var root = CSharpSyntaxTree.ParseText(text).GetRoot();
        var parsed = new ParsedSource(text, root, text.ToString());
        lock (_lock)
        {
            if (_syntaxCache.TryGetValue(hashKey, out var existing)) return existing;
            while (_syntaxCache.Count >= MaxCachedSyntaxTrees && _syntaxOrder.TryDequeue(out var oldest))
                _syntaxCache.Remove(oldest);
            _syntaxCache[hashKey] = parsed;
            _syntaxOrder.Enqueue(hashKey);
        }
        return parsed;
    }

    private Loaded? Load(string path)
    {
        var writtenAt = System.IO.File.GetLastWriteTimeUtc(path);
        lock (_lock)
        {
            if (_cache.TryGetValue(path, out var cached) && cached.WrittenAt == writtenAt) return cached.Value;
            // The replaced entry is not disposed: a lookup on another thread may still be reading it. It holds no file
            // handle (everything is read into memory), so the garbage collector frees it.
            var loaded = Open(path);
            _cache[path] = (writtenAt, loaded);
            return loaded;
        }
    }

    private static Loaded? Open(string path)
    {
        // Read into memory: no file stays open or mapped, so rebuilding the app (which rewrites these files) never
        // fails or races with a lookup.
        PEReader pe;
        try { pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(System.IO.File.ReadAllBytes(path))); }
        catch (IOException) { return null; }
        try
        {
            if (!pe.TryOpenAssociatedPortablePdb(path, p => System.IO.File.Exists(p) ? new MemoryStream(System.IO.File.ReadAllBytes(p)) : null, out var provider, out _) || provider is null)
            {
                pe.Dispose();
                return null;
            }
            var md = pe.GetMetadataReader();
            var pdb = provider.GetMetadataReader();
            var moveNext = new Dictionary<int, MethodDefinitionHandle>();
            foreach (var handle in pdb.MethodDebugInformation)
            {
                var kickoff = pdb.GetMethodDebugInformation(handle).GetStateMachineKickoffMethod();
                if (!kickoff.IsNil) moveNext[MetadataTokens.GetRowNumber(kickoff)] = handle.ToDefinitionHandle();
            }
            return new Loaded(md.GetGuid(md.GetModuleDefinition().Mvid), md.MethodDefinitions.Count, pe, provider, moveNext);
        }
        catch (Exception)
        {
            pe.Dispose();
            return null;
        }
    }

    private static List<SequencePoint> Visible(MethodDebugInformation debug)
    {
        var points = new List<SequencePoint>();
        foreach (var p in debug.GetSequencePoints())
            if (!p.IsHidden) points.Add(p);
        return points;
    }

    // Innermost function-like syntax node containing every sequence point.
    private static (int Start, int End, string Kind)? Enclosing(ParsedSource parsed, List<SequencePoint> points)
    {
        var lines = parsed.Text.Lines;
        var minPos = int.MaxValue;
        var maxPos = int.MinValue;
        var firstPos = lines[points[0].StartLine - 1].Start + points[0].StartColumn - 1;
        for (var i = 0; i < points.Count; i++)
        {
            var p = points[i];
            var pos = lines[p.StartLine - 1].Start + p.StartColumn - 1;
            if (pos < minPos) minPos = pos;
            if (pos > maxPos) maxPos = pos;
        }
        for (var node = parsed.Root.FindToken(firstPos).Parent; node is not null; node = node.Parent)
        {
            var kind = node switch
            {
                AnonymousFunctionExpressionSyntax => "lambda",
                LocalFunctionStatementSyntax => "local function",
                ConstructorDeclarationSyntax => "constructor",
                BaseMethodDeclarationSyntax => "method",
                AccessorDeclarationSyntax => "accessor",
                PropertyDeclarationSyntax => "property",
                TypeDeclarationSyntax { ParameterList: not null } => "primary constructor",
                // An implicit constructor runs the field and property initializers: point at their type.
                TypeDeclarationSyntax => "field initializers",
                CompilationUnitSyntax unit when unit.Members.OfType<GlobalStatementSyntax>().Any() => "top-level statements",
                _ => null,
            };
            if (kind is null) continue;
            var fullSpan = node.FullSpan;
            if (!fullSpan.Contains(minPos) || !fullSpan.Contains(maxPos)) continue;
            var span = node.GetLocation().GetLineSpan();
            return (span.StartLinePosition.Line + 1, span.EndLinePosition.Line + 1, kind);
        }
        return null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var (_, value) in _cache.Values) value?.Dispose();
            _cache.Clear();
            _syntaxCache.Clear();
            _syntaxOrder.Clear();
        }
    }
}

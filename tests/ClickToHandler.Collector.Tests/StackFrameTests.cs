using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text.Json;
using ClickToHandler.Collector.Analysis;
using ClickToHandler.Collector.Store;
using ClickToHandler.Collector.Tests.Support;
using OpenTelemetry.Proto.Trace.V1;
using SpanKind = OpenTelemetry.Proto.Trace.V1.Span.Types.SpanKind;

namespace ClickToHandler.Collector.Tests;

/// <summary>The app's own frames of a recorded exception: in the trace view, and as the only way to a file that no span names.</summary>
public sealed class StackFrameTests : IDisposable
{
    private static readonly string Trace = TestOtlp.TraceId(1);
    private static readonly string Endpoint = TestOtlp.SpanId(2);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "click-to-handler-frames-" + Guid.NewGuid().ToString("N"));
    private readonly string _outside = Path.Combine(Path.GetTempPath(), "click-to-handler-outside-" + Guid.NewGuid().ToString("N"));
    private readonly FixtureAssembly _fixture;

    public StackFrameTests()
    {
        Directory.CreateDirectory(_outside);
        _fixture = FixtureAssembly.Build(Path.Combine(_root, "app"), FixtureAssembly.FixtureText);
    }

    public void Dispose()
    {
        foreach (var folder in (string[])[_root, _outside])
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
    }

    private string Write(string folder, string name, string text = "one\ntwo\nthree\n")
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, text);
        // The recorded exception is from 2023 (TestOtlp.Epoch); the file must be older.
        File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddDays(1));
        return path;
    }

    private static string Frame(string method, string file, int line) => $"   at {method} in {file}:line {line}\n";

    /// <param name="started">When the app started, as the package reports it together with the app's assembly; null for an older package.</param>
    /// <param name="onlyServer">The request ended before it reached an endpoint, so no step names an assembly.</param>
    private async Task<CollectorHost> StartAsync(string stack, bool withHandler = false, bool onServer = false, string function = "Fixture.Orders.LoadAsync", int? token = null,
        DateTime? started = null, bool onlyServer = false, params string[] extra)
    {
        var host = await CollectorHost.StartAsync([$"--source-root={_root}", .. extra]);
        (string, object)[] code =
        [
            ("click_to_handler.code.function", function), ("click_to_handler.code.mvid", _fixture.Mvid.ToString()),
            ("click_to_handler.code.token", token ?? _fixture.Token("Fixture.Orders", "LoadAsync")), ("click_to_handler.code.assembly_path", _fixture.DllPath),
        ];
        var server = TestOtlp.Span(Trace, TestOtlp.SpanId(1), null, "GET /x", SpanKind.Server, 0, 30, ("http.request.method", "GET"), ("http.route", "/x"), ("http.response.status_code", 500));
        var endpoint = TestOtlp.Span(Trace, Endpoint, TestOtlp.SpanId(1), "endpoint HTTP: GET /x", SpanKind.Internal, 1, 29,
            [("click_to_handler.component", "endpoint"), ("click_to_handler.code.evidence", "routing"), .. code]);
        (onServer || onlyServer ? server : endpoint).Events.Add(new Span.Types.Event
        {
            Name = "exception",
            TimeUnixNano = TestOtlp.Epoch,
            Attributes = { TestOtlp.Kv("exception.type", "System.Exception"), TestOtlp.Kv("exception.message", "boom"), TestOtlp.Kv("exception.stacktrace", "System.Exception: boom\n" + stack) },
        });
        List<Span> own = [endpoint];
        if (withHandler)
            own.Add(TestOtlp.Span(Trace, TestOtlp.SpanId(3), Endpoint, "handler Orders.LoadAsync", SpanKind.Internal, 2, 28,
                [("click_to_handler.component", "handler"), ("click_to_handler.code.evidence", "executed"), .. code]));
        (string, object)[] app = started is not { } time ? [] :
        [
            ("click_to_handler.app.assembly_path", _fixture.DllPath), ("click_to_handler.app.mvid", _fixture.Mvid.ToString()), ("click_to_handler.app.started", time.ToString("O")),
        ];
        await TestOtlp.PostAsync(host.Client, TestOtlp.Request("api", "Microsoft.AspNetCore", [server], app));
        if (!onlyServer) await TestOtlp.PostAsync(host.Client, TestOtlp.Request("api", "ClickToHandler.Components", own, app));
        return host;
    }

    private static async Task<JsonElement> EndpointAsync(CollectorHost host) =>
        (await host.Client.GetFromJsonAsync<JsonElement>($"api/traces/{Trace}")).GetProperty("roots")[0].GetProperty("children")[0];

    private static Task<JsonElement> FrameAsync(CollectorHost host, int frame = 0, int exception = 0, string? span = null) =>
        host.Client.GetFromJsonAsync<JsonElement>($"api/source/frame?trace={Trace}&span={span ?? Endpoint}&exception={exception}&frame={frame}");

    private static async Task RefusedAsync(CollectorHost host, string reason, int frame = 0, int exception = 0, string? span = null)
    {
        var answer = await FrameAsync(host, frame, exception, span);
        Assert.False(answer.GetProperty("location").GetProperty("found").GetBoolean());
        Assert.Contains(reason, answer.GetProperty("location").GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("text").ValueKind);

        // The editor gets nothing either.
        var token = (await host.Client.GetFromJsonAsync<JsonElement>("api/session")).GetProperty("token").GetString();
        using var open = new HttpRequestMessage(HttpMethod.Post, "api/open/frame") { Content = JsonContent.Create(new { trace = Trace, span = span ?? Endpoint, exception, frame }) };
        open.Headers.Add("X-Click-To-Handler-Token", token);
        using var response = await host.Client.SendAsync(open);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task The_trace_view_lists_the_own_frames_and_their_files_can_be_read()
    {
        var stock = Write(Path.Combine(_root, "app"), "Stock.cs");
        await using var host = await StartAsync(
            Frame("Fixture.Stock.Reserve(String sku)", stock, 2) + "   at System.Runtime.Thing.Invoke()\n" + Frame("Vendor.Lib.Wrap()", "/_/vendor/Lib.cs", 7)
            + Frame("Fixture.Orders.LoadAsync(Int32 id)", _fixture.SourcePath, 15));

        var frames = (await EndpointAsync(host)).GetProperty("exceptions")[0].GetProperty("frames");
        Assert.Equal(["Stock.Reserve app/Stock.cs:2 True False", "Orders.LoadAsync app/Fixture.cs:15 False True"], frames.EnumerateArray().Select(f =>
            $"{f.GetProperty("function")} {f.GetProperty("path")}:{f.GetProperty("line")} {f.GetProperty("thrown")} {f.GetProperty("inMethod")}"));

        var first = await FrameAsync(host);
        Assert.Equal("one\ntwo\nthree\n", first.GetProperty("text").GetString());
        Assert.Equal(2, first.GetProperty("location").GetProperty("navigationLine").GetInt32());
        Assert.Equal("app/Stock.cs", first.GetProperty("location").GetProperty("relativePath").GetString());
        // Written after the exception, but exactly what the assembly was built from.
        Assert.True((await FrameAsync(host, 1)).GetProperty("location").GetProperty("found").GetBoolean());
        await RefusedAsync(host, "not recorded", frame: 2);
        await RefusedAsync(host, "not recorded", frame: -1);
        await RefusedAsync(host, "not recorded", exception: 1);
        await RefusedAsync(host, "not recorded", span: TestOtlp.SpanId(9));
    }

    [Fact]
    public async Task A_recorded_path_outside_the_roots_is_no_frame()
    {
        await using var host = await StartAsync(Frame("A.B()", Write(_outside, "Secret.cs"), 1) + Frame("A.C()", "relative/Path.cs", 1)
            + Frame("A.D()", Path.Combine(_root, "..", Path.GetFileName(_outside), "Secret.cs"), 1));

        Assert.Empty((await EndpointAsync(host)).GetProperty("exceptions")[0].GetProperty("frames").EnumerateArray());
        await RefusedAsync(host, "outside the configured source roots");
    }

    [Fact]
    public async Task A_link_that_leads_out_of_the_roots_is_refused_also_when_it_appears_later()
    {
        if (OperatingSystem.IsWindows()) return; // Creating links needs extra rights there.
        var secret = Write(_outside, "Secret.cs");
        var late = Write(Path.Combine(_root, "app"), "Late.cs");
        File.CreateSymbolicLink(Path.Combine(_root, "app", "Link.cs"), secret);
        Directory.CreateSymbolicLink(Path.Combine(_root, "linked"), _outside);
        await using var host = await StartAsync(Frame("A.B()", Path.Combine(_root, "app", "Link.cs"), 1)
            + Frame("A.C()", Path.Combine(_root, "linked", "Secret.cs"), 1) + Frame("A.D()", late, 1));

        Assert.Equal("app/Late.cs", Assert.Single((await EndpointAsync(host)).GetProperty("exceptions")[0].GetProperty("frames").EnumerateArray()).GetProperty("path").GetString());
        File.Delete(late);
        File.CreateSymbolicLink(late, secret);
        await RefusedAsync(host, "outside the configured source roots");
    }

    [Fact]
    public async Task Only_source_files_are_read_also_through_a_link()
    {
        var env = Write(Path.Combine(_root, "app"), ".env", "PASSWORD=1");
        var stack = Frame("A.B()", env, 1);
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(_root, "app", "Env.cs"), env);
            stack += Frame("A.C()", Path.Combine(_root, "app", "Env.cs"), 1);
        }
        await using var host = await StartAsync(stack);

        await RefusedAsync(host, "not a source file");
        if (!OperatingSystem.IsWindows()) await RefusedAsync(host, "not a source file", frame: 1);
    }

    [Theory]
    [InlineData("Page.razor")]
    [InlineData("Page.cshtml")]
    [InlineData("Page.vb")]
    [InlineData("Page.fs")]
    public async Task Other_dotnet_sources_can_be_read(string name)
    {
        await using var host = await StartAsync(Frame("A.B()", Write(Path.Combine(_root, "app"), name), 3));

        Assert.True((await FrameAsync(host)).GetProperty("location").GetProperty("found").GetBoolean());
    }

    [Fact]
    public async Task A_file_that_is_gone_or_changed_gives_the_reason()
    {
        var gone = Write(Path.Combine(_root, "app"), "Gone.cs");
        var edited = Write(Path.Combine(_root, "app"), "Edited.cs");
        await using var host = await StartAsync(Frame("A.B()", gone, 1) + Frame("A.C()", edited, 1) + Frame("Fixture.Orders.LoadAsync(Int32 id)", _fixture.SourcePath, 15));
        File.Delete(gone);
        File.AppendAllText(edited, "four");
        File.AppendAllText(_fixture.SourcePath, "// more");
        File.SetLastWriteTimeUtc(_fixture.SourcePath, DateTime.UnixEpoch.AddDays(1));

        await RefusedAsync(host, "no longer exists: app/Gone.cs");
        await RefusedAsync(host, "changed after the build", frame: 1);
        await RefusedAsync(host, "changed after the build", frame: 2);
    }

    [Fact]
    public async Task A_class_library_beside_the_recorded_assembly_knows_its_own_files()
    {
        var domain = Directory.CreateDirectory(Path.Combine(_root, "domain")).FullName;
        var text = FixtureAssembly.FixtureText.Replace("\r\n", "\n");
        var source = Write(domain, "OrderService.cs", text);
        var library = FixtureAssembly.Build(Path.GetDirectoryName(_fixture.DllPath)!, text, assemblyName: "Domain", sourcePathOverride: source);
        var before = DateTime.UnixEpoch.AddDays(1);
        File.SetLastWriteTimeUtc(library.DllPath, before);
        await using var host = await StartAsync(Frame("Fixture.Orders.Count(String a)", source, 11));

        // Touched after the exception, but still what the build used.
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow);
        Assert.True((await FrameAsync(host)).GetProperty("location").GetProperty("found").GetBoolean());

        // Edited before the exception and not rebuilt.
        Write(domain, "OrderService.cs", "// one more line\n" + text);
        await RefusedAsync(host, "changed after the build");

        // Rebuilt after the exception: the file fits the new build, the recorded line belongs to the old one.
        FixtureAssembly.Build(Path.GetDirectoryName(_fixture.DllPath)!, "// one more line\n" + text, assemblyName: "Domain", sourcePathOverride: source);
        await RefusedAsync(host, "an older build than the one on disk");
    }

    // The exception is recorded at TestOtlp.Epoch; these apps started an hour earlier.
    private static readonly DateTime Thrown = DateTime.UnixEpoch.AddTicks((long)(TestOtlp.Epoch / 100));
    private static readonly DateTime Started = Thrown.AddHours(-1);

    [Fact]
    public async Task A_class_library_that_was_rebuilt_while_the_app_ran_is_refused()
    {
        var domain = Directory.CreateDirectory(Path.Combine(_root, "domain")).FullName;
        var text = FixtureAssembly.FixtureText.Replace("\r\n", "\n");
        var source = Write(domain, "OrderService.cs", text);
        var output = Path.GetDirectoryName(_fixture.DllPath)!;
        void Build(string sourceText, DateTime at)
        {
            Write(domain, "OrderService.cs", sourceText);
            File.SetLastWriteTimeUtc(FixtureAssembly.Build(output, sourceText, assemblyName: "Domain", sourcePathOverride: source).DllPath, at);
        }

        Build(text, Started.AddMinutes(-1));
        await using var host = await StartAsync(Frame("Fixture.Orders.Count(String a)", source, 11), started: Started);
        Assert.True((await FrameAsync(host)).GetProperty("location").GetProperty("found").GetBoolean());

        // The app still ran the build from before it started, so its line numbers do not fit this file.
        Build("// one more line\n" + text, Started.AddMinutes(30));
        await RefusedAsync(host, "an older build than the one on disk");
    }

    // Two apps in one trace, each with its own copy of the class library that threw in the first one. The other app was
    // built and started later, and a step of it is a method of the library.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_same_library_in_the_folder_of_another_app_does_not_count(bool edited)
    {
        var domain = Directory.CreateDirectory(Path.Combine(_root, "domain")).FullName;
        var text = FixtureAssembly.FixtureText.Replace("\r\n", "\n");
        var source = Write(domain, "OrderService.cs", text);
        FixtureAssembly Build(string output, DateTime at)
        {
            var library = FixtureAssembly.Build(output, File.ReadAllText(source), assemblyName: "Domain", sourcePathOverride: source);
            File.SetLastWriteTimeUtc(library.DllPath, at);
            return library;
        }
        Build(Path.GetDirectoryName(_fixture.DllPath)!, Started.AddMinutes(-1));
        if (edited) Write(domain, "OrderService.cs", "// one more line\n" + text);
        var other = Build(Path.Combine(_root, "stock"), Started.AddMinutes(30));

        await using var host = await StartAsync(Frame("Fixture.Orders.Count(String a)", source, 11), started: Started);
        var step = TestOtlp.Span(Trace, TestOtlp.SpanId(9), Endpoint, "handler Orders.Count", SpanKind.Internal, 2, 3,
            ("click_to_handler.component", "handler"), ("click_to_handler.code.evidence", "executed"), ("click_to_handler.code.function", "Fixture.Orders.Count"),
            ("click_to_handler.code.mvid", other.Mvid.ToString()), ("click_to_handler.code.token", other.Token("Fixture.Orders", "Count", "Int32")), ("click_to_handler.code.assembly_path", other.DllPath));
        await TestOtlp.PostAsync(host.Client, TestOtlp.Request("stock", "ClickToHandler.Components", [step]));

        if (edited) await RefusedAsync(host, "changed after the build");
        else Assert.True((await FrameAsync(host)).GetProperty("location").GetProperty("found").GetBoolean());
    }

    [Fact]
    public async Task Without_a_step_the_app_itself_tells_which_build_threw()
    {
        var line = Frame("Fixture.Orders.LoadAsync(Int32 id)", _fixture.SourcePath, 15);
        var server = TestOtlp.SpanId(1);
        await using var host = await StartAsync(line, started: Started, onlyServer: true);
        // Newer than the exception, but exactly what the assembly was built from.
        Assert.True((await FrameAsync(host, span: server)).GetProperty("location").GetProperty("found").GetBoolean());

        // Edited before the exception and not rebuilt.
        File.AppendAllText(_fixture.SourcePath, "// more");
        File.SetLastWriteTimeUtc(_fixture.SourcePath, Thrown.AddMinutes(-1));
        await RefusedAsync(host, "changed after the build", span: server);

        // Rebuilt before the exception, and the app not restarted.
        var rebuilt = FixtureAssembly.Build(Path.GetDirectoryName(_fixture.DllPath)!, File.ReadAllText(_fixture.SourcePath));
        File.SetLastWriteTimeUtc(rebuilt.DllPath, Thrown.AddMinutes(-1));
        await RefusedAsync(host, "an older build than the one on disk", span: server);
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(30, false)]
    public async Task A_file_that_no_build_knows_has_to_be_older_than_the_running_app(int minutes, bool shown)
    {
        var file = Write(Path.Combine(_root, "app"), "Unknown.cs");
        File.SetLastWriteTimeUtc(file, Started.AddMinutes(minutes));
        await using var host = await StartAsync(Frame("A.B()", file, 1), started: Started);

        if (shown) Assert.True((await FrameAsync(host)).GetProperty("location").GetProperty("found").GetBoolean());
        else await RefusedAsync(host, "changed after the build");
    }

    [Fact]
    public async Task A_frame_from_before_a_rebuild_is_refused()
    {
        await using var host = await StartAsync(Frame("Fixture.Orders.LoadAsync(Int32 id)", _fixture.SourcePath, 15));
        FixtureAssembly.Build(Path.GetDirectoryName(_fixture.DllPath)!, "// one more line\n" + FixtureAssembly.FixtureText);

        await RefusedAsync(host, "an older build than the one on disk");
    }

    [Fact]
    public async Task The_editor_opens_the_line_of_the_frame()
    {
        if (OperatingSystem.IsWindows()) return;
        var stock = Write(Path.Combine(_root, "app"), "Stock.cs");

        Assert.Equal(["-r", "-g", $"{stock}:2"], await EditorArgumentsAsync(Frame("A.B()", stock, 2)));
    }

    [Fact]
    public async Task The_editor_gets_the_path_that_was_checked()
    {
        if (OperatingSystem.IsWindows()) return;
        // The system follows the link before "..", so for it "linked/../Stock.cs" lies outside the roots.
        Directory.CreateSymbolicLink(Path.Combine(_root, "app", "linked"), Directory.CreateDirectory(Path.Combine(_outside, "nested")).FullName);
        Write(_outside, "Stock.cs");
        var stock = Write(Path.Combine(_root, "app"), "Stock.cs");

        Assert.Equal(["-r", "-g", $"{stock}:2"], await EditorArgumentsAsync(Frame("A.B()", Path.Combine(_root, "app", "linked", "..", "Stock.cs"), 2)));
    }

    [UnsupportedOSPlatform("windows")]
    private async Task<string[]> EditorArgumentsAsync(string stack)
    {
        var args = Path.Combine(_root, "args.txt");
        var editor = Path.Combine(_root, "editor.sh");
        File.WriteAllText(editor, $"#!/bin/sh\nfor a in \"$@\"; do printf '%s\\n' \"$a\"; done > '{args}'\n");
        File.SetUnixFileMode(editor, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var host = await StartAsync(stack, extra: $"--editor-command={editor}");
        var body = JsonContent.Create(new { trace = Trace, span = Endpoint, exception = 0, frame = 0 });

        using var without = await host.Client.PostAsync("api/open/frame", body);
        Assert.Equal(HttpStatusCode.Unauthorized, without.StatusCode);
        host.Client.DefaultRequestHeaders.Add("X-Click-To-Handler-Token", (await host.Client.GetFromJsonAsync<JsonElement>("api/session")).GetProperty("token").GetString());
        using var response = await host.Client.PostAsync("api/open/frame", JsonContent.Create(new { trace = Trace, span = Endpoint, exception = 0, frame = 0 }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return File.ReadAllLines(args);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stack_trace_that_names_the_routed_method_shows_that_it_ran(bool onServer)
    {
        await using var host = await StartAsync(Frame("Fixture.Orders.LoadAsync(Int32 id)", _fixture.SourcePath, 15), onServer: onServer);

        var endpoint = await EndpointAsync(host);
        Assert.Equal("stack", endpoint.GetProperty("code").GetProperty("evidence").GetString());
        Assert.DoesNotContain(endpoint.GetProperty("gaps").EnumerateArray(), g => g.GetProperty("kind").GetString() == "handler-not-recorded");
        var explanation = (await host.Client.GetFromJsonAsync<JsonElement>($"api/traces/{Trace}")).GetProperty("explanation").EnumerateArray().Select(l => l.GetProperty("text").GetString()).ToList();
        Assert.Contains("Fixture.Orders.LoadAsync ran: the stack trace names it.", explanation);
        Assert.DoesNotContain(explanation, l => l!.Contains("whether it ran"));
        var text = await host.Client.GetStringAsync($"api/agent/traces/{Trace}");
        Assert.Contains("Fixture.cs:13, ran: the stack trace names it", text);
        Assert.DoesNotContain("whether it ran", text);
        Assert.DoesNotContain("no step of its own", text);
    }

    [Fact]
    public async Task Another_method_on_the_same_lines_does_not_show_that_the_routed_method_ran()
    {
        await using var host = await StartAsync(Frame("Fixture.Orders.<>c.<LoadAsync2>b__0()", _fixture.SourcePath, 15));

        Assert.Equal("routing", (await EndpointAsync(host)).GetProperty("code").GetProperty("evidence").GetString());
    }

    [Fact]
    public async Task An_inline_endpoint_is_named_by_its_place()
    {
        await using var host = await StartAsync("", withHandler: true, function: "Program (lambda)", token: _fixture.LambdaToken("MakeLambda"));

        var line = File.ReadAllLines(_fixture.SourcePath).Index().First(l => l.Item.Contains("x => x * 3")).Index + 1;
        Assert.Equal($"Fixture.cs:{line}", (await EndpointAsync(host)).GetProperty("code").GetProperty("place").GetString());
        var text = await host.Client.GetStringAsync($"api/agent/traces/{Trace}");
        Assert.Contains($"handler Fixture.cs:{line}", text);
        Assert.DoesNotContain("(lambda)", text);
    }

    private static SpanEventRecord Recorded(Exception e) => new("exception", 0, new Dictionary<string, object?>
    {
        ["exception.type"] = e.GetType().ToString(), ["exception.message"] = e.Message, ["exception.stacktrace"] = e.ToString(),
    });

    private static IEnumerable<string> Shown(Exception e) =>
        StackFrames.Own(Recorded(e), file => Path.GetFileName(file)).Select(f => $"{f.Function}{(f.Thrown ? " threw" : "")}");

    private static T Caught<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T e) { return e; }
        throw new UnreachableException();
    }

    private static void Save() => throw new TimeoutException("no answer");
    private static void Reserve() => throw new ArgumentException("no such product");
    private static void Order()
    {
        try { Save(); }
        catch (TimeoutException e) { throw new InvalidOperationException("Not ordered", e); }
    }

    [Fact]
    public void A_method_that_wraps_an_exception_is_shown_at_both_lines()
    {
        var frames = Shown(Caught<InvalidOperationException>(Order)).ToList();

        Assert.Equal(["StackFrameTests.Save threw", "StackFrameTests.Order", "StackFrameTests.Order threw"], frames.Take(3));
    }

    [Fact]
    public void Every_exception_of_an_aggregate_is_read()
    {
        var all = new AggregateException(Caught<TimeoutException>(Save), Caught<ArgumentException>(Reserve), new FormatException("never thrown"));

        Assert.Equal(["StackFrameTests.Save threw", "StackFrameTests.Caught[T]", "StackFrameTests.Reserve threw", "StackFrameTests.Caught[T]"], Shown(all));
        Assert.Equal(["no answer", "no such product", "never thrown"], StackFrames.Causes(Recorded(all)).Select(c => c.Message));
    }
}

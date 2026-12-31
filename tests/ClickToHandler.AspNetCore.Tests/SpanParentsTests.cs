using System.Diagnostics;
using ClickToHandler.AspNetCore.Tracing;

namespace ClickToHandler.AspNetCore.Tests;

/// <summary>The parent rules, one line per case. The step is started below the activity named in the second column.</summary>
public class SpanParentsTests
{
    private const string Remote = "1111111111111111";

    // "server > own > http" is a chain of activities, each started below the one before it. "own" is the app's, "off" is
    // a database call the sampler dropped. "remote" as the first link is a parent outside this process.
    [Theory]
    // An activity, no step
    [InlineData("server > db", null, "server")]
    [InlineData("server > own > db", null, "server")]
    [InlineData("server > off > own > http", null, "server")]
    [InlineData("server > http > db", null, "http")]
    [InlineData("own > db", null, "own")] // never exported: the recorded parent
    [InlineData("remote > db", null, "remote")]
    [InlineData("db", null, "none")]
    // MySqlConnector opens a connection, which is not exported unless it fails
    [InlineData("server > open > http", null, "server")]
    [InlineData("server > open > own > http", null, "server")]
    [InlineData("server > open > http", "server", "step")]
    [InlineData("server > http > open > http2", null, "http")]
    [InlineData("server > open", null, "server")]
    [InlineData("open > http", null, "none")]
    [InlineData("remote > open > http", null, "remote")]
    [InlineData("server > mysql > http", null, "mysql")]
    // An activity below a step
    [InlineData("server > db", "server", "step")]
    [InlineData("server > own > db", "server", "step")]
    [InlineData("server > http > db", "server", "http")] // http is itself below the step
    [InlineData("server > http > db", "http", "step")]
    [InlineData("remote > db", "server", "step")] // same trace, and its parent is not in the process
    [InlineData("server > other trace > db", "server", "other trace")]
    // A server activity keeps the parent its caller sent
    [InlineData("remote > server", null, "remote")]
    [InlineData("remote > server", "server", "remote")]
    public void Parent_of_an_activity(string chain, string? stepBelow, string expected)
    {
        using var world = new World();
        world.Run(chain, stepBelow);

        var activity = world.Last;
        var actual = SpanParents.Of(activity, SpanParents.NearestExported(activity.Parent), world.Step);

        Assert.Equal(expected, world.NameOf(actual));
    }

    [Theory]
    [InlineData("server", null, "server")]
    [InlineData("server > own", null, "server")]
    [InlineData("server", "server", "step")]
    [InlineData("server > own", "server", "step")]
    [InlineData("server > http", "server", "http")]
    [InlineData("own", null, "no step")]
    [InlineData("off", null, "no step")]
    [InlineData("", null, "no step")]
    public void Parent_of_a_step(string chain, string? stepBelow, string expected)
    {
        using var world = new World();
        world.Run(chain, stepBelow);

        using var inner = Step.Start("inner", _ => { });

        Assert.Equal(expected, inner is null ? "no step" : world.NameOf(inner.ParentSpanId));
    }

    private sealed class World : IDisposable
    {
        private readonly Dictionary<string, ActivitySource> _sources = new()
        {
            ["server"] = new("Microsoft.AspNetCore"), ["http"] = new("System.Net.Http"), ["db"] = new("Npgsql"),
            ["off"] = new("Npgsql"), ["open"] = new("MySqlConnector"), ["mysql"] = new("MySqlConnector"), ["http2"] = new("System.Net.Http"), ["own"] = new("App.Work"), ["other trace"] = new("App.Work"),
        };
        private readonly ActivityListener _listener;
        private readonly ActivityTraceId _trace = ActivityTraceId.CreateRandom();
        private readonly Dictionary<string, ActivitySpanId> _ids = new() { ["none"] = default, ["remote"] = ActivitySpanId.CreateFromString(Remote) };

        public World()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = _sources.ContainsValue,
                Sample = (ref ActivityCreationOptions<ActivityContext> o) =>
                    o.Source == _sources["off"] ? ActivitySamplingResult.PropagationData : ActivitySamplingResult.AllData,
            };
            ActivitySource.AddActivityListener(_listener);
            Activity.Current = null;
        }

        public Step? Step { get; private set; }
        public Activity Last { get; private set; } = null!;

        public void Run(string chain, string? stepBelow)
        {
            var links = chain.Split(" > ", StringSplitOptions.RemoveEmptyEntries);
            // A step below an activity that is not in the chain before its last link belongs to a request around it.
            if (stepBelow is not null && !links.SkipLast(links.Length > 1 ? 1 : 0).Contains(stepBelow))
            {
                Start(stepBelow, new ActivityContext(_trace, ActivitySpanId.CreateRandom(), default, isRemote: true));
                StartStep();
            }
            var remote = false;
            foreach (var link in links)
            {
                if (link == "remote") { remote = true; continue; }
                Last = Start(link, remote ? new ActivityContext(_trace, _ids["remote"], default, isRemote: true) : default);
                remote = false;
                if (link == stepBelow && Step is null) StartStep();
            }
        }

        private Activity Start(string name, ActivityContext parent)
        {
            if (name == "other trace") Activity.Current = null;
            var kind = name switch { "server" => ActivityKind.Server, "own" or "other trace" => ActivityKind.Internal, _ => ActivityKind.Client };
            var activity = _sources[name].StartActivity(name switch { "server" => SpanParents.RequestName, "open" => "Open", _ => name }, kind, parent)!;
            _ids[name] = activity.SpanId;
            return activity;
        }

        private void StartStep()
        {
            Step = Step.Start("step", _ => { });
            _ids["step"] = Step!.SpanId;
        }

        public string NameOf(ActivitySpanId id) => _ids.Single(x => x.Value == id).Key;

        public void Dispose()
        {
            Step?.Dispose();
            Activity.Current = null;
            _listener.Dispose();
            foreach (var source in _sources.Values) source.Dispose();
        }
    }
}

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace ClickToHandler.Benchmarks;

internal sealed record BenchResult(
    string Name,
    double MedianUs,
    double MinUs,
    double MaxUs,
    double P25Us,
    double P75Us,
    long AllocBytes,
    int IterationsPerSample,
    int Samples);

internal sealed class BenchRunner(string? filter, bool jsonOnly)
{
    private readonly List<BenchResult> _results = [];

    public bool ShouldRun(string name) =>
        string.IsNullOrEmpty(filter) || name.Contains(filter, StringComparison.OrdinalIgnoreCase);

    public void Run(string name, Action action, int warmup = 5, int samples = 11, int iterationsPerSample = 1)
    {
        if (!ShouldRun(name)) return;
        for (var i = 0; i < warmup; i++)
            for (var j = 0; j < iterationsPerSample; j++)
                action();

        // Measure allocations on one clean single-iteration call after warmup (exact per-op bytes on current thread).
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        action();
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        var allocBytes = Math.Max(0, allocAfter - allocBefore);

        var timingsUs = new double[samples];
        var sw = new Stopwatch();
        for (var s = 0; s < samples; s++)
        {
            sw.Restart();
            for (var j = 0; j < iterationsPerSample; j++)
                action();
            sw.Stop();
            timingsUs[s] = sw.Elapsed.TotalMicroseconds / iterationsPerSample;
        }

        Record(name, timingsUs, allocBytes, iterationsPerSample, samples);
    }

    public async Task RunAsync(string name, Func<Task> action, int warmup = 3, int samples = 9, int iterationsPerSample = 1)
    {
        if (!ShouldRun(name)) return;
        for (var i = 0; i < warmup; i++)
            for (var j = 0; j < iterationsPerSample; j++)
                await action();

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        await action();
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        var allocBytes = Math.Max(0, allocAfter - allocBefore);

        var timingsUs = new double[samples];
        var sw = new Stopwatch();
        for (var s = 0; s < samples; s++)
        {
            sw.Restart();
            for (var j = 0; j < iterationsPerSample; j++)
                await action();
            sw.Stop();
            timingsUs[s] = sw.Elapsed.TotalMicroseconds / iterationsPerSample;
        }

        Record(name, timingsUs, allocBytes, iterationsPerSample, samples);
    }

    private void Record(string name, double[] timingsUs, long allocBytes, int iterationsPerSample, int samples)
    {
        Array.Sort(timingsUs);
        var result = new BenchResult(
            name,
            Percentile(timingsUs, 0.50),
            timingsUs[0],
            timingsUs[^1],
            Percentile(timingsUs, 0.25),
            Percentile(timingsUs, 0.75),
            allocBytes,
            iterationsPerSample,
            samples);
        _results.Add(result);
        if (!jsonOnly)
            Console.WriteLine(FormatRow(result));
    }

    public void PrintSummary()
    {
        if (jsonOnly)
        {
            Console.WriteLine(JsonSerializer.Serialize(_results, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private static double Percentile(double[] sorted, double p)
    {
        var idx = p * (sorted.Length - 1);
        var lo = (int)Math.Floor(idx);
        var hi = (int)Math.Ceiling(idx);
        return lo == hi ? sorted[lo] : sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
    }

    public static string FormatTime(double us) => us switch
    {
        >= 1_000_000 => $"{(us / 1_000_000).ToString("0.00", CultureInfo.InvariantCulture)} s",
        >= 1_000 => $"{(us / 1_000).ToString("0.00", CultureInfo.InvariantCulture)} ms",
        _ => $"{us.ToString("0.0", CultureInfo.InvariantCulture)} us",
    };

    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{(bytes / (1024.0 * 1024.0)).ToString("0.00", CultureInfo.InvariantCulture)} MB",
        >= 1024 => $"{(bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture)} KB",
        _ => $"{bytes} B",
    };

    private static string FormatRow(BenchResult r) =>
        $"{r.Name,-44} median={FormatTime(r.MedianUs),10}  iqr=[{FormatTime(r.P25Us),9}..{FormatTime(r.P75Us),9}]  range=[{FormatTime(r.MinUs),9}..{FormatTime(r.MaxUs),9}]  alloc={FormatBytes(r.AllocBytes),10}";
}

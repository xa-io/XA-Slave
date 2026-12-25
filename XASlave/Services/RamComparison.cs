using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace XASlave.Services;

// Private resident pages of this process. Commit and the managed heap are different metrics.
internal static class PrivateRam
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Counters
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSet, WorkingSet, PeakPaged, Paged, PeakNonPaged, NonPaged;
        public nuint PageFile, PeakPageFile, PrivateUsage, PrivateWorkingSet;
        public ulong SharedCommitUsage;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool K32GetProcessMemoryInfo(nint process, ref Counters counters, uint size);

    internal static double ReadMiB()
    {
        var counters = new Counters { Size = (uint)Marshal.SizeOf<Counters>() };
        if (!K32GetProcessMemoryInfo(-1, ref counters, counters.Size) || counters.PrivateWorkingSet == 0 ||
            counters.PrivateWorkingSet > counters.WorkingSet)
            throw new InvalidOperationException("Private working set unavailable.");
        return (double)counters.PrivateWorkingSet / 1048576d;
    }
}

internal sealed class RamComparison
{
    internal sealed record Result(double Enabled, double Disabled, bool Loaded, DateTime At)
    {
        internal double Difference => Enabled - Disabled;
    }

    private sealed record Pending(string Id, bool Loaded, double Before, long Started);
    private readonly Queue<double> prior = new(10);
    private readonly List<double> after = new(5);
    private Pending? pending;
    private long previousTick;
    internal readonly Dictionary<string, Result> Results = new(StringComparer.OrdinalIgnoreCase);
    internal string? Target => pending?.Id;
    internal int Remaining { get; private set; }
    internal bool Skipped { get; private set; }
    internal bool Ready => pending == null && prior.Count == 10;

    internal void Restart(bool clear)
    {
        prior.Clear();
        pending = null;
        after.Clear();
        previousTick = 0;
        Remaining = 10;
        Skipped = false;
        if (clear) Results.Clear();
    }

    private static double Median(IEnumerable<double> readings)
    {
        Span<double> values = stackalloc double[5];
        var index = 0;
        foreach (var value in readings)
        {
            values[index++] = value;
            if (index == values.Length) break;
        }
        values.Sort();
        return values[2];
    }

    internal void Observe(long now, double mib, string? changed, bool loaded, bool ambiguous)
    {
        if (previousTick != 0 && now - previousTick > 3000)
        {
            Restart(false);
            Skipped = true;
        }
        previousTick = now;
        if (ambiguous || changed != null)
        {
            // Use the older half of the rolling baseline. The loader may start work
            // several seconds before Dalamud reports the final state.
            if (changed != null) Results.Remove(changed);
            var accept = !ambiguous && changed != null && Ready;
            pending = accept ? new Pending(changed!, loaded, Median(prior), now) : null;
            prior.Clear();
            after.Clear();
            Skipped = !accept;
        }
        if (prior.Count == 10) prior.Dequeue();
        prior.Enqueue(mib);
        if (pending is not { } test)
        {
            Remaining = 10 - prior.Count;
            return;
        }
        var elapsed = now - test.Started;
        Remaining = (int)Math.Max(0, (19000 - elapsed + 999) / 1000);
        if (elapsed < 15000) return;
        after.Add(mib);
        if (after.Count < 5) return;
        var settled = Median(after);
        Results[test.Id] = new Result(test.Loaded ? settled : test.Before,
            test.Loaded ? test.Before : settled, test.Loaded, DateTime.Now);
        pending = null;
        Remaining = 0;
    }
}

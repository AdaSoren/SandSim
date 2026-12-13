using System.Diagnostics;
using System.Threading;

namespace SandSim.Core.Sim;

/// <summary>Developer aid (M6c): process-wide wall-time profile of the main phases, printed to stderr at exit when
/// SANDSIM_PROF=1. Off (one static bool test per phase) otherwise.</summary>
public static class SimProf
{
    public static readonly bool On = System.Environment.GetEnvironmentVariable("SANDSIM_PROF") == "1";
    public static readonly long[] T = new long[80];
    public static readonly long[] N = new long[80];
    private static readonly string[] Names =
    {
        "events(all)", "frames", "slow bodies", "structure", "gas", "chem+blast", "loose", "thermal", "event states", "",
        "p:dt", "p:owned bodies", "p:frames+ev", "p:clusters", "p:occupancy", "p:dyn+bonds", "p:gravity+contacts",
        "p:prepare bonds", "p:solve", "p:drift+post", "p:hash", "p:search", "p:strips", "p:edges", "c:grid build", "c:grid search", "c:grid join", "c:in grid C", "c:in strip C", "c:in edge C",
        "f:crop", "f:render", "f:bodies", "f:health", "f:snapshot", "vl:count", "vl:bonds", "vl:woken", "vl:moved", "vl:reuse",
        "g:node build", "g:cycle prep", "g:sub prep", "g:levels", "g:faces", "g:apply", "g:push+absorb", "g:finish",
        "g:lvl0", "g:lvl1", "g:lvl2", "g:lvl3", "g:lvl4", "g:lvl5", "g:lvl6", "g:lvl7", "g:tile steps", "g:cycles", "g:finish nodes", "g:push slow bodies", "g:sweep thin", "g:wake owned", "g:faces simd", "g:faces scalar", "g:f queue", "g:f kernel", "g:f apply",
        "", "", "", "dust", "d:list", "d:settle", "d:post", "d:beds", "d:condense",
    };

    static SimProf()
    {
        if (On) System.AppDomain.CurrentDomain.ProcessExit += (_, _) => Dump();
    }

    public static long Now() => On ? Stopwatch.GetTimestamp() : 0;

    public static void Add(int k, long t0)
    {
        if (!On) return;
        Interlocked.Add(ref T[k], Stopwatch.GetTimestamp() - t0);
        Interlocked.Increment(ref N[k]);
    }

    public static void AddTicks(int k, long ticks)
    {
        if (!On) return;
        Interlocked.Add(ref T[k], ticks);
        Interlocked.Increment(ref N[k]);
    }

    public static void Dump()
    {
        var sb = new System.Text.StringBuilder("simprof (ms, calls):");
        for (int k = 0; k < T.Length; k++)
            if (T[k] != 0 || N[k] != 0) sb.Append($"\n  {(k < Names.Length ? Names[k] : k.ToString()),-20} {T[k] * 1000.0 / Stopwatch.Frequency,10:F0} {N[k],10}");
        if (SandSim.Core.Native.CNative.Available)
            unsafe { long* st = stackalloc long[12]; SandSim.Core.Native.CNative.ss_cgrid_stats(st); sb.Append($"\n  cgrid stats: classes {st[0]} rows {st[1]} cells {st[2]} members {st[3]} dist-pass {st[4]} particles {st[5]} cpu {st[6] / 1e9:F2} s wall {st[7] / 1e9:F2} s; build: candidates {st[8] / 1e9:F2} s sort {st[9] / 1e9:F2} s grid {st[10] / 1e9:F2} s");
                SandSim.Core.Native.CNative.ss_solve_stats(st); sb.Append($"\n  solve stats: bonds {st[0]} contacts {st[1]} tryRelease {st[2]} holdCap {st[3]} callbacks {st[4]} cpu {st[5] / 1e9:F2} s wall {st[6] / 1e9:F2} s"); }
        System.Console.Error.WriteLine(sb.ToString());
    }
}

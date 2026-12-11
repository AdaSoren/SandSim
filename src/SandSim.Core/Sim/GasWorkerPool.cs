using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace SandSim.Core.Sim;

/// <summary>
/// M6e: persistent workers for the gas sub-step. The calling thread and <c>workers - 1</c> background threads run each
/// parallel loop together, taking chunks of the item list from a shared counter (the same chunk size as the
/// Parallel.ForEach range partitioner it replaces). Between loops the workers spin for a short time (the gas sub-step's
/// serial parts are tens of microseconds), then block; a worker that has had no work for a few seconds exits and is
/// started again when needed, so a simulation that is dropped does not keep threads alive for long.
/// Work is split by tile and every per-tile result is summed in tile order by the caller, so which thread runs a tile
/// does not change any result.
///
/// Used only when SimConfig.GasPool is on (default) and SANDSIM_THREADS > 1; Simulation.EnsurePool makes one per
/// simulation and remakes it when the thread count, CPU list or spin time changes. Loops of fewer than 8 tiles run on
/// the caller alone (Simulation.ForTiles).
///
/// Optional pinning (SimConfig.GasPinCpus, off by default because it measured no gain on Jon's laptop; see that
/// property for the measured numbers and the CPU list that fits the i7-13620H). With a list, background worker i
/// (i = 0 .. workers-2) is pinned for its life to entry (i + 1) mod length, and the caller to entry 0 for the length
/// of each gas step (PinCaller / UnpinCaller). Fewer threads than entries use the first entries only; more threads
/// than entries wrap round and share CPUs. Pinning never changes results, only where the threads run.
/// </summary>
internal sealed class GasWorkerPool
{
    private readonly int _want;               // background threads
    private readonly int[] _cpus;             // pinning list (empty: no pinning); thread k (caller 0) takes _cpus[k % n]
    private readonly long _spinTicks;
    private readonly object _lock = new();
    private int _alive, _sleepers, _gen, _pending, _next;
    private int _count, _chunk;
    private List<int>? _items;
    private Action<int>? _body;
    private Exception? _error;
    private ulong[]? _callerMask;

    public int Threads => _want + 1;
    public bool Pinned => _cpus.Length > 0;

    public GasWorkerPool(int workers, int[] cpus, double spinMicroseconds)
    {
        _want = Math.Max(0, workers - 1);
        _cpus = cpus;
        _spinTicks = (long)(spinMicroseconds * 1e-6 * Stopwatch.Frequency);
    }

    /// <summary>Run body(items[k]) for every k, in chunks, on the caller and the workers; returns when all are done.</summary>
    public void For(List<int> items, int chunk, Action<int> body)
    {
        lock (_lock)
        {
            while (_alive < _want) StartWorker(_alive++, _gen + 1);
            _items = items; _body = body; _count = items.Count; _chunk = chunk; _next = 0; _error = null;
            Volatile.Write(ref _pending, _alive);
            Interlocked.Increment(ref _gen);
            if (_sleepers > 0) Monitor.PulseAll(_lock);
        }
        Work();
        var sw = new SpinWait();
        while (Volatile.Read(ref _pending) > 0) sw.SpinOnce(-1);
        _items = null; _body = null;
        if (_error != null) { var e = _error; _error = null; System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e).Throw(); }
    }

    private void Work()
    {
        var items = _items!; var body = _body!;
        int n = _count, ch = _chunk;
        try
        {
            while (true)
            {
                int k0 = Interlocked.Add(ref _next, ch) - ch;
                if (k0 >= n) break;
                int k1 = Math.Min(n, k0 + ch);
                for (int k = k0; k < k1; k++) body(items[k]);
            }
        }
        catch (Exception e)
        {
            Interlocked.CompareExchange(ref _error, e, null);
            Volatile.Write(ref _next, int.MaxValue / 2); // stop handing out chunks
        }
    }

    private void StartWorker(int index, int firstGen)
    {
        var t = new Thread(() => Loop(index, firstGen)) { IsBackground = true, Name = "sandsim-gas-" + (index + 1) };
        t.Start();
    }

    private void Loop(int index, int firstGen)
    {
        if (_cpus.Length > 0) Affinity.PinCurrentThread(_cpus[(index + 1) % _cpus.Length]);
        // A worker started inside For() takes part in the job published right after it was counted (generation
        // firstGen), and waits until that job is fully published.
        int seen = firstGen - 1;
        while (true)
        {
            if (Volatile.Read(ref _gen) == seen)
            {
                long t0 = Stopwatch.GetTimestamp();
                while (Volatile.Read(ref _gen) == seen && Stopwatch.GetTimestamp() - t0 < _spinTicks) Thread.SpinWait(20);
                if (Volatile.Read(ref _gen) == seen)
                {
                    lock (_lock)
                    {
                        _sleepers++;
                        bool exit = false;
                        while (Volatile.Read(ref _gen) == seen)
                        {
                            if (!Monitor.Wait(_lock, 3000) && Volatile.Read(ref _gen) == seen) { exit = true; break; }
                        }
                        _sleepers--;
                        if (exit) { _alive--; return; }
                    }
                }
            }
            seen = Volatile.Read(ref _gen);
            Work();
            Interlocked.Decrement(ref _pending);
        }
    }

    /// <summary>Pin the calling thread to the first CPU of the list for the gas step (restored by <see cref="UnpinCaller"/>).
    /// No-op when pinning is off (empty list).</summary>
    public void PinCaller()
    {
        if (_cpus.Length == 0) return;
        _callerMask = Affinity.PinCurrentThreadSaving(_cpus[0]);
    }

    /// <summary>Give the calling thread back the CPU mask it had before <see cref="PinCaller"/>. Linux reads the old mask
    /// with sched_getaffinity before pinning; Windows gets it back from SetThreadAffinityMask, which returns the previous
    /// mask (M6h; before, Windows left the caller on the first CPU of the list). Nothing is restored if the old mask
    /// could not be had (the pin failed, macOS). Pinning is off by default and was only measured on Linux.</summary>
    public void UnpinCaller()
    {
        if (_callerMask == null) return;
        Affinity.SetCurrentThreadMask(_callerMask);
        _callerMask = null;
    }

    /// <summary>Parse a CPU list such as "0,2,4,6,8,10" or "0-5,12-15" (order kept: thread k takes entry k). CPUs this
    /// machine does not have are dropped; a list with none left means no pinning. A malformed entry throws.</summary>
    public static int[] ParseCpuList(string? s)
    {
        var list = new List<int>();
        if (string.IsNullOrWhiteSpace(s)) return Array.Empty<int>();
        foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int dash = part.IndexOf('-');
            if (dash > 0)
            {
                int a = int.Parse(part[..dash]), b = int.Parse(part[(dash + 1)..]);
                for (int c = a; c <= b; c++) list.Add(c);
            }
            else list.Add(int.Parse(part));
        }
        list.RemoveAll(c => c < 0 || c >= Environment.ProcessorCount);
        return list.ToArray();
    }
}

/// <summary>Native thread affinity (Linux sched_setaffinity on the calling thread, Windows SetThreadAffinityMask). Failures are
/// ignored: pinning is a speed hint. On Windows only CPUs 0–63 can be set (the first mask word; on a 32-bit process
/// 0–31), and the current mask is only known as the value SetThreadAffinityMask returns when it is changed; other
/// systems (macOS) do nothing.</summary>
internal static class Affinity
{
    [DllImport("libc", SetLastError = true)] private static extern int sched_setaffinity(int pid, IntPtr size, ulong[] mask);
    [DllImport("libc", SetLastError = true)] private static extern int sched_getaffinity(int pid, IntPtr size, ulong[] mask);
    [DllImport("kernel32")] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32")] private static extern UIntPtr SetThreadAffinityMask(IntPtr thread, UIntPtr mask);

    private const int Words = 16; // 1024 CPUs

    public static void PinCurrentThread(int cpu)
    {
        var m = new ulong[Words];
        m[cpu / 64] |= 1UL << (cpu % 64);
        SetCurrentThreadMask(m);
    }

    /// <summary>M6h: pin the calling thread to one CPU and return the mask it had before, for <see cref="SetCurrentThreadMask"/>
    /// to restore; null if that mask is not known (the pin failed, or another system). Linux: read with sched_getaffinity,
    /// then pinned (as before). Windows: SetThreadAffinityMask returns the previous mask (0 = failed, nothing changed).</summary>
    public static ulong[]? PinCurrentThreadSaving(int cpu)
    {
        if (OperatingSystem.IsLinux())
        {
            var old = GetCurrentThreadMask();
            PinCurrentThread(cpu);
            return old;
        }
        try
        {
            if (!OperatingSystem.IsWindows() || cpu < 0 || cpu >= 8 * UIntPtr.Size) return null;
            UIntPtr prev = SetThreadAffinityMask(GetCurrentThread(), (UIntPtr)(1UL << cpu));
            if (prev == UIntPtr.Zero) return null;
            var m = new ulong[Words];
            m[0] = (ulong)prev;
            return m;
        }
        catch (Exception) { return null; }
    }

    public static ulong[]? GetCurrentThreadMask()
    {
        try
        {
            if (!OperatingSystem.IsLinux()) return null;
            var m = new ulong[Words];
            return sched_getaffinity(0, (IntPtr)(Words * 8), m) == 0 ? m : null;
        }
        catch (Exception) { return null; }
    }

    public static void SetCurrentThreadMask(ulong[] m)
    {
        try
        {
            if (OperatingSystem.IsLinux()) sched_setaffinity(0, (IntPtr)(Words * 8), m);
            else if (OperatingSystem.IsWindows()) SetThreadAffinityMask(GetCurrentThread(), (UIntPtr)m[0]);
        }
        catch (Exception) { }
    }
}

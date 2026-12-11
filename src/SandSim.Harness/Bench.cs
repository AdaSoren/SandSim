using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace SandSim.Core.Harness;

/// <summary>What one bench run needs. The factory makes a fresh sim; the loader loads the scenario's scene into it.</summary>
public sealed class BenchOptions
{
    public required Func<ISimHarness> Factory { get; init; }
    public required Scenario Scenario { get; init; }
    /// <summary>Load the scene into a sim. Default: SceneFiles.Load (official scene by id/path, else the sim's own id).</summary>
    public Action<ISimHarness, string>? LoadScene { get; init; }
    public int Runs { get; init; } = 30;
    public int Warmup { get; init; } = 3;
    public int Seed { get; init; } = 1;
    /// <summary>Worker cap. Sets SANDSIM_THREADS for the process. Null = leave it as is.</summary>
    public int? Threads { get; init; } = 6;
    /// <summary>Instances in parallel for the parallel test (0 or 1 = skip).</summary>
    public int Parallel { get; init; }
    /// <summary>Overrides Scenario.Battle when &gt; 0.</summary>
    public int Battle { get; init; }
    public string? OutDir { get; init; }
    public string? Commit { get; init; }
    public string ModelLabel { get; init; } = "";
    public Action<string>? Log { get; init; }
}

public sealed class BenchHit
{
    public int Index { get; set; }
    public double WallMs { get; set; }
    public int Steps { get; set; }
    public long SubSteps { get; set; }
    public double SimTimeS { get; set; }
    public bool TimedOut { get; set; }
    public bool Failed { get; set; }
    public string? Error { get; set; }
    public double AimXM { get; set; }
    public double AimYM { get; set; }
    public double SpeedMs { get; set; }
    /// <summary>tag=health;...  (empty if the sim does not report health)</summary>
    public string Health { get; set; } = "";
    public double MinHealth { get; set; } = double.NaN;
    public double PeakLiveCells { get; set; } = double.NaN;
}

public sealed class BenchSummary
{
    public string Scene { get; set; } = "";
    public string Scenario { get; set; } = "";
    public string Model { get; set; } = "";
    public string Mode { get; set; } = "hits";
    public int Runs { get; set; }
    public double MedianMs { get; set; }
    public double P95Ms { get; set; }
    public double MaxMs { get; set; }
    public double MinMs { get; set; }
    public double MeanMs { get; set; }
    /// <summary>Wall time of the very first hit on a fresh process / sim (includes JIT).</summary>
    public double ColdFirstHitMs { get; set; }
    public int Timeouts { get; set; }
    public int Failures { get; set; }
    public double TotalSubSteps { get; set; }
    public double PeakLiveCells { get; set; } = double.NaN;
    public int Threads { get; set; }
    public int? ThreadCap { get; set; }
    public string Cpu { get; set; } = "";
    public int LogicalCores { get; set; }
    public string? Commit { get; set; }
    public double? BattleTotalMs { get; set; }
    public double? BattleFirstHitMs { get; set; }
    public double? BattleLastHitMs { get; set; }
    public int? ParallelInstances { get; set; }
    public double? ParallelBatchMedianMs { get; set; }
    public double? ParallelRatioToSingleP95 { get; set; }
    public bool HealthSupported { get; set; }
    public List<TargetReport> Targets { get; set; } = new();
    public string Note { get; set; } = "Targets are aims, not gates: a miss is recorded here and scored in review.";
}

public sealed class TargetReport
{
    public string Name { get; set; } = "";
    public double Aim { get; set; }
    public double Measured { get; set; }
    public bool Met { get; set; }
}

/// <summary>
/// The bench: launches a scenario's events at seeded aim points, steps until every event settles, reads component
/// health, and times launch to health-ready with a Stopwatch. Overlays, PNGs and UI are not in the timing.
/// A missed target is reported, never an error.
/// </summary>
public static class BenchRunner
{
    public static BenchSummary Run(BenchOptions o)
    {
        if (o.Threads is int t) Environment.SetEnvironmentVariable("SANDSIM_THREADS", t.ToString(CultureInfo.InvariantCulture));
        var load = o.LoadScene ?? ((sim, scene) => SceneFiles.Load(sim, scene));
        var sc = o.Scenario;
        int battle = o.Battle > 0 ? o.Battle : sc.Battle;
        var hits = new List<BenchHit>();
        var summary = new BenchSummary
        {
            Scene = sc.Scene, Scenario = sc.Name, Model = o.ModelLabel, Cpu = CpuName(), LogicalCores = Environment.ProcessorCount,
            Commit = o.Commit ?? TryGitCommit(), ThreadCap = o.Threads,
        };
        var rng = new Random(o.Seed);
        double cold = double.NaN;

        using (var sim = o.Factory())
        {
            if (battle > 0)
            {
                summary.Mode = "battle";
                load(sim, sc.Scene);
                for (int i = 0; i < battle; i++)
                {
                    var h = Hit(sim, sc, rng, i);
                    if (i == 0) cold = h.WallMs;
                    hits.Add(h);
                    Console.Error.WriteLine($"battle hit {i + 1}/{battle}: {h.WallMs:F1} ms (total {hits.Sum(x => x.WallMs) / 1000:F1} s)"); // progress (additive)
                }
                summary.BattleTotalMs = hits.Sum(h => h.WallMs);
                summary.BattleFirstHitMs = hits[0].WallMs;
                summary.BattleLastHitMs = hits[^1].WallMs;
            }
            else
            {
                int total = o.Warmup + o.Runs;
                for (int i = 0; i < total; i++)
                {
                    load(sim, sc.Scene);              // fresh scene, not timed
                    var h = Hit(sim, sc, rng, i - o.Warmup);
                    if (i == 0) cold = h.WallMs;
                    if (i >= o.Warmup) hits.Add(h);
                    o.Log?.Invoke($"  hit {i - o.Warmup,3}: {h.WallMs,8:F2} ms{(h.TimedOut ? "  (timed out)" : "")}{(i < o.Warmup ? "  (warm-up)" : "")}");
                }
            }
            summary.HealthSupported = hits.Any(h => h.Health.Length > 0);
        }

        FillStats(summary, hits, cold);
        summary.Threads = o.Threads ?? 0;

        if (o.Parallel > 1 && battle == 0)
            RunParallel(o, load, summary);

        EvaluateTargets(sc.Targets, summary, battle > 0);
        if (!string.IsNullOrEmpty(o.OutDir)) Write(o.OutDir!, summary, hits);
        return summary;
    }

    // ------------------------------------------------------------------ one hit

    /// <summary>Launch the scenario's events with a drawn aim, step to settled, read health. Timed.</summary>
    public static BenchHit Hit(ISimHarness sim, Scenario sc, Random rng, int index)
    {
        var events = DrawEvents(sc, rng, out double ax, out double ay, out double speed);
        var hit = new BenchHit { Index = index, AimXM = ax, AimYM = ay, SpeedMs = speed };
        double dt = sc.StepDtS is > 0 ? sc.StepDtS.Value : Math.Max(sim.SuggestedDt, 1e-6);
        var ids = new List<int>();
        var health = new List<ComponentHealth>();
        var comps = sim.Components;
        double t0 = sim.SimTime;
        long sw = Stopwatch.GetTimestamp();
        try
        {
            foreach (var ev in events)
            {
                if (!sim.TryLaunchEvent(ev, out int id, out string? err))
                {
                    hit.Failed = true; hit.Error = err ?? "launch refused";
                    break;
                }
                ids.Add(id);
            }
            while (!hit.Failed && ids.Count > 0)
            {
                bool active = false;
                var status = sim.Events;
                foreach (int id in ids)
                    foreach (var e in status)
                        if (e.Id == id && e.State is EventState.Pending or EventState.Running) active = true;
                if (!active) break;
                if (sim.SimTime - t0 >= sc.MaxSimTimeS) { hit.TimedOut = true; break; }
                var r = sim.Step(dt);
                hit.Steps++;
                hit.SubSteps += Math.Max(1, r.SubSteps);
                if (r.Status != StepStatus.Ok) { hit.Failed = true; hit.Error = "step failed"; break; }
            }
            sim.ReadComponentHealth(health);
        }
        catch (Exception e)
        {
            hit.Failed = true; hit.Error = e.GetType().Name + ": " + e.Message;
        }
        hit.WallMs = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
        hit.SimTimeS = sim.SimTime - t0;
        if (health.Count > 0)
        {
            var tags = new Dictionary<int, string>();
            foreach (var c in comps) tags[c.Id] = c.Tag;
            hit.Health = string.Join(";", health.Select(h => $"{(tags.TryGetValue(h.ComponentId, out var tg) ? tg : "c" + h.ComponentId)}={h.Health.ToString("0.###", CultureInfo.InvariantCulture)}"));
            hit.MinHealth = health.Min(h => h.Health);
        }
        var m = new Dictionary<string, double>();
        sim.ReadMetrics(m);
        if (m.TryGetValue(MetricKeys.PeakLiveCells, out double plc)) hit.PeakLiveCells = plc;
        return hit;
    }

    /// <summary>Copies of the scenario's events with the aim and speed drawn for this hit.</summary>
    public static List<EventSpec> DrawEvents(Scenario sc, Random rng, out double aimX, out double aimY, out double speed)
    {
        aimX = aimY = double.NaN;
        speed = double.NaN;
        var aim = sc.Aim;
        if (aim != null)
        {
            aimX = aim.XM + rng.NextDouble() * aim.WM;
            aimY = aim.YM + rng.NextDouble() * aim.HM;
            if (aim.SpeedRangeMs is { Length: 2 }) speed = aim.SpeedRangeMs[0] + rng.NextDouble() * (aim.SpeedRangeMs[1] - aim.SpeedRangeMs[0]);
        }
        var list = new List<EventSpec>();
        foreach (var src in sc.Events)
        {
            var ev = SpecJson.Deserialize<EventSpec>(SpecJson.Serialize(src)); // deep copy
            ev.AtTimeS = 0;
            if (aim != null)
            {
                switch (ev)
                {
                    case ProjectileSpec p:
                        p.TargetXM = aimX; p.TargetYM = aimY;
                        if (!double.IsNaN(speed)) p.SpeedMs = speed;
                        break;
                    case LaserSpec l:
                        var (dx, dy) = EventGeometry.Direction(l.DirectionDeg);
                        l.OriginXM = aimX - dx * aim.StandoffM;
                        l.OriginYM = aimY - dy * aim.StandoffM;
                        break;
                    case BlastSpec b:
                        b.CenterXM = aimX; b.CenterYM = aimY;
                        break;
                }
            }
            if (ev is ProjectileSpec ps && double.IsNaN(speed)) speed = ps.SpeedMs;
            list.Add(ev);
        }
        return list;
    }

    // -------------------------------------------------------------- parallel

    private static void RunParallel(BenchOptions o, Action<ISimHarness, string> load, BenchSummary summary)
    {
        int p = o.Parallel;
        int rounds = Math.Clamp(o.Runs, 3, 10);
        var sims = new ISimHarness[p];
        var rngs = new Random[p];
        for (int i = 0; i < p; i++) { sims[i] = o.Factory(); rngs[i] = new Random(o.Seed + 1000 + i); }
        var batch = new List<double>();
        try
        {
            for (int round = -1; round < rounds; round++) // round -1 is a warm-up
            {
                for (int i = 0; i < p; i++) load(sims[i], o.Scenario.Scene);
                using var start = new ManualResetEventSlim(false);
                var done = new CountdownEvent(p);
                long t0 = 0;
                var threads = new Thread[p];
                for (int i = 0; i < p; i++)
                {
                    int k = i;
                    threads[i] = new Thread(() =>
                    {
                        start.Wait();
                        try { Hit(sims[k], o.Scenario, rngs[k], 0); } catch { }
                        done.Signal();
                    }) { IsBackground = true };
                    threads[i].Start();
                }
                t0 = Stopwatch.GetTimestamp();
                start.Set();
                done.Wait();
                double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                if (round >= 0) batch.Add(ms);
            }
        }
        finally { foreach (var s in sims) s.Dispose(); }
        batch.Sort();
        summary.ParallelInstances = p;
        summary.ParallelBatchMedianMs = Percentile(batch, 0.5);
        summary.ParallelRatioToSingleP95 = summary.P95Ms > 0 ? summary.ParallelBatchMedianMs / summary.P95Ms : null;
    }

    // ------------------------------------------------------------ statistics

    private static void FillStats(BenchSummary s, List<BenchHit> hits, double cold)
    {
        var ms = hits.Where(h => !h.Failed).Select(h => h.WallMs).OrderBy(x => x).ToList(); // failed hits are counted, not timed
        s.Runs = hits.Count;
        s.ColdFirstHitMs = cold;
        s.Timeouts = hits.Count(h => h.TimedOut);
        s.Failures = hits.Count(h => h.Failed);
        s.TotalSubSteps = hits.Sum(h => (double)h.SubSteps);
        var plc = hits.Where(h => !double.IsNaN(h.PeakLiveCells)).Select(h => h.PeakLiveCells).ToList();
        s.PeakLiveCells = plc.Count > 0 ? plc.Max() : double.NaN;
        if (ms.Count == 0) { s.MedianMs = s.P95Ms = s.MaxMs = s.MinMs = s.MeanMs = double.NaN; return; }
        s.MedianMs = Percentile(ms, 0.5);
        s.P95Ms = Percentile(ms, 0.95);
        s.MaxMs = ms[^1];
        s.MinMs = ms[0];
        s.MeanMs = ms.Average();
    }

    public static double Percentile(IReadOnlyList<double> sorted, double q)
    {
        if (sorted.Count == 0) return double.NaN;
        if (sorted.Count == 1) return sorted[0];
        double pos = q * (sorted.Count - 1);
        int lo = (int)Math.Floor(pos), hi = (int)Math.Ceiling(pos);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }

    private static void EvaluateTargets(BenchTargets? t, BenchSummary s, bool battle)
    {
        if (t == null) return;
        void Add(string name, double? aim, double measured)
        {
            if (aim is double a && !double.IsNaN(measured))
                s.Targets.Add(new TargetReport { Name = name, Aim = a, Measured = measured, Met = measured <= a });
        }
        if (battle)
        {
            Add("battleTotalMs", t.BattleTotalMs, s.BattleTotalMs ?? double.NaN);
            Add("battleCeilingMs", t.CeilingMs, s.BattleTotalMs ?? double.NaN);
            Add("p95Ms", t.P95Ms, s.P95Ms);
        }
        else
        {
            Add("medianMs", t.MedianMs, s.MedianMs);
            Add("p95Ms", t.P95Ms, s.P95Ms);
            Add("ceilingMs", t.CeilingMs, s.MaxMs);
        }
    }

    // ---------------------------------------------------------------- output

    /// <summary>NaN and infinity are written as null so bench.json stays plain JSON.</summary>
    private sealed class NanToNull : JsonConverter<double>
    {
        public override double Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => r.TokenType == JsonTokenType.Null ? double.NaN : r.GetDouble();
        public override void Write(Utf8JsonWriter w, double v, JsonSerializerOptions o)
        {
            if (double.IsFinite(v)) w.WriteNumberValue(v); else w.WriteNullValue();
        }
    }

    private static readonly JsonSerializerOptions JsonOut = new(SpecJson.Options) { Converters = { new NanToNull() }, WriteIndented = true };

    private static void Write(string dir, BenchSummary s, List<BenchHit> hits)
    {
        Directory.CreateDirectory(dir);
        var sb = new StringBuilder("index,wall_ms,steps,substeps,sim_time_s,timed_out,failed,aim_x_m,aim_y_m,speed_ms,min_health,peak_live_cells,health,error\n");
        string F(double v) => double.IsNaN(v) ? "" : v.ToString("G6", CultureInfo.InvariantCulture);
        foreach (var h in hits)
            sb.Append(CultureInfo.InvariantCulture, $"{h.Index},{F(h.WallMs)},{h.Steps},{h.SubSteps},{F(h.SimTimeS)},{(h.TimedOut ? 1 : 0)},{(h.Failed ? 1 : 0)},{F(h.AimXM)},{F(h.AimYM)},{F(h.SpeedMs)},{F(h.MinHealth)},{F(h.PeakLiveCells)},\"{h.Health}\",\"{h.Error?.Replace("\"", "'")}\"\n");
        File.WriteAllText(Path.Combine(dir, "bench.csv"), sb.ToString());
        File.WriteAllText(Path.Combine(dir, "bench.json"), JsonSerializer.Serialize(s, JsonOut));
    }

    public static string Format(BenchSummary s)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"bench: {s.Scenario} on {s.Scene}  [{s.Model}]  ({s.Mode}, {s.Runs} hits, threads cap {(s.ThreadCap?.ToString() ?? "unset")})");
        sb.AppendLine($"  median {s.MedianMs:F2} ms   p95 {s.P95Ms:F2} ms   max {s.MaxMs:F2} ms   cold first hit {s.ColdFirstHitMs:F2} ms");
        if (s.BattleTotalMs is double bt) sb.AppendLine($"  battle total {bt:F1} ms   first hit {s.BattleFirstHitMs:F2} ms   last hit {s.BattleLastHitMs:F2} ms");
        if (s.ParallelInstances is int pi) sb.AppendLine($"  {pi} parallel instances: batch median {s.ParallelBatchMedianMs:F2} ms = {s.ParallelRatioToSingleP95:F2} x single-hit p95");
        if (s.Timeouts > 0 || s.Failures > 0) sb.AppendLine($"  timeouts {s.Timeouts}, failures {s.Failures}");
        sb.AppendLine($"  health reported: {(s.HealthSupported ? "yes" : "no (sim does not implement ReadComponentHealth)")}   cpu: {s.Cpu} ({s.LogicalCores} logical)");
        foreach (var t in s.Targets)
            sb.AppendLine($"  aim {t.Name,-14} {t.Aim,8:F1}   measured {t.Measured,8:F2}   {(t.Met ? "met" : "MISSED (recorded, not a failure)")}");
        return sb.ToString();
    }

    public static string CpuName()
    {
        try
        {
            if (File.Exists("/proc/cpuinfo"))
                foreach (string line in File.ReadLines("/proc/cpuinfo"))
                    if (line.StartsWith("model name", StringComparison.OrdinalIgnoreCase))
                        return line[(line.IndexOf(':') + 1)..].Trim();
        }
        catch { }
        return RuntimeInformation.ProcessArchitecture.ToString();
    }

    private static string? TryGitCommit()
    {
        try
        {
            var psi = new ProcessStartInfo("git", "rev-parse --short HEAD") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi);
            if (p == null) return null;
            string o = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(2000);
            return p.ExitCode == 0 && o.Length > 0 ? o : null;
        }
        catch { return null; }
    }
}

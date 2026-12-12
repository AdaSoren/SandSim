using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using SandSim.Core.Harness;

namespace SandSim.Runner;

/// <summary>What a run produced.</summary>
public sealed class RunSummary
{
    public string Scenario { get; set; } = "";
    public string Harness { get; set; } = "";
    public string Scene { get; set; } = "";
    public double DurationS { get; set; }
    public double FinalSimTimeS { get; set; }
    public int OuterSteps { get; set; }
    public long TotalSubSteps { get; set; }
    public double WallTimeS { get; set; }
    public int AuditSamples { get; set; }
    public int EnergyGainFlags { get; set; }
    public double? FirstEnergyGainTimeS { get; set; }
    public double MaxUnexplainedEnergyJ { get; set; }
    public int MassDriftFlags { get; set; }
    public double MaxAbsMassDriftKg { get; set; }
    public bool AuditOk => EnergyGainFlags == 0 && MassDriftFlags == 0;
    public bool StepFailed { get; set; }
    public AuditTotals FinalAudit { get; set; }
    public Dictionary<string, double> FinalMetrics { get; set; } = new();
    public List<string> LaunchErrors { get; set; } = new();
    public List<string> Files { get; set; } = new();
    public Dictionary<string, double[]> RangesUsed { get; set; } = new();
}

/// <summary>Runs a scenario against a harness and writes PNG / CSV / JSON output.</summary>
public static class ScenarioRunner
{
    public static RunSummary Run(ISimHarness sim, Scenario scenario, string outputDir, Action<string>? log = null, bool loadScene = true)
    {
        Directory.CreateDirectory(outputDir);
        var sw = Stopwatch.StartNew();
        var summary = new RunSummary { Scenario = scenario.Name, Harness = sim.Name, Scene = scenario.Scene, DurationS = scenario.DurationS };
        File.WriteAllText(Path.Combine(outputDir, "scenario.json"), scenario.ToJson());

        var player = new ScenarioPlayer(sim, scenario, loadScene);
        foreach (var (spec, id, err) in player.Launched)
            if (err != null) summary.LaunchErrors.Add($"t={sim.SimTime:G6} {spec.Kind} '{spec.Name}': {err}");

        var overlays = scenario.SnapshotOverlays.Count > 0
            ? scenario.SnapshotOverlays.Where(o => sim.SupportedOverlays.Contains(o)).ToList()
            : sim.SupportedOverlays.ToList();
        var snapTimes = scenario.SnapshotTimesS.Where(t => t >= 0 && t <= scenario.DurationS).Distinct().OrderBy(t => t).ToList();
        if (snapTimes.Count == 0 || Math.Abs(snapTimes[^1] - scenario.DurationS) > 1e-12)
            snapTimes.Add(scenario.DurationS);

        var tracker = new AuditTracker(scenario.AuditRelativeTolerance);
        var metrics = new Dictionary<string, double>();
        // Rows are kept until the end so the CSV gets every metric that appeared at any time
        // (a sim may only report some metrics after an event, e.g. damage fractions).
        var rows = new List<(AuditSample S, StepResult Step, Dictionary<string, double> M)>();
        var field = new float[sim.Grid.CellCount];
        double sampleEvery = scenario.SampleIntervalS ?? 0;
        double nextSample = 0;
        int snapIndex = 0;
        StepResult last = default;
        int launchedSeen = player.Launched.Count;

        void Sample()
        {
            var s = tracker.Record(sim.ReadAudit());
            metrics.Clear();
            AddViewMetrics(sim, field, metrics);
            sim.ReadMetrics(metrics);
            rows.Add((s, last, new Dictionary<string, double>(metrics)));
        }

        Sample();
        nextSample = sampleEvery > 0 ? sampleEvery : 0;
        while (true)
        {
            while (snapIndex < snapTimes.Count && sim.SimTime >= snapTimes[snapIndex] - 1e-12)
            {
                WriteSnapshot(sim, scenario, overlays, outputDir, $"t{sim.SimTime:0.######}s", summary, field);
                snapIndex++;
            }
            if (player.Finished)
                break;
            double stopAt = snapIndex < snapTimes.Count ? snapTimes[snapIndex] : double.PositiveInfinity;
            if (sampleEvery > 0)
                stopAt = Math.Min(stopAt, nextSample);
            last = player.StepOnce(stopAt);
            summary.OuterSteps++;
            summary.TotalSubSteps += Math.Max(last.SubSteps, 0);
            if (last.Status != StepStatus.Ok || last.AdvancedS <= 0 && !player.Finished && player.NextLaunchTime > sim.SimTime)
            {
                summary.StepFailed = true;
                log?.Invoke($"Step failed or did not advance at t={sim.SimTime:G6}; stopping.");
                break;
            }
            for (; launchedSeen < player.Launched.Count; launchedSeen++)
            {
                var (spec, _, err) = player.Launched[launchedSeen];
                if (err != null) summary.LaunchErrors.Add($"t={sim.SimTime:G6} {spec.Kind} '{spec.Name}': {err}");
            }
            if (sampleEvery <= 0 || sim.SimTime >= nextSample - 1e-12 || player.Finished)
            {
                Sample();
                if (sampleEvery > 0)
                    while (nextSample <= sim.SimTime + 1e-12) nextSample += sampleEvery;
            }
        }

        File.WriteAllText(Path.Combine(outputDir, "audit.csv"), BuildCsv(rows));
        summary.Files.Add("audit.csv");

        WriteEvents(sim, scenario, outputDir, summary, field);

        summary.WallTimeS = sw.Elapsed.TotalSeconds;
        summary.FinalSimTimeS = sim.SimTime;
        summary.AuditSamples = tracker.Samples.Count;
        summary.EnergyGainFlags = tracker.EnergyGainCount;
        summary.FirstEnergyGainTimeS = double.IsNaN(tracker.FirstEnergyGainTime) ? null : tracker.FirstEnergyGainTime;
        summary.MaxUnexplainedEnergyJ = tracker.MaxUnexplainedEnergyJ;
        summary.MassDriftFlags = tracker.MassDriftCount;
        summary.MaxAbsMassDriftKg = tracker.MaxAbsMassDriftKg;
        summary.FinalAudit = sim.ReadAudit();
        summary.FinalMetrics = new Dictionary<string, double>(metrics);
        File.WriteAllText(Path.Combine(outputDir, "summary.json"), SpecJson.Serialize(summary));
        summary.Files.Add("summary.json");
        log?.Invoke($"{scenario.Name}: t={sim.SimTime:G6}s, {summary.OuterSteps} steps, audit {(summary.AuditOk ? "OK" : "FLAGGED")}, {summary.Files.Count} files -> {outputDir}");
        return summary;
    }

    private static string BuildCsv(List<(AuditSample S, StepResult Step, Dictionary<string, double> M)> rows)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var r in rows)
            foreach (var k in r.M.Keys) names.Add(k);
        var csv = new StringBuilder("t_s,mass_kg,energy_j,injected_mass_kg,injected_energy_j,energy_lost_j,mass_drift_kg,unexplained_energy_j,step_unexplained_gain_j,energy_gain_flag,mass_drift_flag,substeps,min_dt_s");
        foreach (var n in names) csv.Append(',').Append(n);
        csv.Append('\n');
        foreach (var (s, step, m) in rows)
        {
            var a = s.Totals;
            csv.Append(F(a.SimTimeS)).Append(',').Append(F(a.MassKg)).Append(',').Append(F(a.EnergyJ)).Append(',')
               .Append(F(a.InjectedMassKg)).Append(',').Append(F(a.InjectedEnergyJ)).Append(',').Append(F(a.EnergyLostJ)).Append(',')
               .Append(F(s.MassDriftKg)).Append(',').Append(F(s.UnexplainedEnergyJ)).Append(',').Append(F(s.StepUnexplainedGainJ)).Append(',')
               .Append(s.EnergyGainFlag ? 1 : 0).Append(',').Append(s.MassDriftFlag ? 1 : 0).Append(',')
               .Append(step.SubSteps).Append(',').Append(F(step.MinDtS));
            foreach (var n in names)
                csv.Append(',').Append(m.TryGetValue(n, out double v) ? F(v) : "");
            csv.Append('\n');
        }
        return csv.ToString();
    }

    /// <summary>Metrics every harness gets, read from overlays.</summary>
    private static void AddViewMetrics(ISimHarness sim, float[] field, Dictionary<string, double> metrics)
    {
        if (sim.ReadOverlay(OverlayKind.Material, field))
        {
            int n = 0;
            foreach (float v in field) if (v > 0) n++;
            metrics["view_nonvacuum_cells"] = n;
        }
        if (sim.SupportedOverlays.Contains(OverlayKind.Temperature) && sim.ReadOverlay(OverlayKind.Temperature, field))
            metrics["view_max_temperature_k"] = MaxFinite(field);
        if (sim.SupportedOverlays.Contains(OverlayKind.Pressure) && sim.ReadOverlay(OverlayKind.Pressure, field))
            metrics["view_max_pressure_pa"] = MaxFinite(field);
        if (sim.SupportedOverlays.Contains(OverlayKind.Damage) && sim.ReadOverlay(OverlayKind.Damage, field))
        {
            int n = 0;
            foreach (float v in field) if (v > 0) n++;
            metrics["view_damaged_cells"] = n;
        }
        int active = 0;
        foreach (var e in sim.Events) if (e.State is EventState.Pending or EventState.Running) active++;
        metrics["view_events_active"] = active;
        metrics["view_events_total"] = sim.Events.Count;
    }

    private static double MaxFinite(float[] a)
    {
        double m = 0;
        foreach (float v in a) if (float.IsFinite(v) && v > m) m = v;
        return m;
    }

    private static void WriteSnapshot(ISimHarness sim, Scenario sc, List<OverlayKind> overlays, string dir, string tag, RunSummary summary, float[] field)
    {
        string sub = Path.Combine(dir, "snapshots");
        Directory.CreateDirectory(sub);
        var rects = new List<DebugRect>();
        sim.ReadDebugRects(rects);
        foreach (var kind in overlays)
        {
            if (!sim.ReadOverlay(kind, field))
                continue;
            string name = $"{Slug(kind)}_{tag}.png";
            float[]? under = null;
            if (kind == OverlayKind.Dust)
            {
                under = new float[field.Length];
                if (!sim.ReadOverlay(OverlayKind.Material, under)) under = null;
            }
            WriteOverlayPng(Path.Combine(sub, name), kind, field, sim.Grid, sim.Materials, sc, kind == OverlayKind.ChunkDebug ? rects : null, summary, under);
            summary.Files.Add($"snapshots/{name}");
        }
    }

    private static void WriteEvents(ISimHarness sim, Scenario sc, string dir, RunSummary summary, float[] field)
    {
        var csv = new StringBuilder("id,kind,name,state,t0_s,t_end_s,merged_into,has_first_frame,has_last_frame\n");
        foreach (var e in sim.Events)
        {
            csv.Append(e.Id).Append(',').Append(e.Kind).Append(',').Append(Csv(e.Name)).Append(',').Append(e.State).Append(',')
               .Append(F(e.T0)).Append(',').Append(double.IsNaN(e.TEnd) ? "" : F(e.TEnd)).Append(',').Append(e.MergedIntoId).Append(',')
               .Append(e.HasFirstFrame ? 1 : 0).Append(',').Append(e.HasLastFrame ? 1 : 0).Append('\n');
            if (!sc.WriteEventFrames)
                continue;
            foreach (var which in new[] { EventFrameWhich.First, EventFrameWhich.Last })
            {
                var frame = sim.GetEventFrame(e.Id, which);
                if (frame == null) continue;
                string sub = Path.Combine(dir, "events");
                Directory.CreateDirectory(sub);
                var kinds = sc.SnapshotOverlays.Count > 0 ? sc.SnapshotOverlays : new List<OverlayKind> { OverlayKind.Material, OverlayKind.Temperature };
                foreach (var kind in kinds)
                {
                    var src = kind == OverlayKind.ChunkDebug ? OverlayKind.Material : kind;
                    if (!frame.Overlays.TryGetValue(src, out var data)) continue;
                    string name = $"event{e.Id}_{which.ToString().ToLowerInvariant()}_{Slug(kind)}.png";
                    frame.Overlays.TryGetValue(OverlayKind.Material, out var under);
                    WriteOverlayPng(Path.Combine(sub, name), kind, data, frame.Grid, sim.Materials, sc, frame.Rects, summary,
                        kind == OverlayKind.Dust ? under : null);
                    summary.Files.Add($"events/{name}");
                }
            }
        }
        File.WriteAllText(Path.Combine(dir, "events.csv"), csv.ToString());
        summary.Files.Add("events.csv");
    }

    public static (double Min, double Max, bool Log) RangeFor(OverlayKind kind, Scenario sc)
    {
        var (min, max, log) = OverlayColorizer.DefaultRange(kind);
        if (sc.Ranges.TryGetValue(kind, out var r) && r.Length >= 2)
        {
            min = r[0]; max = r[1];
            if (r.Length >= 3) log = r[2] != 0;
        }
        return (min, max, log);
    }

    private static void WriteOverlayPng(string path, OverlayKind kind, float[] data, GridInfo grid, IReadOnlyList<MaterialInfo> mats,
        Scenario sc, List<DebugRect>? rects, RunSummary summary, float[]? materialUnder = null)
    {
        var (min, max, log) = RangeFor(kind, sc);
        if (!OverlayColorizer.IsCategorical(kind))
            summary.RangesUsed[Slug(kind)] = new[] { min, max, log ? 1 : 0 };
        var rgba = new byte[grid.CellCount * 4];
        if (kind == OverlayKind.Dust && materialUnder != null && materialUnder.Length >= grid.CellCount)
        {
            // dust is see-through: draw the material view, then blend the dust over it
            OverlayColorizer.Render(OverlayKind.Material, materialUnder.AsSpan(0, grid.CellCount), mats, 0, 1, false, rgba);
            OverlayColorizer.BlendDust(data.AsSpan(0, grid.CellCount), mats, rgba);
        }
        else
            OverlayColorizer.Render(kind, data.AsSpan(0, grid.CellCount), mats, min, max, log, rgba);
        int scale = sc.PngScale ?? Math.Clamp((int)Math.Ceiling(512.0 / Math.Max(grid.Width, grid.Height)), 1, 8);
        var big = OverlayColorizer.Upscale(rgba, grid.Width, grid.Height, scale);
        if (rects != null && (kind == OverlayKind.ChunkDebug || rects.Any(r => r.Kind == DebugRectKind.EventFrame)))
        {
            var draw = kind == OverlayKind.ChunkDebug ? rects : rects.Where(r => r.Kind == DebugRectKind.EventFrame).ToList();
            OverlayColorizer.DrawRects(draw, big, grid.Width * scale, grid.Height * scale, scale);
        }
        PngWriter.Write(path, big, grid.Width * scale, grid.Height * scale);
    }

    public static string Slug(OverlayKind k) => k switch
    {
        OverlayKind.ComponentId => "component_id",
        OverlayKind.ChunkDebug => "chunk_debug",
        _ => k.ToString().ToLowerInvariant(),
    };

    private static string F(double v) => v.ToString("G9", CultureInfo.InvariantCulture);

    private static string Csv(string s) => s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
}

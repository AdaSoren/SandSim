using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

public class Probe
{
    private readonly ITestOutputHelper _log;
    public Probe(ITestOutputHelper log) { _log = log; }

    [Fact]
    public void EnergyTrace()
    {
        if (Environment.GetEnvironmentVariable("PROBE") != "1") return; // developer probe: PROBE=1 to run
        string scene = Environment.GetEnvironmentVariable("PROBE_SCENE") ?? "plate";
        double v = double.Parse(Environment.GetEnvironmentVariable("PROBE_V") ?? "1000");
        double ty = double.Parse(Environment.GetEnvironmentVariable("PROBE_TY") ?? "1.0");
        double tx = double.Parse(Environment.GetEnvironmentVariable("PROBE_TX") ?? "1.5");
        double mass = double.Parse(Environment.GetEnvironmentVariable("PROBE_M") ?? "0.05");
        using var sim = Kit.Load(scene);
        var s = sim.Sim;
        var spec = Kit.Slug(v, tx, ty, mass: mass, startDistance: double.Parse(Environment.GetEnvironmentVariable("PROBE_SD") ?? "0.3"));
        Assert.True(sim.TryLaunchEvent(spec, out int id, out _));
        var a0 = sim.ReadAudit();
        s.DebugClusters = true;
        double prevGain = 0;
        double dt = double.Parse(Environment.GetEnvironmentVariable("PROBE_DT") ?? (Math.Min(1e-4, 0.3 / v / 10)).ToString("R"));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int k = 0; k < 20000; k++)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var en0 = (double[])s.Gas.En.Clone();
            var r = sim.Step(dt);
            if (Environment.GetEnvironmentVariable("PROBE_DIFF") == "1")
            {
                int wi = -1; double wd = 0, sum = 0; int nch = 0;
                for (int i = 0; i < s.W.N; i++) { double d = s.Gas.En[i] - en0[i]; if (d != 0) { nch++; sum += d; } if (Math.Abs(d) > Math.Abs(wd)) { wd = d; wi = i; } }
                if (wi >= 0) _log.WriteLine($"  dEn: {nch} cells changed, sum {sum:E3} J, largest {wd:E3} J at ({wi % s.W.W},{wi / s.W.W}) of En {en0[wi]:E4}");
            }
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (r.SubSteps > 2000) foreach (var b in s.Bodies) _log.WriteLine($"   body {b.Id} {b.Kind} ev={b.EventId} n={b.Count} m={b.Mass:E2} v=({b.Vx:F1},{b.Vy:F1}) w={b.Omega:E2} R={b.Radius:E2} contact={b.InContact} sleep={b.Sleeping} at ({b.X:F3},{b.Y:F3})");
            if (ms > 5) _log.WriteLine($"  step {k} t={s.Time:E3}: {ms:F1} ms, sub={r.SubSteps}, P={s.P.Count}, live={s.Metrics()["live_cells"]}, bodies={s.Bodies.Count}, frames={sim.EventFrameCount(id)}");
            var a = sim.ReadAudit();
            double gain = a.EnergyJ - a0.EnergyJ - (a.InjectedEnergyJ - a0.InjectedEnergyJ);
            if (Math.Abs(gain - prevGain) > 1e-3 || k % 200 == 0)
                _log.WriteLine($"k={k} t={s.Time:E3} gain={gain:E3} d={gain - prevGain:E3} P={s.P.Count} live={s.Metrics()["live_cells"]} bodies={s.Bodies.Count} ev={sim.Events[0].State} sub={r.SubSteps}");
            if (Math.Abs(gain - prevGain) > 1e6)
            {
                double ec = 0, eg = 0, eb = 0; int gi = -1; double gmax = 0;
                for (int i = 0; i < s.W.N; i++) { ec += s.W.Energy[i]; eg += s.Gas.En[i]; if (Math.Abs(s.Gas.En[i]) > gmax) { gmax = Math.Abs(s.Gas.En[i]); gi = i; } }
                foreach (var b in s.Bodies) eb += b.InternalEnergy + b.KineticEnergy;
                _log.WriteLine($"   cells {ec:E3} gas {eg:E3} bodies {eb:E3} lost {s.LostEnergy:E3} inj {s.InjEnergy:E3}; max gas cell {gi % s.W.W},{gi / s.W.W} En {s.Gas.En[Math.Max(gi, 0)]:E3} m {s.Gas.Total[Math.Max(gi, 0)]:E3} kind {s.W.Kind[Math.Max(gi, 0)]}");
                foreach (var b in s.Bodies) if (Math.Abs(b.InternalEnergy + b.KineticEnergy) > 1e8) _log.WriteLine($"   body {b.Id} {b.Kind} E {b.InternalEnergy:E3} KE {b.KineticEnergy:E3} m {b.Mass:E3} n {b.Count} I {b.Inertia:E3} w {b.Omega:E3} v ({b.Vx:E3},{b.Vy:E3}) ev {b.EventId} cs {b.CellSize}");
            }
            prevGain = gain;
            if (sim.Events[0].State is not (EventState.Pending or EventState.Running)) break;
        }
        foreach (var l in s.TraceLog.Skip(Math.Max(0, s.TraceLog.Count - int.Parse(Environment.GetEnvironmentVariable("PROBE_TAIL") ?? "80")))) _log.WriteLine("TRACE " + l);
        var st = new EventStats(); sim.TryGetEventStats(id, out st);
        _log.WriteLine($"wall {sw.ElapsedMilliseconds} ms; event {st.WallMs:F1} ms, substeps {st.SubSteps}, peak {st.PeakLiveCells}");
        foreach (var h in Kit.Health(sim).Values) _log.WriteLine($"comp {h.ComponentId} health {h.Health:F4} mass {h.MassRemainingKg:F4}");
        var bl = new List<BodyState>(); sim.ReadBodies(bl);
        foreach (var b in bl) _log.WriteLine($"body {b.Id} {b.Kind} m={b.MassKg:F4} v=({b.VxMs:F1},{b.VyMs:F1}) cells={b.CellCount}");
        foreach (var kv in Kit.Metrics(sim)) _log.WriteLine($"{kv.Key} = {kv.Value}");
    }
}

public class ProbeScene
{
    private readonly ITestOutputHelper _log;
    public ProbeScene(ITestOutputHelper log) { _log = log; }

    [Fact]
    public void StepScene()
    {
        if (Environment.GetEnvironmentVariable("PROBE") != "1") return;
        string sceneName = Environment.GetEnvironmentVariable("PROBE_SCENE") ?? "ship-fighter";
        var spec0 = SceneFiles.Find(sceneName.Replace("-lid", ""), new[] { Kit.ScenesDir })!;
        if (sceneName == "column-lid") spec0.Ops.Insert(spec0.Ops.Count - 1, new SceneOpSpec { Label = "lid", Component = "walls", XM = 0.2, YM = 1.6, WM = 0.6, HM = 0.04, Material = "aluminium", Bond = "structure", Op = "rect" });
        if (Environment.GetEnvironmentVariable("PROBE_GLEFT") == "1") spec0.Gravity = new GravitySpec { Kind = GravityKind.Uniform, Ax = -9.81 };
        if (Environment.GetEnvironmentVariable("PROBE_ZEROG") == "1") spec0.Gravity = new GravitySpec { Kind = GravityKind.None };
        using var sim = new SandSimHarness();
        Assert.True(sim.TryLoadSceneSpec(spec0, out var lerr), lerr);
        var s = sim.Sim;
        if (Environment.GetEnvironmentVariable("PROBE_NOTHERMAL") == "1") s.ThermalIntervalS = 1e9;
        if (Environment.GetEnvironmentVariable("PROBE_FE") == "1") s.Cfg.GasRk2 = false;
        if (Environment.GetEnvironmentVariable("PROBE_OPEN") == "1")
            foreach (int i in Enumerable.Range(0, s.W.N).Where(i => s.W.Comp[i] == 2 && s.W.Mass[i] > 0).ToList()) sim.Paint(PaintOp.Vacuum(i % s.W.W, i / s.W.W, 0));
        if (Environment.GetEnvironmentVariable("PROBE_BLOB") == "1") { int bx = s.W.W / 2, by = s.W.H / 2 + 10; sim.Paint(PaintOp.Heat(bx, by, 3, 100)); }
        double Centroid() { double q = 0, qy = 0, mt = 0, mm = 0; for (int i = 0; i < s.W.N; i++) if (s.Gas.Total[i] > 0) { mt += s.Gas.Total[i] * s.GasTemperature(i); mm += s.Gas.Total[i]; } double tm = mt / Math.Max(mm, 1e-30); for (int i = 0; i < s.W.N; i++) if (s.Gas.Total[i] > 0) { double ex = Math.Max(0, s.GasTemperature(i) - tm); q += s.Gas.Total[i] * ex; qy += s.Gas.Total[i] * ex * s.W.Centre(i % s.W.W, i / s.W.W).Y; } return qy / Math.Max(q, 1e-30); }
        _log.WriteLine($"  hot centroid y {Centroid():F3}");
        int watch = Environment.GetEnvironmentVariable("PROBE_WATCH") is string ws ? s.W.Idx(int.Parse(ws.Split(',')[0]), int.Parse(ws.Split(',')[1])) : -1;
        double dt = double.Parse(Environment.GetEnvironmentVariable("PROBE_DT") ?? "1e-3");
        int steps = int.Parse(Environment.GetEnvironmentVariable("PROBE_STEPS") ?? "3");
        int Bad() { int b = 0; for (int i = 0; i < s.W.N; i++) if (s.Gas.Total[i] > 0 && (s.W.Kind[i] != CellKind.Empty || s.W.BodyAt[i] != 0)) b++; return b; }
        _log.WriteLine($"gas in non-open cells at load: {Bad()}");
        for (int k = 0; k < steps; k++)
        {
            _log.WriteLine($"  bad before step {k}: {Bad()}");
            { double mt = 0, mm = 0, ct = 0, cn = 0; for (int i = 0; i < s.W.N; i++) { if (s.Gas.Total[i] > 0) { mt += s.Gas.Total[i] * s.GasTemperature(i); mm += s.Gas.Total[i]; } if (s.W.Mass[i] > 0 && s.Mats[s.W.Mat[i]].Name == "copper") { ct += s.Mats[s.W.Mat[i]].TemperatureFromE(s.W.Energy[i] / s.W.Mass[i]); cn++; } }
              { double rx = 0, rm = 0; int ng = 0; for (int i = 0; i < s.W.N; i++) if (s.W.Kind[i] == CellKind.Granular) { ng++; rm += s.W.Mass[i]; rx += s.W.Mass[i] * (i % s.W.W); } if (ng > 0) _log.WriteLine($"  granular {ng}, mean x {rx / rm:F2}"); }
              _log.WriteLine($"  mean gas T {mt / Math.Max(mm, 1e-30):F2}, mean copper T {ct / Math.Max(cn, 1):F1}, lost {s.LostEnergy:E3}"); }
            long u0 = s.GasCellUpdates;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var en0 = (double[])s.Gas.En.Clone();
            var r = sim.Step(dt);
            if (Environment.GetEnvironmentVariable("PROBE_DIFF") == "1")
            {
                int wi = -1; double wd = 0, sum = 0; int nch = 0;
                for (int i = 0; i < s.W.N; i++) { double d = s.Gas.En[i] - en0[i]; if (d != 0) { nch++; sum += d; } if (Math.Abs(d) > Math.Abs(wd)) { wd = d; wi = i; } }
                if (wi >= 0) _log.WriteLine($"  dEn: {nch} cells changed, sum {sum:E3} J, largest {wd:E3} J at ({wi % s.W.W},{wi / s.W.W}) of En {en0[wi]:E4}");
            }
            if (watch >= 0 && s.Gas.Total[watch] > 0 && Environment.GetEnvironmentVariable("PROBE_WATCHV") == "1")
            {
                for (int dyy = -5; dyy <= 5; dyy += 1) { int j = watch + dyy * s.W.W; if (s.Gas.Total[j] > 0) _log.WriteLine($"    dy {dyy}: T {s.GasTemperature(j):F1} rho {s.Gas.Total[j] / s.W.CellVolume:F4} p {s.GasPressure(j):F1} vy {s.Gas.My[j] / s.Gas.Total[j]:F4}"); }
            }
            if (watch >= 0 && s.Gas.Total[watch] > 0)
            {
                string wl = "";
                for (int d = 0; d < 8; d += 2) { int j = watch + World.DX[d] + World.DY[d] * s.W.W; wl += s.W.Mass[j] > 0 ? $" [{s.Mats[s.W.Mat[j]].Name[..3]} {s.Mats[s.W.Mat[j]].TemperatureFromE(s.W.Energy[j] / s.W.Mass[j]):F1}]" : s.Gas.Total[j] > 0 ? $" gas {s.GasTemperature(j):F1}" : " vac"; }
                _log.WriteLine($"  watch T {s.GasTemperature(watch):F2} rho {s.Gas.Total[watch] / s.W.CellVolume:F3} | E,S,W,N:{wl}");
            }
            _log.WriteLine($"step {k}: {sw.ElapsedMilliseconds} ms, substeps {r.SubSteps}, minDt {r.MinDtS:E2}, gas cell updates {s.GasCellUpdates - u0}, vaporised {s.VaporisedMass:E3}");
        }
        if (Environment.GetEnvironmentVariable("PROBE_MAP") == "1")
            for (int y = 0; y < s.W.H; y += 2) { var sb = new System.Text.StringBuilder(); for (int x = 0; x < s.W.W; x++) { int i = s.W.Idx(x, y); sb.Append(s.W.Kind[i] == CellKind.Granular ? 'o' : s.W.Kind[i] == CellKind.Solid ? '#' : '.'); } if (sb.ToString().Trim('.').Length > 0) _log.WriteLine(sb.ToString()); }
        _log.WriteLine($"  hot centroid y {Centroid():F3}");
        double vmax = 0, tmax = 0, tmin = 1e9; int gc = 0;
        for (int i = 0; i < s.W.N; i++) if (s.Gas.Total[i] > 0) { gc++; double t = s.GasTemperature(i); tmax = Math.Max(tmax, t); tmin = Math.Min(tmin, t); vmax = Math.Max(vmax, Math.Sqrt(s.Gas.Mx[i] * s.Gas.Mx[i] + s.Gas.My[i] * s.Gas.My[i]) / s.Gas.Total[i]); }
        _log.WriteLine($"gas cells {gc}, T {tmin:F1}..{tmax:F1}, vmax {vmax:F2}");
        if (Environment.GetEnvironmentVariable("PROBE_BOX") is string boxs)
        {
            var q = boxs.Split(',').Select(double.Parse).ToArray();
            double inM = 0, outM = 0; int outC = 0;
            for (int i = 0; i < s.W.N; i++) { if (s.Gas.Total[i] <= 0) continue; var (cx, cy) = s.W.Centre(i % s.W.W, i / s.W.W); if (cx > q[0] && cx < q[1] && cy > q[2] && cy < q[3]) inM += s.Gas.Total[i]; else { outM += s.Gas.Total[i]; outC++; } }
            _log.WriteLine($"  gas inside box {inM:E4} kg, outside {outM:E4} kg in {outC} cells; audit outflow? InjMass {s.ReadAudit().InjectedMassKg:E4}");
            int hot = -1; double ht = 0; for (int i = 0; i < s.W.N; i++) if (s.Gas.Total[i] > 0 && s.GasTemperature(i) > ht) { ht = s.GasTemperature(i); hot = i; }
            int fast = -1; double fv = 0; for (int i = 0; i < s.W.N; i++) if (s.Gas.Total[i] > 0) { double v = Math.Sqrt(s.Gas.Mx[i] * s.Gas.Mx[i] + s.Gas.My[i] * s.Gas.My[i]) / s.Gas.Total[i]; if (v > fv) { fv = v; fast = i; } }
            _log.WriteLine($"  hottest at {s.W.Centre(hot % s.W.W, hot / s.W.W)} {ht:F0} K; fastest at {s.W.Centre(fast % s.W.W, fast / s.W.W)} {fv:F1} m/s");
        }
        { double my = 0, myAbs = 0; for (int i = 0; i < s.W.N; i++) { my += s.Gas.My[i]; myAbs += Math.Abs(s.Gas.My[i]); } _log.WriteLine($"  sum My {my:E3}, sum |My| {myAbs:E3}, HasGravity {s.HasGravity}, grav {s.GravKind}"); }
        for (int sp = 0; sp < s.Gas.Species.Count; sp++) { double tm = 0; for (int i = 0; i < s.W.N; i++) tm += s.Gas.Rho[sp][i]; _log.WriteLine($"  species {s.Mats[s.Gas.Species[sp]].Name}: {tm:E4} kg"); }
        int worst = -1; double wt = 0;
        for (int i = 0; i < s.W.N; i++) if (s.Gas.Total[i] > 0 && s.GasTemperature(i) > wt) { wt = s.GasTemperature(i); worst = i; }
        if (worst >= 0)
        {
            int x = worst % s.W.W, y = worst / s.W.W;
            for (int yy = y - 2; yy <= y + 2; yy++)
            {
                var line = "";
                for (int xx = x - 3; xx <= x + 3; xx++)
                {
                    if (!s.W.InGrid(xx, yy)) { line += " [edge]"; continue; }
                    int c = s.W.Idx(xx, yy);
                    if (s.W.Kind[c] != CellKind.Empty) { line += $" [{s.Mats[s.W.Mat[c]].Name[..3]}]"; continue; }
                    double m = s.Gas.Total[c];
                    line += m > 0 ? $" {m / s.W.CellVolume:E1}/{s.GasTemperature(c):F0}" : " vac";
                }
                _log.WriteLine(line);
            }
        }
    }
}

public class ProbeHabitat
{
    private readonly Xunit.Abstractions.ITestOutputHelper _log;
    public ProbeHabitat(Xunit.Abstractions.ITestOutputHelper log) { _log = log; }
    [Fact]
    public void Plug()
    {
        if (Environment.GetEnvironmentVariable("PROBE") != "1") return;
        using var sim = Kit.Load("habitat");
        var s = sim.Sim;
        for (int y = 50; y <= 55; y++)
        {
            var line = $"y{y}:";
            for (int x = 120; x <= 127; x++) { int i = s.W.Idx(x, y); var (cx, cy) = s.W.Centre(x, y); line += $" ({cx:F2},{cy:F2}) c{s.W.Comp[i]} m{(s.W.Mass[i] > 0 ? 1 : 0)} g{(s.Gas.Total[i] > 0 ? 1 : 0)}"; }
            _log.WriteLine(line);
        }
    }
}

public class ProbeTwin
{
    private readonly Xunit.Abstractions.ITestOutputHelper _log;
    public ProbeTwin(Xunit.Abstractions.ITestOutputHelper log) { _log = log; }
    [Fact]
    public void Diff()
    {
        if (Environment.GetEnvironmentVariable("PROBE") != "1") return;
        using var a = Kit.Load("habitat");
        using var b = Kit.Load("habitat");
        b.Sim.ThermalIntervalS = 1e9;
        foreach (var sim in new[] { a, b })
            foreach (int i in Enumerable.Range(0, sim.Sim.W.N).Where(i => sim.Sim.W.Comp[i] == 2 && sim.Sim.W.Mass[i] > 0).ToList()) sim.Paint(PaintOp.Vacuum(i % sim.Sim.W.W, i / sim.Sim.W.W, 0));
        double dt = 2.5e-4;
        for (int k = 0; k < 24; k++)
        {
            a.Step(dt); b.Step(dt);
            var sa = a.Sim; var sb = b.Sim;
            var diffs = new List<(double d, int i)>();
            for (int i = 0; i < sa.W.N; i++)
            {
                double d = Math.Abs(sa.Gas.En[i] - sb.Gas.En[i]) + Math.Abs(sa.Gas.Mx[i] - sb.Gas.Mx[i]) * 300 + Math.Abs(sa.Gas.My[i] - sb.Gas.My[i]) * 300 + Math.Abs(sa.Gas.Total[i] - sb.Gas.Total[i]) * 3e5;
                if (d > 0) diffs.Add((d, i));
            }
            diffs.Sort((x, y) => y.d.CompareTo(x.d));
            string top = string.Join(" ", diffs.Take(6).Select(p => $"({p.i % sa.W.W},{p.i / sa.W.W}):{p.d:E1}{(sa.W.Mass[p.i] > 0 ? "S" : "")}[Ta {(sa.Gas.Total[p.i] > 0 ? sa.GasTemperature(p.i) : 0):F0} Tb {(sb.Gas.Total[p.i] > 0 ? sb.GasTemperature(p.i) : 0):F0}]"));
            _log.WriteLine($"t={sa.Time * 1000:F2} ms: {diffs.Count} cells differ; top {top}");
        }
    }
}

public class ProbeOrifice
{
    private readonly Xunit.Abstractions.ITestOutputHelper _log;
    public ProbeOrifice(Xunit.Abstractions.ITestOutputHelper log) { _log = log; }
    [Fact]
    public void Resolution()
    {
        if (Environment.GetEnvironmentVariable("PROBE") != "1") return;
        double cell = double.Parse(Environment.GetEnvironmentVariable("PROBE_CELL") ?? "0.02");
        var spec = SceneFiles.Find("habitat", new[] { Kit.ScenesDir })!;
        spec.CellSizeM = cell;
        using var sim = new SandSimHarness();
        Assert.True(sim.TryLoadSceneSpec(spec, out var err), err);
        var s = sim.Sim;
        double Interior() { double m = 0; for (int i = 0; i < s.W.N; i++) { var (x, y) = s.W.Centre(i % s.W.W, i / s.W.W); if (x > 0.53 && x < 2.47 && y > 0.53 && y < 1.47) m += s.Gas.Total[i]; } return m; }
        double m0 = Interior();
        foreach (int i in Enumerable.Range(0, s.W.N).Where(i => s.W.Comp[i] == 2 && s.W.Mass[i] > 0).ToList()) sim.Paint(PaintOp.Vacuum(i % s.W.W, i / s.W.W, 0));
        double ma = 0, ta = 0;
        for (int k = 1; k <= 80; k++)
        {
            sim.Step(0.001);
            if (k == 30) { ma = Interior(); ta = s.Time; }
        }
        double mb = Interior(), tb = s.Time;
        double rate = (ma - mb) / (tb - ta), p = 101325 * 0.5 * (ma + mb) / m0;
        double t0 = 293 * Math.Pow(p / 101325, 0.4 / 1.4), g = 1.4;
        double est = 0.02 * s.Depth * p * Math.Sqrt(g / (287 * t0)) * Math.Pow(2 / (g + 1), (g + 1) / (2 * (g - 1)));
        _log.WriteLine($"cell {cell}: leak {rate * 1000:F3} g/s, choked Cd=1 {est * 1000:F3} g/s, ratio {rate / est:F3}");
    }
}

public class ProbeHyper
{
    private readonly Xunit.Abstractions.ITestOutputHelper _log;
    public ProbeHyper(Xunit.Abstractions.ITestOutputHelper log) { _log = log; }
    [Fact]
    public void Plate15()
    {
        if (Environment.GetEnvironmentVariable("PROBE") != "1") return;
        using var sim = Kit.Load("plate");
        var s = sim.Sim;
        if (Environment.GetEnvironmentVariable("PROBE_HLLE") == "1") s.Cfg.GasHllc = false;
        if (Environment.GetEnvironmentVariable("PROBE_NOLM") == "1") s.Cfg.GasLowMach = false;
        var spec = Kit.Slug(15000, 1.5, 1.0, radius: 0.015, mass: 0.05, startDistance: 0.6);
        Assert.True(sim.TryLaunchEvent(spec, out int id, out string? err), err);
        double dt = double.Parse(Environment.GetEnvironmentVariable("PROBE_DT") ?? "2e-6");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long g0 = s.GasCellUpdates; long sub = 0; double lastT = 0;
        for (int k = 0; k < 200000; k++)
        {
            var r = sim.Step(dt); sub += r.SubSteps;
            {
                string bad = "";
                for (int i = 0; i < s.W.N && bad == ""; i++)
                {
                    if (double.IsNaN(s.Gas.Total[i]) || double.IsNaN(s.Gas.En[i]) || double.IsNaN(s.Gas.Mx[i])) bad = $"gas NaN at ({i % s.W.W},{i / s.W.W})";
                    else if (double.IsNaN(s.W.Mass[i]) || double.IsNaN(s.W.Energy[i])) bad = $"cell NaN at ({i % s.W.W},{i / s.W.W}) kind {s.W.Kind[i]}";
                }
                for (int i = 0; i < s.P.Count && bad == ""; i++) if (s.P.Alive(i) && s.P.M[i] > 0 && (s.P.E[i] / s.P.M[i] > 1e9 || Math.Abs(s.P.Vx[i]) + Math.Abs(s.P.Vy[i]) > 2e5)) bad = $"particle hot/fast {i} e/m {s.P.E[i] / s.P.M[i]:E3} v {s.P.Vx[i]:E3},{s.P.Vy[i]:E3} m {s.P.M[i]:E3} flags {s.P.Flags[i]}";
                for (int i = 0; i < s.W.N && bad == ""; i++) if (s.Gas.Total[i] > 0 && s.Gas.En[i] > 1e10 * s.Gas.Total[i]) bad = $"gas hot ({i % s.W.W},{i / s.W.W}) e/m {s.Gas.En[i] / s.Gas.Total[i]:E3}";
                for (int i = 0; i < s.P.Count && bad == ""; i++) if (s.P.Alive(i) && (double.IsNaN(s.P.X[i]) || double.IsNaN(s.P.E[i]) || double.IsNaN(s.P.Vx[i]) || double.IsNaN(s.P.M[i]))) bad = $"particle NaN {i}";
                foreach (var b in s.Bodies) if (bad == "" && (double.IsNaN(b.X) || double.IsNaN(b.Vx))) bad = $"body NaN {b.Id}";
                if (bad != "") { _log.WriteLine($"k {k} t {s.Time * 1e6:F2} us: FIRST NaN: {bad}; gas substeps {r.SubSteps}"); break; }
            }
            if (Environment.GetEnvironmentVariable("PROBE_PSTAT") == "1")
            {
                int na = 0; double mmin = 1e9, vmax = 0, emax = 0;
                for (int i = 0; i < s.P.Count; i++) if (s.P.Alive(i)) { na++; mmin = Math.Min(mmin, s.P.M[i]); vmax = Math.Max(vmax, Math.Sqrt(s.P.Vx[i] * s.P.Vx[i] + s.P.Vy[i] * s.P.Vy[i])); emax = Math.Max(emax, s.P.E[i] / Math.Max(s.P.M[i], 1e-30)); }
                int gc = 0; double gm = 0; for (int i = 0; i < s.W.N; i++) if (s.Gas.Total[i] > 0) { gc++; gm += s.Gas.Total[i]; }
                _log.WriteLine($"  k {k} alive {na} mmin {mmin:E3} vmax {vmax:E3} e/m max {emax:E3} gas cells {gc} gas mass {gm:E3} vap {s.VaporisedMass:E3}");
            }
            bool active = sim.Events.First(e => e.Id == id).State is EventState.Pending or EventState.Running;
            if (k % 500 == 0 || !active || sw.Elapsed.TotalSeconds - lastT > 10)
            {
                lastT = sw.Elapsed.TotalSeconds;
                int gc = 0; double tmax = 0; for (int i = 0; i < s.W.N; i++) if (s.Gas.Total[i] > 0) { gc++; tmax = Math.Max(tmax, s.GasTemperature(i)); }
                _log.WriteLine($"k {k} t {s.Time * 1000:F3} ms wall {sw.ElapsedMilliseconds} ms substeps {sub} gas updates {s.GasCellUpdates - g0} gas cells {gc} Tmax {tmax:F0} particles {s.P.Count} active {active}");
            }
            if (!active || sw.Elapsed.TotalSeconds > 120) break;
        }
    }
}

public class ProbeFighterHit
{
    private readonly Xunit.Abstractions.ITestOutputHelper _log;
    public ProbeFighterHit(Xunit.Abstractions.ITestOutputHelper log) { _log = log; }
    [Fact]
    public void Hit()
    {
        if (Environment.GetEnvironmentVariable("PROBE") != "1") return;
        using var sim = Kit.Load("ship-fighter");
        var s = sim.Sim;
        double v = double.Parse(Environment.GetEnvironmentVariable("PROBE_V") ?? "300");
        var spec = Kit.Slug(v, 3.0, 2.75, dirDeg: -90, radius: 0.01, mass: null, startDistance: 0.9);
        Assert.True(sim.TryLaunchEvent(spec, out int id, out string? err), err);
        for (int k = 0; k < 40; k++)
        {
            var r = sim.Step(0.001);
            var ev = sim.Events.First(e => e.Id == id);
            string bodies = string.Join(" ", s.Bodies.Select(b => $"[{b.Id} ev{b.EventId} y {b.Y:F3} vy {b.Vy:F1} m {b.Mass:E2}]"));
            _log.WriteLine($"k {k} t {s.Time:F3} state {ev.State} sub {r.SubSteps} bodies {bodies} outflow {s.ReadAudit().MassKg:E4}");
            if (ev.State is not (EventState.Pending or EventState.Running)) break;
        }
    }
}

public class ProbeBlock
{
    private readonly Xunit.Abstractions.ITestOutputHelper _log;
    public ProbeBlock(Xunit.Abstractions.ITestOutputHelper log) { _log = log; }
    [Fact]
    public void Run()
    {
        if (Environment.GetEnvironmentVariable("PROBE") != "1") return;
        var sc = Scenario.Load(System.IO.Path.Combine(Kit.AcceptDir, Environment.GetEnvironmentVariable("PROBE_FILE") ?? "b4-momentum-1000ms.json"));
        using var sim = Kit.Load(sc.Scene);
        var s = sim.Sim;
        string B() => string.Join(" ", s.Bodies.Select(b => $"[{b.Id} {b.Kind} ev{b.EventId} n{b.Count} m {b.Mass:F3} x {b.X:F3} vx {b.Vx:F3} w {b.Omega:F3} sl {b.Sleeping}]"));
        int G() { int n = 0; for (int i = 0; i < s.W.N; i++) if (s.W.Kind[i] != CellKind.Empty) n++; return n; }
        _log.WriteLine($"load: bodies {B()} grid cells {G()}");
        Assert.True(sim.TryLaunchEvent(sc.Events[0], out int id, out string? err), err);
        double dt = sc.StepDtS ?? 1e-3;
        for (int k = 0; sim.SimTime < sc.DurationS - 1e-12; k++)
        {
            sim.Step(dt);
            var ev = sim.Events.First(e => e.Id == id);
            if (k < 5 || k % 50 == 0) _log.WriteLine($"k {k} t {sim.SimTime:F4} {ev.State} particles {s.P.Count} grid {G()} bodies {B()} peakP {s.Events.First(q => q.Id == id).PeakParticles} frames {s.Events.First(q => q.Id == id).Frames.Count} contacted {s.Events.First(q => q.Id == id).Contacted} err {s.LastError}");
        }
        _log.WriteLine($"end: bodies {B()} grid cells {G()} px {s.Metrics()[MetricKeys.MomentumX]:F4}");
    }
}

public class ScenarioProbe
{
    private readonly ITestOutputHelper _log;
    public ScenarioProbe(ITestOutputHelper log) { _log = log; }

    [Fact]
    public void Run()
    {
        string? file = Environment.GetEnvironmentVariable("SPROBE");
        if (file == null) return; // developer probe: SPROBE=<scenario file> to run
        var sc = Scenario.Load(System.IO.Path.Combine(Kit.AcceptDir, file));
        using var sim = Kit.Load(sc.Scene);
        var s = sim.Sim;
        Assert.True(sim.TryLaunchEvent(sc.Events[0], out int id, out string? err), err);
        double dt = double.Parse(Environment.GetEnvironmentVariable("SPROBE_DT") ?? (sc.StepDtS ?? 1e-3).ToString("R"));
        int every = int.Parse(Environment.GetEnvironmentVariable("SPROBE_EVERY") ?? "1");
        double dur = double.Parse(Environment.GetEnvironmentVariable("SPROBE_T") ?? sc.DurationS.ToString("R"));
        for (int k = 0; k * dt < dur; k++)
        {
            int tl0 = s.TraceLog.Count;
            sim.Step(dt);
            foreach (var l in s.TraceLog.Skip(tl0).Where(l => l.StartsWith("JOIN") || l.StartsWith("cluster->body")).Take(int.Parse(Environment.GetEnvironmentVariable("SPROBE_TL") ?? "0"))) _log.WriteLine("  " + l.Substring(0, Math.Min(l.Length, 220)));
            if (k % every != 0) continue;
            if (Environment.GetEnvironmentVariable("SPROBE_PF") == "1")
                foreach (int i in Enumerable.Range(0, s.P.Count).Where(i => s.P.Alive(i)).OrderByDescending(i => s.P.Vx[i] * s.P.Vx[i] + s.P.Vy[i] * s.P.Vy[i]).Take(3))
                    _log.WriteLine($"   p{i} ev{s.P.Ev[i]} at ({s.P.X[i]:F3},{s.P.Y[i]:F3}) v=({s.P.Vx[i]:F1},{s.P.Vy[i]:F1}) m={s.P.M[i]:E2} s={s.P.S[i]:E2} flags={s.P.Flags[i]} nb={s.P.NBond[i]} lastContact={s.P.LastContactStep[i]} pstep={s.PStep}");
            var fast = s.Bodies.Where(b => Math.Abs(b.Vx) > 50).ToList();
            _log.WriteLine($"k={k} t={s.Time:E3} pc={s.PClock:E3} P={s.P.Count} bodies={s.Bodies.Count} fast={fast.Count} fastP={fast.Sum(b => b.Mass * b.Vx):F4} " +
                $"pv={(s.P.Count > 0 ? Enumerable.Range(0, s.P.Count).Where(i => s.P.Alive(i)).Select(i => Math.Sqrt(s.P.Vx[i] * s.P.Vx[i] + s.P.Vy[i] * s.P.Vy[i])).DefaultIfEmpty(0).Max() : 0):F0} pPx={Enumerable.Range(0, s.P.Count).Where(i => s.P.Alive(i)).Sum(i => s.P.M[i] * s.P.Vx[i]):F4} ev={sim.Events.First(e => e.Id == id).State} ps={string.Join(",", s.Events.Select(e => $"{e.Id}:{e.ParticleStartTime:E2}/{e.Contacted}/{e.Owned.Count}"))} np={string.Join(",", Enumerable.Range(0, s.P.Count).Where(i => s.P.Alive(i)).GroupBy(i => s.P.Ev[i]).Select(g => $"{g.Key}:{g.Count()}"))} " +
                string.Join(" ", s.Bodies.OrderByDescending(b => Environment.GetEnvironmentVariable("SPROBE_FAST") == "1" ? b.Mass * Math.Abs(b.Vx) : b.Mass).Take(4).Select(b => $"[{b.Id} m={b.Mass:F4} x={b.X:F3} vx={b.Vx:F1} ev={b.EventId} {s.Mats[b.DominantMaterial()].Name} T={s.Mats[b.DominantMaterial()].TemperatureFromE(b.InternalEnergy / b.Mass):F0} n={b.Count}]")));
        }
    }
}

public class ProbeRow
{
    private readonly ITestOutputHelper _log;
    public ProbeRow(ITestOutputHelper log) { _log = log; }

    [Fact]
    public void BeamRow()
    {
        if (Environment.GetEnvironmentVariable("PROBE") != "1") return;
        using var sim = Kit.Load("ship-modular");
        var s = sim.Sim;
        int y = int.Parse(Environment.GetEnvironmentVariable("PROBE_ROW") ?? "128");
        _log.WriteLine($"cell {s.W.Cell} row {y}");
        var sb = new System.Text.StringBuilder();
        int last = -1, lastC = -1, start = 0;
        for (int x = 0; x <= s.W.W; x++)
        {
            int m = x < s.W.W ? s.W.Mat[y * s.W.W + x] : -9, c = x < s.W.W ? s.W.Comp[y * s.W.W + x] : -9;
            if (m != last || c != lastC)
            {
                if (last >= 0) sb.Append($"[{start}-{x - 1}] {s.Mats[last].Name} comp {lastC}\n");
                last = m; lastC = c; start = x;
            }
        }
        _log.WriteLine(sb.ToString());
        foreach (var ci in s.Components) _log.WriteLine($"{ci.Id} {ci.Tag}");
    }
}

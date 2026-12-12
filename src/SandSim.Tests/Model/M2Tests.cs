using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>Milestone M2: C1 to C5 (the slow world). F1 (bench) is exercised in BenchTests.</summary>
public class M2Tests
{
    private readonly ITestOutputHelper _log;
    public M2Tests(ITestOutputHelper log) { _log = log; }

    private static SceneSpec Spec(string id) => SceneFiles.Find(id, new[] { Kit.ScenesDir })!;

    private static SandSimHarness LoadSpec(SceneSpec spec)
    {
        var h = new SandSimHarness();
        Assert.True(h.TryLoadSceneSpec(spec, out var err), err);
        return h;
    }

    private static void Run(ISimHarness sim, double seconds, double dt, Action? each = null)
    {
        int n = (int)Math.Round(seconds / dt);
        for (int k = 0; k < n; k++)
        {
            var r = sim.Step(dt);
            Assert.True(r.Status == StepStatus.Ok, (sim as SandSimHarness)?.Sim.LastError);
            each?.Invoke();
        }
    }

    // ------------------------------------------------------------------ C1

    private static (double m, double x, double y, int outside) RockStats(Simulation s, int rockMat)
    {
        double m = 0, sx = 0, sy = 0; int outside = 0;
        for (int i = 0; i < s.W.N; i++)
        {
            if (s.W.Mat[i] != rockMat || s.W.Mass[i] <= 0) continue;
            var (x, y) = s.W.Centre(i % s.W.W, i / s.W.W);
            m += s.W.Mass[i]; sx += s.W.Mass[i] * x; sy += s.W.Mass[i] * y;
            // Float trial: cell centres are float; the cells on 0.43 / 1.57 are inside (1.57f is 1.5700000524 as a double).
            const double eps = 1e-6;
            if (x < 0.43 - eps || x > 1.57 + eps || y < 0.43 - eps || y > 1.57 + eps) outside++;
        }
        return (m, sx / m, sy / m, outside);
    }

    [Theory]
    [InlineData("down")]
    [InlineData("left")]
    [InlineData("zero")]
    [InlineData("point")]
    public void C1_gravity_vector_moves_rubble(string mode)
    {
        var spec = Spec("rock-box");
        spec.Gravity = mode switch
        {
            "down" => new GravitySpec { Kind = GravityKind.Uniform, Ax = 0, Ay = -9.81 },
            "left" => new GravitySpec { Kind = GravityKind.Uniform, Ax = -9.81, Ay = 0 },
            "zero" => new GravitySpec { Kind = GravityKind.None },
            _ => new GravitySpec { Kind = GravityKind.Point, XM = 1.0, YM = 1.0, G = 9.81 },
        };
        using var sim = LoadSpec(spec);
        var s = sim.Sim;
        int rock = s.Mats.IdOf("rock");
        var a0 = sim.ReadAudit();
        var st0 = RockStats(s, rock);
        double d0 = Math.Sqrt((st0.x - 1) * (st0.x - 1) + (st0.y - 1) * (st0.y - 1));
        Run(sim, 2.0, 0.01);
        var st1 = RockStats(s, rock);
        double d1 = Math.Sqrt((st1.x - 1) * (st1.x - 1) + (st1.y - 1) * (st1.y - 1));
        _log.WriteLine($"{mode}: COM ({st0.x:F3},{st0.y:F3}) -> ({st1.x:F3},{st1.y:F3}), distance to centre {d0:F3} -> {d1:F3}, outside box {st1.outside}");
        Assert.Equal(0, st1.outside);                  // nothing leaks through the shell
        Assert.Equal(st0.m, st1.m, 9);                  // all the rock is still rock
        switch (mode)
        {
            case "down": Assert.True(st1.y <= st0.y + 1e-9); Assert.True(Math.Abs(st1.x - st0.x) < 0.01); break;
            case "left": Assert.True(st1.x < st0.x - 0.05, "rubble should pile against the left wall (45 degree repose: the slab slumps into a slope)"); break;
            case "zero": Assert.Equal(st0.x, st1.x, 12); Assert.Equal(st0.y, st1.y, 12); break;
            case "point": Assert.True(d1 < d0 - 0.02, "rubble should gather toward the point"); break;
        }
        Kit.AssertAuditClean(sim, a0, _log);
    }

    // ------------------------------------------------------------------ C2

    [Fact]
    public void C2_hot_plate_in_vacuum_cools_by_radiation_like_stefan_boltzmann()
    {
        using var sim = Kit.Load("plate");
        var s = sim.Sim;
        // Heat the whole plate to ~800 K.
        for (int i = 0; i < s.W.N; i++) if (s.W.Mass[i] > 0) sim.Paint(PaintOp.Heat(i % s.W.W, i / s.W.W, 0, 507));
        var a0 = sim.ReadAudit();
        double T0 = PlateMeanT(s);
        // Exposed faces that see open space: compute the Stefan-Boltzmann estimate along the way.
        double area = s.W.Cell * s.Depth, eps = s.Mats[s.Mats.IdOf("aluminium")].Emissivity;
        int faces = ExposedFaces(s);
        double estimate = 0, dt = 0.01;
        double lost0 = s.LostEnergy;
        for (int k = 0; k < 200; k++)
        {
            double t = PlateMeanT(s);
            estimate += eps * 5.670374419e-8 * (Math.Pow(t, 4) - Math.Pow(3, 4)) * faces * area * dt;
            Assert.Equal(StepStatus.Ok, sim.Step(dt).Status);
        }
        double lost = s.LostEnergy - lost0;
        double T1 = PlateMeanT(s);
        _log.WriteLine($"T {T0:F1} -> {T1:F1} K in 2 s; radiated {lost:F2} J, Stefan-Boltzmann estimate {estimate:F2} J ({faces} faces), ratio {lost / estimate:F3}");
        Assert.InRange(lost / estimate, 0.85, 1.15);
        Assert.True(T1 < T0);
        Kit.AssertAuditClean(sim, a0, _log);
    }

    private static double PlateMeanT(Simulation s)
    {
        double m = 0, mt = 0;
        for (int i = 0; i < s.W.N; i++)
            if (s.W.Mass[i] > 0) { var md = s.Mats[s.W.Mat[i]]; m += s.W.Mass[i]; mt += s.W.Mass[i] * md.TemperatureFromE(s.W.Energy[i] / s.W.Mass[i]); }
        return mt / m;
    }

    private static int ExposedFaces(Simulation s)
    {
        int n = 0;
        for (int i = 0; i < s.W.N; i++)
        {
            if (s.W.Mass[i] <= 0) continue;
            int x = i % s.W.W, y = i / s.W.W;
            foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
            {
                int nx = x + dx, ny = y + dy;
                if (!s.W.InGrid(nx, ny) || s.W.Mass[s.W.Idx(nx, ny)] <= 0) n++;
            }
        }
        return n;
    }

    [Theory]
    [InlineData("plate")]
    [InlineData("hull-box")]
    public void C2_heat_soaks_through_metal(string scene)
    {
        using var sim = Kit.Load(scene);
        var s = sim.Sim;
        // Heat a spot at one end of the structure; the far side warms over time.
        int hot = -1, far = -1; double best = double.MaxValue, worst = double.MinValue;
        for (int i = 0; i < s.W.N; i++)
        {
            if (s.W.Mass[i] <= 0 || s.W.Comp[i] != 1) continue;
            int y = i / s.W.W;
            if (y < best) { best = y; hot = i; }
        }
        // Heat a spot (radius 2 cells) at the top end; a cell of the same component 5 cells from its centre warms.
        // (Aluminium diffusivity ~1e-4 m^2/s: in 3 s heat spreads ~3 cm, so the spot has to be a few cells wide.)
        int hx = hot % s.W.W, hy = hot / s.W.W;
        hy += 2; hot = s.W.Idx(hx, hy);
        if (s.W.Mass[hot] <= 0) { hy -= 2; hot = s.W.Idx(hx, hy); }
        sim.Paint(PaintOp.Heat(hx, hy, 2, 500));
        for (int i = 0; i < s.W.N; i++)
        {
            if (s.W.Mass[i] <= 0 || s.W.Comp[i] != 1) continue;
            int dx = i % s.W.W - hx, dy = i / s.W.W - hy;
            double d = Math.Sqrt(dx * dx + dy * dy);
            if (d >= 4.5 && d <= 5.5 && (far < 0 || i / s.W.W > far / s.W.W)) { worst = d; far = i; }
        }
        Assert.True(far >= 0);
        double tFar0 = s.Mats[s.W.Mat[far]].TemperatureFromE(s.W.Energy[far] / s.W.Mass[far]);
        double tHot0 = s.Mats[s.W.Mat[hot]].TemperatureFromE(s.W.Energy[hot] / s.W.Mass[hot]);
        var a0 = sim.ReadAudit();
        Run(sim, 3.0, 0.01);
        double tFar1 = s.Mats[s.W.Mat[far]].TemperatureFromE(s.W.Energy[far] / s.W.Mass[far]);
        double tHot1 = s.Mats[s.W.Mat[hot]].TemperatureFromE(s.W.Energy[hot] / s.W.Mass[hot]);
        _log.WriteLine($"{scene}: hot cell {tHot0:F1} -> {tHot1:F1} K, cell {worst} cells away {tFar0:F1} -> {tFar1:F1} K");
        Assert.True(tFar1 > tFar0 + 1, "heat should reach the far cell");
        Assert.True(tHot1 < tHot0 - 1, "the hot spot should cool");
        Kit.AssertAuditClean(sim, a0, _log);
    }

    // ------------------------------------------------------------------ C3

    private static double InteriorGas(Simulation s)
    {
        double m = 0;
        for (int i = 0; i < s.W.N; i++)
        {
            var (x, y) = s.W.Centre(i % s.W.W, i / s.W.W);
            if (x > 0.53 && x < 2.47 && y > 0.53 && y < 1.47) m += s.Gas.Total[i];
        }
        return m;
    }

    private static double Choked(double p0, double t0, double area)
    {
        // Ideal choked mass flow of air through area A (Cd = 1).
        double g = 1.4, r = 287.0;
        return area * p0 * Math.Sqrt(g / (r * t0)) * Math.Pow(2 / (g + 1), (g + 1) / (2 * (g - 1)));
    }

    [Trait("Speed", "slow")]
    [Fact]
    public void C3_habitat_vents_at_the_orifice_rate()
    {
        using var sim = Kit.Load("habitat");
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        double m0 = InteriorGas(s);
        // Remove the plug (2 cm hole through the 3 cm wall).
        var plug = Enumerable.Range(0, s.W.N).Where(i => s.W.Comp[i] == 2 && s.W.Mass[i] > 0).ToList();
        foreach (int i in plug) sim.Paint(PaintOp.Vacuum(i % s.W.W, i / s.W.W, 0));
        double area = 0.02 * s.Depth;
        var series = new List<(double t, double m)>();
        double dt = 0.001;
        for (int k = 0; k <= 200; k++)
        {
            if (k > 0) Assert.Equal(StepStatus.Ok, sim.Step(dt).Status);
            if (k % 10 == 0) series.Add((s.Time, InteriorGas(s)));
        }
        // Rate over 0.05 .. 0.2 s (after the start-up transient), against the choked estimate at the mean pressure.
        var a = series.First(p => p.t >= 0.05 - 1e-9); var b = series.First(p => p.t >= 0.2 - 1e-9);
        double rate = (a.m - b.m) / (b.t - a.t);
        double meanM = 0.5 * (a.m + b.m);
        double p = 101325 * meanM / m0;               // isothermal estimate of the interior pressure
        double est = Choked(p, 293 * Math.Pow(p / 101325, 0.4 / 1.4), area); // adiabatic interior cooling
        // Orifice-flow estimate: ideal choked flow times the discharge coefficient usually quoted for choked flow
        // through a short sharp-edged hole into vacuum, Cd = 0.8 (0.61 is the incompressible sharp-edged value).
        const double cd = 0.8;
        _log.WriteLine($"leak rate {rate * 1000:F3} g/s, choked estimate {est * 1000:F3} g/s at Cd = 1 (ratio {rate / est:F3}), orifice estimate at Cd = {cd} {cd * est * 1000:F3} g/s (ratio {rate / (cd * est):F3}); interior {m0 * 1000:F2} -> {series[^1].m * 1000:F2} g");
        Assert.InRange(rate / (cd * est), 0.8, 1.2);
        Kit.AssertAuditClean(sim, a0, _log);
    }

    [Fact]
    public void C3_leak_rate_is_continuous_across_event_handoff()
    {
        using var sim = Kit.Load("habitat");
        var s = sim.Sim;
        // Open the hole and let the leak establish, then hit the wall right next to the hole from outside, so an event
        // runs over the leaking region; compare the leak rate just before and just after that event hands off.
        foreach (int i in Enumerable.Range(0, s.W.N).Where(i => s.W.Comp[i] == 2 && s.W.Mass[i] > 0).ToList())
            sim.Paint(PaintOp.Vacuum(i % s.W.W, i / s.W.W, 0));
        var series = new List<(double t, double m)>();
        for (int k = 0; k < 30; k++) { Assert.Equal(StepStatus.Ok, sim.Step(0.001).Status); series.Add((s.Time, InteriorGas(s))); }
        var spec = Kit.Slug(300, 2.485, 0.90, dirDeg: 180, radius: 0.008, mass: 0.01, startDistance: 0.05);
        Assert.True(sim.TryLaunchEvent(spec, out int id, out string? err), err);
        double dt = 2e-4, tEnd = double.NaN, tStart = s.Time;
        for (int k = 0; k < 5000; k++)
        {
            Assert.Equal(StepStatus.Ok, sim.Step(dt).Status);
            bool active = sim.Events.First(e => e.Id == id).State is EventState.Pending or EventState.Running;
            series.Add((s.Time, InteriorGas(s)));
            if (!active && double.IsNaN(tEnd)) tEnd = s.Time;
            if (!double.IsNaN(tEnd) && s.Time > tEnd + 0.003) break;
        }
        Assert.False(double.IsNaN(tEnd), "the event did not settle");
        double Rate(double t0, double t1)
        {
            var a = series.Last(p => p.t <= t0 + 1e-12); var b = series.Last(p => p.t <= t1 + 1e-12);
            return (a.m - b.m) / (b.t - a.t);
        }
        double win = Math.Min(0.002, tEnd - tStart);
        double before = Rate(tEnd - win, tEnd), after = Rate(tEnd, tEnd + win);
        _log.WriteLine($"event {tStart * 1000:F1} -> {tEnd * 1000:F2} ms (handoff): leak before {before * 1000:F3} g/s, after {after * 1000:F3} g/s, ratio {after / before:F3}");
        Assert.True(before > 0, "the hole should leak while the event runs");
        Assert.InRange(after / before, 0.9, 1.1);
    }

    // ------------------------------------------------------------------ C4

    private static double MaxGasSpeed(Simulation s)
    {
        double v = 0;
        for (int i = 0; i < s.W.N; i++)
        {
            double m = s.Gas.Total[i];
            if (m <= 0) continue;
            v = Math.Max(v, Math.Sqrt(s.Gas.Mx[i] * s.Gas.Mx[i] + s.Gas.My[i] * s.Gas.My[i]) / m);
        }
        return v;
    }

    [Trait("Speed", "slow")]
    [Fact]
    public void C4_convection_under_gravity_and_not_in_zero_g()
    {
        // Measures after 3 s of heating from below: the upward heat flux carried by the gas,
        // sum m (T - T_mean) v_y (positive when warm gas rises and cool gas sinks), averaged over the last 0.25 s,
        // and the largest gas speed. In zero G there is no buoyancy and the gas does not conduct here, so only
        // weak sound from the heating moves it and the heat flux averages to about zero.
        double Measure(GravitySpec g, out double vmax)
        {
            var spec = Spec("column");
            spec.Gravity = g;
            // The official column is open at the top (gas would vent to vacuum and swamp the measurement): close it
            // with a lid for this test. See NOTES.md, Questions.
            spec.Ops.Insert(spec.Ops.Count - 1, new SceneOpSpec { Label = "lid", Component = "walls", XM = 0.2, YM = 1.6, WM = 0.6, HM = 0.04, Material = "aluminium", Bond = "structure", Op = "rect" });
            using var sim = LoadSpec(spec);
            var s = sim.Sim;
            var a0 = sim.ReadAudit();
            double flux = 0; int samples = 0;
            int nsteps = 600;
            for (int k = 0; k < nsteps; k++)
            {
                Assert.Equal(StepStatus.Ok, sim.Step(0.005).Status);
                if (k < nsteps - 50) continue;
                double mt = 0, mm = 0;
                for (int i = 0; i < s.W.N; i++) if (s.Gas.Total[i] > 0) { mt += s.Gas.Total[i] * s.GasTemperature(i); mm += s.Gas.Total[i]; }
                double tMean = mt / mm, f = 0;
                for (int i = 0; i < s.W.N; i++) if (s.Gas.Total[i] > 0) f += (s.GasTemperature(i) - tMean) * s.Gas.My[i];
                flux += f; samples++;
            }
            Kit.AssertAuditClean(sim, a0, _log);
            vmax = MaxGasSpeed(s);
            return flux / samples;
        }
        double fg = Measure(new GravitySpec { Kind = GravityKind.Uniform, Ay = -9.81 }, out double vg);
        double f0 = Measure(new GravitySpec { Kind = GravityKind.None }, out double v0);
        _log.WriteLine($"after 3 s: upward heat flux sum m (T - Tmean) vy: gravity {fg:E3} K kg m/s (max gas speed {vg * 1000:F1} mm/s), zero G {f0:E3} ({v0 * 1000:F1} mm/s)");
        Assert.True(fg > 0, "under gravity warm gas should rise");
        Assert.True(fg > 5 * Math.Abs(f0), "zero G: no convective heat flux");
        Assert.True(vg > 3 * v0, "zero G: only weak motion (sound from the heating)");
    }

    // ------------------------------------------------------------------ C5

    [Trait("Speed", "slow")]
    [Theory]
    [InlineData("air", 293.0, 101325.0)]
    [InlineData("water", 500.0, 300000.0)]
    public void C5_gas_front_into_vacuum_never_heats(string species, double t0, double p0)
    {
        var spec = Spec("habitat");
        var gasOp = spec.Ops.First(o => o.Op == "gas");
        gasOp.Species = species; gasOp.TemperatureK = t0; gasOp.PressurePa = p0;
        using var sim = LoadSpec(spec);
        var s = sim.Sim;
        // The hole is open from the start: remove the plug (the shell is continuous under it).
        foreach (int i in Enumerable.Range(0, s.W.N).Where(i => s.W.Comp[i] == 2 && s.W.Mass[i] > 0).ToList())
            sim.Paint(PaintOp.Vacuum(i % s.W.W, i / s.W.W, 0));
        var a0 = sim.ReadAudit();
        double tMax = 0; string where = "";
        Run(sim, 0.3, 0.001, () =>
        {
            for (int i = 0; i < s.W.N; i++)
                if (s.Gas.Total[i] > 0 && s.GasTemperature(i) > tMax)
                {
                    tMax = s.GasTemperature(i);
                    where = $"cell ({i % s.W.W},{i / s.W.W}) at t={s.Time * 1000:F0} ms, density {s.Gas.Total[i] / s.W.CellVolume:E2} kg/m^3, speed {Math.Sqrt(s.Gas.Mx[i] * s.Gas.Mx[i] + s.Gas.My[i] * s.Gas.My[i]) / s.Gas.Total[i]:F0} m/s";
                }
        });
        _log.WriteLine($"{species}: initial {t0} K, highest gas temperature seen {tMax:F2} K ({where}); energy booked lost {s.LostEnergy:E3} J");
        Assert.True(tMax <= t0 * 1.01, $"gas reached {tMax:F1} K");
        Kit.AssertAuditClean(sim, a0, _log);
    }
}

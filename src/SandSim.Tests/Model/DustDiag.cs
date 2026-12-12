using System;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Tests.Harness;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>Developer aid (Speed=tool): per-step dust, bed, mass and energy ledgers of the dust box.</summary>
public class DustDiag
{
    private readonly ITestOutputHelper _log;
    public DustDiag(ITestOutputHelper log) { _log = log; }

    private static string TR(SandSim.Core.Sim.Simulation s)
    {
        float lo = 1e9f, hi = 0, vmax = 0; int nz = 0;
        for (int i = 0; i < s.W.N; i++) if (s.Gas.Total[i] > 0) { float t = s.GasTemperature(i); lo = Math.Min(lo, t); hi = Math.Max(hi, t); float v = MathF.Sqrt(s.Gas.Mx[i] * s.Gas.Mx[i] + s.Gas.My[i] * s.Gas.My[i]) / s.Gas.Total[i]; vmax = Math.Max(vmax, v); nz++; }
        return $"{lo:F2}..{hi:F2} vmax {vmax:F3} n {nz}";
    }

    [Fact, Trait("Speed", "tool")]
    public void Diag()
    {
        foreach (double fill in new[] { 1.0, 100.0 })
        {
            bool grav = true;
            var d = SandSim.Core.Sim.SimData.LoadDefault(); d.Config.DustBedFillFraction = (float)fill;
            using var sim = DustTests.Box("diag", "air@101325@293", grav, d);
            var s = sim.Sim;
            s.AddDustRect(0.12, 0.30, 0.56, 0.18, s.Mats.IdOf("rock"), grav ? 200 : 50, 293);
            var a0 = sim.ReadAudit();
            for (int k = 0; k < 150; k++)
            {
                Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status);
                var a = sim.ReadAudit();
                if (k % 10 == 0 || k < 5)
                    _log.WriteLine($"fill {fill} k {k}: dust {DustTests.Species(s, "rock_dust"):E6} bed {s.BedDustKg():E4} rub {s.DustRubbleCells} dM {a.MassKg - a0.MassKg - (a.InjectedMassKg - a0.InjectedMassKg):E3} dE {a.EnergyJ - a0.EnergyJ - (a.InjectedEnergyJ - a0.InjectedEnergyJ):E4} lost {s.LostEnergy:E4} clipR {s.GasClipRepaid:E3} clipU {s.GasClipUnpaid:E3} T {TR(s)}");
            }
        }
    }

    [Fact, Trait("Speed", "tool")]
    public void DiagHull()
    {
      foreach (var (v, mm) in new[] { (100.0, 0.02), (300.0, 0.02), (3000.0, 0.02) })
      {
        var dd = Kit.HiFi(); 
        using var sim = Kit.Load("hull-box", dd);
        var s = sim.Sim;
        s.AuditTrace = Environment.GetEnvironmentVariable("DUST_TRACE") == "1";
        var spec = Kit.Slug(v, 0.6, 1.2, startDistance: 0.4, mass: mm, radius: 0.0075 * Math.Sqrt(mm / 0.02));
        _log.WriteLine($"== {v} m/s {mm} kg");
        var a0 = sim.ReadAudit();
        Assert.True(sim.TryLaunchEvent(spec, out int id, out string? err), err);
        for (int k = 0; k < 300; k++)
        {
            Assert.Equal(StepStatus.Ok, sim.Step(1e-3).Status);
            var a = sim.ReadAudit();
            double dm = a.MassKg - a0.MassKg - (a.InjectedMassKg - a0.InjectedMassKg);
            if (k % 20 == 0 || Math.Abs(dm) > 1e-6)
                _log.WriteLine($"k {k} t {sim.SimTime:F3}: dM {dm:E3} dust {s.SuspendedDustKg():E4} frag {s.DustFromFragmentsKg:E4} ({s.DustFragments}) bed {s.BedDustKg():E3} inj {a.InjectedMassKg - a0.InjectedMassKg:E3} bodies {s.Bodies.Count} ev {s.Events.Count(e => e.Active)}");
            for (int i = 0; i < s.W.N; i++)
                if (!float.IsFinite(s.Gas.Total[i]) || !float.IsFinite(s.Gas.En[i]) )
                {
                    _log.WriteLine($"   cell {i % s.W.W},{i / s.W.W} kind {s.W.Kind[i]} tot {s.Gas.Total[i]:E3} en {s.Gas.En[i]:E3} mx {s.Gas.Mx[i]:E3} my {s.Gas.My[i]:E3} T {s.GasTemperature(i):E3} owner {s.W.TileOwner[s.W.TileOfIndex(i)]} body {s.W.BodyAt[i]}");
                }
            if (Math.Abs(dm) > 1e-6) break;
        }
        foreach (var l in s.TraceLog.Where(l => l.Contains("NAN") || l.StartsWith("   nb") || (l.Contains("MASS") && !l.Contains("species"))).Take(14)) _log.WriteLine(l);
      }
    }

    /// <summary>Cost of a dusty scene: planet-city-atmosphere (from ../workbench/scenes) stepped clean, then with a haze
    /// of rock dust and soot in all of its air. Wall ms per 1 ms step.</summary>
    [Fact, Trait("Speed", "tool")]
    public void DustCost()
    {
        string dir = System.IO.Path.Combine(TestPaths.RepoRoot, "..", "workbench", "scenes");
        var spec = SceneFiles.Find("planet-city-atmosphere", new[] { dir }) ?? throw new ArgumentException("no planet-city-atmosphere in " + dir);
        using var sim = new SandSim.Core.SandSimHarness();
        Assert.True(sim.TryLoadSceneSpec(spec, out var err), err);
        var s = sim.Sim;
        double Run(int n)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int k = 0; k < n; k++) Assert.Equal(StepStatus.Ok, sim.Step(1e-3).Status);
            return sw.Elapsed.TotalMilliseconds / n;
        }
        Run(200);
        double clean = Run(500);
        double wM = s.W.W * s.W.Cell, hM = s.W.H * s.W.Cell;
        var a0 = sim.ReadAudit();
        s.AddDustRect(s.W.OX, s.W.OY, wM, hM, s.Mats.IdOf("rock"), 0.05, 293);
        s.AddDustRect(s.W.OX, s.W.OY, wM, hM, s.Mats.IdOf("soot"), 0.01, 293);
        double rock0 = DustTests.Species(s, "rock_dust"), soot0 = DustTests.Species(s, "soot");
        double first = Run(200);
        double dusty = Run(500);
        var a = sim.ReadAudit();
        long rssMb = Environment.WorkingSet >> 20;
        _log.WriteLine($"grid {s.W.W}x{s.W.H}; clean {clean:F2} ms/step; with dust (rock 0.05 + soot 0.01 kg/m^3 in all air: {rock0:E3} + {soot0:E3} kg) first 200 steps {first:F2}, next 500 {dusty:F2} ms/step ({dusty / clean:F2}x); " +
            $"settled {s.DustSettledKg:E3} kg, rubble cells {s.DustRubbleCells}, suspended {s.SuspendedDustKg():E3} kg; dM {a.MassKg - a0.MassKg - (a.InjectedMassKg - a0.InjectedMassKg):E3} kg; RSS {rssMb} MB");
    }

    /// <summary>Dust view (material view with the dust blended over it) and temperature as PNGs in runner-output/dust-smoke.</summary>
    private static void Pics(SandSim.Core.SandSimHarness sim, string name)
    {
        var g = sim.Grid;
        int n = g.CellCount;
        float[] mat = new float[n], dust = new float[n], tk = new float[n];
        sim.ReadOverlay(OverlayKind.Material, mat);
        sim.ReadOverlay(OverlayKind.Dust, dust);
        sim.ReadOverlay(OverlayKind.Temperature, tk);
        string dir = System.IO.Path.Combine(TestPaths.RepoRoot, "runner-output", "dust-smoke");
        System.IO.Directory.CreateDirectory(dir);
        int scale = Math.Clamp((int)Math.Ceiling(640.0 / Math.Max(g.Width, g.Height)), 1, 8);
        var rgba = new byte[n * 4];
        OverlayColorizer.Render(OverlayKind.Material, mat, sim.Materials, 0, 1, false, rgba);
        OverlayColorizer.BlendDust(dust, sim.Materials, rgba);
        SandSim.Runner.PngWriter.Write(System.IO.Path.Combine(dir, name + "_dust.png"), OverlayColorizer.Upscale(rgba, g.Width, g.Height, scale), g.Width * scale, g.Height * scale);
        var (mn, mx, lg) = OverlayColorizer.DefaultRange(OverlayKind.Temperature);
        OverlayColorizer.Render(OverlayKind.Temperature, tk, sim.Materials, mn, mx, lg, rgba);
        SandSim.Runner.PngWriter.Write(System.IO.Path.Combine(dir, name + "_temperature.png"), OverlayColorizer.Upscale(rgba, g.Width, g.Height, scale), g.Width * scale, g.Height * scale);
    }

    /// <summary>Optional scenarios for the dust job: a rod (slug) hit on a ceramic plate making a dust plume that
    /// settles, and a plastic dust explosion lit at one end. PNGs in runner-output/dust-smoke (not committed).</summary>
    [Fact, Trait("Speed", "tool")]
    public void DustPictures()
    {
        string ops = """{ "label": "plate", "component": "plate", "xM": 0.50, "yM": 0.14, "wM": 0.02, "hM": 0.32, "material": "ceramic", "bond": "structure", "op": "rect" }""";
        using (var sim = DustTests.Box("dust-plume", "air@101325@293", gravity: true, null, ops))
        {
            var s = sim.Sim;
            Assert.True(sim.TryLaunchEvent(Kit.Slug(1500, 0.51, 0.30, radius: 0.0075, mass: 0.02, startDistance: 0.25), out int id, out var err), err);
            foreach (double t in new[] { 0.002, 0.01, 0.05, 0.2, 0.5, 1.0 })
            {
                while (sim.SimTime < t - 1e-9) Assert.Equal(StepStatus.Ok, sim.Step(Math.Min(1e-3, t - sim.SimTime)).Status);
                Pics(sim, $"plume_t{t * 1000:0000}ms");
                _log.WriteLine($"plume t {t:F3}: fragments to dust {s.DustFragments} ({s.DustFromFragmentsKg * 1e3:F2} g), suspended {s.SuspendedDustKg() * 1e3:F2} g, bed {s.BedDustKg() * 1e3:F2} g, settled {s.DustSettledKg * 1e3:F2} g, rubble cells {s.DustRubbleCells}, bodies {s.Bodies.Count}");
            }
        }
        using (var sim = DustTests.Box("dust-explosion-pics", "air@101325@293", gravity: false))
        {
            var s = sim.Sim;
            s.AddDustRect(0.12, 0.12, 0.56, 0.36, s.Mats.IdOf("plastic"), 0.08, 293);
            DustTests.HeatGas(s, 0.60, 0.12, 0.08, 0.36, 1500);
            foreach (double t in new[] { 0.0, 0.02, 0.05, 0.1, 0.2, 0.3 })
            {
                while (sim.SimTime < t - 1e-9) Assert.Equal(StepStatus.Ok, sim.Step(0.002).Status);
                Pics(sim, $"explosion_t{t * 1000:0000}ms");
                _log.WriteLine($"explosion t {t:F3}: plastic dust {DustTests.Species(s, "plastic_dust") * 1e3:F3} g, soot {DustTests.Species(s, "soot") * 1e3:F4} g, heat {s.ChemReleased / 1e3:F2} kJ");
            }
        }
    }
}

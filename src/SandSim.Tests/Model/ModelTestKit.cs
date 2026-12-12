using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using SandSim.Tests.Harness;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>Helpers for the brief's section 6 tests against the sandsim-v2 adapter.</summary>
internal static class Kit
{
    public static string ScenesDir => Path.Combine(TestPaths.RepoRoot, "scenes");
    public static string AcceptDir => Path.Combine(TestPaths.RepoRoot, "scenarios", "accept");

    /// <summary>M6c: data with the speed trades of M6c turned back up (SimConfig.HighFidelity): for tests that check a
    /// fine physical behaviour of a small slug (listed in NOTES §4 as modified tests).</summary>
    public static SimData HiFi()
    {
        var d = SimData.LoadDefault();
        d.Config.HighFidelity();
        return d;
    }

    public static SandSimHarness Load(string scene, SimData? data = null)
    {
        var h = data == null ? new SandSimHarness() : new SandSimHarness(data);
        var spec = SceneFiles.Find(scene, new[] { ScenesDir }) ?? throw new ArgumentException(scene);
        Assert.True(h.TryLoadSceneSpec(spec, out var err), err);
        return h;
    }

    /// <summary>Load a workbench scene (../workbench/scenes: planet-city and its variants).</summary>
    public static SandSimHarness LoadWorkbench(string scene, SimData? data = null)
    {
        string dir = Path.Combine(TestPaths.RepoRoot, "..", "workbench", "scenes");
        var h = data == null ? new SandSimHarness() : new SandSimHarness(data);
        var spec = SceneFiles.Find(scene, new[] { dir }) ?? throw new ArgumentException($"no {scene} in {dir}");
        Assert.True(h.TryLoadSceneSpec(spec, out var err), err);
        return h;
    }

    public static ProjectileSpec Slug(double speed, double tx, double ty, double dirDeg = 0, double radius = 0.015, double? mass = 0.05,
        double startDistance = 0.3, string material = "steel") => new()
    {
        Name = "slug", Material = material, Shape = ProjectileShape.Circle, RadiusM = radius, MassKg = mass, SpeedMs = speed,
        DirectionDeg = dirDeg, TargetXM = tx, TargetYM = ty, Start = StartMode.DistanceBeforeTarget, StartDistanceM = startDistance,
    };

    public static ProjectileSpec FromScenario(string file)
    {
        var sc = Scenario.Load(Path.Combine(AcceptDir, file));
        return (ProjectileSpec)sc.Events[0];
    }

    /// <summary>Step until the event is no longer Pending/Running (or the time cap). Returns the steps taken.</summary>
    public static int RunEvent(ISimHarness sim, int id, double dt, double maxT, Action? perStep = null)
    {
        int n = 0;
        double t0 = sim.SimTime;
        while (sim.SimTime - t0 < maxT)
        {
            var r = sim.Step(dt);
            Assert.True(r.Status == StepStatus.Ok, "step failed: " + ((sim as SandSimHarness)?.Sim.LastError ?? ""));
            n++;
            perStep?.Invoke();
            var st = sim.Events.First(e => e.Id == id).State;
            if (st is not (EventState.Pending or EventState.Running)) break;
        }
        return n;
    }

    public static Dictionary<int, ComponentHealth> Health(ISimHarness sim)
    {
        var l = new List<ComponentHealth>();
        Assert.True(sim.ReadComponentHealth(l));
        return l.ToDictionary(h => h.ComponentId);
    }

    public static Dictionary<string, double> Metrics(ISimHarness sim)
    {
        var d = new Dictionary<string, double>();
        sim.ReadMetrics(d);
        return d;
    }

    /// <summary>Mass summed over the view grid from a snapshot's Density overlay (vacuum scenes: no gas shares a cell).</summary>
    public static double GridMass(FrameSnapshot f, double depth)
    {
        double v = f.Grid.CellSizeM * f.Grid.CellSizeM * depth, m = 0;
        foreach (float d in f.Overlays[OverlayKind.Density]) m += d * v;
        return m;
    }

    /// <summary>Mass and centroid of the cells whose BodyId overlay equals id.</summary>
    public static (double M, double X, double Y, int Cells) BodyCells(FrameSnapshot f, int id, double depth)
    {
        var g = f.Grid;
        double v = g.CellSizeM * g.CellSizeM * depth, m = 0, sx = 0, sy = 0;
        int n = 0;
        var ids = f.Overlays[OverlayKind.BodyId];
        var rho = f.Overlays[OverlayKind.Density];
        for (int y = 0; y < g.Height; y++)
            for (int x = 0; x < g.Width; x++)
            {
                int i = y * g.Width + x;
                if ((int)ids[i] != id) continue;
                var (wx, wy) = g.CellCentreToWorld(x, y);
                double mi = rho[i] * v;
                m += mi; sx += mi * wx; sy += mi * wy; n++;
            }
        return m > 0 ? (m, sx / m, sy / m, n) : (0, double.NaN, double.NaN, 0);
    }

    /// <summary>Write the Material overlay of the current state as a PNG under runner-output/frames (for NOTES).</summary>
    public static string SaveMaterialPng(ISimHarness sim, string name)
    {
        var g = sim.Grid;
        var data = new float[g.CellCount];
        sim.ReadOverlay(OverlayKind.Material, data);
        var rgba = new byte[g.CellCount * 4];
        OverlayColorizer.Render(OverlayKind.Material, data, sim.Materials, 0, 1, false, rgba);
        int scale = Math.Clamp((int)Math.Ceiling(512.0 / Math.Max(g.Width, g.Height)), 1, 8);
        var big = OverlayColorizer.Upscale(rgba, g.Width, g.Height, scale);
        string dir = Path.Combine(TestPaths.RepoRoot, "runner-output", "frames");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, name + ".png");
        SandSim.Runner.PngWriter.Write(path, big, g.Width * scale, g.Height * scale);
        return Path.GetRelativePath(TestPaths.RepoRoot, path);
    }

    public static void AssertAuditClean(ISimHarness sim, AuditTotals start, ITestOutputHelper? log = null)
    {
        var a = sim.ReadAudit();
        double expectM = start.MassKg + (a.InjectedMassKg - start.InjectedMassKg);
        double drift = Math.Abs(a.MassKg - expectM) / Math.Max(1e-12, expectM);
        double gain = a.EnergyJ - (start.EnergyJ + (a.InjectedEnergyJ - start.InjectedEnergyJ));
        double tol = 1e-6 * Math.Max(Math.Abs(start.EnergyJ), Math.Abs(a.InjectedEnergyJ)) + 1e-6;
        log?.WriteLine($"audit: mass drift {drift:E2} rel, energy gain {gain:E3} J (tol {tol:E2})");
        if (sim is SandSimHarness h && h.Sim.AuditTrace) // developer aid: where mass appeared or vanished
            foreach (var l in h.Sim.TraceLog.Where(l => l.Contains("MASS")).Take(40)) log?.WriteLine("TRACE " + l);
        Assert.True(drift < 1e-6, $"mass drift {drift:E3}");
        Assert.True(gain <= tol, $"energy created: {gain:E3} J");
    }
}

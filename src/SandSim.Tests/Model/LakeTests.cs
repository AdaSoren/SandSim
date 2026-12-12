using System;
using System.Linq;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using SandSim.Tests.Harness;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>The lakes in planet-city-atmosphere and planet-city-dome (workbench/tools/planet_city_variants.py): a 22 m
/// wide, 3.5 m deep basin left of the city at x = 250-272 m, water up to 0.5 m below the rim (y = 131.5 m).</summary>
public class LakeTests
{
    private readonly ITestOutputHelper _log;
    public LakeTests(ITestOutputHelper log) { _log = log; }

    private const double X0 = 249, X1 = 273, Y0 = 127.5, Y1 = 133; // a box round the basin, metres

    /// <summary>Liquid water in the lake box: (mass kg, cells, fastest cell m/s).</summary>
    private static (double kg, int cells, double vMax) Lake(Simulation s)
    {
        int water = s.Mats.IdOf("water");
        var w = s.W;
        double kg = 0, vMax = 0; int cells = 0;
        for (int y = 0; y < w.H; y++)
        {
            double ym = w.OY + (w.H - 1 - y + 0.5) * w.Cell;
            if (ym < Y0 || ym > Y1) continue;
            for (int x = 0; x < w.W; x++)
            {
                double xm = w.OX + (x + 0.5) * w.Cell;
                if (xm < X0 || xm > X1) continue;
                int i = w.Idx(x, y);
                if (w.Kind[i] != CellKind.Liquid || w.Mat[i] != water) continue;
                kg += w.Mass[i]; cells++;
                vMax = Math.Max(vMax, Math.Sqrt((double)w.Vx[i] * w.Vx[i] + (double)w.Vy[i] * w.Vy[i]));
            }
        }
        return (kg, cells, vMax);
    }

    /// <summary>About 2 s at rest: the lake keeps its water (evaporation into the dry air only), nothing moves fast,
    /// the audit stays clean.</summary>
    [Theory, Trait("Speed", "slow")]
    [InlineData("planet-city-atmosphere")]
    [InlineData("planet-city-dome")]
    public void The_lake_holds_at_rest(string scene)
    {
        using var sim = Kit.LoadWorkbench(scene);
        var s = sim.Sim;
        var l0 = Lake(s);
        _log.WriteLine($"{scene}: lake {l0.kg:F0} kg in {l0.cells} cells");
        Assert.True(l0.cells > 500, "no lake in the scene");
        var a0 = sim.ReadAudit();
        double vMax = 0;
        for (int k = 0; k < 1000; k++)
        {
            Assert.Equal(StepStatus.Ok, sim.Step(2e-3).Status);
            if (k % 100 == 99)
            {
                var l = Lake(s);
                vMax = Math.Max(vMax, l.vMax);
                _log.WriteLine($"  t {s.Time:F2} s: {l.kg:F1} kg, {l.cells} cells, fastest {l.vMax:F3} m/s");
            }
        }
        var l1 = Lake(s);
        _log.WriteLine($"{scene}: after {s.Time:F2} s lake {l1.kg:F1} kg ({(l1.kg / l0.kg - 1) * 100:F4} %), fastest water seen {vMax:F3} m/s");
        Assert.InRange(l1.kg / l0.kg, 0.999, 1.000001);
        Assert.True(vMax < 0.5, $"lake water moving at {vMax:F2} m/s");
        Kit.AssertAuditClean(sim, a0, _log);
    }

    /// <summary>The big-hit rod (planet-city-big-hit, shifted with the city) on tower A gives the same damage with and
    /// without the lake 8 m beyond the city's edge. Not bit-identical: the stress waves of an 8 km/s hit reach the lake
    /// within the 20 ms and fracture amplifies tiny differences (measured: health 0.685 with, 0.682 without; bonds 569
    /// and 572), so the check is a 2 % band.</summary>
    [Fact, Trait("Speed", "slow")]
    public void The_lake_does_not_change_the_big_hit()
    {
        string dir = System.IO.Path.Combine(TestPaths.RepoRoot, "..", "workbench", "scenes");
        (double health, int bonds, int cells) Run(bool withLake)
        {
            var spec = SceneFiles.Find("planet-city-atmosphere", new[] { dir }) ?? throw new ArgumentException(dir);
            if (!withLake) spec.Ops.RemoveAll(o => o.Label != null && o.Label.StartsWith("lake ", StringComparison.Ordinal));
            using var sim = new SandSimHarness();
            Assert.True(sim.TryLoadSceneSpec(spec, out var err), err);
            int towerA = sim.Components.First(c => c.Tag == "tower_a").Id;
            var a0 = sim.ReadAudit();
            var rod = new ProjectileSpec
            {
                Name = "rod", Material = "steel", Shape = ProjectileShape.Rectangle, LengthM = 1.0, WidthM = 0.1, SpeedMs = 7800,
                DirectionDeg = -65, TargetXM = 31.5 + 260, TargetYM = 56.0 + 100, Start = StartMode.DistanceBeforeTarget, StartDistanceM = 5.0,
            };
            Assert.True(sim.TryLaunchEvent(rod, out _, out var e), e);
            for (int k = 0; k < 40; k++) Assert.Equal(StepStatus.Ok, sim.Step(5e-4).Status);
            var h = Kit.Health(sim)[towerA];
            _log.WriteLine($"lake {withLake}: tower A health {h.Health:F4}, bonds {h.BondsIntact}, cells {h.CellsRemaining}");
            Kit.AssertAuditClean(sim, a0, _log);
            return (h.Health, h.BondsIntact, h.CellsRemaining);
        }
        var with = Run(true);
        var without = Run(false);
        Assert.InRange(with.health, without.health - 0.02, without.health + 0.02);
        Assert.InRange(with.bonds, without.bonds * 0.98, without.bonds * 1.02);
        Assert.InRange(with.cells, without.cells * 0.98, without.cells * 1.02);
    }
}

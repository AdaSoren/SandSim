using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;
using Xunit;

namespace SandSim.Tests.Harness;

/// <summary>
/// Contract checks run against EVERY harness registered in HarnessCatalog.
/// A model's adapter gets these for free once it is registered.
/// </summary>
public class HarnessContractTests
{
    public static IEnumerable<object[]> Harnesses() => HarnessCatalog.Names.Select(n => new object[] { n });

    [Theory]
    [MemberData(nameof(Harnesses))]
    public void ScenesLoad_AndGridAndMaterialsAreSane(string name)
    {
        using var sim = HarnessCatalog.Create(name);
        Assert.NotEmpty(sim.Scenes);
        foreach (var scene in sim.Scenes)
        {
            sim.LoadScene(scene.Id);
            Assert.Equal(scene.Id, sim.CurrentSceneId);
            Assert.Equal(0, sim.SimTime);
            var g = sim.Grid;
            Assert.True(g.Width > 0 && g.Height > 0 && g.CellSizeM > 0, $"{scene.Id}: bad grid");
            Assert.Contains(sim.Materials, m => m.Id == 0);
            Assert.Equal(sim.Materials.Count, sim.Materials.Select(m => m.Id).Distinct().Count());
            Assert.Contains(OverlayKind.Material, sim.SupportedOverlays);
            var buf = new float[g.CellCount];
            Assert.True(sim.ReadOverlay(OverlayKind.Material, buf));
            var ids = sim.Materials.Select(m => m.Id).ToHashSet();
            Assert.All(buf.Distinct(), v => Assert.Contains((int)v, ids));
        }
    }

    [Theory]
    [MemberData(nameof(Harnesses))]
    public void Step_AdvancesSimTime_AndQuietSceneCreatesNoEnergy(string name)
    {
        using var sim = HarnessCatalog.Create(name);
        sim.LoadScene(sim.Scenes[0].Id);
        var tracker = new AuditTracker(1e-6);
        tracker.Record(sim.ReadAudit());
        double dt = sim.SuggestedDt;
        Assert.True(dt > 0);
        for (int i = 0; i < 3; i++)
        {
            var r = sim.Step(dt);
            Assert.Equal(StepStatus.Ok, r.Status);
            tracker.Record(sim.ReadAudit());
        }
        Assert.Equal(3 * dt, sim.SimTime, 9);
        Assert.Equal(0, tracker.EnergyGainCount);
    }

    [Theory]
    [MemberData(nameof(Harnesses))]
    public void Overlays_InspectAndDebugRects_StayInBounds(string name)
    {
        using var sim = HarnessCatalog.Create(name);
        sim.LoadScene(sim.Scenes[0].Id);
        var g = sim.Grid;
        var buf = new float[g.CellCount];
        foreach (var k in sim.SupportedOverlays)
        {
            Assert.True(sim.ReadOverlay(k, buf), $"{k} listed as supported but not readable");
            var info = sim.DescribeOverlay(k);
            Assert.Equal(k, info.Kind);
        }
        var c = sim.InspectCell(g.Width - 1, g.Height - 1);
        Assert.Equal((g.Width - 1, g.Height - 1), (c.X, c.Y));
        var rects = new List<DebugRect>();
        sim.ReadDebugRects(rects);
        Assert.All(rects, r => Assert.True(r.X >= 0 && r.Y >= 0 && r.X + r.W <= g.Width && r.Y + r.H <= g.Height && r.W > 0 && r.H > 0, $"rect {r.X},{r.Y},{r.W},{r.H} out of bounds"));
        var a = sim.ReadAudit();
        Assert.True(double.IsFinite(a.MassKg) && double.IsFinite(a.EnergyJ));
    }

    [Theory]
    [MemberData(nameof(Harnesses))]
    public void LaunchingEachKind_EitherWorksOrExplains(string name)
    {
        using var sim = HarnessCatalog.Create(name);
        sim.LoadScene(sim.Scenes[0].Id);
        var g = sim.Grid;
        double cx = g.OriginXM + g.WidthM / 2, cy = g.OriginYM + g.HeightM / 2;
        EventSpec[] specs =
        {
            new ProjectileSpec { TargetXM = cx, TargetYM = cy, StartDistanceM = g.WidthM / 4, RadiusM = 2 * g.CellSizeM, SpeedMs = 100 },
            new LaserSpec { OriginXM = g.OriginXM + g.CellSizeM, OriginYM = cy, PowerW = 1000, BeamWidthM = 2 * g.CellSizeM, PulseDurationS = sim.SuggestedDt },
            new BlastSpec { CenterXM = cx, CenterYM = cy, EnergyJ = 1000, RadiusM = 4 * g.CellSizeM },
        };
        foreach (var spec in specs)
        {
            bool ok = sim.TryLaunchEvent(spec, out int id, out string? err);
            if (ok)
            {
                Assert.Contains(sim.Events, e => e.Id == id);
                Assert.Equal(StepStatus.Ok, sim.Step(sim.SuggestedDt).Status);
            }
            else
            {
                Assert.False(string.IsNullOrWhiteSpace(err), $"{spec.Kind} refused without a reason");
            }
        }
    }
}

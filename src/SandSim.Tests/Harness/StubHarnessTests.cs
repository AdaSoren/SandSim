using System;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;
using Xunit;

namespace SandSim.Tests.Harness;

public class StubHarnessTests
{
    [Fact]
    public void Materials_ComeFromExampleJson_ById()
    {
        using var s = new StubHarness();
        Assert.Equal("vacuum", s.Materials[0].Name);
        Assert.Equal(0, s.Materials[0].Id);
        Assert.Contains(s.Materials, m => m.Name == "steel");
        Assert.All(s.Materials.Select((m, i) => (m, i)), p => Assert.Equal(p.i, p.m.Id));
    }

    [Fact]
    public void StaticScene_DoesNotChange_WhenStepped()
    {
        using var s = new StubHarness();
        s.LoadScene("stub-hull");
        var before = new float[s.Grid.CellCount];
        var after = new float[s.Grid.CellCount];
        s.ReadOverlay(OverlayKind.Material, before);
        var a0 = s.ReadAudit();
        for (int i = 0; i < 10; i++) s.Step(0.1);
        s.ReadOverlay(OverlayKind.Material, after);
        Assert.Equal(before, after);
        Assert.Equal(1.0, s.SimTime, 9);
        Assert.Equal(a0.EnergyJ, s.ReadAudit().EnergyJ);
        Assert.False(s.ReadOverlay(OverlayKind.Speed, after)); // unsupported overlays say so
    }

    [Fact]
    public void Projectile_MarksHitCells_AndAuditBooksIt()
    {
        using var s = new StubHarness();
        s.LoadScene("stub-hull");
        var tracker = new AuditTracker();
        tracker.Record(s.ReadAudit());
        var p = new ProjectileSpec { RadiusM = 0.05, SpeedMs = 800, DirectionDeg = 0, TargetXM = 3.2, TargetYM = 4.0, StartDistanceM = 1.0 };
        Assert.True(s.TryLaunchEvent(p, out int id, out _));
        Assert.Equal(EventState.Pending, s.Events[0].State);
        for (int i = 0; i < 5; i++) { s.Step(0.001); tracker.Record(s.ReadAudit()); }

        var e = s.Events.Single(x => x.Id == id);
        Assert.Equal(EventState.Settled, e.State);
        Assert.True(e.HasFirstFrame && e.HasLastFrame);
        var dmg = new float[s.Grid.CellCount];
        s.ReadOverlay(OverlayKind.Damage, dmg);
        Assert.True(dmg.Count(d => d > 0) > 0);
        Assert.True(s.ReadAudit().InjectedEnergyJ > 0);
        Assert.Equal(0, tracker.EnergyGainCount);
        Assert.Equal(0, tracker.MassDriftCount);

        var first = s.GetEventFrame(id, EventFrameWhich.First)!;
        var last = s.GetEventFrame(id, EventFrameWhich.Last)!;
        Assert.True(last.SimTime > first.SimTime);
        Assert.Contains(last.Rects, r => r.Kind == DebugRectKind.EventFrame && r.Id == id);
        Assert.NotEqual(first.Overlays[OverlayKind.Damage], last.Overlays[OverlayKind.Damage]);
    }

    [Fact]
    public void Laser_HeatsOnlyTheFirstSurface()
    {
        using var s = new StubHarness();
        s.LoadScene("stub-plate");
        var l = new LaserSpec { OriginXM = 0.2, OriginYM = 0.64, DirectionDeg = 0, PowerW = 1e4, BeamWidthM = 0.01, PulseDurationS = 0.05 };
        Assert.True(s.TryLaunchEvent(l, out int id, out _));
        for (int i = 0; i < 10; i++) s.Step(0.01);
        // Plate spans cells x = 150..157. Front face hot, back face untouched.
        var g = s.Grid;
        g.TryWorldToCellIndex(0.2, 0.64, out _, out int row);
        Assert.True(s.InspectCell(150, row).TemperatureK > StubHarness.AmbientK + 1);
        Assert.Equal(StubHarness.AmbientK, s.InspectCell(157, row).TemperatureK, 6);
        Assert.Equal(EventState.Settled, s.Events.Single(e => e.Id == id).State);
        Assert.Equal(1e4 * 0.05, s.ReadAudit().InjectedEnergyJ, 3);
    }

    [Fact]
    public void Blast_DamagesWithinRadiusOnly()
    {
        using var s = new StubHarness();
        s.LoadScene("stub-hull");
        Assert.True(s.TryLaunchEvent(new BlastSpec { CenterXM = 7, CenterYM = 1.0, EnergyJ = 1e6, RadiusM = 0.5 }, out int id, out _));
        Assert.True(s.Events.Single(e => e.Id == id).HasLastFrame);
        var g = s.Grid;
        g.TryWorldToCellIndex(7, 1.0, out int cx, out int cy);
        Assert.True(s.InspectCell(cx, cy + 3).Damage > 0 || s.InspectCell(cx, cy).Damage > 0);
        Assert.Equal(0, s.InspectCell(70, 40).Damage); // far away
    }

    [Fact]
    public void PaintOps_ChangeCells_AndAreBookedAsInjected()
    {
        using var s = new StubHarness();
        s.LoadScene("stub-plate");
        var tracker = new AuditTracker();
        tracker.Record(s.ReadAudit());
        int rock = s.MaterialId("rock");
        Assert.True(s.Paint(PaintOp.Material(40, 40, 3, rock)) > 0);
        Assert.Equal(rock, s.InspectCell(40, 40).MaterialId);
        Assert.True(s.Paint(PaintOp.Heat(40, 40, 1, 500)) > 0);
        Assert.Equal(StubHarness.AmbientK + 500, s.InspectCell(40, 40).TemperatureK, 6);
        Assert.True(s.Paint(PaintOp.Vacuum(153, 60, 2)) > 0);
        Assert.Equal(0, s.InspectCell(153, 60).MaterialId);
        tracker.Record(s.ReadAudit());
        Assert.Equal(0, tracker.EnergyGainCount);
        Assert.Equal(0, tracker.MassDriftCount);
    }

    [Fact]
    public void BadPolygon_IsRefusedWithReason()
    {
        using var s = new StubHarness();
        var p = new ProjectileSpec { Shape = ProjectileShape.Polygon };
        Assert.False(s.TryLaunchEvent(p, out _, out string? err));
        Assert.False(string.IsNullOrEmpty(err));
    }

    [Fact]
    public void AuditTracker_FlagsEnergyCreation()
    {
        var t = new AuditTracker();
        t.Record(new AuditTotals { MassKg = 10, EnergyJ = 1000 });
        t.Record(new AuditTotals { MassKg = 10, EnergyJ = 1500, InjectedEnergyJ = 500 }); // explained
        Assert.Equal(0, t.EnergyGainCount);
        t.Record(new AuditTotals { MassKg = 10, EnergyJ = 1400, InjectedEnergyJ = 500 }); // loss is fine
        Assert.Equal(0, t.EnergyGainCount);
        var s = t.Record(new AuditTotals { SimTimeS = 3, MassKg = 10.5, EnergyJ = 1600, InjectedEnergyJ = 500 });
        Assert.True(s.EnergyGainFlag);
        Assert.True(s.MassDriftFlag);
        Assert.Equal(3, t.FirstEnergyGainTime);
    }
}

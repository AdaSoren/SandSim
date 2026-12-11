using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using SandSim.Tests.Harness;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>Milestone M1: A1, B1, B2, B3, D1, D2.</summary>
public class M1Tests
{
    private readonly ITestOutputHelper _log;
    public M1Tests(ITestOutputHelper log) { _log = log; }

    // ------------------------------------------------------------------ A1

    private static string DataDirWith(Action<JsonObject> editMaterials)
    {
        string src = Path.Combine(AppContext.BaseDirectory, "Data");
        string dst = TestPaths.NewTempDir("a1");
        foreach (string f in Directory.GetFiles(src, "*.json")) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)));
        string mp = Path.Combine(dst, "materials.json");
        var root = JsonNode.Parse(File.ReadAllText(mp))!.AsObject();
        editMaterials(root);
        File.WriteAllText(mp, root.ToJsonString());
        return dst;
    }

    private static JsonArray MaterialsArray(JsonObject root) => root["materials"]!.AsArray();

    [Fact]
    public void A1_new_material_from_data_only_and_density_change_shows()
    {
        // A new material "test_tungsten", defined only in the JSON (copied from steel, density and strength changed).
        static Action<JsonObject> Add(double density) => root =>
        {
            var arr = MaterialsArray(root);
            var steel = arr.First(m => (string?)m!["name"] == "steel")!.DeepClone().AsObject();
            steel["name"] = "test_tungsten";
            steel.Remove("aliases");
            steel["density"] = density;
            steel["yieldPa"] = 7.5e8;
            steel["tensilePa"] = 9.8e8;
            steel["color"] = "#40ff40";
            arr.Add(steel);
        };
        var results = new List<(double mass, double health, double bodyMass)>();
        foreach (double rho in new[] { 19300.0, 4000.0 })
        {
            var data = SimData.LoadDefault(dataDir: DataDirWith(Add(rho)));
            using var sim = Kit.Load("plate", data);
            Assert.Contains(sim.Materials, m => m.Name == "test_tungsten");
            Assert.Empty(V2Materials.Missing(sim.Materials.Select(m => m.Name)));
            var spec = Kit.Slug(1000, 1.5, 1.0, mass: null, radius: 0.015, material: "test_tungsten");
            Assert.True(sim.TryLaunchEvent(spec, out int id, out string? err), err);
            var bodies = new List<BodyState>();
            sim.ReadBodies(bodies);
            double bm = bodies.Single(b => b.Kind == BodyKind.Projectile).MassKg;
            double expect = EventGeometry.Area(spec) * data.Config.SlabDepthM * rho;
            var a0 = sim.ReadAudit();
            Kit.RunEvent(sim, id, 1e-4, 0.2);
            var h = Kit.Health(sim)[1].Health;
            Kit.AssertAuditClean(sim, a0, _log);
            _log.WriteLine($"rho {rho}: body mass {bm:F5} kg (area x depth x rho = {expect:F5}), plate health {h:F4}");
            Assert.InRange(bm, expect * 0.95, expect * 1.05);
            results.Add((expect, h, bm));
        }
        Assert.True(results[0].bodyMass > 4 * results[1].bodyMass);
        Assert.True(results[0].health < results[1].health, "the heavier slug should leave the plate less healthy");
    }

    // ------------------------------------------------------------------ B1, B2

    [Theory]
    [InlineData(5.0, 0.05, null, 0.3)]
    [InlineData(15000.0, 0.015, 0.05, 0.6)]
    public void B1_B2_projectile_is_cells_and_nothing_is_hidden(double speed, double radius, double? mass, double start)
    {
        using var sim = Kit.Load("plate");
        double depth = sim.Sim.Depth;
        var a0 = sim.ReadAudit();
        var spec = Kit.Slug(speed, 1.5, 1.0, radius: radius, mass: mass, startDistance: start);
        Assert.True(sim.TryLaunchEvent(spec, out int id, out string? err), err);
        var bl = new List<BodyState>(); sim.ReadBodies(bl);
        var proj = bl.Single(b => b.Kind == BodyKind.Projectile);
        double m0 = proj.MassKg;
        double tContact = (start - radius) / speed;
        double dt = Math.Min(1e-3, start / speed / 20);
        double maxMassErr = 0;
        Kit.RunEvent(sim, id, dt, 5.0, () =>
        {
            // B2 live: grid mass equals the audit mass.
            var snap = FrameSnapshot.Capture(sim);
            double gm = Kit.GridMass(snap, depth), am = sim.ReadAudit().MassKg;
            maxMassErr = Math.Max(maxMassErr, Math.Abs(gm - am) / am);
        });
        int n = sim.EventFrameCount(id);
        _log.WriteLine($"{speed} m/s: {n} frames, live grid-vs-audit mass error {maxMassErr:E2}");
        Assert.True(n >= 3);
        Assert.True(maxMassErr < 1e-6, $"B2 live: grid mass differs from audit by {maxMassErr:E3}");
        double cell = sim.Grid.CellSizeM;
        int checkedFrames = 0;
        for (int k = 0; k < n; k++)
        {
            var f = sim.GetEventFrameAt(id, k)!;
            // B2 per frame: the frame's grid mass is the scene mass at that time (initial + projectile, nothing left yet).
            double gm = Kit.GridMass(f, depth);
            double expectM = a0.MassKg + m0;
            bool beforeOutflow = f.SimTime < tContact;
            if (beforeOutflow) Assert.True(Math.Abs(gm - expectM) / expectM < 1e-6, $"B2 frame {k}: {gm} vs {expectM}");
            // B1: the projectile's cells exist; mass within 5% until contact; body centroid within 1 cell of its cells.
            var pb = f.Bodies.Where(b => b.Id == proj.Id).ToList();
            if (f.SimTime < tContact - 1e-12)
            {
                Assert.Single(pb);
                var (cm, cx, cy, cells) = Kit.BodyCells(f, proj.Id, depth);
                Assert.True(cells > 0, $"frame {k}: projectile has no cells");
                Assert.InRange(cm, 0.95 * m0, 1.05 * m0);
                double d = Math.Sqrt((cx - pb[0].XM) * (cx - pb[0].XM) + (cy - pb[0].YM) * (cy - pb[0].YM));
                Assert.True(d <= cell, $"frame {k}: centroid off by {d / cell:F2} cells");
                checkedFrames++;
            }
            else if (pb.Count == 1)
            {
                var (cm, cx, cy, cells) = Kit.BodyCells(f, proj.Id, depth);
                Assert.True(cells > 0, $"frame {k} t={f.SimTime:E4} (contact {tContact:E4}): listed body has no cells: m={pb[0].MassKg:E3} at ({pb[0].XM:F3},{pb[0].YM:F3}) kind {pb[0].Kind}; crop origin ({f.Grid.OriginXM:F3},{f.Grid.OriginYM:F3}) size {f.Grid.Width}x{f.Grid.Height} cell {f.Grid.CellSizeM}; ids here: {string.Join(",", f.Overlays[OverlayKind.BodyId].Select(v => (int)v).Where(v => v != 0).Distinct())}");
            }
        }
        _log.WriteLine($"checked {checkedFrames} approach frames");
        Assert.True(checkedFrames >= 2);
        Kit.AssertAuditClean(sim, a0, _log);
    }

    // ------------------------------------------------------------------ B3

    [Theory]
    [InlineData("b3-approach-5ms.json")]
    [InlineData("b3-approach-15kms.json")]
    public void B3_approach_is_visible_as_cells(string file)
    {
        var sc = Scenario.Load(Path.Combine(Kit.AcceptDir, file));
        using var sim = Kit.Load(sc.Scene);
        var spec = (ProjectileSpec)sc.Events[0];
        Assert.True(sim.TryLaunchEvent(spec, out int id, out string? err), err);
        var bl = new List<BodyState>(); sim.ReadBodies(bl);
        int pid = bl.Single(b => b.Kind == BodyKind.Projectile).Id;
        Kit.RunEvent(sim, id, sc.StepDtS ?? 1e-3, sc.DurationS);
        int n = sim.EventFrameCount(id);
        double tContact = spec.TimeToTargetS - spec.RadiusM / spec.SpeedMs;
        double cell = sim.Grid.CellSizeM, maxStep = 0, minDtRec = double.MaxValue;
        int approach = 0;
        (double x, double y, double t)? prev = null;
        for (int k = 0; k < n; k++)
        {
            var f = sim.GetEventFrameAt(id, k)!;
            if (f.SimTime > tContact) break;
            var b = f.Bodies.FirstOrDefault(x => x.Id == pid);
            Assert.True(b.CellCount > 0, $"frame {k} at t={f.SimTime}: projectile not in the frame as cells");
            if (prev is { } p)
            {
                double d = Math.Sqrt((b.XM - p.x) * (b.XM - p.x) + (b.YM - p.y) * (b.YM - p.y)) / cell;
                maxStep = Math.Max(maxStep, d);
                minDtRec = Math.Min(minDtRec, f.SimTime - p.t);
            }
            prev = (b.XM, b.YM, f.SimTime);
            approach++;
        }
        _log.WriteLine($"{file}: {approach} approach frames, largest step {maxStep:F2} cells, recorded step {minDtRec:E2} s");
        Assert.True(approach >= 10);
        Assert.True(maxStep <= 2.0, $"approach moved {maxStep:F2} view cells between frames");
    }

    // ------------------------------------------------------------------ D1, D2

    [Fact]
    public void D1_health_fractions_on_hull_box()
    {
        using var sim = Kit.Load("hull-box");
        var spec = Kit.FromScenario("d1-hull-hit-300ms.json");
        var a0 = sim.ReadAudit();
        Assert.True(sim.TryLaunchEvent(spec, out int id, out string? err), err);
        Kit.RunEvent(sim, id, 1e-3, 1.0);
        var h = Kit.Health(sim);
        foreach (var c in h.Values) _log.WriteLine($"component {c.ComponentId}: health {c.Health:F5}, mass {c.MassRemainingKg:F4} kg, bonds {c.BondsIntact}, peak T {c.PeakTemperatureK:F0} K, exposed {c.VacuumExposedFraction:F3}");
        Assert.Equal(2, h.Count); // per component, not per cell
        Assert.All(h.Values, c => Assert.InRange(c.Health, 0, 1));
        Assert.True(h[1].Health < 1, "hull should be damaged");
        Assert.InRange(h[2].Health, 1 - 1e-3, 1);
        Kit.AssertAuditClean(sim, a0, _log);
    }

    private double HealthAfter(string scene, ProjectileSpec spec, int comp, out Dictionary<int, ComponentHealth> all, bool hiFi = false)
    {
        using var sim = Kit.Load(scene, hiFi ? Kit.HiFi() : null);
        var a0 = sim.ReadAudit();
        Assert.True(sim.TryLaunchEvent(spec, out int id, out string? err), err);
        Kit.RunEvent(sim, id, Math.Min(1e-3, spec.StartDistanceM / spec.SpeedMs / 10), 1.0);
        all = Kit.Health(sim);
        Kit.AssertAuditClean(sim, a0);
        return all[comp].Health;
    }

    [Fact]
    public void D2_bigger_or_faster_gives_lower_health()
    {
        // Same aim on the hull's left wall (away from the equipment).
        var speeds = new[] { 100.0, 300.0, 1000.0, 3000.0 };
        // M6c: run at high fidelity (4 particles across the slug): at the speed default (2 across) a 7.5 mm slug is two
        // particles wide and the size ordering is lost in the noise (see NOTES §4, modified tests).
        var hs = speeds.Select(v => HealthAfter("hull-box", Kit.Slug(v, 0.6, 1.2, startDistance: 0.4), 1, out _, hiFi: true)).ToList();
        _log.WriteLine("hull health vs speed: " + string.Join(", ", speeds.Zip(hs, (v, h) => $"{v} m/s -> {h:F4}")));
        for (int i = 1; i < hs.Count; i++) Assert.True(hs[i] <= hs[i - 1] + 1e-9, $"faster gave higher health at {speeds[i]}");
        var masses = new[] { 0.02, 0.05, 0.1, 0.2 };
        var hm = masses.Select(m =>
        {
            double h = HealthAfter("hull-box", Kit.Slug(1000, 0.6, 1.2, startDistance: 0.4, mass: m, radius: 0.0075 * Math.Sqrt(m / 0.02) * 1.0), 1, out var all, hiFi: true);
            var c = all[1];
            _log.WriteLine($"  {m} kg: hull health {c.Health:F5}, mass {c.MassRemainingKg:F4} kg, bonds {c.BondsIntact}, peak T {c.PeakTemperatureK:F0} K, exposed {c.VacuumExposedFraction:F4}");
            return h;
        }).ToList();
        _log.WriteLine("hull health vs mass: " + string.Join(", ", masses.Zip(hm, (m, h) => $"{m} kg -> {h:F4}")));
        // Equal within the model's resolution: these slugs only dent the 3 cm wall (about 1170 bonds); one bond more or
        // less is ~0.0009 of health. A difference below 0.0005 is counted as equal (see NOTES).
        for (int i = 1; i < hm.Count; i++) Assert.True(hm[i] <= hm[i - 1] + 5e-4, $"bigger gave higher health at {masses[i]} kg");
        Assert.True(hm[^1] < hm[0], "the heaviest slug did not do more than the lightest");
    }

    [Fact]
    public void D2_hit_component_reads_lower_than_the_other()
    {
        // A hit on the equipment: fired from inside the box (its interior is vacuum) at the equipment block.
        var onEquip = Kit.Slug(1000, 1.15, 1.2, startDistance: 0.4);
        HealthAfter("hull-box", onEquip, 2, out var h1);
        _log.WriteLine($"hit on equipment: hull {h1[1].Health:F4}, equipment {h1[2].Health:F4}");
        Assert.True(h1[2].Health < h1[1].Health);
        // A hit on the hull wall away from the equipment (low on the left wall: nothing behind it but the far wall).
        HealthAfter("hull-box", Kit.Slug(1000, 0.6, 0.7, startDistance: 0.4), 1, out var h2);
        _log.WriteLine($"hit on hull: hull {h2[1].Health:F4}, equipment {h2[2].Health:F4}");
        Assert.True(h2[1].Health < h2[2].Health);
    }
}

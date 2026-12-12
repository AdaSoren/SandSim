using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>Sandbox fixes (branch feature/sandbox-fixes-and-fuels): brush placement modes, loose and liquid cells that
/// start to fall at once, finite overlays after any brush stroke.</summary>
public class SandboxTests
{
    private readonly ITestOutputHelper _log;
    public SandboxTests(ITestOutputHelper log) { _log = log; }

    private static int Mat(Simulation s, string name) => s.Mats.IdOf(name);

    /// <summary>Every overlay value that must be a number is one: temperature of every cell holding anything, density and
    /// pressure everywhere; a cell with gas mass has a species with mass.</summary>
    internal static void AssertFinite(SandSimHarness sim, string where)
    {
        var s = sim.Sim;
        int n = sim.Grid.CellCount;
        var t = new float[n]; var d = new float[n]; var p = new float[n]; var m = new float[n];
        Assert.True(sim.ReadOverlay(OverlayKind.Temperature, t));
        Assert.True(sim.ReadOverlay(OverlayKind.Density, d));
        Assert.True(sim.ReadOverlay(OverlayKind.Pressure, p));
        Assert.True(sim.ReadOverlay(OverlayKind.Material, m));
        for (int i = 0; i < n; i++)
        {
            Assert.True(float.IsFinite(d[i]) && d[i] >= 0, $"{where}: density {d[i]} at cell {i % sim.Grid.Width},{i / sim.Grid.Width}");
            Assert.True(float.IsFinite(p[i]) && p[i] >= 0, $"{where}: pressure {p[i]} at cell {i % sim.Grid.Width},{i / sim.Grid.Width}");
            if (d[i] > 0 || m[i] != 0)
                Assert.True(float.IsFinite(t[i]), $"{where}: temperature {t[i]} (material {m[i]}, density {d[i]}) at cell {i % sim.Grid.Width},{i / sim.Grid.Width}");
        }
        for (int i = 0; i < s.W.N; i++)
        {
            if (s.Gas.Total[i] <= 0) continue;
            bool any = false;
            for (int k = 0; k < s.Gas.Species.Count; k++) if (s.Gas.Rho[k][i] > 0) { any = true; break; }
            Assert.True(any, $"{where}: gas mass {s.Gas.Total[i]:E3} with no species at {i % s.W.W},{i / s.W.W}");
        }
    }

    /// <summary>A closed steel tank (inside 0.1-0.5 m x 0.1-0.5 m, 2 cm cells) full of water up to waterTopM, air above,
    /// air around it, 1 g.</summary>
    internal static SandSimHarness Tank(string id, double waterTopM = 0.5)
    {
        string water = waterTopM > 0.1 ? $$""", { "label": "water", "component": "water", "xM": 0.1, "yM": 0.1, "wM": 0.4, "hM": {{waterTopM - 0.1}}, "material": "water", "bond": "none", "op": "rect" }""" : "";
        return DustTests.LoadSpec($$"""
        {
          "id": "{{id}}", "description": "tank",
          "widthM": 0.8, "heightM": 0.8, "cellSizeM": 0.02, "originXM": 0, "originYM": 0,
          "gravity": { "kind": "uniform", "ax": 0, "ay": -9.81 }, "exterior": "vacuum", "defaultTemperatureK": 293,
          "components": [ { "tag": "tank" }, { "tag": "water" }, { "tag": "gas" } ],
          "ops": [
            { "label": "air", "component": "gas", "xM": 0, "yM": 0, "wM": 0.8, "hM": 0.8, "species": "air", "pressurePa": 101325, "temperatureK": 293, "op": "gas" },
            { "label": "tank", "component": "tank", "xM": 0.08, "yM": 0.08, "wM": 0.44, "hM": 0.44, "thicknessM": 0.02, "material": "steel", "bond": "structure", "op": "shell" }
            {{water}}
          ]
        }
        """);
    }

    private static (int x, int y) CellOf(SandSimHarness sim, double xM, double yM)
    {
        var g = sim.Grid;
        return ((int)((xM - g.OriginXM) / g.CellSizeM), g.Height - 1 - (int)((yM - g.OriginYM) / g.CellSizeM));
    }

    // ------------------------------------------------------------------ brush placement modes

    [Fact, Trait("Speed", "fast")]
    public void Auto_placement_follows_the_material()
    {
        using var sim = Tank("auto");
        var s = sim.Sim;
        Assert.Equal(PaintPlacement.Dust, sim.ResolvePlacement(Mat(s, "copper_dust"), PaintPlacement.Auto));
        Assert.Equal(PaintPlacement.Dust, sim.ResolvePlacement(Mat(s, "soot"), PaintPlacement.Auto));
        Assert.Equal(PaintPlacement.Dust, sim.ResolvePlacement(Mat(s, "copper_dust"), PaintPlacement.Solid)); // never an anchored powder
        Assert.Equal(PaintPlacement.Loose, sim.ResolvePlacement(Mat(s, "water"), PaintPlacement.Auto));
        Assert.Equal(PaintPlacement.Loose, sim.ResolvePlacement(Mat(s, "air"), PaintPlacement.Auto));
        Assert.Equal(PaintPlacement.Solid, sim.ResolvePlacement(Mat(s, "copper"), PaintPlacement.Auto));
        Assert.Equal(PaintPlacement.Loose, sim.ResolvePlacement(Mat(s, "water"), PaintPlacement.Dust)); // no water dust
        Assert.Equal(PaintPlacement.Dust, sim.ResolvePlacement(Mat(s, "copper"), PaintPlacement.Dust));
    }

    [Fact, Trait("Speed", "fast")]
    public void Powdered_copper_hangs_as_dust_and_settles_never_an_anchored_solid()
    {
        using var sim = Tank("copper-dust", waterTopM: 0);
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        int cells0 = Enumerable.Range(0, s.W.N).Count(i => s.W.Kind[i] != CellKind.Empty);
        var (x, y) = CellOf(sim, 0.3, 0.42);
        Assert.True(sim.Paint(PaintOp.Material(x, y, 3, Mat(s, "copper_dust"), placement: PaintPlacement.Auto)) > 0);
        Assert.Equal(cells0, Enumerable.Range(0, s.W.N).Count(i => s.W.Kind[i] != CellKind.Empty)); // no cells made
        double d0 = DustTests.Species(s, "copper_dust");
        Assert.True(d0 > 0, "no copper dust in the air");
        // The old behaviour (Solid on a dust material) also gives dust now.
        Assert.True(sim.Paint(PaintOp.Material(x, y - 5, 1, Mat(s, "copper_dust"))) > 0);
        Assert.Equal(cells0, Enumerable.Range(0, s.W.N).Count(i => s.W.Kind[i] != CellKind.Empty));
        AssertFinite(sim, "after dust paint");
        for (int k = 0; k < 100; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status);
        double d1 = DustTests.Species(s, "copper_dust");
        _log.WriteLine($"copper dust suspended {d0 * 1e3:F3} g -> {d1 * 1e3:F3} g after 1 s; beds {s.BedDustKg() * 1e3:F3} g");
        Assert.True(s.DustSettledKg > 0 || s.BedDustKg() > 0, "the copper dust did not settle at all");
        AssertFinite(sim, "after 1 s");
        Kit.AssertAuditClean(sim, a0, _log);
    }

    [Fact, Trait("Speed", "fast")]
    public void Brush_over_gas_water_and_solid_in_every_mode_leaves_finite_values()
    {
        string[] mats = { "copper", "copper_dust", "water", "rock", "air", "soot", "steel", "vacuum" };
        var modes = new[] { PaintPlacement.Solid, PaintPlacement.Loose, PaintPlacement.Dust, PaintPlacement.Auto };
        using var sim = Tank("brush-all", waterTopM: 0.3);
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        // Over gas (above the water), water, the tank wall (solid) and outside air.
        double[][] spots = { new[] { 0.3, 0.4 }, new[] { 0.3, 0.2 }, new[] { 0.09, 0.3 }, new[] { 0.7, 0.7 } };
        int k = 0;
        foreach (var sp in spots)
            foreach (var mode in modes)
                foreach (var name in mats)
                {
                    var (x, y) = CellOf(sim, sp[0] + 0.002 * (k % 5), sp[1]);
                    sim.Paint(PaintOp.Material(x, y, 2, Mat(s, name), placement: mode));
                    if (++k % 8 == 0) Assert.Equal(StepStatus.Ok, sim.Step(0.002).Status);
                    AssertFinite(sim, $"{name} {mode} at {sp[0]},{sp[1]}");
                }
        // Heat, spark and vacuum strokes on top.
        foreach (var sp in spots)
        {
            var (x, y) = CellOf(sim, sp[0], sp[1]);
            sim.Paint(PaintOp.Heat(x, y, 2, 2500));
            sim.Paint(PaintOp.Spark(x + 3, y, 2));
            sim.Paint(PaintOp.Vacuum(x - 3, y, 1));
            AssertFinite(sim, $"heat/spark/vacuum at {sp[0]},{sp[1]}");
        }
        for (int j = 0; j < 50; j++) Assert.Equal(StepStatus.Ok, sim.Step(0.002).Status);
        AssertFinite(sim, "after stepping");
        Kit.AssertAuditClean(sim, a0, _log);
    }

    // ------------------------------------------------------------------ loose cells fall at once

    [Fact, Trait("Speed", "fast")]
    public void A_loose_copper_cell_painted_in_mid_air_falls_at_g_from_the_first_step()
    {
        using var sim = Tank("fall", waterTopM: 0);
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        var (x, y) = CellOf(sim, 0.3, 0.48);
        Assert.Equal(1, sim.Paint(PaintOp.Material(x, y, 0, Mat(s, "copper"), placement: PaintPlacement.Loose)));
        int i0 = s.W.Idx(x, y);
        Assert.Equal(CellKind.Granular, s.W.Kind[i0]);
        double dt = 1e-3, cell = s.W.Cell;
        int row0 = y;
        var rows = new List<(double t, double fall)>();
        for (int k = 1; k <= 250; k++)
        {
            Assert.Equal(StepStatus.Ok, sim.Step(dt).Status);
            int idx = Enumerable.Range(0, s.W.N).First(i => s.W.Kind[i] == CellKind.Granular);
            double fall = (idx / s.W.W - row0) * cell;
            if (k % 25 == 0) rows.Add((k * dt, fall));
        }
        foreach (var (t, fall) in rows)
        {
            double ideal = 0.5 * 9.81 * t * t;
            _log.WriteLine($"t {t:F3} s: fell {fall:F3} m, ideal {ideal:F3} m");
            Assert.True(Math.Abs(fall - ideal) <= 2 * cell + 1e-9, $"at t {t:F3} s fell {fall:F3} m, ideal {ideal:F3} m");
        }
        Assert.True(rows[^1].fall > 0.2, "the copper cell barely fell");
        Kit.AssertAuditClean(sim, a0, _log);
    }

    [Fact, Trait("Speed", "fast")]
    public void Water_above_an_air_band_in_a_sealed_tank_falls_and_the_air_rises_to_the_top()
    {
        using var sim = Tank("bubble", waterTopM: 0.5);
        var s = sim.Sim;
        // The tank is full: no gas inside it.
        bool Inside(int i) { var (cx, cy) = s.W.Centre(i % s.W.W, i / s.W.W); return cx > 0.1 && cx < 0.5 && cy > 0.1 && cy < 0.5; }
        Assert.DoesNotContain(Enumerable.Range(0, s.W.N), i => Inside(i) && s.Gas.Total[i] > 0);
        // A one-cell band of air across the tank at mid height (the band in Jon's tower A tank).
        var (x0, y) = CellOf(sim, 0.11, 0.30);
        var (x1, _) = CellOf(sim, 0.49, 0.30);
        for (int x = x0; x <= x1; x++) sim.Paint(PaintOp.Material(x, y, 0, Mat(s, "air"), placement: PaintPlacement.Auto));
        var a0 = sim.ReadAudit();
        double water0 = Enumerable.Range(0, s.W.N).Where(i => s.W.Kind[i] == CellKind.Liquid).Sum(i => (double)s.W.Mass[i]);
        double gas0 = Enumerable.Range(0, s.W.N).Where(Inside).Sum(i => (double)s.Gas.Total[i]);
        Assert.True(gas0 > 0);
        double topY = 0;
        double tRise = -1;
        for (int k = 1; k <= 200; k++)
        {
            Assert.Equal(StepStatus.Ok, sim.Step(0.005).Status);
            // Mean height of the gas inside the tank.
            double gm = 0, gy = 0;
            for (int i = 0; i < s.W.N; i++)
                if (Inside(i) && s.Gas.Total[i] > 0) { gm += s.Gas.Total[i]; gy += s.Gas.Total[i] * s.W.Centre(i % s.W.W, i / s.W.W).Item2; }
            topY = gy / gm;
            if (tRise < 0 && topY > 0.47) tRise = k * 0.005;
        }
        double water1 = Enumerable.Range(0, s.W.N).Where(i => s.W.Kind[i] == CellKind.Liquid).Sum(i => (double)s.W.Mass[i]);
        _log.WriteLine($"air band at 0.30 m: gas mean height {topY:F3} m after 1 s, reached the top at {tRise:F3} s; water {water0:F4} -> {water1:F4} kg");
        // Ten cells of water above the band, each falls one cell from rest (sqrt(2 x 0.02 / 9.81) = 0.064 s): the air
        // reaches the top in about 0.1-0.7 s, not in one step.
        Assert.True(tRise > 0.06 && tRise < 0.8, $"the air did not rise to the top at a sensible speed (mean height {topY:F3} m, top at {tRise:F3} s)");
        Assert.InRange(water1 / water0, 1 - 1e-4, 1 + 1e-6); // a little evaporates into the air
        Kit.AssertAuditClean(sim, a0, _log);
    }

    [Fact, Trait("Speed", "fast")]
    public void A_settled_sand_pile_and_tank_water_stay_at_rest()
    {
        using var sim = Tank("rest", waterTopM: 0.3);
        var s = sim.Sim;
        // A rubble pile on the floor outside the tank's water: loose rock in a triangle on the tank's top lid.
        var (cx, cy) = CellOf(sim, 0.3, 0.53);
        for (int r = 0; r < 4; r++)
            for (int dx = -r; dx <= r; dx++)
                sim.Paint(PaintOp.Material(cx + dx, cy - 3 + r, 0, Mat(s, "rock"), placement: PaintPlacement.Loose));
        for (int k = 0; k < 150; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status); // let it settle
        var snapKind = (CellKind[])s.W.Kind.Clone();
        var snapMat = (short[])s.W.Mat.Clone();
        var a0 = sim.ReadAudit();
        for (int k = 0; k < 100; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status);
        int changed = 0;
        for (int i = 0; i < s.W.N; i++) if (s.W.Kind[i] != snapKind[i] || s.W.Mat[i] != snapMat[i]) changed++;
        _log.WriteLine($"cells changed in the second second: {changed}");
        Assert.Equal(0, changed);
        Kit.AssertAuditClean(sim, a0, _log);
    }

    // ------------------------------------------------------------------ hot dusty cloud: gas sub-step

    /// <summary>Sub-steps over 50 ms and the smallest sub-step that is not the end-of-step remainder (the last cycle
    /// of each step takes whatever time is left, which can be nanoseconds and means nothing).</summary>
    private static (int subs, double wallMs) RunBox(SandSimHarness sim, int steps)
    {
        int subs = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int k = 0; k < steps; k++) { var r = sim.Step(1e-3); Assert.Equal(StepStatus.Ok, r.Status); subs += r.SubSteps; }
        return (subs, sw.Elapsed.TotalMilliseconds);
    }

    /// <summary>Issue 5 of the brief: a hot (~3200 K) spot holding rock vapour and dust next to cold air must not make
    /// the gas step much finer than the same spot of plain hot air. (The planet-city slowdown Jon saw was the blast
    /// wave of the heat-brushed spot waking the whole atmosphere, the same with or without dust: STATUS.md.)</summary>
    [Fact, Trait("Speed", "fast")]
    public void A_hot_dusty_spot_steps_like_a_plain_hot_spot()
    {
        SandSimHarness Make(bool dusty, bool hot)
        {
            var sim = DustTests.Box(dusty ? "hot-dusty" : "hot-plain", "air@101325@293", gravity: true);
            var s = sim.Sim;
            var (x, y) = CellOf(sim, 0.4, 0.3);
            if (dusty)
            {
                s.AddDustRect(0.36, 0.26, 0.08, 0.08, Mat(s, "rock"), 2.0, 3200);
                // and rock vapour (gas), as an evaporating wall gives off
                foreach (int i in Enumerable.Range(0, s.W.N))
                {
                    var (cx, cy) = s.W.Centre(i % s.W.W, i / s.W.W);
                    if (cx < 0.36 || cx > 0.44 || cy < 0.26 || cy > 0.34 || s.W.Kind[i] != CellKind.Empty) continue;
                    var rock = s.Mats[Mat(s, "rock")];
                    float m = 0.1f * s.W.CellVolume; // ~44 kPa of vapour at 3200 K: the spot stays close to the plain one in pressure
                    s.AddVapour((float)cx, (float)cy, Mat(s, "rock"), m, m * rock.GasEFromT(3200f), 0, 0);
                }
            }
            if (hot) sim.Paint(PaintOp.Heat(x, y, 2, 2900));
            return sim;
        }
        using var clean = Make(false, false);
        using var plain = Make(false, true);
        using var dusty = Make(true, true);
        RunBox(clean, 5); RunBox(plain, 5); RunBox(dusty, 5); // warm-up (JIT)
        var c = RunBox(clean, 50);
        var p = RunBox(plain, 50);
        var d = RunBox(dusty, 50);
        _log.WriteLine($"50 ms: clean {c.subs} sub-steps {c.wallMs:F0} ms; plain hot {p.subs} sub-steps {p.wallMs:F0} ms; hot with rock vapour + dust {d.subs} sub-steps {d.wallMs:F0} ms");
        Assert.True(d.subs <= 1.5 * p.subs, $"the dusty hot spot needs {d.subs} sub-steps against {p.subs} for plain hot air");
        Assert.True(d.wallMs <= 3 * p.wallMs + 50, $"the dusty hot spot took {d.wallMs:F0} ms against {p.wallMs:F0} ms");
        Assert.True(p.subs <= 8 * c.subs, $"plain hot air needs {p.subs} sub-steps against {c.subs} clean");
        AssertFinite(dusty, "hot dusty box");
    }

    // ------------------------------------------------------------------ Jon's case: brushing copper in planet-city

    [Fact, Trait("Speed", "slow")]
    public void Planet_city_brush_strokes_leave_no_nan_cells()
    {
        using var sim = Kit.LoadWorkbench("planet-city-atmosphere");
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        var (x, y) = CellOf(sim, 281, 147);
        int cu = Mat(s, "copper");
        for (int k = 0; k < 40; k++)
        {
            sim.Paint(PaintOp.Material(x + (k % 10) - 5, y + (k / 10) * 2, 3, cu));
            sim.Paint(PaintOp.Material(x + 10 + (k % 7), y - 6, 2, Mat(s, "copper_dust"), placement: PaintPlacement.Auto));
            Assert.Equal(StepStatus.Ok, sim.Step(0.001).Status);
        }
        AssertFinite(sim, "after strokes");
        for (int k = 0; k < 100; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.001).Status);
        AssertFinite(sim, "after 0.1 s");
        Kit.AssertAuditClean(sim, a0, _log);
    }
}

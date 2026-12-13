using System;
using System.Globalization;
using System.Linq;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>
/// Blast upgrades: (1) the wall check sees walls of any thickness and free-standing (unanchored-end) plates; (2) a blast
/// in a liquid tank loads its walls with a hydraulic pulse; (3) a contact charge spalls the far face of the plate it
/// sits on, with no help from exterior gas.
/// </summary>
public class BlastUpgradeTests
{
    private readonly ITestOutputHelper _log;
    public BlastUpgradeTests(ITestOutputHelper log) { _log = log; }

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static string F(double v) => v.ToString("R", Inv);

    private static SandSimHarness LoadSpec(string json)
    {
        var h = new SandSimHarness();
        Assert.True(h.TryLoadSceneSpec(SceneSpec.Parse(json), out var err), err);
        return h;
    }

    /// <summary>A zero-g vacuum scene of 2 cm cells with the given ops (JSON objects, comma separated).</summary>
    private static string Scene(string id, double w, double h, string ops) => $$"""
        {
          "id": "{{id}}", "description": "blast upgrade test",
          "widthM": {{F(w)}}, "heightM": {{F(h)}}, "cellSizeM": 0.02, "originXM": 0, "originYM": 0,
          "gravity": { "kind": "none" }, "exterior": "vacuum", "defaultTemperatureK": 293,
          "components": [ { "tag": "hull" }, { "tag": "fill" } ],
          "ops": [ {{ops}} ]
        }
        """;

    private static string Shell(double x, double y, double w, double h, double t, string mat = "steel") =>
        $$"""{ "op": "shell", "component": "hull", "material": "{{mat}}", "bond": "structure", "xM": {{F(x)}}, "yM": {{F(y)}}, "wM": {{F(w)}}, "hM": {{F(h)}}, "thicknessM": {{F(t)}} }""";

    private static string Plate(double x, double y, double w, double h, string mat = "steel") =>
        $$"""{ "op": "rect", "component": "hull", "material": "{{mat}}", "bond": "structure", "xM": {{F(x)}}, "yM": {{F(y)}}, "wM": {{F(w)}}, "hM": {{F(h)}} }""";

    private static string Water(double x, double y, double w, double h) =>
        $$"""{ "op": "rect", "component": "fill", "material": "water", "bond": "none", "temperatureK": 293, "xM": {{F(x)}}, "yM": {{F(y)}}, "wM": {{F(w)}}, "hM": {{F(h)}} }""";

    private static string Air(double x, double y, double w, double h) =>
        $$"""{ "op": "gas", "component": "fill", "species": "air", "pressurePa": 101325, "temperatureK": 293, "xM": {{F(x)}}, "yM": {{F(y)}}, "wM": {{F(w)}}, "hM": {{F(h)}} }""";

    private sealed record Outcome(int Panels, long Bonds, int NewBodies, float Ratio, float LiquidPeakPa);

    /// <summary>Launch the blast, run for tEnd, return what broke. Checks the audit stays clean.</summary>
    private Outcome RunBlast(string sceneJson, BlastSpec blast, double tEnd = 0.03, double dt = 5e-4, string label = "", Action<Simulation>? inspect = null)
    {
        using var sim = LoadSpec(sceneJson);
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        long bonds0 = s.BondsBroken;
        int bodies0 = s.Bodies.Count;
        Assert.True(sim.TryLaunchEvent(blast, out int id, out string? err), err);
        while (sim.SimTime < tEnd - 1e-9) Assert.True(sim.Step(dt).Status == StepStatus.Ok, s.LastError);
        var o = new Outcome(s.PanelFailures, s.BondsBroken - bonds0, s.Bodies.Count - bodies0, s.LastPanelRatio, s.BlastLiquidPeakPa(id));
        _log.WriteLine($"{label}: {blast.EnergyJ:E2} J -> panels {o.Panels}, bonds {o.Bonds}, new bodies {o.NewBodies}, " +
                       $"largest load/capacity {o.Ratio:F3}, liquid peak {o.LiquidPeakPa / 1e6:F2} MPa");
        Kit.AssertAuditClean(sim, a0, _log);
        inspect?.Invoke(s);
        return o;
    }

    private static BlastSpec Blast(double x, double y, double e, double r = 0.1, BlastMode mode = BlastMode.Gas) =>
        new() { Name = "b", CenterXM = x, CenterYM = y, EnergyJ = e, RadiusM = r, DurationS = 0.001, Mode = mode };

    // ------------------------------------------------------------------ (1a) thick walls

    /// <summary>An aluminium box 1.0 x 0.6 m inside, walls of thickness t, full of air.</summary>
    private static string Box(double t) =>
        Scene("thick-box", 1.6 + 2 * t, 1.2 + 2 * t, Shell(0.3, 0.3, 1.0 + 2 * t, 0.6 + 2 * t, t, "aluminium") + ", " + Air(0.3 + t, 0.3 + t, 1.0, 0.6));

    [Trait("Speed", "slow")]
    [Fact]
    public void Thick_walls_break_under_enough_pressure_and_need_more_than_thin_walls()
    {
        static double cx(double t) => 0.3 + t + 0.5;
        static double cy(double t) => 0.3 + t + 0.3;
        // 8-cell (16 cm) walls: the old 6-cell walk took them as backed and they could never break.
        var thickLo = RunBlast(Box(0.16), Blast(cx(0.16), cy(0.16), 1e5), label: "16 cm walls, 100 kJ");
        var thickHi = RunBlast(Box(0.16), Blast(cx(0.16), cy(0.16), 2e6), label: "16 cm walls, 2 MJ");
        var thinLo = RunBlast(Box(0.04), Blast(cx(0.04), cy(0.04), 1e5), label: "4 cm walls, 100 kJ");
        Assert.Equal(0, thickLo.Panels);
        Assert.True(thickHi.Panels > 0, "a 16 cm wall never broke");
        Assert.True(thickHi.Bonds > 0, "no bond of the thick wall broke"); // (its pieces leave this small grid fast)
        Assert.True(thinLo.Panels > 0, "the thin wall held where it should break");
        // Same blast, thick walls carry a far smaller share of their capacity (capacity grows with t^2).
        Assert.True(thickLo.Ratio < 0.25 * thinLo.Ratio, $"thick ratio {thickLo.Ratio} vs thin {thinLo.Ratio}");
    }

    // ------------------------------------------------------------------ (1b) free-standing plates

    private static string Plug(double x, double y) =>
        $$"""{ "op": "rect", "component": "fill", "material": "plastic", "bond": "none", "xM": {{F(x)}}, "yM": {{F(y)}}, "wM": 0.04, "hM": 0.04 }""";

    /// <summary>A "conformance ship": four separate steel plates (2 cm) around a 1.0 x 0.6 m space. The plates do not
    /// touch (no bonds between them, so no plate has a supported end); the corner gaps are sealed with loose plugs
    /// (unbonded granular plastic) so the space is closed, as a ship's interior is.</summary>
    private static string FourPlates() => Scene("four-plates", 2.0, 1.6,
        Plate(0.52, 1.1, 0.96, 0.02) + ", " +   // top
        Plate(0.52, 0.48, 0.96, 0.02) + ", " +  // bottom
        Plate(0.48, 0.52, 0.02, 0.56) + ", " +  // left
        Plate(1.5, 0.52, 0.02, 0.56) + ", " +   // right
        Plug(0.48, 1.08) + ", " + Plug(1.48, 1.08) + ", " + Plug(0.48, 0.48) + ", " + Plug(1.48, 0.48));

    [Fact]
    public void Free_standing_plates_are_checked_and_thrown_outward()
    {
        var lo = RunBlast(FourPlates(), Blast(1.0, 0.8, 50), label: "four plates, 50 J");
        Assert.Equal(0, lo.Panels);
        Assert.Equal(0, lo.NewBodies);
        int outward = 0, inward = 0;
        // (Checked soon after the failure: the pieces leave this small grid within a few tens of ms.)
        var hi = RunBlast(FourPlates(), Blast(1.0, 0.8, 1e5), tEnd: 0.005, label: "four plates, 100 kJ", inspect: s =>
        {
            // The pieces move away from the blast.
            foreach (var b in s.Bodies)
            {
                double rx = b.X - 1.0, ry = b.Y - 0.8;
                double vr = (rx * b.Vx + ry * b.Vy) / Math.Max(1e-9, Math.Sqrt(rx * rx + ry * ry));
                if (vr > 0.1) outward++; else if (vr < -0.1) inward++;
                _log.WriteLine($"body {b.Id}: {b.Count} cells at ({b.X:F2}, {b.Y:F2}) v ({b.Vx:F2}, {b.Vy:F2}) m/s");
            }
        });
        Assert.True(hi.Panels > 0, "no free-standing plate failed");
        Assert.True(hi.NewBodies >= 2, "plates were not freed as bodies");
        Assert.True(outward > 0 && inward == 0, $"outward {outward}, inward {inward}");
    }

    [Fact]
    public void Anchored_panels_still_break_as_before()
    {
        // A closed box of 2 cm aluminium (supported corners): breaks under a big blast, holds under a tiny one.
        string box = Scene("box", 1.6, 1.2, Shell(0.3, 0.3, 1.0, 0.6, 0.02, "aluminium") + ", " + Air(0.32, 0.32, 0.96, 0.56));
        Assert.Equal(0, RunBlast(box, Blast(0.8, 0.6, 20), label: "2 cm box, 20 J").Panels);
        Assert.True(RunBlast(box, Blast(0.8, 0.6, 1e5), label: "2 cm box, 100 kJ").Panels > 0);
    }

    // ------------------------------------------------------------------ (2) liquid tanks

    /// <summary>A steel tank (4 cm walls), 1.0 x 0.6 m inside, in vacuum. fill: 0 (empty), 1 (full), or a fraction
    /// (water at the bottom, vacuum ullage above; zero g).</summary>
    private static string Tank(double fill)
    {
        string ops = Shell(0.3, 0.3, 1.08, 0.68, 0.04);
        if (fill > 0) ops += ", " + Water(0.34, 0.34, 1.0, Math.Round(0.6 * fill / 0.02) * 0.02);
        return Scene("tank", 1.68, 1.28, ops);
    }

    [Trait("Speed", "slow")]
    [Fact]
    public void Blast_in_a_liquid_tank_breaks_walls_an_empty_tank_holds()
    {
        const double E = 5000, cx = 0.84, cy = 0.5;
        var empty = RunBlast(Tank(0), Blast(cx, cy, E), label: "empty tank");
        var full = RunBlast(Tank(1), Blast(cx, cy, E), label: "full tank");
        var part = RunBlast(Tank(0.7), Blast(cx, cy, E), label: "70% tank");
        Assert.Equal(0f, empty.LiquidPeakPa);
        Assert.True(full.LiquidPeakPa > 0 && part.LiquidPeakPa > 0, "no liquid pulse");
        Assert.True(full.LiquidPeakPa > part.LiquidPeakPa, "ullage did not relieve the pulse");
        Assert.True(full.Panels > empty.Panels, $"full {full.Panels} vs empty {empty.Panels}");
        Assert.True(part.Panels > empty.Panels, $"70% {part.Panels} vs empty {empty.Panels}");
        Assert.True(full.Ratio > 3 * empty.Ratio, $"load ratio full {full.Ratio} vs empty {empty.Ratio}");
    }

    [Trait("Speed", "slow")]
    [Fact]
    public void Liquid_tank_fails_at_a_lower_energy_than_an_empty_one()
    {
        // Lowest of a ladder of energies that breaks a wall, for the full tank and the empty one.
        double[] ladder = { 500, 2000, 8000, 32000, 128000 };
        double First(double fill) { foreach (double e in ladder) if (RunBlast(Tank(fill), Blast(0.84, 0.5, e), tEnd: 0.02, label: $"fill {fill}").Panels > 0) return e; return double.PositiveInfinity; }
        double eFull = First(1), eEmpty = First(0);
        _log.WriteLine($"first failure: full tank {eFull} J, empty tank {eEmpty} J");
        Assert.True(eFull < eEmpty, $"full {eFull} J vs empty {eEmpty} J");
    }

    [Fact]
    public void Blast_far_from_liquid_is_unchanged_by_liquid_coupling()
    {
        // A tank of water elsewhere in the scene does not take part in a blast that does not touch it.
        string ops = Shell(0.3, 0.3, 1.08, 0.68, 0.04) + ", " + Water(0.34, 0.34, 1.0, 0.6) + ", " + Shell(1.8, 0.3, 1.08, 0.68, 0.04, "aluminium") + ", " + Air(1.84, 0.34, 1.0, 0.6);
        var o = RunBlast(Scene("two-tanks", 3.2, 1.28, ops), Blast(2.34, 0.64, 2000), tEnd: 0.01, label: "blast in the air tank");
        Assert.Equal(0f, o.LiquidPeakPa);
    }

    // ------------------------------------------------------------------ (3) contact charge

    /// <summary>A closed steel hull 1.0 x 0.6 m outside, walls of thickness t, vacuum inside and out.</summary>
    private static string Hull(double t) => Scene("hull", 1.6, 1.2, Shell(0.3, 0.3, 1.0, 0.6, t));

    [Fact]
    public void Contact_charge_spalls_the_inner_face_of_a_hull_in_vacuum()
    {
        const double top = 0.9; // outer face of the top wall
        using var sim = LoadSpec(Hull(0.04));
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        double gas0 = 0; for (int i = 0; i < s.W.N; i++) gas0 += s.Gas.Total[i];
        Assert.Equal(0, gas0); // vacuum everywhere: nothing outside to push
        int bodies0 = s.Bodies.Count;
        var spec = Blast(0.8, top, 1e6, 0.1, BlastMode.Contact);
        Assert.True(sim.TryLaunchEvent(spec, out int id, out string? err), err);
        var ev = s.Events.First(e => e.Id == id);
        // At launch, before any gas has moved: the scab is already off and flying inward (down).
        var scabs = s.Bodies.Skip(bodies0).ToList();
        _log.WriteLine($"contact 1 MJ on 4 cm steel: coupled {ev.ContactJ:E3} J, scabs {ev.SpallBodies} ({ev.SpallCells} cells), " +
                       $"kinetic {ev.SpallKineticJ:E3} J; " + string.Join("; ", scabs.Select(b => $"({b.X:F3}, {b.Y:F3}) v ({b.Vx:F1}, {b.Vy:F1}) {b.Mass:F3} kg")));
        Assert.True(ev.SpallBodies > 0 && scabs.Count > 0, "no spall");
        foreach (var b in scabs)
        {
            Assert.True(b.Vy < -10 && Math.Abs(b.Vx) < 1e-3, $"scab velocity ({b.Vx}, {b.Vy})");
            Assert.True(b.Y < top - 0.02, $"scab at y {b.Y}: not the inner layer");
        }
        Assert.True(ev.SpallKineticJ <= ev.ContactJ, "scabs carry more energy than the charge put in");
        Assert.True(ev.SpallKineticJ <= spec.EnergyJ);
        // The outer layer of the top wall is still there under the charge (a scab, not a hole).
        Assert.True(s.W.CellAt(0.8, top - 0.01, out int ox, out int oy) && s.W.Kind[s.W.Idx(ox, oy)] == CellKind.Solid, "outer face gone");
        for (int k = 0; k < 20; k++) Assert.Equal(StepStatus.Ok, sim.Step(5e-4).Status);
        // The scabs keep going inward.
        foreach (var b in scabs.Where(b => s.Bodies.Contains(b))) Assert.True(b.Vy < 0);
        Kit.AssertAuditClean(sim, a0, _log);
    }

    [Fact]
    public void Contact_charge_spall_needs_enough_energy_and_a_free_back_face()
    {
        // Too small a charge: no spall.
        using (var sim = LoadSpec(Hull(0.04)))
        {
            Assert.True(sim.TryLaunchEvent(Blast(0.8, 0.9, 1e4, 0.1, BlastMode.Contact), out int id, out var err), err);
            Assert.Equal(0, sim.Sim.Events.First(e => e.Id == id).SpallBodies);
        }
        // A thick block (backed far beyond the pulse): the stress has died away before the back face.
        using (var sim = LoadSpec(Scene("block", 1.6, 1.2, Plate(0.3, 0.3, 1.0, 0.6))))
        {
            Assert.True(sim.TryLaunchEvent(Blast(0.8, 0.9, 1e6, 0.1, BlastMode.Contact), out int id, out var err), err);
            Assert.Equal(0, sim.Sim.Events.First(e => e.Id == id).SpallBodies);
        }
    }

    [Fact]
    public void Contact_charge_on_a_one_cell_plate_punches_through()
    {
        using var sim = LoadSpec(Hull(0.02));
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        Assert.True(sim.TryLaunchEvent(Blast(0.8, 0.9, 1e6, 0.1, BlastMode.Contact), out int id, out var err), err);
        var ev = s.Events.First(e => e.Id == id);
        _log.WriteLine($"1-cell plate: scabs {ev.SpallBodies}, cells {ev.SpallCells}, kinetic {ev.SpallKineticJ:E3} J");
        Assert.True(ev.SpallBodies > 0);
        // The plate under the charge is gone: a hole through to the inside.
        Assert.True(s.W.CellAt(0.8, 0.89, out int x, out int y));
        Assert.NotEqual(CellKind.Solid, s.W.Kind[s.W.Idx(x, y)]);
        for (int k = 0; k < 10; k++) Assert.Equal(StepStatus.Ok, sim.Step(5e-4).Status);
        Kit.AssertAuditClean(sim, a0, _log);
    }

    [Fact]
    public void Contact_charge_on_sub_cell_armour_punches_through()
    {
        // Pulsar-like: 3 mm steel armour on 0.15 m cells (a partly filled cell row), in vacuum.
        using var sim = LoadSpec("""
        {
          "id": "thin-armour", "description": "3 mm plate on 15 cm cells",
          "widthM": 3.0, "heightM": 3.0, "cellSizeM": 0.15, "originXM": 0, "originYM": 0,
          "gravity": { "kind": "none" }, "exterior": "vacuum", "defaultTemperatureK": 293,
          "components": [ { "tag": "armour" } ],
          "ops": [ { "op": "rect", "component": "armour", "material": "steel", "bond": "structure", "xM": 0.75, "yM": 1.5, "wM": 1.5, "hM": 0.003 } ]
        }
        """);
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        Assert.True(s.W.CellAt(1.5, 1.501, out int x, out int y));
        int c = s.W.Idx(x, y);
        Assert.Equal(CellKind.Solid, s.W.Kind[c]);
        _log.WriteLine($"armour cell fill {s.W.Mass[c] / (7850 * s.W.CellVolume):F4}");
        Assert.True(sim.TryLaunchEvent(Blast(1.5, 1.503, 1e6, 0.1, BlastMode.Contact), out int id, out var err), err);
        var ev = s.Events.First(e => e.Id == id);
        _log.WriteLine($"3 mm armour: scabs {ev.SpallBodies}, cells {ev.SpallCells}, kinetic {ev.SpallKineticJ:E3} J of {ev.ContactJ:E3} J");
        Assert.True(ev.SpallBodies > 0, "no punch-through");
        Assert.NotEqual(CellKind.Solid, s.W.Kind[c]); // the plate under the charge is gone
        Assert.True(ev.SpallKineticJ <= ev.ContactJ);
        foreach (var b in s.Bodies) Assert.True(b.Vy < 0, "plug not thrown away from the charge");
        for (int k = 0; k < 10; k++) Assert.Equal(StepStatus.Ok, sim.Step(5e-4).Status);
        Kit.AssertAuditClean(sim, a0, _log);
    }

    [Fact]
    public void Default_blast_mode_is_gas_and_throws_no_spall()
    {
        Assert.Equal(BlastMode.Gas, new BlastSpec().Mode);
        using var sim = LoadSpec(Hull(0.04));
        int bodies0 = sim.Sim.Bodies.Count;
        Assert.True(sim.TryLaunchEvent(Blast(0.8, 0.92, 1e6, 0.1), out int id, out var err), err);
        var ev = sim.Sim.Events.First(e => e.Id == id);
        Assert.Equal(0, ev.SpallBodies);
        Assert.Equal(0f, ev.ContactJ);
        Assert.Equal(1f, ev.BlastGasFrac);
        Assert.Equal(bodies0, sim.Sim.Bodies.Count);
    }

    [Fact]
    public void Blast_mode_json_defaults_and_round_trips()
    {
        string json = SpecJson.Serialize<EventSpec>(new BlastSpec { Name = "b", EnergyJ = 1e5 });
        Assert.DoesNotContain("mode", json, StringComparison.OrdinalIgnoreCase);
        var back = (BlastSpec)SpecJson.Deserialize<EventSpec>(json);
        Assert.Equal(BlastMode.Gas, back.Mode);
        string jc = SpecJson.Serialize<EventSpec>(new BlastSpec { Name = "c", Mode = BlastMode.Contact });
        Assert.Contains("\"mode\": \"contact\"", jc);
        Assert.Equal(BlastMode.Contact, ((BlastSpec)SpecJson.Deserialize<EventSpec>(jc)).Mode);
        // Older files (no field) read as gas.
        var old = (BlastSpec)SpecJson.Deserialize<EventSpec>("""{ "type": "blast", "energyJ": 1000, "radiusM": 0.2 }""");
        Assert.Equal(BlastMode.Gas, old.Mode);
    }
}

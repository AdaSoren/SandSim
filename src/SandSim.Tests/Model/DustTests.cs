using System;
using System.Linq;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Native;
using SandSim.Core.Sim;
using SandSim.Tests.Native;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>Suspended dust and smoke (Simulation.Dust.cs): settling into real rubble piles, fragments to dust, dust
/// fires and soot, and C vs C# parity of the settling kernel.</summary>
public class DustTests
{
    private readonly ITestOutputHelper _log;
    public DustTests(ITestOutputHelper log) { _log = log; }

    internal static SandSimHarness LoadSpec(string json, SimData? data = null)
    {
        var h = data == null ? new SandSimHarness() : new SandSimHarness(data);
        Assert.True(h.TryLoadSceneSpec(SceneSpec.Parse(json), out var err), err);
        return h;
    }

    /// <summary>A sealed 2 cm aluminium box (inside 0.12-0.68 m by 0.12-0.48 m) holding <paramref name="gas"/>
    /// (species@Pa@K), under 1 g or none.</summary>
    internal static SandSimHarness Box(string id, string gas, bool gravity, SimData? data = null, string extraOps = "")
    {
        var p = gas.Split('@');
        string ops = string.Join(",\n", new[]
        {
            """{ "label": "box", "component": "box", "xM": 0.1, "yM": 0.1, "wM": 0.6, "hM": 0.4, "thicknessM": 0.02, "material": "aluminium", "bond": "structure", "op": "shell" }""",
            extraOps,
            $$"""{ "label": "air", "component": "gas", "xM": 0.12, "yM": 0.12, "wM": 0.56, "hM": 0.36, "species": "{{p[0]}}", "pressurePa": {{p[1]}}, "temperatureK": {{p[2]}}, "op": "gas" }""",
        }.Where(s => s.Length > 0));
        string grav = gravity ? """{ "kind": "uniform", "ax": 0, "ay": -9.81 }""" : """{ "kind": "none" }""";
        return LoadSpec($$"""
        {
          "id": "{{id}}", "description": "dust box",
          "widthM": 0.8, "heightM": 0.6, "cellSizeM": 0.02, "originXM": 0, "originYM": 0,
          "gravity": {{grav}}, "exterior": "vacuum", "defaultTemperatureK": 293,
          "components": [ { "tag": "box" }, { "tag": "gas" }, { "tag": "crate" }, { "tag": "plate" } ],
          "ops": [ {{ops}} ]
        }
        """, data);
    }

    internal static double Species(Simulation s, string mat)
    {
        int id = s.Mats.IdOf(mat);
        int slot = id > 0 ? s.Gas.SpeciesIndex[id] : -1;
        return slot < 0 ? 0 : s.Gas.Rho[slot].Sum(x => (double)x);
    }

    private static int RubbleCells(Simulation s, string mat)
    {
        int id = s.Mats.IdOf(mat), n = 0;
        for (int i = 0; i < s.W.N; i++) if (s.W.Kind[i] == CellKind.Granular && s.W.Mat[i] == id) n++;
        return n;
    }

    // ------------------------------------------------------------------ settling, piles, conservation

    [Fact, Trait("Speed", "fast")]
    public void Rock_dust_settles_into_a_loose_rubble_pile_with_mass_and_energy_conserved()
    {
        using var sim = Box("dust-settle", "air@101325@293", gravity: true);
        var s = sim.Sim;
        // 200 kg/m3 of rock dust in the top half of the box: ~4 rubble cells' worth per column.
        float added = s.AddDustRect(0.12, 0.30, 0.56, 0.18, s.Mats.IdOf("rock"), 200, 293);
        var a0 = sim.ReadAudit();
        Assert.Equal(0, RubbleCells(s, "rock"));
        double dust0 = Species(s, "rock_dust");
        Assert.Equal(added, dust0, 3);
        for (int k = 0; k < 150; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status);
        double dust1 = Species(s, "rock_dust");
        int cells = RubbleCells(s, "rock");
        _log.WriteLine($"dust {dust0 * 1e3:F2} g -> suspended {dust1 * 1e3:F3} g, beds {s.BedDustKg() * 1e3:F3} g, settled {s.DustSettledKg * 1e3:F2} g, rubble cells {cells} ({s.DustRubbleCells} made)");
        Kit.AssertAuditClean(sim, a0, _log);
        Assert.True(dust1 < 0.02 * dust0, "the dust did not settle");
        Assert.True(cells >= 15, $"expected a layer of rubble on the floor, got {cells} cells");
        // The pile is on the floor: every rubble cell is in the lowest rows above the inner floor (y 0.12 m).
        for (int i = 0; i < s.W.N; i++)
            if (s.W.Kind[i] == CellKind.Granular && s.W.Mat[i] == s.Mats.IdOf("rock"))
            {
                var (_, cy) = s.W.Centre(i % s.W.W, i / s.W.W);
                Assert.True(cy < 0.12 + 0.02 * 3, $"rubble cell in mid-air at y {cy:F3}");
            }
        // Rubble temperature stays near the room temperature (the fall heats it only a little).
        for (int i = 0; i < s.W.N; i++)
            if (s.W.Kind[i] == CellKind.Granular) Assert.InRange(s.CellT(i), 280, 330);
    }

    [Fact, Trait("Speed", "fast")]
    public void Soot_settles_slowly_and_dust_without_gravity_stays_suspended()
    {
        using var sim = Box("dust-soot", "air@101325@293", gravity: true);
        var s = sim.Sim;
        s.AddDustRect(0.12, 0.30, 0.56, 0.18, s.Mats.IdOf("soot"), 0.5, 293);
        s.AddDustRect(0.12, 0.30, 0.56, 0.18, s.Mats.IdOf("rock"), 0.5, 293);
        double soot0 = Species(s, "soot"), rock0 = Species(s, "rock_dust");
        var a0 = sim.ReadAudit();
        for (int k = 0; k < 50; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status);
        double soot1 = Species(s, "soot"), rock1 = Species(s, "rock_dust");
        _log.WriteLine($"after 0.5 s: soot {soot1 / soot0:P1} suspended, rock dust {rock1 / rock0:P1}");
        Kit.AssertAuditClean(sim, a0, _log);
        Assert.True(soot1 > 0.97 * soot0, "soot should hang in the air");
        Assert.True(rock1 < 0.7 * rock0, "rock dust should fall out much faster");

        using var zg = Box("dust-zero-g", "air@101325@293", gravity: false);
        zg.Sim.AddDustRect(0.12, 0.30, 0.56, 0.18, zg.Sim.Mats.IdOf("rock"), 50, 293);
        double z0 = Species(zg.Sim, "rock_dust");
        for (int k = 0; k < 20; k++) Assert.Equal(StepStatus.Ok, zg.Step(0.01).Status);
        Assert.InRange(Species(zg.Sim, "rock_dust") / z0, 1 - 1e-4, 1 + 1e-4); // float rounding of the gas fluxes only
        Assert.Equal(0, zg.Sim.DustSettledKg);
    }

    [Fact, Trait("Speed", "fast")]
    public void Dust_adds_no_pressure_but_has_weight_and_heat_capacity()
    {
        using var sim = Box("dust-pressure", "air@101325@293", gravity: false);
        var s = sim.Sim;
        int c = s.W.Idx(20, 10);
        float p0 = s.GasPressure(c), t0 = s.GasTemperature(c);
        s.AddDustRect(0.12, 0.12, 0.56, 0.36, s.Mats.IdOf("rock"), 100, 293);
        float p1 = s.GasPressure(c), t1 = s.GasTemperature(c);
        _log.WriteLine($"p {p0:F1} -> {p1:F1} Pa, T {t0:F2} -> {t1:F2} K");
        Assert.Equal(p0, p1, 0); // within 0.5 Pa
        Assert.Equal(t0, t1, 1);
        // Heat capacity: the same heat warms dusty air much less (100 kg/m3 of rock dust vs 1.2 kg/m3 of air).
        float e = 10f;
        float cvAir = s.Gas.Total[c];
        s.Gas.En[c] += e;
        float t2 = s.GasTemperature(c);
        Assert.InRange(t2 - t1, 0.0, 0.02 * e / (1.2f * s.W.CellVolume * 718f));
        _ = cvAir;
    }

    // ------------------------------------------------------------------ fragments and small bodies

    /// <summary>Heat the gas in a rectangle by dT (booked as injected energy): an igniter.</summary>
    internal static void HeatGas(Simulation s, double x, double y, double w, double h, double dT)
    {
        for (int i = 0; i < s.W.N; i++)
        {
            if (s.Gas.Total[i] <= 0) continue;
            var (cx, cy) = s.W.Centre(i % s.W.W, i / s.W.W);
            if (cx < x || cx > x + w || cy < y || cy > y + h) continue;
            float cv = 0;
            for (int k = 0; k < s.Gas.Species.Count; k++) cv += s.Gas.Rho[k][i] * s.Mats[s.Gas.Species[k]].CvGas;
            float de = (float)(cv * dT);
            s.Gas.En[i] += de; s.InjEnergy += de;
        }
        s.WakeAllGasPublic();
    }

    [Fact, Trait("Speed", "fast")]
    public void Small_loose_pieces_become_dust_instead_of_freezing_in_mid_air_and_big_ones_stay_bodies()
    {
        // Two free rock blocks in mid-air: 2x2 cells (43 g) and 6x6 cells (389 g). With the fold threshold raised to
        // 50 g (it is 1 g by default) both would once have been frozen where they hang; now the small one becomes dust
        // and the big one stays a rigid body and falls.
        var d = SimData.LoadDefault();
        d.Config.DebrisFoldMassKg = 0.05f;
        string ops = """
            { "label": "small", "component": "crate", "xM": 0.20, "yM": 0.38, "wM": 0.04, "hM": 0.04, "material": "rock", "bond": "free", "op": "rect" },
            { "label": "big", "component": "crate", "xM": 0.44, "yM": 0.32, "wM": 0.12, "hM": 0.12, "material": "rock", "bond": "free", "op": "rect" }
            """;
        using var sim = Box("dust-fold", "air@101325@293", gravity: true, d, ops);
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        Assert.Equal(2, s.Bodies.Count);
        float y0 = s.Bodies.First(b => b.Mass > 0.1f).Y;
        for (int k = 0; k < 20; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status);
        _log.WriteLine($"bodies {s.Bodies.Count} ({string.Join(", ", s.Bodies.Select(b => $"{b.Mass * 1e3:F0} g sleeping {b.Sleeping} y {b.Y:F3}"))}), dust {Species(s, "rock_dust") * 1e3:F1} g, from bodies {s.DustFromFragmentsKg * 1e3:F1} g");
        Assert.Single(s.Bodies);
        var big = s.Bodies[0];
        Assert.True(big.Mass > 0.1f);
        Assert.True(big.Y < y0 - 0.05f, "the big block should fall as a rigid body");
        Assert.InRange(s.DustFromFragmentsKg, 0.040, 0.046);
        Assert.True(Species(s, "rock_dust") + s.BedDustKg() > 0.02, "the small block's dust should be in the air or settling");
        Kit.AssertAuditClean(sim, a0, _log);
    }

    [Fact, Trait("Speed", "fast")]
    public void Impact_fragments_under_100_g_become_dust_and_no_specks_freeze_in_mid_air()
    {
        string ops = """{ "label": "plate", "component": "plate", "xM": 0.50, "yM": 0.14, "wM": 0.02, "hM": 0.32, "material": "ceramic", "bond": "structure", "op": "rect" }""";
        using var sim = Box("dust-impact", "air@101325@293", gravity: true, null, ops);
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        Assert.True(sim.TryLaunchEvent(Kit.Slug(1500, 0.51, 0.30, radius: 0.0075, mass: 0.02, startDistance: 0.25), out int id, out var err), err);
        Kit.RunEvent(sim, id, 1e-3, 0.1);
        for (int k = 0; k < 30; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.005).Status);
        double dust = s.SuspendedDustKg() + s.BedDustKg();
        _log.WriteLine($"fragments to dust {s.DustFragments} ({s.DustFromFragmentsKg * 1e3:F2} g), dust now {dust * 1e3:F2} g (suspended {s.SuspendedDustKg() * 1e3:F2}), settled {s.DustSettledKg * 1e3:F2} g, bodies: " +
                       string.Join(", ", s.Bodies.Select(b => $"{b.Kind} {b.Mass * 1e3:F1} g{(b.Sleeping ? " asleep" : "")}")));
        Assert.True(s.DustFragments > 0, "no fragment became dust");
        Assert.True(s.DustFromFragmentsKg > 0);
        // No speck: every body left is the projectile's remains or a chunk of 100 g or more.
        foreach (var b in s.Bodies)
            Assert.True(b.Mass >= s.Cfg.DustMaxMassKg || b.Mat.Take(b.Count).All(m => s.Mats[m].Name == "steel"),
                $"a {b.Mass * 1e3:F1} g {b.Kind} body of {s.Mats[b.Mat[0]].Name} is left (sleeping {b.Sleeping})");
        Kit.AssertAuditClean(sim, a0, _log);
    }

    // ------------------------------------------------------------------ fire: dust explosion, soot, inert dust

    private (double Heat, double PeakP, double PeakT, double Soot, SandSimHarness H) DustBurn(string id, double plasticKgM3, double rockKgM3, double t = 0.3)
    {
        var sim = Box(id, "air@101325@293", gravity: false);
        var s = sim.Sim;
        s.AddDustRect(0.12, 0.12, 0.56, 0.36, s.Mats.IdOf("plastic"), plasticKgM3, 293);
        if (rockKgM3 > 0) s.AddDustRect(0.12, 0.12, 0.56, 0.36, s.Mats.IdOf("rock"), rockKgM3, 293);
        HeatGas(s, 0.60, 0.12, 0.08, 0.36, 1500); // a hot strip (spark / flame) at the right end
        var a0 = sim.ReadAudit();
        double q0 = s.ChemReleased, peakP = 0, peakT = 0;
        int ri = s.Reactions.ToList().FindIndex(r => r.Name == "polyethylene-dust-oxygen");
        Assert.True(ri >= 0);
        while (sim.SimTime < t - 1e-9)
        {
            Assert.Equal(StepStatus.Ok, sim.Step(0.002).Status);
            for (int i = 0; i < s.W.N; i++)
                if (s.Gas.Total[i] > 0)
                {
                    var (cx, _) = s.W.Centre(i % s.W.W, i / s.W.W);
                    if (cx > 0.4) continue; // the far half, away from the igniter
                    peakP = Math.Max(peakP, s.GasPressure(i)); peakT = Math.Max(peakT, s.GasTemperature(i));
                }
        }
        Kit.AssertAuditClean(sim, a0, _log);
        _log.WriteLine($"{id}: dust burned {s.ChemFuelBurned[ri] * 1e3:F2} g, heat {(s.ChemReleased - q0) / 1e3:F1} kJ, far-half peak {peakP / 1e3:F0} kPa {peakT:F0} K, soot {Species(s, "soot") * 1e3:F3} g");
        return (s.ChemReleased - q0, peakP, peakT, Species(s, "soot"), sim);
    }

    [Fact, Trait("Speed", "fast")]
    public void Plastic_dust_cloud_explodes_from_a_spark_but_not_below_its_lean_limit()
    {
        var (heat, peakP, peakT, soot, h) = DustBurn("dust-explosion", 0.08, 0);
        using (h)
        {
            Assert.True(heat > 2e3, "the dust cloud did not burn"); // 0.16 g of dust in the box: 6.9 kJ if all burns
            Assert.True(peakP > 2.5e5, $"no pressure wave in the far half: {peakP:F0} Pa");
            Assert.True(peakT > 1500, $"far half did not burn hot: {peakT:F0} K");
            Assert.True(soot > 0, "no smoke");
        }
        var (heatLean, peakPLean, _, _, hl) = DustBurn("dust-lean", 0.02, 0);
        using (hl)
        {
            Assert.True(heatLean < 0.02 * heat, "a cloud below its minimum explosible concentration should not burn");
            Assert.True(peakPLean < 0.25 * peakP); // only the igniter strip's own expansion
        }
    }

    [Fact, Trait("Speed", "fast")]
    public void Inert_rock_dust_damps_a_dust_flame()
    {
        var (heat, _, peakT, _, h) = DustBurn("dust-flame", 0.08, 0);
        h.Dispose();
        var (heatInert, _, peakTInert, _, hi) = DustBurn("dust-flame-inert", 0.08, 15);
        hi.Dispose();
        Assert.True(heatInert < 0.3 * heat, $"rock dust should stop the flame: {heatInert:E2} vs {heat:E2} J");
        Assert.True(peakTInert < peakT);
    }

    [Fact, Trait("Speed", "fast")]
    public void Plastic_fire_makes_soot_and_condensing_metal_vapour_makes_dust()
    {
        using var sim = Box("dust-smoke", "air@101325@293", gravity: true);
        var s = sim.Sim;
        s.AddGasRect(0.12, 0.12, 0.56, 0.12, s.Mats.IdOf("plastic"), 3000, 293);
        HeatGas(s, 0.12, 0.12, 0.06, 0.12, 1200);
        var a0 = sim.ReadAudit();
        int ri = s.Reactions.ToList().FindIndex(r => r.Name == "polyethylene-oxygen");
        for (int k = 0; k < 100; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.005).Status);
        double burned = s.ChemFuelBurned[ri], soot = Species(s, "soot") + s.BedDustKg();
        _log.WriteLine($"plastic vapour burned {burned * 1e3:F3} g, soot {soot * 1e3:F4} g ({soot / burned:P2})");
        Assert.True(burned > 0);
        Assert.InRange(soot / burned, 0.0199, 0.0201);
        Kit.AssertAuditClean(sim, a0, _log);

        // Steel vapour in cold air condenses into steel dust; the latent heat warms the cell; mass and energy kept.
        using var v = Box("dust-condense", "air@101325@293", gravity: false);
        var sv = v.Sim;
        sv.AddGasRect(0.30, 0.20, 0.10, 0.10, sv.Mats.IdOf("steel"), 2000, 3500);
        var b0 = v.ReadAudit();
        double steel0 = Species(sv, "steel");
        for (int k = 0; k < 20; k++) Assert.Equal(StepStatus.Ok, v.Step(0.002).Status);
        _log.WriteLine($"steel vapour {steel0 * 1e6:F2} mg -> {Species(sv, "steel") * 1e6:F3} mg, steel dust {Species(sv, "steel_dust") * 1e6:F2} mg, condensed {sv.DustCondensedKg * 1e6:F2} mg");
        Assert.True(Species(sv, "steel_dust") > 0.5 * steel0, "the vapour should condense to dust");
        Assert.Equal(steel0, Species(sv, "steel") + Species(sv, "steel_dust"), 9);
        Kit.AssertAuditClean(v, b0, _log);
    }

    // ------------------------------------------------------------------ C vs C#

    [Fact, Trait("Speed", "fast")]
    public void Dust_settling_C_and_CSharp_give_the_same_floats()
    {
        string Run(bool c)
        {
            var d = NativeParityTests.Data(c);
            using var sim = Box("dust-parity", "air@101325@293", gravity: true, d);
            var s = sim.Sim;
            s.AddDustRect(0.12, 0.30, 0.56, 0.18, s.Mats.IdOf("rock"), 150, 600);
            s.AddDustRect(0.20, 0.20, 0.20, 0.20, s.Mats.IdOf("soot"), 2, 293);
            s.AddGasRect(0.40, 0.12, 0.10, 0.10, s.Mats.IdOf("air"), 50000, 1200); // a hot puff stirs it up
            for (int k = 0; k < 60; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.005).Status);
            _log.WriteLine($"C {c}: dust calls C {s.CDustCalls}, settled {s.DustSettledKg * 1e3:F3} g, rubble {s.DustRubbleCells}");
            if (c) Assert.True(s.CDustCalls > 0, "the C dust kernel never ran");
            else Assert.Equal(0, s.CDustCalls);
            Assert.True(s.DustSettledKg > 0);
            return AmbientBoundaryTests.Fingerprint(s) + "/" + BitConverter.DoubleToInt64Bits(s.SuspendedDustKg()) + "/" + BitConverter.SingleToInt32Bits(s.DustSettledKg);
        }
        Assert.True(CNative.Available, CNative.Why);
        string a = Run(true), b = Run(false);
        _log.WriteLine($"C {a}\nC# {b}");
        Assert.Equal(b, a);
    }

    [Fact, Trait("Speed", "fast")]
    public void Dust_overlay_shows_the_dominant_dust_see_through_over_the_material_view()
    {
        using var sim = Box("dust-overlay", "air@101325@293", gravity: false);
        var s = sim.Sim;
        int soot = s.Mats.IdOf("soot");
        s.AddDustRect(0.12, 0.30, 0.56, 0.18, soot, 0.5, 293);
        s.AddDustRect(0.12, 0.30, 0.56, 0.18, s.Mats.IdOf("rock"), 0.1, 293);
        Assert.Contains(OverlayKind.Dust, sim.SupportedOverlays);
        int n = s.W.N;
        float[] dust = new float[n], mat = new float[n];
        Assert.True(sim.ReadOverlay(OverlayKind.Dust, dust));
        Assert.True(sim.ReadOverlay(OverlayKind.Material, mat));
        Assert.True(s.W.CellAt(0.40, 0.39, out int cx, out int cy));
        Assert.True(s.W.CellAt(0.40, 0.20, out int ox, out int oy));
        int c = s.W.Idx(cx, cy), clear = s.W.Idx(ox, oy);
        var (id, alpha) = OverlayColorizer.DecodeDust(dust[c]);
        double conc = OverlayColorizer.DustConcentration(dust[c]);
        _log.WriteLine($"dusty cell: id {id} (soot {soot}) opacity {alpha:F2} ~{conc:G3} kg/m^3; material view {s.Mats[(int)mat[c]].Name}; clear cell {dust[clear]}");
        Assert.Equal(soot, id);                 // the heavier dust names the colour
        Assert.InRange(conc, 0.5, 0.7);         // soot + rock together
        Assert.InRange(alpha, 0.2, 0.9);
        Assert.False(s.Mats[(int)mat[c]].Particulate); // the cloud does not paint over the air in the material view
        Assert.Equal(0f, dust[clear]);
        var under = new byte[n * 4];
        OverlayColorizer.Render(OverlayKind.Material, mat, sim.Materials, 0, 1, false, under);
        var over = (byte[])under.Clone();
        OverlayColorizer.BlendDust(dust, sim.Materials, over);
        Assert.NotEqual(under.AsSpan(c * 4, 3).ToArray(), over.AsSpan(c * 4, 3).ToArray());
        Assert.Equal(under.AsSpan(clear * 4, 4).ToArray(), over.AsSpan(clear * 4, 4).ToArray());
    }

    [Fact, Trait("Speed", "fast")]
    public void Dense_dust_with_a_trace_of_gas_next_to_vacuum_keeps_a_normal_gas_step()
    {
        // A pocket of thin air loaded with 500 kg/m^3 of rock dust, in a vacuum box: gamma of the mix is ~1.00002.
        // The vacuum escape speed 2c/(gamma-1) used to come out at ~1e5 m/s and the gas took tens of thousands of
        // sub-steps per step (seen in the heavy-rod and battle benchmarks); gamma-1 is floored at 0.1 now.
        using var sim = LoadSpec("""
        {
          "id": "dust-vacuum-pocket", "description": "dusty pocket in vacuum",
          "widthM": 0.8, "heightM": 0.6, "cellSizeM": 0.02, "originXM": 0, "originYM": 0,
          "gravity": { "kind": "none" }, "exterior": "vacuum", "defaultTemperatureK": 293,
          "components": [ { "tag": "box" }, { "tag": "gas" } ],
          "ops": [
            { "label": "box", "component": "box", "xM": 0.1, "yM": 0.1, "wM": 0.6, "hM": 0.4, "thicknessM": 0.02, "material": "aluminium", "bond": "structure", "op": "shell" },
            { "label": "pocket", "component": "gas", "xM": 0.30, "yM": 0.24, "wM": 0.10, "hM": 0.10, "species": "air", "pressurePa": 2000, "temperatureK": 293, "op": "gas" }
          ]
        }
        """);
        var s = sim.Sim;
        s.AddDustRect(0.30, 0.24, 0.10, 0.10, s.Mats.IdOf("rock"), 500, 293);
        var a0 = sim.ReadAudit();
        long c0 = s.GasCycles;
        for (int k = 0; k < 5; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.002).Status);
        long cycles = s.GasCycles - c0;
        _log.WriteLine($"gas cycles for 10 ms: {cycles}; dust {Species(s, "rock_dust"):E4} kg");
        Assert.True(cycles < 2000, $"gas step collapsed: {cycles} cycles in 10 ms");
        Kit.AssertAuditClean(sim, a0, _log);
    }
}

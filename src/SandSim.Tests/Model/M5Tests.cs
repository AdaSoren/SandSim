using System;
using System.Linq;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>Milestone 5: chemistry (brief §6 J1–J3). The scenes are small sealed aluminium boxes in zero G.</summary>
public class M5Tests
{
    private readonly ITestOutputHelper _log;
    public M5Tests(ITestOutputHelper log) { _log = log; }

    private static SandSimHarness LoadSpec(string json)
    {
        var h = new SandSimHarness();
        Assert.True(h.TryLoadSceneSpec(SceneSpec.Parse(json), out var err), err);
        return h;
    }

    /// <summary>A sealed 2 cm aluminium box (inside 0.12-0.68 m by 0.12-0.48 m) in vacuum. The main volume (x 0.12-0.60)
    /// holds <paramref name="mainGas"/>; the strip x 0.60-0.68 holds <paramref name="hotGas"/> (the igniter).</summary>
    private static SandSimHarness Box(string id, string mainGas, string hotGas, string extraOps = "")
    {
        // A scene cell holds one gas; further species in a region are added after loading (AddGasRect).
        var mainParts = mainGas.Split(';'); var hotParts = hotGas.Split(';');
        var h = BoxScene(id, mainParts[0], hotParts[0], extraOps);
        foreach (var (list, x, w) in new[] { (mainParts, 0.12, 0.48), (hotParts, 0.60, 0.08) })
            foreach (var e in list.Skip(1))
            {
                var p = e.Split('@');
                h.Sim.AddGasRect(x, 0.12, w, 0.36, h.Sim.Mats.IdOf(p[0]), double.Parse(p[1]), double.Parse(p[2]));
            }
        return h;
    }

    private static SandSimHarness BoxScene(string id, string mainGas, string hotGas, string extraOps)
    {
        string G(string label, double x, double w, string list) => string.Join(",\n", list.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(e =>
        {
            var p = e.Split('@'); // species@pressurePa@temperatureK
            return $$"""{ "label": "{{label}}", "component": "gas", "xM": {{x}}, "yM": 0.12, "wM": {{w}}, "hM": 0.36, "species": "{{p[0]}}", "pressurePa": {{p[1]}}, "temperatureK": {{p[2]}}, "op": "gas" }""";
        }));
        string ops = string.Join(",\n", new[]
        {
            """{ "label": "box", "component": "box", "xM": 0.1, "yM": 0.1, "wM": 0.6, "hM": 0.4, "thicknessM": 0.02, "material": "aluminium", "bond": "structure", "op": "shell" }""",
            extraOps, G("main", 0.12, 0.48, mainGas), G("igniter", 0.60, 0.08, hotGas),
        }.Where(s => s.Length > 0));
        return LoadSpec($$"""
        {
          "id": "{{id}}", "description": "M5 sealed box",
          "widthM": 0.8, "heightM": 0.6, "cellSizeM": 0.02, "originXM": 0, "originYM": 0,
          "gravity": { "kind": "none" }, "exterior": "vacuum", "defaultTemperatureK": 293,
          "components": [ { "tag": "box" }, { "tag": "gas" }, { "tag": "lox" } ],
          "ops": [ {{ops}} ]
        }
        """);
    }

    private static double Species(Simulation s, string mat)
    {
        int slot = s.Gas.SpeciesIndex[s.Mats.IdOf(mat)];
        return slot < 0 ? 0 : s.Gas.Rho[slot].Sum();
    }

    private static double MaxGasT(Simulation s)
    {
        double t = 0;
        for (int i = 0; i < s.W.N; i++) if (s.Gas.Total[i] > 0) t = Math.Max(t, s.GasTemperature(i));
        return t;
    }

    /// <summary>Sensible energy relative to 298 K: the audited energy less each gas species' energy at 298 K.</summary>
    private static double Sensible(SandSimHarness sim)
    {
        var s = sim.Sim;
        double e = sim.ReadAudit().EnergyJ;
        for (int k = 0; k < s.Gas.Species.Count; k++)
            e -= s.Gas.Rho[k].Sum() * s.Mats[s.Gas.Species[k]].GasEFromT(Simulation.ChemRefK);
        return e;
    }

    private record Run(double Released, double PeakT, double O2Start, double O2End, double H2Start, double H2End, double LastRelease, double MeanTEnd);

    private Run Burn(SandSimHarness sim, double tEnd, double dt = 0.005)
    {
        var s = sim.Sim;
        double o0 = Species(s, "lox"), h0 = Species(s, "lh2"), peak = MaxGasT(s), q0 = s.ChemReleased, qLast = 0;
        while (sim.SimTime < tEnd - 1e-9)
        {
            double before = s.ChemReleased;
            Assert.True(sim.Step(dt).Status == StepStatus.Ok, s.LastError);
            peak = Math.Max(peak, MaxGasT(s));
            if (sim.SimTime > tEnd - 0.2) qLast += s.ChemReleased - before;
            if (Math.Round(sim.SimTime / dt) % 40 == 0)
                _log.WriteLine($"   t {sim.SimTime:F2}: released {(s.ChemReleased - q0) / 1e3:F1} kJ, O2 {Species(s, "lox") * 1e3:F2} g, H2 {Species(s, "lh2") * 1e3:F3} g, " +
                               $"water {Species(s, "water") * 1e3:F2} g, max gas T {MaxGasT(s):F0} K");
        }
        double mt = 0, mm = 0;
        for (int i = 0; i < s.W.N; i++) if (s.Gas.Total[i] > 0) { mt += s.Gas.Total[i] * s.GasTemperature(i); mm += s.Gas.Total[i]; }
        return new Run(s.ChemReleased - q0, peak, o0, Species(s, "lox"), h0, Species(s, "lh2"), qLast, mt / mm);
    }

    // ------------------------------------------------------------------ J1

    [Trait("Speed", "slow")]
    [Fact]
    public void J1_fire_needs_oxygen_and_a_sealed_volume_burns_until_the_oxygen_is_gone()
    {
        // Hydrogen-rich mixture (H2 : O2 about 2.4 : 1 by moles), so oxygen runs out first. Hot air lights it.
        using var air = Box("j1-air", "air@101325@293;lh2@50000@293", "air@101325@1500");
        var a0 = air.ReadAudit();
        // The fire is out before t 0.2 s; 0.5 s (was 1.0 s; J1_T overrides) still leaves 0.3 s of no release for the
        // "went out" check over the last 0.2 s.
        var r = Burn(air, double.Parse(Environment.GetEnvironmentVariable("J1_T") ?? "0.5"));
        _log.WriteLine($"J1 air: released {r.Released / 1e3:F1} kJ, O2 {r.O2Start * 1e3:F2} -> {r.O2End * 1e3:F4} g, H2 {r.H2Start * 1e3:F3} -> {r.H2End * 1e3:F3} g, " +
                       $"peak gas {r.PeakT:F0} K, mean gas at end {r.MeanTEnd:F0} K, released in the last 0.2 s {r.LastRelease:E2} J");
        Kit.AssertAuditClean(air, a0, _log);
        Assert.True(r.Released > 0, "no fire");
        Assert.True(r.O2End < 0.01 * r.O2Start, "the fire did not use up the oxygen");
        Assert.True(r.H2End > 0.1 * r.H2Start, "fuel should be left over (the mixture is rich)");
        Assert.True(r.LastRelease < 1e-3 * r.Released, "the fire did not go out");

        // The same with no oxygen: hydrogen and hot nitrogen.
        using var n2 = Box("j1-nitrogen", "lh2@50000@293;nitrogen@101325@293", "lh2@50000@1500;nitrogen@101325@1500");
        var b0 = n2.ReadAudit();
        var rn = Burn(n2, 0.5);
        _log.WriteLine($"J1 nitrogen: released {rn.Released:E2} J, peak gas {rn.PeakT:F0} K");
        Kit.AssertAuditClean(n2, b0, _log);
        Assert.Equal(0.0, rn.Released);

        // And in vacuum: hydrogen next to a hot hydrogen pocket, nothing else.
        using var vac = Box("j1-vacuum", "lh2@50000@293", "lh2@50000@1500");
        var c0 = vac.ReadAudit();
        var rv = Burn(vac, 0.5);
        _log.WriteLine($"J1 vacuum: released {rv.Released:E2} J, peak gas {rv.PeakT:F0} K");
        Kit.AssertAuditClean(vac, c0, _log);
        Assert.Equal(0.0, rv.Released);

        // Cold mixture with no igniter does not light on its own.
        using var cold = Box("j1-cold", "air@101325@293;lh2@50000@293", "air@101325@293");
        var rc = Burn(cold, 0.3);
        _log.WriteLine($"J1 cold: released {rc.Released:E2} J");
        Assert.Equal(0.0, rc.Released);
    }

    // ------------------------------------------------------------------ J2

    [Trait("Speed", "slow")]
    [Fact]
    public void J2_lox_leak_next_to_hot_gas_burns_hotter()
    {
        // Very rich (H2 : O2 about 4.8 : 1 by moles): without the leak the oxygen runs out with most of the fuel unburned.
        const string mix = "air@101325@293;lh2@101325@293", igniter = "air@101325@1500";
        const string loxOp = """{ "label": "lox", "component": "lox", "xM": 0.26, "yM": 0.24, "wM": 0.06, "hM": 0.12, "material": "lox", "temperatureK": 90, "bond": "none", "op": "rect" }""";
        // Both fires are over before t 0.2 s (heat released, peak T and H2 left are the same at 0.3, 0.6 and 1.5 s), so
        // 0.3 s covers the whole burn; J2_T=1.5 runs the original window.
        double tEnd = double.Parse(Environment.GetEnvironmentVariable("J2_T") ?? "0.3");
        using var dry = Box("j2-dry", mix, igniter);
        var ad = dry.ReadAudit();
        var rd = Burn(dry, tEnd);
        Kit.AssertAuditClean(dry, ad, _log);
        using var wet = Box("j2-lox", mix, igniter, loxOp);
        var aw = wet.ReadAudit();
        int lox = wet.Sim.Mats.IdOf("lox");
        double Liquid() { double m = 0; for (int i = 0; i < wet.Sim.W.N; i++) if (wet.Sim.W.Mat[i] == lox) m += wet.Sim.W.Mass[i]; return m; }
        double l0 = Liquid();
        var rw = Burn(wet, tEnd);
        Kit.AssertAuditClean(wet, aw, _log);
        _log.WriteLine($"J2 without LOX: released {rd.Released / 1e3:F1} kJ, peak gas {rd.PeakT:F0} K, mean gas at end {rd.MeanTEnd:F0} K, H2 left {rd.H2End * 1e3:F3} g");
        _log.WriteLine($"J2 with LOX:    released {rw.Released / 1e3:F1} kJ, peak gas {rw.PeakT:F0} K, mean gas at end {rw.MeanTEnd:F0} K, H2 left {rw.H2End * 1e3:F3} g; " +
                       $"LOX {l0 * 1e3:F1} -> {Liquid() * 1e3:F1} g");
        Assert.True(rw.Released > 1.2 * rd.Released, "the LOX leak did not feed the fire");
        Assert.True(rw.H2End < rd.H2End, "the LOX leak did not burn more fuel");
        Assert.True(rw.PeakT > rd.PeakT, "the fire with the LOX leak is not hotter");
        Assert.True(Liquid() < l0, "the LOX did not boil");
    }

    // ------------------------------------------------------------------ J3

    [Trait("Speed", "slow")]
    [Fact]
    public void J3_heat_released_equals_burned_mass_times_heat_of_reaction_and_mass_is_conserved()
    {
        using var sim = Box("j3", "air@101325@293;lh2@20000@293", "air@101325@1500");
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        var hr = s.Reactions.First(r => r.Fuel == s.Mats.IdOf("lh2"));
        double s0 = Sensible(sim), lost0 = a0.EnergyLostJ, h0 = Species(s, "lh2"), o0 = Species(s, "lox"), w0 = Species(s, "water");
        double booked0 = s.ChemBooked, inj0 = a0.InjectedEnergyJ;
        Burn(sim, 1.0);
        var a1 = sim.ReadAudit();
        double burned = h0 - Species(s, "lh2");
        double expected = burned * hr.HeatJPerKgFuel;
        double sensible = Sensible(sim) - s0 + (a1.EnergyLostJ - lost0);
        double oxUsed = o0 - Species(s, "lox"), water = Species(s, "water") - w0;
        _log.WriteLine($"J3: H2 burned {burned * 1e3:F3} g, O2 used {oxUsed * 1e3:F3} g ({oxUsed / burned:F3} per kg fuel), water made {water * 1e3:F3} g; " +
                       $"heat expected {expected / 1e3:F2} kJ, sensible heat gained (incl. {(a1.EnergyLostJ - lost0) / 1e3:F2} kJ radiated) {sensible / 1e3:F2} kJ " +
                       $"({sensible / expected:F4}); reported released {s.ChemReleased / 1e3:F2} kJ; booked chem->thermal {(s.ChemBooked - booked0) / 1e3:F2} kJ = injected {(a1.InjectedEnergyJ - inj0) / 1e3:F2} kJ");
        Assert.True(burned > 0);
        Assert.InRange(sensible, 0.95 * expected, 1.05 * expected);
        Assert.InRange(s.ChemReleased, 0.95 * expected, 1.05 * expected);
        // Float trial: was 1e-9 relative; float species masses round to ~1e-7 (measured 5.8e-8).
        Assert.InRange(water, (burned + oxUsed) * (1 - 1e-6), (burned + oxUsed) * (1 + 1e-6));
        // M6f (float trial): was equal to 6 decimals. Both ledgers get the same float term per reaction
        // (Simulation.Chemistry: InjEnergy += de; ChemBooked += de), but ChemBooked is a float running sum and the
        // injected ledger a double, so ChemBooked drifts by its own rounding (ulp at 4.1 kJ is 4.9e-4 J; measured
        // 0.050 J = 1.2e-5 relative). 1e-4 relative is that drift with ~8x headroom; a chemistry change not booked
        // as injected energy would still show (and the audit below catches any unbooked energy).
        double bookedChem = s.ChemBooked - booked0, injectedChem = a1.InjectedEnergyJ - inj0;
        Assert.True(Math.Abs(bookedChem - injectedChem) <= 1e-4 * Math.Abs(injectedChem),
            $"chem booked {bookedChem:F4} J vs injected {injectedChem:F4} J (rel {(bookedChem - injectedChem) / injectedChem:E2})");
        Kit.AssertAuditClean(sim, a0, _log);
    }
}

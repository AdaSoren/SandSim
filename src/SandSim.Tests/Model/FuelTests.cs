using System;
using System.Linq;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>RP-1 (liquid) and wood (charring solid) fuels, lit with the Spark paint (Simulation.Fuels.cs).</summary>
public class FuelTests
{
    private readonly ITestOutputHelper _log;
    public FuelTests(ITestOutputHelper log) { _log = log; }

    private static int Mat(Simulation s, string n) => s.Mats.IdOf(n);
    private static int Rx(Simulation s, string name) => s.Reactions.Select((r, k) => (r, k)).First(p => p.r.Name == name).k;

    private static (int x, int y) CellOf(SandSimHarness sim, double xM, double yM)
    {
        var g = sim.Grid;
        return ((int)((xM - g.OriginXM) / g.CellSizeM), g.Height - 1 - (int)((yM - g.OriginYM) / g.CellSizeM));
    }

    /// <summary>The dust box (inside 0.12-0.68 x 0.12-0.48 m, 2 cm cells, 1 g) with a 4 cm puddle of RP-1 on its floor.</summary>
    private static SandSimHarness Puddle(string gas = "air@101325@293") => DustTests.Box("rp1-pool", gas, gravity: true, extraOps:
        """{ "label": "rp1", "component": "plate", "xM": 0.24, "yM": 0.12, "wM": 0.32, "hM": 0.04, "material": "rp1", "bond": "none", "op": "rect" }""");

    /// <summary>The dust box with a 10 x 6 cm block of wood standing on its floor.</summary>
    private static SandSimHarness WoodBlock(string gas) => DustTests.Box("wood", gas, gravity: true, extraOps:
        """{ "label": "wood", "component": "crate", "xM": 0.34, "yM": 0.12, "wM": 0.1, "hM": 0.06, "material": "wood", "bond": "structure", "op": "rect" }""");

    private static double MaxGasT(Simulation s)
    {
        double t = 0;
        for (int i = 0; i < s.W.N; i++) if (s.Gas.Total[i] > 0) t = Math.Max(t, s.GasTemperature(i));
        return t;
    }

    [Fact, Trait("Speed", "fast")]
    public void Rp1_and_wood_are_in_the_tables()
    {
        using var sim = Puddle();
        var s = sim.Sim;
        Assert.True(Mat(s, "rp1") > 0 && Mat(s, "wood") > 0 && Mat(s, "kerosene") == Mat(s, "rp1"));
        Assert.Equal(PaintPlacement.Loose, sim.ResolvePlacement(Mat(s, "rp1"), PaintPlacement.Auto)); // poured as liquid
        Assert.Equal(PaintPlacement.Solid, sim.ResolvePlacement(Mat(s, "wood"), PaintPlacement.Auto));
        // The puddle loaded as liquid and the brush pours RP-1 as liquid.
        Assert.Contains(Enumerable.Range(0, s.W.N), i => s.W.Mat[i] == Mat(s, "rp1") && s.W.Kind[i] == CellKind.Liquid);
        var (x, y) = CellOf(sim, 0.2, 0.4);
        sim.Paint(PaintOp.Material(x, y, 0, Mat(s, "rp1"), placement: PaintPlacement.Auto));
        Assert.Equal(CellKind.Liquid, s.W.Kind[s.W.Idx(x, y)]);
        foreach (var r in s.Reactions.Where(r => r.Name is "rp1-oxygen" or "wood-gas-oxygen" or "char-oxygen"))
        {
            double prod = r.Products.Sum(p => (double)p.KgPerKgFuel);
            Assert.Equal(1 + r.OxPerFuel, prod, 4);
            Assert.True(r.IgnitionK < s.Cfg.SparkTemperatureK);
        }
    }

    [Fact, Trait("Speed", "fast")]
    public void An_rp1_puddle_lit_by_a_spark_burns_with_soot_and_a_cold_one_does_not()
    {
        // Without a spark: nothing burns in 0.5 s at room temperature.
        using (var cold = Puddle())
        {
            for (int k = 0; k < 50; k++) Assert.Equal(StepStatus.Ok, cold.Step(0.01).Status);
            Assert.All(cold.Sim.ChemFuelBurned, b => Assert.Equal(0, b));
        }
        using var sim = Puddle();
        var s = sim.Sim;
        double o2Before = DustTests.Species(s, "lox");
        var a0 = sim.ReadAudit();
        var (x, y) = CellOf(sim, 0.40, 0.17);
        Assert.True(sim.Paint(PaintOp.Spark(x, y, 2)) > 0);
        var sparks = new System.Collections.Generic.List<int>();
        Assert.True(sim.ReadSparkCells(sparks) && sparks.Count > 0);
        double tMax = 0;
        for (int k = 0; k < 60; k++)
        {
            Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status);
            tMax = Math.Max(tMax, MaxGasT(s));
        }
        sparks.Clear(); sim.ReadSparkCells(sparks);
        Assert.Empty(sparks); // the glow is over after 0.2 s
        int rx = Rx(s, "rp1-oxygen");
        double burned = s.ChemFuelBurned[rx], soot = DustTests.Species(s, "soot") + s.BedDustKg();
        double o2After = DustTests.Species(s, "lox");
        _log.WriteLine($"rp1 burned {burned * 1e3:F2} g, heat {s.ChemHeat[rx] / 1e3:F1} kJ, gas T max {tMax:F0} K, soot {soot * 1e6:F1} mg, O2 {o2Before * 1e3:F2} -> {o2After * 1e3:F2} g, CO2 {DustTests.Species(s, "carbon_dioxide") * 1e3:F2} g");
        Assert.True(burned > 1e-4, "the RP-1 did not burn");
        Assert.True(tMax > 1200, "no flame");
        Assert.True(o2After < o2Before - 2 * burned, "oxygen not used");
        Assert.True(soot > 0, "no soot");
        Assert.True(DustTests.Species(s, "carbon_dioxide") > 2 * burned);
        Kit.AssertAuditClean(sim, a0, _log);
    }

    [Fact, Trait("Speed", "fast")]
    public void A_wood_block_lit_by_a_spark_pyrolyses_burns_and_leaves_char()
    {
        using var sim = WoodBlock("air@101325@293");
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        var (x, y) = CellOf(sim, 0.39, 0.19);
        Assert.True(sim.Paint(PaintOp.Spark(x, y, 2)) > 0);
        double tMax = 0;
        for (int k = 0; k < 60; k++) { Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status); tMax = Math.Max(tMax, MaxGasT(s)); }
        int carbon = Mat(s, "carbon");
        int charCells = Enumerable.Range(0, s.W.N).Count(i => s.W.Mat[i] == carbon && s.W.Mass[i] > 0);
        int rx = Rx(s, "wood-gas-oxygen");
        _log.WriteLine($"wood pyrolysed {s.PyrolysedMass * 1e3:F2} g, char {s.CharMade * 1e3:F2} g in {charCells} cells; wood gas burned {s.ChemFuelBurned[rx] * 1e3:F3} g, gas T max {tMax:F0} K, char burned {s.ChemFuelBurned[Rx(s, "char-oxygen")] * 1e6:F2} mg");
        Assert.True(s.PyrolysedMass > 0 && charCells > 0, "no char");
        Assert.True(s.ChemFuelBurned[rx] > 0, "the wood gas did not burn");
        Assert.True(tMax > 1000);
        Kit.AssertAuditClean(sim, a0, _log);
    }

    [Fact, Trait("Speed", "fast")]
    public void Wood_in_nitrogen_only_chars_and_a_cold_wood_block_does_nothing()
    {
        using var sim = WoodBlock("nitrogen@101325@293");
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        var (x, y) = CellOf(sim, 0.39, 0.19);
        sim.Paint(PaintOp.Spark(x, y, 2));
        for (int k = 0; k < 60; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status);
        _log.WriteLine($"nitrogen: pyrolysed {s.PyrolysedMass * 1e3:F2} g, burned {s.ChemFuelBurned.Sum() * 1e3:F3} g");
        Assert.True(s.PyrolysedMass > 0, "the spark should still char the wood");
        Assert.All(s.ChemFuelBurned, b => Assert.Equal(0, b));
        Kit.AssertAuditClean(sim, a0, _log);

        using var cold = WoodBlock("air@101325@293");
        for (int k = 0; k < 50; k++) Assert.Equal(StepStatus.Ok, cold.Step(0.01).Status);
        Assert.Equal(0, cold.Sim.PyrolysedMass);
        Assert.All(cold.Sim.ChemFuelBurned, b => Assert.Equal(0, b));
    }

    [Fact, Trait("Speed", "fast")]
    public void A_spark_lights_a_plastic_dust_cloud_and_hydrogen_in_air_but_not_inert_matter()
    {
        // Plastic dust cloud.
        using (var sim = DustTests.Box("spark-dust", "air@101325@293", gravity: true))
        {
            var s = sim.Sim;
            s.AddDustRect(0.12, 0.2, 0.56, 0.2, Mat(s, "plastic"), 0.2, 293);
            var a0 = sim.ReadAudit();
            var (x, y) = CellOf(sim, 0.3, 0.3);
            sim.Paint(PaintOp.Spark(x, y, 1));
            for (int k = 0; k < 30; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status);
            double b = s.ChemFuelBurned[Rx(s, "polyethylene-dust-oxygen")];
            _log.WriteLine($"plastic dust burned {b * 1e3:F2} g");
            Assert.True(b > 0, "the dust cloud did not light");
            Kit.AssertAuditClean(sim, a0, _log);
        }
        // Hydrogen mixed into the air.
        using (var sim = DustTests.Box("spark-h2", "air@101325@293", gravity: true))
        {
            var s = sim.Sim;
            int h2 = Mat(s, "lh2");
            var md = s.Mats[h2];
            for (int i = 0; i < s.W.N; i++)
            {
                if (s.W.Kind[i] != CellKind.Empty || s.Gas.Total[i] <= 0) continue;
                var (cx, cy) = s.W.Centre(i % s.W.W, i / s.W.W);
                float m = 0.005f * s.W.CellVolume; // ~6 % by volume
                s.AddVapour((float)cx, (float)cy, h2, m, m * md.GasEFromT(293f), 0, 0);
            }
            var a0 = sim.ReadAudit();
            var (x, y) = CellOf(sim, 0.3, 0.3);
            sim.Paint(PaintOp.Spark(x, y, 1));
            for (int k = 0; k < 30; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.002).Status);
            double b = s.ChemFuelBurned[Rx(s, "hydrogen-oxygen")];
            _log.WriteLine($"hydrogen burned {b * 1e3:F3} g");
            Assert.True(b > 0, "the hydrogen did not light");
        }
        // Inert matter: a spark on the steel box and the rock-dusted air makes heat (booked) and nothing else.
        using (var sim = DustTests.Box("spark-inert", "air@101325@293", gravity: true))
        {
            var s = sim.Sim;
            s.AddDustRect(0.12, 0.2, 0.56, 0.2, Mat(s, "rock"), 0.2, 293);
            var a0 = sim.ReadAudit();
            var (x, y) = CellOf(sim, 0.11, 0.3); // on the aluminium wall
            Assert.True(sim.Paint(PaintOp.Spark(x, y, 2)) > 0);
            var a1 = sim.ReadAudit();
            Assert.True(a1.InjectedEnergyJ > a0.InjectedEnergyJ, "spark heat not booked");
            for (int k = 0; k < 20; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status);
            Assert.All(s.ChemFuelBurned, b => Assert.Equal(0, b));
            // the aluminium did not melt
            Assert.DoesNotContain(Enumerable.Range(0, s.W.N), i => s.W.Mat[i] == Mat(s, "aluminium") && s.W.Kind[i] == CellKind.Liquid);
            Kit.AssertAuditClean(sim, a0, _log);
        }
    }
}

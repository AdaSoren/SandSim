using System;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>Float trial (docs/float-trial.md): checks added with the single-precision conversion.</summary>
public class FloatTrialTests
{
    private readonly ITestOutputHelper _log;
    public FloatTrialTests(ITestOutputHelper log) { _log = log; }

    /// <summary>The SIMD face fluxes (Vector&lt;float&gt;, 8 lanes on AVX2) and the scalar faces give the same state to the
    /// last bit: an 8 km/s hit on the modular ship, 2 ms, with gasSimd on and off.</summary>
    [Trait("Speed", "slow")]
    [Fact]
    public void Simd_and_scalar_gas_faces_give_identical_results_in_float()
    {
        Simulation Run(bool simd)
        {
            var data = SimData.LoadDefault();
            data.Config.GasSimd = simd;
            var h = Kit.Load("ship-modular", data);
            var slug = Kit.Slug(8000, 5.60115, 4.8, dirDeg: -90, radius: 0.01, mass: null, startDistance: 0.9);
            Assert.True(h.TryLaunchEvent(slug, out _, out string? err), err);
            for (int k = 0; k < 10; k++) Assert.Equal(StepStatus.Ok, h.Step(2e-4).Status);
            return h.Sim;
        }
        var a = Run(true);
        var b = Run(false);
        int diff = 0, gasCells = 0;
        for (int i = 0; i < a.W.N; i++)
        {
            if (a.Gas.Total[i] > 0) gasCells++;
            if (BitConverter.SingleToInt32Bits(a.Gas.Total[i]) != BitConverter.SingleToInt32Bits(b.Gas.Total[i]) ||
                BitConverter.SingleToInt32Bits(a.Gas.En[i]) != BitConverter.SingleToInt32Bits(b.Gas.En[i]) ||
                BitConverter.SingleToInt32Bits(a.Gas.Mx[i]) != BitConverter.SingleToInt32Bits(b.Gas.Mx[i]) ||
                BitConverter.SingleToInt32Bits(a.Gas.My[i]) != BitConverter.SingleToInt32Bits(b.Gas.My[i]) ||
                BitConverter.SingleToInt32Bits(a.W.Mass[i]) != BitConverter.SingleToInt32Bits(b.W.Mass[i]))
                diff++;
        }
        _log.WriteLine($"SIMD lanes {System.Numerics.Vector<float>.Count}, hardware accelerated {System.Numerics.Vector.IsHardwareAccelerated}; gas cells {gasCells}; cells that differ {diff}");
        Assert.Equal(0, diff);
    }

    /// <summary>M6g slug raster: a size that is a whole number of finest cells is not given an extra lattice slot by the
    /// float cell size (0.02 / 0.01f = 2.00000004). The 1 cm-radius battle slug on the 2 cm ship grid (finest cell
    /// 1 cm) was 2 x 2 = 4 cells; with the snap its lattice is 3 x 3 with the outer centres on the outline, and the
    /// half-open point-in-polygon rule keeps the centre and one of them: 2 cells, at any aim point (on doubles it was
    /// 1 or 2 depending on the start position's rounding). A 1.25 cm radius (2.5 cells across) does not snap and keeps
    /// its 2 x 2 cells, as before. A 3 x 3 cm block keeps 3 x 3. All carry the full projectile mass, and the audit
    /// books exactly the body's mass.</summary>
    [Theory]
    [InlineData(0.01, 0.0, 2)]
    [InlineData(0.0125, 0.0, 4)]
    [InlineData(0.0, 0.03, 9)]
    public void Whole_cell_projectile_sizes_are_not_rounded_up_by_the_float_cell(double radius, double block, int cells)
    {
        foreach (double aimX in new[] { 0.7, 0.61234, 0.38765, 0.5 })
            LaunchOne(radius, block, cells, aimX);
    }

    private void LaunchOne(double radius, double block, int cells, double aimX)
    {
        var spec = SceneSpec.Parse("""
        {
          "id": "m6g-raster", "description": "M6g: empty vacuum box with a plate off the slug's path",
          "widthM": 1.0, "heightM": 1.0, "cellSizeM": 0.02, "originXM": 0, "originYM": 0,
          "gravity": { "kind": "none" }, "exterior": "vacuum", "defaultTemperatureK": 293,
          "components": [ { "tag": "plate" } ],
          "ops": [ { "label": "plate", "component": "plate", "xM": 0.1, "yM": 0.1, "wM": 0.1, "hM": 0.04, "material": "aluminium", "bond": "structure", "op": "rect" } ]
        }
        """);
        using var h = new SandSimHarness();
        Assert.True(h.TryLoadSceneSpec(spec, out string? err), err);
        var a0 = h.ReadAudit();
        var slug = Kit.Slug(1000, aimX, 0.5, dirDeg: -90, radius: radius, mass: null, startDistance: 0.2);
        if (block > 0) { slug.Shape = ProjectileShape.Rectangle; slug.LengthM = block; slug.WidthM = block; }
        Assert.True(h.TryLaunchEvent(slug, out int id, out err), err);
        var s = h.Sim;
        var body = Assert.Single(s.Bodies, b => b.EventId == id && b.Kind == BodyKind.Projectile);
        double mExp = EventGeometry.Mass(slug, s.Mats[s.Mats.IdOf("steel")].Density, s.Depth);
        var a1 = h.ReadAudit();
        _log.WriteLine($"r {radius} m, block {block} m, aim x {aimX}: cell {body.CellSize} m, {body.Count} cells, mass {body.Mass:R} kg (outline {mExp:R}), injected {a1.InjectedMassKg - a0.InjectedMassKg:R}");
        Assert.Equal(0.01f, body.CellSize);
        Assert.Equal(cells, body.Count);
        Assert.Equal((float)mExp, body.Mass);
        Assert.Equal(body.Mass, s.LaunchedMass);
        Assert.Equal((double)body.Mass, a1.InjectedMassKg - a0.InjectedMassKg, 12);
        Assert.Equal((double)body.Mass, a1.MassKg - a0.MassKg, 6);
    }
}

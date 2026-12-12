using System;
using System.Collections.Generic;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using SandSim.Tests.Harness;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>
/// Jon's report (brush-ui-job): loose water and loose RP-1 painted in mid-air over planet-city-atmosphere seemed to stay
/// put. This paints them the way the workbench brush does (a PaintOp with Loose placement, radius 2, 0.25 m cells) 18 m
/// above open ground, well away from the city and the lake, and checks the liquid falls like a dropped body:
/// s = g t^2 / 2 within a couple of cells, from the first step.
/// </summary>
public class LooseLiquidFallTests
{
    private readonly ITestOutputHelper _log;
    public LooseLiquidFallTests(ITestOutputHelper log) { _log = log; }

    private const double PaintYM = 150; // the ground is at y = 132 m

    /// <summary>Mass and mass-weighted mean height (m) of liquid of one material in columns x0M..x1M.</summary>
    private static (double kg, double yM) Liquid(Simulation s, int mat, double x0M, double x1M)
    {
        var w = s.W;
        double kg = 0, my = 0;
        int cx0 = Math.Max(0, (int)((x0M - w.OX) / w.Cell)), cx1 = Math.Min(w.W - 1, (int)((x1M - w.OX) / w.Cell));
        for (int y = 0; y < w.H; y++)
            for (int x = cx0; x <= cx1; x++)
            {
                int i = w.Idx(x, y);
                if (w.Kind[i] != CellKind.Liquid || w.Mat[i] != mat) continue;
                kg += w.Mass[i];
                my += w.Mass[i] * w.Centre(x, y).Item2;
            }
        return (kg, kg > 0 ? my / kg : double.NaN);
    }

    [Theory, Trait("Speed", "slow")]
    [InlineData("water", 100.0)]
    [InlineData("rp1", 140.0)]
    public void Loose_liquid_painted_in_mid_air_over_planet_city_falls_at_g(string material, double xM)
    {
        using var sim = Kit.LoadWorkbench("planet-city-atmosphere");
        var s = sim.Sim;
        int mat = s.Mats.IdOf(material);
        Assert.True(mat > 0, $"no {material} in the material table");
        var g = sim.Grid;
        int cx = (int)((xM - g.OriginXM) / g.CellSizeM), cy = g.Height - 1 - (int)((PaintYM - g.OriginYM) / g.CellSizeM);
        Assert.Equal(CellKind.Empty, s.W.Kind[s.W.Idx(cx, cy)]); // mid-air
        double x0 = xM - 8, x1 = xM + 8;
        Assert.Equal(0, Liquid(s, mat, x0, x1).kg);

        int painted = sim.Paint(PaintOp.Material(cx, cy, 2, mat, placement: PaintPlacement.Loose));
        Assert.True(painted > 0);
        Assert.Equal(CellKind.Liquid, s.W.Kind[s.W.Idx(cx, cy)]);
        var (kg0, y0) = Liquid(s, mat, x0, x1);
        _log.WriteLine($"{material}: {painted} cells, {kg0:F1} kg at y {y0:F3} m (cell {s.W.Cell} m)");
        var a0 = sim.ReadAudit();

        const double dt = 2e-3;
        double cell = s.W.Cell, worst = 0;
        var marks = new List<string>();
        for (int k = 1; k <= 400; k++) // 0.8 s
        {
            Assert.Equal(StepStatus.Ok, sim.Step(dt).Status);
            if (k % 50 != 0) continue;
            double t = k * dt;
            var (kg, y) = Liquid(s, mat, x0, x1);
            double fell = y0 - y, ideal = 0.5 * 9.81 * t * t;
            worst = Math.Max(worst, Math.Abs(fell - ideal));
            marks.Add($"t {t:F2} s: fell {fell:F3} m (ideal {ideal:F3} m), {kg:F2} kg");
            Assert.True(Math.Abs(fell - ideal) <= 2 * cell + 1e-9, $"{material} at t {t:F2} s fell {fell:F3} m, free fall {ideal:F3} m");
        }
        foreach (var m in marks) _log.WriteLine("  " + m);
        var (kg1, _) = Liquid(s, mat, x0, x1);
        _log.WriteLine($"{material}: worst difference from free fall {worst:F3} m ({worst / cell:F2} cells); mass {kg0:F2} -> {kg1:F2} kg");
        Assert.InRange(kg1 / kg0, 0.99, 1.000001); // a little evaporates into the air
        Kit.AssertAuditClean(sim, a0, _log);
    }
}

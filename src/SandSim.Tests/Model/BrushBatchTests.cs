using System;
using System.Collections.Generic;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>
/// Brush speed (brush-ui-job): Paint no longer recounts every component (a full-grid pass) on each stroke; it notes
/// the components it authored and takes their baseline before the next step, health read, launch or a stroke that
/// would change them. The result must be the same as taking the baseline right after every stroke (the old way).
/// </summary>
public class BrushBatchTests
{
    private readonly ITestOutputHelper _log;
    public BrushBatchTests(ITestOutputHelper log) { _log = log; }

    private static (int x, int y) CellOf(SandSimHarness sim, double xM, double yM)
    {
        var g = sim.Grid;
        return ((int)((xM - g.OriginXM) / g.CellSizeM), g.Height - 1 - (int)((yM - g.OriginYM) / g.CellSizeM));
    }

    /// <summary>A drag of mixed strokes across the tank wall, its water, the air in and round it, and a new component.</summary>
    private static List<PaintOp> Strokes(SandSimHarness sim)
    {
        var s = sim.Sim;
        int M(string n) => s.Mats.IdOf(n);
        var ops = new List<PaintOp>();
        for (int k = 0; k < 12; k++)
        {
            var (x, y) = CellOf(sim, 0.05 + 0.02 * k, 0.3); // across the left wall into the water
            ops.Add(PaintOp.Material(x, y, 2, M("copper")));
        }
        for (int k = 0; k < 8; k++)
        {
            var (x, y) = CellOf(sim, 0.2 + 0.02 * k, 0.45); // water poured in above the water line, loose
            ops.Add(PaintOp.Material(x, y, 1, M("water"), placement: PaintPlacement.Loose));
        }
        for (int k = 0; k < 5; k++)
        {
            var (x, y) = CellOf(sim, 0.6 + 0.02 * k, 0.65);
            ops.Add(PaintOp.Material(x, y, 1, M("steel"), componentId: 7)); // a new component in the outside air
        }
        for (int k = 0; k < 6; k++)
        {
            var (x, y) = CellOf(sim, 0.3 + 0.02 * k, 0.53); // over the lid (the tank), next to the pending components
            ops.Add(PaintOp.Material(x, y, 2, M("rock"), placement: PaintPlacement.Loose));
        }
        var (dx, dy) = CellOf(sim, 0.3, 0.6);
        ops.Add(PaintOp.Material(dx, dy, 2, M("copper_dust"), placement: PaintPlacement.Dust));
        // Last, strokes that change pending components without authoring them: nothing re-takes those baselines after.
        var (vx, vy) = CellOf(sim, 0.1, 0.2);
        ops.Add(PaintOp.Vacuum(vx, vy, 2));                 // eats wall and water
        var (hx, hy) = CellOf(sim, 0.52, 0.3);
        ops.Add(PaintOp.Heat(hx, hy, 2, 800));              // heats the right wall
        var (sx, sy) = CellOf(sim, 0.62, 0.65);
        ops.Add(PaintOp.Heat(sx, sy, 1, 300));              // and component 7
        ops.Add(PaintOp.Spark(hx, hy - 3, 1));
        var (cx, cy) = CellOf(sim, 0.3, 0.15);
        ops.Add(PaintOp.Component(cx, cy, 1, 7));            // re-tag some water as component 7
        return ops;
    }

    private static string State(SandSimHarness sim)
    {
        var h = new List<ComponentHealth>();
        Assert.True(sim.ReadComponentHealth(h));
        var sb = new System.Text.StringBuilder();
        foreach (var c in sim.Components) sb.Append($"{c.Id} {c.Tag} {c.InitialCells} {c.InitialMassKg:R} {c.InitialBonds}\n");
        foreach (var x in h)
            sb.Append($"{x.ComponentId} {x.Health:R} {x.CellsRemaining} {x.MassRemainingKg:R} {x.BondsIntact} {x.PeakTemperatureK:R} " +
                      $"{x.MeanTemperatureK:R} {x.VacuumExposedFraction:R} {x.ContentsRetainedFraction:R}\n");
        return sb.ToString();
    }

    [Fact, Trait("Speed", "fast")]
    public void Deferred_component_baselines_match_a_recount_after_every_stroke()
    {
        using var now = SandboxTests.Tank("batch-now", waterTopM: 0.3);
        using var later = SandboxTests.Tank("batch-later", waterTopM: 0.3);
        var ops = Strokes(now);
        int n1 = 0, n2 = 0;
        foreach (var op in ops)
        {
            n1 += now.Paint(op);
            now.Sim.FlushRebaseline(); // the old way: baseline taken at the end of every Paint
            n2 += later.Paint(op);
        }
        Assert.Equal(n1, n2);
        Assert.True(n1 > 100, $"only {n1} cells painted");
        string a = State(now), b = State(later);
        _log.WriteLine(a);
        Assert.Equal(a, b);
        for (int k = 0; k < 20; k++)
        {
            Assert.Equal(StepStatus.Ok, now.Step(0.002).Status);
            Assert.Equal(StepStatus.Ok, later.Step(0.002).Status);
        }
        Assert.Equal(State(now), State(later));
        // Strokes between steps (a drag while playing) too.
        foreach (var op in ops)
        {
            now.Paint(op); now.Sim.FlushRebaseline(); now.Step(0.001);
            later.Paint(op); later.Step(0.001);
        }
        Assert.Equal(State(now), State(later));
        Assert.Equal(now.ReadAudit().MassKg, later.ReadAudit().MassKg);
        Assert.Equal(now.ReadAudit().EnergyJ, later.ReadAudit().EnergyJ);
    }
    /// <summary>ReadOverlay reuses one full render per state, rendered in parallel row bands (sandpack-speed-job): every
    /// overlay it returns, after any paint, step or repeated read, must equal a fresh serial render of the live simulation.</summary>
    [Fact, Trait("Speed", "fast")]
    public void Cached_overlay_reads_match_a_fresh_render()
    {
        using var sim = SandboxTests.Tank("overlay-cache", waterTopM: 0.3);
        sim.Sim.RenderParallelMinCells = 0; // the harness reads render in parallel row bands even on this small grid
        int n = sim.Sim.W.N;
        var buf = new float[n];
        void Check(string when)
        {
            var fresh = new float[Simulation.OverlayCount][];
            for (int k = 0; k < fresh.Length; k++) fresh[k] = new float[n];
            int workers = sim.Sim.Workers;
            sim.Sim.Workers = 1; // the reference render is serial
            try { sim.Sim.Render(0, 0, sim.Sim.W.W, sim.Sim.W.H, fresh); }
            finally { sim.Sim.Workers = workers; }
            foreach (var kind in Simulation.SupportedOverlays)
                for (int rep = 0; rep < 2; rep++)
                {
                    Assert.True(sim.ReadOverlay(kind, buf));
                    var want = fresh[Simulation.OverlaySlot(kind)];
                    for (int i = 0; i < n; i++)
                        Assert.True(BitConverter.SingleToInt32Bits(want[i]) == BitConverter.SingleToInt32Bits(buf[i]),
                            $"{when}: {kind} differs at cell {i}");
                }
        }
        Check("load");
        foreach (var op in Strokes(sim))
        {
            sim.Paint(op);
            Check($"after {op.Kind}");
        }
        for (int k = 0; k < 5; k++)
        {
            sim.Step(0.002);
            Check($"after step {k}");
        }
    }
}

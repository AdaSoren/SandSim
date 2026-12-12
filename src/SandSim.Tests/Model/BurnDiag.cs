using System;
using System.Diagnostics;
using System.Linq;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using SandSim.Tests.Harness;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>
/// Probe for the sandpack-speed job (Speed=tool, not a test): Jon's burning-fuel session on planet-city-atmosphere.
/// Loose blobs of water, wood, RP-1 and liquid hydrogen dropped on open ground left of the lake, the RP-1 sparked, then
/// 1 ms steps (the workbench's step there). Logs, per block of steps: wall ms per step split by phase, sub-steps per
/// step, the smallest sub-step, active gas tiles, the audit scan's cost, and at the end a hash of the whole state so a
/// speed change can be shown to give the same result bit for bit.
/// BURN_DIAG_S = sim seconds after the spark (default 2), BURN_DIAG_WALL = wall budget in s (default 600),
/// BURN_DIAG_CLEAN = steps of the clean scene to time first (default 100). Log: runner-output/burn/diag.log.
/// </summary>
public class BurnDiag
{
    private readonly SandboxDiag.Logger _log;
    public BurnDiag(ITestOutputHelper log) { _log = new SandboxDiag.Logger(log, "burn"); }

    private static double Env(string name, double dflt) =>
        double.TryParse(Environment.GetEnvironmentVariable(name), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : dflt;

    /// <summary>FNV-1a over the bits of the cell, gas and particle state (order-sensitive).</summary>
    internal static ulong StateHash(Simulation s)
    {
        ulong h = 14695981039346656037UL;
        void Mix(ReadOnlySpan<byte> b) { foreach (byte x in b) { h ^= x; h *= 1099511628211UL; } }
        void F(float[] a) => Mix(System.Runtime.InteropServices.MemoryMarshal.AsBytes(a.AsSpan()));
        var w = s.W;
        F(w.Mass); F(w.Energy); F(w.Vx); F(w.Vy);
        Mix(System.Runtime.InteropServices.MemoryMarshal.AsBytes(w.Mat.AsSpan()));
        Mix(System.Runtime.InteropServices.MemoryMarshal.AsBytes(w.Kind.AsSpan()));
        F(s.Gas.Total); F(s.Gas.En); F(s.Gas.Mx); F(s.Gas.My);
        foreach (var r in s.Gas.Rho) F(r);
        Mix(BitConverter.GetBytes(s.ReadAudit().EnergyJ));
        Mix(BitConverter.GetBytes(s.Time));
        return h;
    }

    [Fact, Trait("Speed", "tool")]
    public void BurningFuels()
    {
        double simS = Env("BURN_DIAG_S", 2), wallS = Env("BURN_DIAG_WALL", 600);
        int cleanSteps = (int)Env("BURN_DIAG_CLEAN", 100);
        const double dt = 1e-3;
        var total = Stopwatch.StartNew();
        using var sim = Kit.LoadWorkbench("planet-city-atmosphere");
        var s = sim.Sim;
        var g = sim.Grid;
        string cfg = Environment.GetEnvironmentVariable("SANDSIM_CFG") ?? "";
        _log.WriteLine($"--- BurningFuels {DateTime.Now:yyyy-MM-dd HH:mm:ss} cfg '{cfg}' native {SandSim.Core.Native.CNative.Available}; grid {g.Width}x{g.Height} @ {g.CellSizeM} m; load {total.Elapsed.TotalSeconds:F1} s");
        (int, int) Cell(double xM, double yM) => ((int)((xM - g.OriginXM) / g.CellSizeM), g.Height - 1 - (int)((yM - g.OriginYM) / g.CellSizeM));

        var audit = Stopwatch.StartNew();
        for (int k = 0; k < 5; k++) sim.ReadAudit();
        double auditMs = audit.Elapsed.TotalMilliseconds / 5;
        _log.WriteLine($"audit scan (ReadAudit, full grid): {auditMs:F1} ms");

        // Clean scene.
        Block("clean", cleanSteps);

        // Jon's blobs: 4 m above open ground (y = 132 m) left of the lake, radius 8 cells (2 m).
        int Mat(string n) { int m = s.Mats.IdOf(n); Assert.True(m > 0, n); return m; }
        var blobs = new (string Name, double X, PaintPlacement Place)[]
        {
            ("water", 60, PaintPlacement.Loose), ("wood", 75, PaintPlacement.Loose), ("rp1", 90, PaintPlacement.Loose), ("lh2", 105, PaintPlacement.Loose),
        };
        foreach (var b in blobs)
        {
            var (cx, cy) = Cell(b.X, 138);
            int n = sim.Paint(PaintOp.Material(cx, cy, 8, Mat(b.Name), placement: b.Place));
            _log.WriteLine($"painted {b.Name} ({b.Place}) at ({b.X}, 138) m: {n} cells");
        }
        Block("blobs falling", (int)(0.6 / dt));
        // Spark the RP-1 where it lies: the highest rp1 cell near x = 90 m.
        int rp1 = Mat("rp1"), sx = -1, sy = int.MaxValue;
        var (lx, _) = Cell(84, 0); var (rx, _) = Cell(96, 0);
        for (int y = 0; y < g.Height && sx < 0; y++)
            for (int x = lx; x <= rx; x++)
                if (s.W.Mat[s.W.Idx(x, y)] == rp1 && s.W.Mass[s.W.Idx(x, y)] > 0) { sx = x; sy = y; break; }
        Assert.True(sx >= 0, "no rp1 found to spark");
        sim.Paint(PaintOp.Spark(sx, sy - 1, 2, 1400));
        sim.Paint(PaintOp.Spark(sx, sy, 2, 1400));
        _log.WriteLine($"spark at cell ({sx}, {sy})");
        int burnSteps = (int)Math.Round(simS / dt);
        for (int done = 0; done < burnSteps && total.Elapsed.TotalSeconds < wallS; done += 100)
            Block($"burning t {sim.SimTime:F2}", Math.Min(100, burnSteps - done));

        audit.Restart();
        for (int k = 0; k < 3; k++) sim.ReadAudit();
        _log.WriteLine($"audit scan at the end: {audit.Elapsed.TotalMilliseconds / 3:F1} ms");
        var m = Kit.Metrics(sim);
        _log.WriteLine($"end t {sim.SimTime:F4} s: chem released {m[MetricKeys.ChemEnergyReleasedJ]:E4} J, fuel burned {m["chem_fuel_burned_kg"]:E4} kg, max T {m["max_temperature_k"]:F0} K");
        _log.WriteLine($"STATE HASH {StateHash(s):X16} at t {sim.SimTime:R}; total wall {total.Elapsed.TotalSeconds:F1} s");

        void Block(string label, int steps)
        {
            var t0 = (long[])s.SlowTicks.Clone();
            var g0 = (long[])s.GasPhaseTicks.Clone();
            long ts0 = s.GasTileSteps, cy0 = s.GasCycles;
            int subs = 0; double minDt = 1, worst = 0;
            var sw = Stopwatch.StartNew();
            for (int k = 0; k < steps; k++)
            {
                double a = sw.Elapsed.TotalMilliseconds;
                var r = sim.Step(dt);
                Assert.Equal(StepStatus.Ok, r.Status);
                subs += r.SubSteps; if (r.MinDtS > 0) minDt = Math.Min(minDt, r.MinDtS);
                worst = Math.Max(worst, sw.Elapsed.TotalMilliseconds - a);
            }
            double ms = sw.Elapsed.TotalMilliseconds / Math.Max(1, steps);
            double F = Stopwatch.Frequency / 1000.0 * Math.Max(1, steps);
            string phases = $"structure {(s.SlowTicks[0] - t0[0]) / F:F2}, gas {(s.SlowTicks[1] - t0[1]) / F:F2}, chem+dust {(s.SlowTicks[2] - t0[2]) / F:F2}, loose {(s.SlowTicks[3] - t0[3]) / F:F2}, thermal {(s.SlowTicks[4] - t0[4]) / F:F2}";
            string[] gn = { "nodes", "cycle prep", "sub prep", "levels", "faces", "apply", "push+absorb", "finish" };
            string prof = FormattableString.Invariant($"; gas cycles/step {(s.GasCycles - cy0) / (double)Math.Max(1, steps):F1}, tile steps/step {(s.GasTileSteps - ts0) / (double)Math.Max(1, steps):F0}; gas ms/step: ")
                          + string.Join(", ", gn.Select((n, k) => FormattableString.Invariant($"{n} {(s.GasPhaseTicks[k] - g0[k]) / F:F2}")));
            _log.WriteLine(FormattableString.Invariant($"{label,-22} {steps,4} steps: {ms,7:F2} ms/step (worst {worst:F1}), {(dt / (ms / 1000)):F4} sim s per wall s; sub-steps/step {subs / (double)Math.Max(1, steps):F1}, min dt {minDt * 1e6:F2} us; active gas tiles {s.ActiveGasTileCount}; ms/step: {phases}{prof}"));
        }
    }
}

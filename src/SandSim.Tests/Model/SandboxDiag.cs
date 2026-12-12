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

/// <summary>Probes for the sandbox job (Speed=tool, not tests): the heat-brush hot cloud at tower A in
/// planet-city-atmosphere and its gas sub-step.</summary>
public class SandboxDiag
{
    private readonly ITestOutputHelper _out;
    private readonly Logger _log;
    public SandboxDiag(ITestOutputHelper log) { _out = log; _log = new Logger(log); }

    /// <summary>Writes to the test output and to runner-output/sandbox/diag.log (passing tests hide their output).</summary>
    internal sealed class Logger : ITestOutputHelper
    {
        private readonly ITestOutputHelper _o;
        private readonly string _file;
        public Logger(ITestOutputHelper o, string folder = "sandbox")
        {
            _o = o;
            string dir = System.IO.Path.Combine(TestPaths.RepoRoot, "runner-output", folder);
            System.IO.Directory.CreateDirectory(dir);
            _file = System.IO.Path.Combine(dir, "diag.log");
        }
        public void WriteLine(string message) { _o.WriteLine(message); System.IO.File.AppendAllText(_file, message + "\n"); }
        public void WriteLine(string format, params object[] args) => WriteLine(string.Format(format, args));
    }

    /// <summary>Heat-brush the base of tower A (the wall and the air beside it) to ~3000 K, as Jon did, then step 1 ms
    /// at a time and log the wall time, sub-steps, smallest sub-step and the hottest gas. SANDBOX_DIAG_S = sim seconds
    /// (default 0.6), SANDBOX_DIAG_WALL = wall-clock budget in s (default 300).</summary>
    [Fact, Trait("Speed", "tool")]
    public void HotCloud()
    {
        using var sim = Kit.LoadWorkbench("planet-city-atmosphere");
        var s = sim.Sim;
        double simS = double.TryParse(Environment.GetEnvironmentVariable("SANDBOX_DIAG_S"), out var v) ? v : 0.6;
        double wallS = double.TryParse(Environment.GetEnvironmentVariable("SANDBOX_DIAG_WALL"), out var w) ? w : 300;
        var g = sim.Grid;
        (int, int) Cell(double xM, double yM) => ((int)((xM - g.OriginXM) / g.CellSizeM), g.Height - 1 - (int)((yM - g.OriginYM) / g.CellSizeM));
        for (int k = 0; k < 20; k++) Assert.Equal(StepStatus.Ok, sim.Step(1e-3).Status);
        var a0 = sim.ReadAudit();
        // Strokes along the wall foot and the air next to it (x 295-304 m, y 132-136 m).
        for (double x = 295; x <= 304; x += 0.75)
            for (double y = 132.5; y <= 135.5; y += 1.0)
            {
                var (cx, cy) = Cell(x, y);
                sim.Paint(PaintOp.Heat(cx, cy, 2, 3000));
            }
        string Hot()
        {
            float tmax = 0; int hot = 0; double dust = 0;
            for (int i = 0; i < s.W.N; i++)
            {
                if (s.Gas.Total[i] <= 0) continue;
                float t = s.GasTemperature(i);
                if (t > tmax) tmax = t;
                if (t > 2000) hot++;
            }
            for (int k = 0; k < s.Gas.Species.Count; k++) if (s.Mats[s.Gas.Species[k]].Particulate) dust += s.Gas.Rho[k].Sum(x => (double)x);
            return $"gas Tmax {tmax:F0} K, cells > 2000 K {hot}, dust {dust:E3} kg";
        }
        string cfg = Environment.GetEnvironmentVariable("SANDSIM_CFG") ?? "";
        _log.WriteLine($"--- HotCloud {DateTime.Now:HH:mm:ss} {cfg}");
        _log.WriteLine($"after the heat strokes: {Hot()}");
        var sw = Stopwatch.StartNew();
        double lastWall = 0; int steps = 0, subs = 0; double minDt = 1;
        var p0 = new[] { SimProf.T[3], SimProf.T[4], SimProf.T[5], SimProf.T[6], SimProf.T[7], SimProf.T[70] };
        while (sim.SimTime < 0.02 + simS && sw.Elapsed.TotalSeconds < wallS)
        {
            var r = sim.Step(1e-3);
            Assert.Equal(StepStatus.Ok, r.Status);
            steps++; subs += r.SubSteps; minDt = Math.Min(minDt, r.MinDtS);
            if (steps % 50 == 0)
            {
                double now = sw.Elapsed.TotalSeconds;
                _log.WriteLine($"t {sim.SimTime:F3} s: {(now - lastWall) * 1e3 / 50:F1} ms/step, sub-steps/step {subs / 50.0:F1}, min dt {minDt * 1e6:F3} us; {Hot()}");
                if (SimProf.On)
                {
                    double F = Stopwatch.Frequency / 1000.0 * 50;
                    _log.WriteLine($"   per step ms: structure {(SimProf.T[3] - p0[0]) / F:F1}, gas {(SimProf.T[4] - p0[1]) / F:F1}, chem+dust {(SimProf.T[5] - p0[2]) / F:F1} (dust pass {(SimProf.T[70] - p0[5]) / F:F1}), loose {(SimProf.T[6] - p0[3]) / F:F1}, thermal {(SimProf.T[7] - p0[4]) / F:F1}");
                    p0 = new[] { SimProf.T[3], SimProf.T[4], SimProf.T[5], SimProf.T[6], SimProf.T[7], SimProf.T[70] };
                    var m = Kit.Metrics(sim);
                    _log.WriteLine("   " + string.Join(", ", m.Where(kv => kv.Key.Contains("gas", StringComparison.OrdinalIgnoreCase) || kv.Key.Contains("tile", StringComparison.OrdinalIgnoreCase) || kv.Key.Contains("thermal", StringComparison.OrdinalIgnoreCase)).Select(kv => $"{kv.Key} {kv.Value:G4}")));
                }
                lastWall = now; subs = 0; minDt = 1;
            }
        }
        Kit.AssertAuditClean(sim, a0, _log);
    }
}

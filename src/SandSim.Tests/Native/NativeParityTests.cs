using System;
using System.IO;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Native;
using SandSim.Core.Sim;
using SandSim.Tests.Harness;
using SandSim.Tests.Model;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Native;

/// <summary>
/// claude-v2-c: the C kernels against the C# code they replace, in the same process on the same scene. Each kernel
/// is written to give the same floats as the C# loop, so the whole simulation state (FNV fingerprint of the gas and
/// matter arrays, bodies and ledgers) must match bit for bit with the kernel on and off, and across thread counts.
/// Fast set: [Trait("Speed", "fast")]; the long ones are "slow".
/// </summary>
public class NativeParityTests
{
    private readonly ITestOutputHelper _log;
    public NativeParityTests(ITestOutputHelper log) { _log = log; }

    /// <summary>Kernel switches for one run (all C kernels on, or all off = the reference C# solver).</summary>
    internal static SimData Data(bool c)
    {
        var d = SimData.LoadDefault();
        d.Config.CThermal = c;
        d.Config.CLoose = c;
        return d;
    }

    internal static (string Fp, long CSteps, SandSimHarness H) RunScenario(string rel, bool c, double maxT, int? threads = null)
    {
        string prev = Environment.GetEnvironmentVariable("SANDSIM_THREADS") ?? "";
        if (threads != null) Environment.SetEnvironmentVariable("SANDSIM_THREADS", threads.ToString());
        try
        {
            var sc = Scenario.Load(Path.Combine(TestPaths.RepoRoot, "scenarios", rel));
            var h = Kit.Load(sc.Scene, Data(c));
            foreach (var ev in sc.Events) Assert.True(h.TryLaunchEvent(ev, out _, out var err), err);
            double dt = sc.StepDtS ?? 1e-3;
            int steps = (int)Math.Round(Math.Min(maxT, sc.DurationS) / dt);
            for (int k = 0; k < steps; k++)
            {
                var r = h.Step(dt);
                Assert.True(r.Status == StepStatus.Ok, "step failed: " + h.Sim.LastError);
            }
            return (AmbientBoundaryTests.Fingerprint(h.Sim), h.Sim.CThermalSteps + h.Sim.CLooseSteps, h);
        }
        finally { if (threads != null) Environment.SetEnvironmentVariable("SANDSIM_THREADS", prev); }
    }

    [Fact, Trait("Speed", "fast")]
    public void C_core_loads()
    {
        Assert.True(CNative.Available, "libsandsim_c did not load: " + CNative.Why);
        _log.WriteLine(CNative.BuildInfo);
    }

    private void Same(string rel, double maxT, int? threads = null)
    {
        var (a, na, ha) = RunScenario(rel, true, maxT, threads);
        var (b, nb, hb) = RunScenario(rel, false, maxT, threads);
        _log.WriteLine($"{rel} {maxT}s: C {a} ({na} C kernel steps), C# {b}; thermal lost {ha.Sim.LostEnergy:E6} vs {hb.Sim.LostEnergy:E6}");
        Assert.True(na > 0, "the C kernels never ran");
        Assert.Equal(0, nb);
        Assert.Equal(b, a);
        ha.Dispose(); hb.Dispose();
    }

    /// <summary>Blast in the habitat: hot products against walls (gas-solid exchange, radiation).</summary>
    [Fact, Trait("Speed", "fast")]
    public void Habitat_blast_matches_csharp() => Same("accept/g4-blast-habitat.json", 0.03);

    /// <summary>Laser on a plate: heating, melting, liquid, evaporation (PhaseChanges candidates, surface exchange).</summary>
    [Fact, Trait("Speed", "fast")]
    public void Laser_plate_matches_csharp() => Same("accept/g1-laser-plate.json", 0.2);

    /// <summary>Cryo slug through the LOX tank: boiling liquid (BulkBoil), loose liquid, impact.</summary>
    [Fact, Trait("Speed", "slow")]
    public void Cryo_slug_matches_csharp() => Same("ship/k2-1-cryo-slug.json", 0.1);

    /// <summary>Hypervelocity hit on a plate: vapour, molten droplets, debris.</summary>
    [Fact, Trait("Speed", "fast")]
    public void Hyper_plate_matches_csharp() => Same("accept/p3-hyper-plate.json", 0.01);

    /// <summary>The C kernels give the same state at 1 and 6 threads.</summary>
    [Fact, Trait("Speed", "fast")]
    public void C_kernels_same_at_1_and_6_threads()
    {
        var (a, _, ha) = RunScenario("accept/g1-laser-plate.json", true, 0.1, threads: 1);
        var (b, _, hb) = RunScenario("accept/g1-laser-plate.json", true, 0.1, threads: 6);
        Assert.Equal(a, b);
        ha.Dispose(); hb.Dispose();
    }
}

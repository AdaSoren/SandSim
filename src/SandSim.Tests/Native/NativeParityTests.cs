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
        d.Config.CGas = c;
        d.Config.CContacts = c;
        d.Config.CSolve = c;
        d.Config.CHealth = c;
        d.Config.CDust = c;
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
            return (AmbientBoundaryTests.Fingerprint(h.Sim), h.Sim.CThermalSteps + h.Sim.CLooseSteps + h.Sim.CGasTiles + h.Sim.CContactCalls, h);
        }
        finally { if (threads != null) Environment.SetEnvironmentVariable("SANDSIM_THREADS", prev); }
    }

    [Fact, Trait("Speed", "fast")]
    public void C_core_loads()
    {
        Assert.True(CNative.Available, "libsandsim_c did not load: " + CNative.Why);
        _log.WriteLine(CNative.BuildInfo);
    }

    private void Same(string rel, double maxT, int? threads = null, bool contacts = false)
    {
        var (a, na, ha) = RunScenario(rel, true, maxT, threads);
        var (b, nb, hb) = RunScenario(rel, false, maxT, threads);
        _log.WriteLine($"{rel} {maxT}s: C {a} ({na} C kernel steps, {ha.Sim.CContactCalls} contact searches), C# {b}; thermal lost {ha.Sim.LostEnergy:E6} vs {hb.Sim.LostEnergy:E6}");
        Assert.True(na > 0, "the C kernels never ran");
        if (contacts) Assert.True(ha.Sim.CContactCalls > 0, "the C contact search never ran");
        if (contacts) Assert.True(ha.Sim.CSolveSubsteps > 0, "the C event solve never ran");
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
    public void Hyper_plate_matches_csharp() => Same("accept/p3-hyper-plate.json", 0.01, contacts: true);

    /// <summary>15 km/s hit on the Whipple shield: thousands of event particles (chunked parallel contact search and
    /// Verlet filter in C), at 6 threads and at 1.</summary>
    [Theory, Trait("Speed", "fast")]
    [InlineData(6)]
    [InlineData(1)]
    public void Whipple_hit_matches_csharp(int threads) => Same("accept/p4-whipple-15kms.json", 0.003, threads, contacts: true);

    /// <summary>ss_dotnet_sort leaves keys and items in exactly the order Array.Sort(keys, items) does, including the
    /// order of equal keys (an unstable introsort): rows of equal potential, sorted, reversed, all equal, short runs.</summary>
    [Fact, Trait("Speed", "fast")]
    public unsafe void C_sort_matches_Array_Sort()
    {
        var rng = new Random(12345);
        foreach (int n in new[] { 0, 1, 2, 3, 5, 16, 17, 33, 100, 1000, 20000, 100003 })
            foreach (int kind in new[] { 0, 1, 2, 3, 4 })
            {
                var k = new float[n]; var v = new int[n];
                for (int i = 0; i < n; i++)
                {
                    v[i] = i;
                    k[i] = kind switch { 0 => rng.Next(0, 20), 1 => (float)rng.NextDouble(), 2 => i / 7, 3 => -(i / 3), _ => 1f };
                }
                var k2 = (float[])k.Clone(); var v2 = (int[])v.Clone();
                Array.Sort(k, v);
                fixed (float* pk = k2) fixed (int* pv = v2) CNative.ss_dotnet_sort(pk, pv, n);
                Assert.True(k.AsSpan().SequenceEqual(k2) && v.AsSpan().SequenceEqual(v2), $"n {n} kind {kind}");
            }
    }

    /// <summary>Sand and water falling onto rock under gravity, with air (loose moves, gas swaps, wakes).</summary>
    internal static SceneSpec FallingPile(bool air) => SceneSpec.Parse((air ? """
        { "id": "falling-pile", "description": "sand and water falling into air", "widthM": 4, "heightM": 3, "cellSizeM": 0.1,
          "gravity": { "kind": "uniform", "ax": 0, "ay": -9.81 }, "defaultTemperatureK": 293,
          "components": [ { "tag": "ground" }, { "tag": "pile" } ],
          "ops": [
            { "op": "gas", "species": "air", "xM": 0, "yM": 0, "wM": 4, "hM": 3, "pressurePa": 101325, "temperatureK": 293 },
        """ : """
        { "id": "falling-pile", "description": "sand and water falling in vacuum", "widthM": 4, "heightM": 3, "cellSizeM": 0.1,
          "gravity": { "kind": "uniform", "ax": 0, "ay": -9.81 }, "defaultTemperatureK": 293,
          "components": [ { "tag": "ground" }, { "tag": "pile" } ],
          "ops": [
        """) + """
            { "op": "rect", "component": "ground", "material": "rock", "bond": "structure", "xM": 0, "yM": 0, "wM": 4, "hM": 0.5 },
            { "op": "rect", "component": "ground", "material": "rock", "bond": "structure", "xM": 2.0, "yM": 0.5, "wM": 0.3, "hM": 0.6 },
            { "op": "rect", "component": "pile", "material": "rock", "bond": "none", "xM": 0.5, "yM": 1.5, "wM": 1.2, "hM": 1.0 },
            { "op": "rect", "component": "pile", "material": "water", "bond": "none", "xM": 2.4, "yM": 1.8, "wM": 1.0, "hM": 0.8 }
          ] }
        """);

    /// <summary>Loose rubble and water falling in vacuum (fast) and through air (slow: the air never settles).</summary>
    [Theory, Trait("Speed", "fast")]
    [InlineData(false)]
    public void Falling_pile_matches_csharp(bool air) => FallingPile_(air);

    [Fact, Trait("Speed", "slow")]
    public void Falling_pile_in_air_matches_csharp() => FallingPile_(true);

    private void FallingPile_(bool air)
    {
        string Run(bool c, int threads)
        {
            string prev = Environment.GetEnvironmentVariable("SANDSIM_THREADS") ?? "";
            Environment.SetEnvironmentVariable("SANDSIM_THREADS", threads.ToString());
            try
            {
                using var h = new SandSimHarness(Data(c));
                Assert.True(h.TryLoadSceneSpec(FallingPile(air), out var err), err);
                var kind0 = (CellKind[])h.Sim.W.Kind.Clone();
                // In air no cell changes before step ~52; by step 64 about 300 of the 400 pile cells have moved and are
                // landing through the air (was 120 steps, settled long before the end).
                for (int k = 0; k < (air ? 64 : 60); k++) Assert.Equal(StepStatus.Ok, h.Step(0.02).Status);
                if (c) Assert.True(h.Sim.CLooseSteps > 0);
                int moved = 0;
                for (int i = 0; i < kind0.Length; i++) if (kind0[i] != h.Sim.W.Kind[i]) moved++;
                Assert.True(moved > 50, $"only {moved} cells changed: the pile did not fall");
                _log.WriteLine($"c={c} threads={threads}: {AmbientBoundaryTests.Fingerprint(h.Sim)} loose steps {h.Sim.CLooseSteps}");
                return AmbientBoundaryTests.Fingerprint(h.Sim);
            }
            finally { Environment.SetEnvironmentVariable("SANDSIM_THREADS", prev); }
        }
        string a = Run(true, 6), b = Run(false, 6), c1 = Run(true, 1);
        Assert.Equal(b, a);
        Assert.Equal(a, c1);
    }

    /// <summary>Ambient boundary under gravity (planet-city's case): a blast 2.5 m from the right edge of a hydrostatic
    /// atmosphere over rock, with ambient ghosts, levelled rows, sleeping sky; and the same slab with vacuum edges.</summary>
    [Theory, Trait("Speed", "fast")]
    [InlineData("ambient")]
    [InlineData(null)]
    public void Atmosphere_blast_matches_csharp(string? boundary)
    {
        string Run(bool c, int threads)
        {
            string prev = Environment.GetEnvironmentVariable("SANDSIM_THREADS") ?? "";
            Environment.SetEnvironmentVariable("SANDSIM_THREADS", threads.ToString());
            try
            {
                using var h = new SandSimHarness(Data(c));
                Assert.True(h.TryLoadSceneSpec(AmbientBoundaryTests.Atmosphere(boundary), out var err), err);
                Assert.True(h.TryLaunchEvent(new BlastSpec { Name = "b", CenterXM = 21, CenterYM = 5, EnergyJ = 2e5, RadiusM = 0.3, DurationS = 0.001 }, out _, out var e), e);
                for (int k = 0; k < 30; k++) Assert.Equal(StepStatus.Ok, h.Step(1e-3).Status);
                if (c) Assert.True(h.Sim.CGasTiles > 0 && h.Sim.CGasCellPasses > 0, "the C gas kernels never ran");
                string fp = AmbientBoundaryTests.Fingerprint(h.Sim);
                _log.WriteLine($"{boundary ?? "vacuum"} c={c} threads={threads}: {fp} C gas tiles {h.Sim.CGasTiles} (C# {h.Sim.CGasTilesSkipped})");
                return fp;
            }
            finally { Environment.SetEnvironmentVariable("SANDSIM_THREADS", prev); }
        }
        string a = Run(true, 6), b = Run(false, 6), a1 = Run(true, 1);
        Assert.Equal(b, a);
        Assert.Equal(a, a1);
    }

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

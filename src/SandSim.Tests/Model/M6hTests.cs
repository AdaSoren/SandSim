using System;
using System.Linq;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>M6h (jam lift): separating a jammed body from an overlap by position may not create energy.</summary>
public class M6hTests
{
    private readonly ITestOutputHelper _log;
    public M6hTests(ITestOutputHelper log) { _log = log; }

    private static SceneSpec CrateOnFloor() => SceneSpec.Parse("""
    {
      "id": "m6h-crate", "description": "M6h: a free steel crate above an aluminium floor, 1 g",
      "widthM": 4.0, "heightM": 2.0, "cellSizeM": 0.02, "originXM": 0, "originYM": 0,
      "gravity": { "kind": "uniform", "ax": 0, "ay": -9.81 },
      "exterior": "vacuum", "defaultTemperatureK": 293,
      "components": [ { "tag": "crate" }, { "tag": "floor" } ],
      "ops": [
        { "label": "crate", "component": "crate", "xM": 0.9, "yM": 0.4, "wM": 0.2, "hM": 0.2, "material": "steel", "bond": "free", "op": "rect" },
        { "label": "floor", "component": "floor", "xM": 0.0, "yM": 0.1, "wM": 4.0, "hM": 0.1, "material": "aluminium", "bond": "structure", "op": "rect" }
      ]
    }
    """);

    /// <summary>
    /// A crate at rest is pushed half a cell into the floor (as a handoff or a corner on a cell edge can leave a body),
    /// then stepped for 1 s. Before M6h the jam separation lifted it out by position and kept the energy that took
    /// (m g * half a cell = 0.31 J here, with no kinetic energy to pay for it). Now the lift is refused when the body
    /// cannot pay for it, so the crate's mechanical energy never rises, and the body stays at rest.
    /// </summary>
    [Fact]
    public void Jam_lift_does_not_create_potential_energy()
    {
        using var sim = new SandSimHarness();
        Assert.True(sim.TryLoadSceneSpec(CrateOnFloor(), out var err), err);
        var s = sim.Sim;
        // A slow nudge frees the crate; it drops 0.2 m onto the floor and settles.
        var slug = Kit.Slug(5, 0.9, 0.5, radius: 0.008, mass: 0.02, startDistance: 0.3);
        Assert.True(sim.TryLaunchEvent(slug, out int id, out string? e2), e2);
        Kit.RunEvent(sim, id, 1e-3, 0.5);
        var crate = s.Bodies.OrderByDescending(b => b.Mass).First();
        while (sim.SimTime < 3.0) sim.Step(0.01);
        Assert.Contains(crate, s.Bodies);
        float g = 9.81f;
        double Mech() => crate.KineticEnergy + crate.Mass * g * crate.Y;
        double y0 = crate.Y;
        // Sink it half a cell into the floor, at rest.
        crate.Sleeping = false; crate.QuietSteps = 0;
        crate.Vx = crate.Vy = crate.Omega = 0;
        crate.Y -= 0.5f * s.W.Cell;
        double e0 = Mech(), maxGain = double.NegativeInfinity, yMax = crate.Y;
        int refused0 = s.LiftsRefused;
        for (int k = 0; k < 100; k++)
        {
            Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status);
            Assert.Contains(crate, s.Bodies);
            maxGain = Math.Max(maxGain, Mech() - e0);
            yMax = Math.Max(yMax, crate.Y);
        }
        double v = Math.Sqrt(crate.Vx * crate.Vx + crate.Vy * crate.Vy);
        _log.WriteLine($"crate {crate.Mass:F3} kg: settled y {y0:F4}, sunk to {y0 - 0.5 * s.W.Cell:F4}, highest after {yMax:F4} m; " +
                       $"max mechanical energy gain {maxGain:E3} J (a half-cell lift is {crate.Mass * g * 0.5 * s.W.Cell:F3} J); " +
                       $"speed {v:F4} m/s, spin {crate.Omega:F4}; lifts refused {s.LiftsRefused - refused0}, jam stops {s.JamStops}, " +
                       $"pivots {s.Pivots}, held stops {s.HeldStops}, lift cuts {s.JamLiftCuts}");
        Assert.True(maxGain <= 1e-3, $"mechanical energy rose by {maxGain:E3} J");
        Assert.True(v < 0.05 && Math.Abs(crate.Omega) < 0.1, "crate did not stay at rest");
    }

    /// <summary>
    /// M6h (pinning): the calling thread is pinned to the first CPU of gasPinCpus for each gas step only, and its CPU
    /// mask is given back afterwards. Read here on Linux from /proc/thread-self/status; the Windows path (the mask
    /// SetThreadAffinityMask returns) cannot run on this machine. Elsewhere the test only checks the run.
    /// </summary>
    [Trait("Speed", "slow")]
    [Fact]
    public void Pinned_gas_step_gives_the_caller_its_cpu_mask_back()
    {
        static string? Mask()
        {
            const string f = "/proc/thread-self/status";
            if (!OperatingSystem.IsLinux() || !System.IO.File.Exists(f)) return null;
            return System.IO.File.ReadLines(f).FirstOrDefault(l => l.StartsWith("Cpus_allowed_list:"))?.Split(':')[1].Trim();
        }
        var data = SimData.LoadDefault();
        data.Config.GasPool = true;
        data.Config.GasPinCpus = Environment.ProcessorCount > 2 ? "2,0" : "0";
        using var h = Kit.Load("ship-modular", data);
        h.Sim.Workers = Math.Min(4, Environment.ProcessorCount);
        string? before = Mask();
        var slug = Kit.Slug(8000, 5.60115, 4.8, dirDeg: -90, radius: 0.01, mass: null, startDistance: 0.9);
        Assert.True(h.TryLaunchEvent(slug, out _, out string? err), err);
        for (int k = 0; k < 5; k++) Assert.Equal(StepStatus.Ok, h.Step(2e-4).Status);
        string? after = Mask();
        _log.WriteLine($"caller CPUs before {before ?? "(not Linux)"}, after {after ?? "(not Linux)"}; pinned list {data.Config.GasPinCpus}, {h.Sim.Workers} threads");
        Assert.Equal(before, after);
        if (before != null && Environment.ProcessorCount > 1) Assert.NotEqual("2", after);
    }
}

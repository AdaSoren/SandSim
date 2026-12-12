using System;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>M6e (gas leftovers): the speed changes must give the same state to the last bit as the code they replace.</summary>
public class M6eTests
{
    private readonly ITestOutputHelper _log;
    public M6eTests(ITestOutputHelper log) { _log = log; }

    /// <summary>An 8 km/s hit on the modular ship, 2 ms, 6 gas threads, with a config change applied before load.</summary>
    private static Simulation Run(Action<SimConfig> cfg)
    {
        var data = SimData.LoadDefault();
        cfg(data.Config);
        var h = Kit.Load("ship-modular", data);
        h.Sim.Workers = 6;
        var slug = Kit.Slug(8000, 5.60115, 4.8, dirDeg: -90, radius: 0.01, mass: null, startDistance: 0.9);
        Assert.True(h.TryLaunchEvent(slug, out _, out string? err), err);
        for (int k = 0; k < 10; k++) Assert.Equal(StepStatus.Ok, h.Step(2e-4).Status);
        return h.Sim;
    }

    private int Diff(Simulation a, Simulation b)
    {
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
        _log.WriteLine($"gas cells {gasCells}; cells that differ {diff}; gas cell updates {a.GasCellUpdates} / {b.GasCellUpdates}");
        Assert.True(gasCells > 1000);
        return diff;
    }

    /// <summary>Step 1: persistent gas workers (pinned, and not), with the primitive and save passes fused, against the
    /// Parallel.ForEach passes of fa9e921.</summary>
    [Trait("Speed", "slow")]
    [Theory]
    [InlineData("")]
    [InlineData("0,2,4,6,8,10")]
    public void Persistent_gas_workers_give_identical_results(string pin)
    {
        var a = Run(c => { c.GasPool = true; c.GasPinCpus = pin; });
        var b = Run(c => c.GasPool = false);
        Assert.Equal(0, Diff(a, b));
    }

    /// <summary>Step 2: faces into per-cell side slots, gathered by each cell (one face loop, no colours), against the
    /// coloured scatter; one stage (the default) and two (SSP-RK2), 6 threads and 1.</summary>
    [Trait("Speed", "slow")]
    [Theory]
    [InlineData(false, 6)]
    [InlineData(true, 6)]
    [InlineData(false, 1)]
    public void Gathered_faces_give_identical_results(bool rk2, int threads)
    {
        Simulation RunT(bool gather)
        {
            var data = SimData.LoadDefault();
            data.Config.GasGather = gather; data.Config.GasRk2 = rk2;
            var h = Kit.Load("ship-modular", data);
            h.Sim.Workers = threads;
            var slug = Kit.Slug(8000, 5.60115, 4.8, dirDeg: -90, radius: 0.01, mass: null, startDistance: 0.9);
            Assert.True(h.TryLaunchEvent(slug, out _, out string? err), err);
            for (int k = 0; k < 10; k++) Assert.Equal(StepStatus.Ok, h.Step(2e-4).Status);
            return h.Sim;
        }
        Assert.Equal(0, Diff(RunT(true), RunT(false)));
    }

    /// <summary>Step 2 under gravity (the hydrostatic terms of the faces): the C4 column with a hot base, 0.3 s.</summary>
    [Trait("Speed", "slow")]
    [Fact]
    public void Gathered_faces_give_identical_results_under_gravity()
    {
        Simulation RunG(bool gather)
        {
            var spec = SceneFiles.Find("column", new[] { Kit.ScenesDir })!;
            spec.Gravity = new GravitySpec { Kind = GravityKind.Uniform, Ay = -9.81 };
            spec.Ops.Insert(spec.Ops.Count - 1, new SceneOpSpec { Label = "lid", Component = "walls", XM = 0.2, YM = 1.6, WM = 0.6, HM = 0.04, Material = "aluminium", Bond = "structure", Op = "rect" });
            var h = new SandSimHarness();
            Assert.True(h.TryLoadSceneSpec(spec, out var err), err);
            var sim = h.Sim;
            sim.Cfg.GasGather = gather;
            for (int k = 0; k < 60; k++) Assert.Equal(StepStatus.Ok, h.Step(0.005).Status);
            return sim;
        }
        var a = RunG(true); var b = RunG(false);
        int diff = 0, gas = 0;
        for (int i = 0; i < a.W.N; i++)
        {
            if (a.Gas.Total[i] > 0) gas++;
            if (BitConverter.SingleToInt32Bits(a.Gas.Total[i]) != BitConverter.SingleToInt32Bits(b.Gas.Total[i]) ||
                BitConverter.SingleToInt32Bits(a.Gas.En[i]) != BitConverter.SingleToInt32Bits(b.Gas.En[i]) ||
                BitConverter.SingleToInt32Bits(a.Gas.Mx[i]) != BitConverter.SingleToInt32Bits(b.Gas.Mx[i]) ||
                BitConverter.SingleToInt32Bits(a.Gas.My[i]) != BitConverter.SingleToInt32Bits(b.Gas.My[i])) diff++;
        }
        _log.WriteLine($"gas cells {gas}; cells that differ {diff}; gas cell updates {a.GasCellUpdates}");
        Assert.True(gas > 100 && a.GasCellUpdates > 0);
        Assert.Equal(0, diff);
    }
}

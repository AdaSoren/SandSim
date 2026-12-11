using System;
using System.IO;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using SandSim.Tests.Harness;
using SandSim.Tests.Model;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Native;

/// <summary>Developer aid: runs a scenario with the C kernels on and off side by side and reports the first step and
/// cells where the state differs. Not part of the fast or slow sets (Trait Speed=tool).</summary>
public class NativeDiffTool
{
    private readonly ITestOutputHelper _log;
    public NativeDiffTool(ITestOutputHelper log) { _log = log; }

    public static string? FirstDiff(Simulation a, Simulation b)
    {
        string? Cmp(string name, float[] x, float[] y)
        {
            for (int i = 0; i < x.Length; i++)
                if (BitConverter.SingleToUInt32Bits(x[i]) != BitConverter.SingleToUInt32Bits(y[i]))
                    return $"{name}[{i}] ({i % a.W.W},{i / a.W.W}) C {x[i]:R} vs C# {y[i]:R}; kind {a.W.Kind[i]}/{b.W.Kind[i]} mat {a.W.Mat[i]} mass {a.W.Mass[i]:R}/{b.W.Mass[i]:R} owner {a.W.TileOwner[a.W.TileOfIndex(i)]} gas {a.Gas.Total[i]:R}";
            return null;
        }
        return Cmp("W.Mass", a.W.Mass, b.W.Mass) ?? Cmp("W.Energy", a.W.Energy, b.W.Energy) ?? Cmp("W.PeakT", a.W.PeakT, b.W.PeakT)
            ?? Cmp("Gas.Total", a.Gas.Total, b.Gas.Total) ?? Cmp("Gas.En", a.Gas.En, b.Gas.En) ?? Cmp("Gas.Mx", a.Gas.Mx, b.Gas.Mx)
            ?? (a.LostEnergy != b.LostEnergy ? $"LostEnergy {a.LostEnergy:R} vs {b.LostEnergy:R}" : null)
            ?? (a.P.Count != b.P.Count ? $"particles {a.P.Count} vs {b.P.Count}" : null);
    }

    [Theory, Trait("Speed", "tool")]
    [InlineData("accept/p3-hyper-plate.json", 0.01)]
    public void Diff(string rel, double maxT)
    {
        var sc = Scenario.Load(Path.Combine(TestPaths.RepoRoot, "scenarios", rel));
        var ha = Kit.Load(sc.Scene, NativeParityTests.Data(true));
        var hb = Kit.Load(sc.Scene, NativeParityTests.Data(false));
        foreach (var ev in sc.Events) { Assert.True(ha.TryLaunchEvent(ev, out _, out _)); Assert.True(hb.TryLaunchEvent(ev, out _, out _)); }
        double dt = sc.StepDtS ?? 1e-3;
        int steps = (int)Math.Round(Math.Min(maxT, sc.DurationS) / dt);
        for (int k = 0; k < steps; k++)
        {
            ha.Step(dt); hb.Step(dt);
            var d = FirstDiff(ha.Sim, hb.Sim);
            if (d != null) { _log.WriteLine($"step {k} t={ha.SimTime:R} thermal clock {ha.Sim.ThermalClock}: {d}"); return; }
        }
        _log.WriteLine("no difference");
    }
}

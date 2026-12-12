using System;
using System.Linq;
using SandSim.Core.Harness;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>Developer aid (Speed=tool): per-step dust, bed, mass and energy ledgers of the dust box.</summary>
public class DustDiag
{
    private readonly ITestOutputHelper _log;
    public DustDiag(ITestOutputHelper log) { _log = log; }

    private static string TR(SandSim.Core.Sim.Simulation s)
    {
        float lo = 1e9f, hi = 0, vmax = 0; int nz = 0;
        for (int i = 0; i < s.W.N; i++) if (s.Gas.Total[i] > 0) { float t = s.GasTemperature(i); lo = Math.Min(lo, t); hi = Math.Max(hi, t); float v = MathF.Sqrt(s.Gas.Mx[i] * s.Gas.Mx[i] + s.Gas.My[i] * s.Gas.My[i]) / s.Gas.Total[i]; vmax = Math.Max(vmax, v); nz++; }
        return $"{lo:F2}..{hi:F2} vmax {vmax:F3} n {nz}";
    }

    [Fact, Trait("Speed", "tool")]
    public void Diag()
    {
        foreach (double fill in new[] { 1.0, 100.0 })
        {
            bool grav = true;
            var d = SandSim.Core.Sim.SimData.LoadDefault(); d.Config.DustBedFillFraction = (float)fill;
            using var sim = DustTests.Box("diag", "air@101325@293", grav, d);
            var s = sim.Sim;
            s.AddDustRect(0.12, 0.30, 0.56, 0.18, s.Mats.IdOf("rock"), grav ? 200 : 50, 293);
            var a0 = sim.ReadAudit();
            for (int k = 0; k < 150; k++)
            {
                Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status);
                var a = sim.ReadAudit();
                if (k % 10 == 0 || k < 5)
                    _log.WriteLine($"fill {fill} k {k}: dust {DustTests.Species(s, "rock_dust"):E6} bed {s.BedDustKg():E4} rub {s.DustRubbleCells} dM {a.MassKg - a0.MassKg - (a.InjectedMassKg - a0.InjectedMassKg):E3} dE {a.EnergyJ - a0.EnergyJ - (a.InjectedEnergyJ - a0.InjectedEnergyJ):E4} lost {s.LostEnergy:E4} clipR {s.GasClipRepaid:E3} clipU {s.GasClipUnpaid:E3} T {TR(s)}");
            }
        }
    }

    [Fact, Trait("Speed", "tool")]
    public void DiagHull()
    {
      foreach (var (v, mm) in new[] { (100.0, 0.02), (300.0, 0.02), (3000.0, 0.02) })
      {
        var dd = Kit.HiFi(); 
        using var sim = Kit.Load("hull-box", dd);
        var s = sim.Sim;
        s.AuditTrace = Environment.GetEnvironmentVariable("DUST_TRACE") == "1";
        var spec = Kit.Slug(v, 0.6, 1.2, startDistance: 0.4, mass: mm, radius: 0.0075 * Math.Sqrt(mm / 0.02));
        _log.WriteLine($"== {v} m/s {mm} kg");
        var a0 = sim.ReadAudit();
        Assert.True(sim.TryLaunchEvent(spec, out int id, out string? err), err);
        for (int k = 0; k < 300; k++)
        {
            Assert.Equal(StepStatus.Ok, sim.Step(1e-3).Status);
            var a = sim.ReadAudit();
            double dm = a.MassKg - a0.MassKg - (a.InjectedMassKg - a0.InjectedMassKg);
            if (k % 20 == 0 || Math.Abs(dm) > 1e-6)
                _log.WriteLine($"k {k} t {sim.SimTime:F3}: dM {dm:E3} dust {s.SuspendedDustKg():E4} frag {s.DustFromFragmentsKg:E4} ({s.DustFragments}) bed {s.BedDustKg():E3} inj {a.InjectedMassKg - a0.InjectedMassKg:E3} bodies {s.Bodies.Count} ev {s.Events.Count(e => e.Active)}");
            for (int i = 0; i < s.W.N; i++)
                if (!float.IsFinite(s.Gas.Total[i]) || !float.IsFinite(s.Gas.En[i]) )
                {
                    _log.WriteLine($"   cell {i % s.W.W},{i / s.W.W} kind {s.W.Kind[i]} tot {s.Gas.Total[i]:E3} en {s.Gas.En[i]:E3} mx {s.Gas.Mx[i]:E3} my {s.Gas.My[i]:E3} T {s.GasTemperature(i):E3} owner {s.W.TileOwner[s.W.TileOfIndex(i)]} body {s.W.BodyAt[i]}");
                }
            if (Math.Abs(dm) > 1e-6) break;
        }
        foreach (var l in s.TraceLog.Where(l => l.Contains("NAN") || l.StartsWith("   nb") || (l.Contains("MASS") && !l.Contains("species"))).Take(14)) _log.WriteLine(l);
      }
    }
}

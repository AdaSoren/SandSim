using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>
/// <see cref="SandSimHarness.RecordFrames"/> off: no frames, backgrounds or replay snapshots, and the same simulation and
/// component health as with recording on (the frame cadence, and the health reads that update the running minimum, are kept).
/// </summary>
public class RecordFramesTests
{
    private readonly ITestOutputHelper _log;
    public RecordFramesTests(ITestOutputHelper log) => _log = log;

    private sealed record Outcome(string Fingerprint, string Health, string Audit, int Frames, int Decimations, int Events, double Time,
        bool Background, bool Replay);

    private static Outcome Run(string scene, bool record, Func<EventSpec[]> events, int steps, double dt)
    {
        // A small frame cap, so that frames are decimated (the recording rate then slows, which moves the health reads).
        var data = SimData.LoadDefault();
        data.Config.MaxFramesPerEvent = 8;
        using var sim = Kit.Load(scene, data);
        sim.RecordFrames = record;
        int last = -1;
        foreach (var e in events())
        {
            Assert.True(sim.TryLaunchEvent(e, out last, out string? err), err);
            for (int k = 0; k < steps; k++) Assert.Equal(StepStatus.Ok, sim.Step(dt).Status);
        }
        var s = sim.Sim;
        var health = new List<ComponentHealth>();
        Assert.True(sim.ReadComponentHealth(health));
        string h = string.Join(" ", health.Select(c => $"{c.ComponentId}:{BitConverter.DoubleToInt64Bits(c.Health):x}"));
        var a = sim.ReadAudit();
        string audit = $"{BitConverter.DoubleToInt64Bits(a.MassKg):x} {BitConverter.DoubleToInt64Bits(a.EnergyJ):x}";
        return new Outcome(AmbientBoundaryTests.Fingerprint(s), h, audit, s.Events.Sum(e => e.Frames.Count), s.Events.Sum(e => e.Decimations),
            s.Events.Count, sim.SimTime, s.Events.Any(e => e.Background != null), s.ReplayFrom(last) != null);
    }

    public static IEnumerable<object[]> Cases => new[] { new object[] { "slug" }, new object[] { "blast" }, new object[] { "laser" } };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Off_gives_the_same_state_and_damage_with_no_frames(string kind)
    {
        (string scene, Func<EventSpec[]> events, int steps, double dt) c = kind switch
        {
            // two slugs through the plate: contact, particles, decimated frames, a second event over the first one's damage
            "slug" => ("plate", () => new EventSpec[] { Kit.Slug(1500, 1.5, 1.0, mass: 0.05), Kit.Slug(2500, 1.5, 0.9, mass: 0.02) }, 40, 2.5e-4),
            "blast" => ("habitat", () => new EventSpec[] { new BlastSpec { Name = "b", CenterXM = 1.5, CenterYM = 1.0, EnergyJ = 50000, RadiusM = 0.15, DurationS = 0.001 } }, 20, 5e-4),
            _ => ("plate", () => new EventSpec[] { new LaserSpec { Name = "l", OriginXM = 0.3, OriginYM = 1.0, DirectionDeg = 0, PowerW = 2e6, BeamWidthM = 0.05, PulseDurationS = 0.004 } }, 30, 2.5e-4),
        };
        var on = Run(c.scene, true, c.events, c.steps, c.dt);
        var off = Run(c.scene, false, c.events, c.steps, c.dt);
        _log.WriteLine($"{kind}: on {on}");
        _log.WriteLine($"{kind}: off {off}");
        Assert.True(on.Frames > 0, "recording on keeps frames");
        if (kind == "slug") Assert.True(on.Decimations > 0, "the slug's frames are decimated");
        Assert.True(on.Background && on.Replay, "recording on keeps a background and a replay snapshot");
        Assert.Equal(0, off.Frames);
        Assert.False(off.Background, "no background with recording off");
        Assert.False(off.Replay, "no replay snapshot with recording off");
        Assert.Equal(on.Fingerprint, off.Fingerprint);
        Assert.Equal(on.Health, off.Health);
        Assert.Equal(on.Audit, off.Audit);
        Assert.Equal(on.Decimations, off.Decimations);
        Assert.Equal(on.Events, off.Events);
        Assert.Equal(on.Time, off.Time);
    }

    [Fact]
    public void The_setting_is_kept_across_scene_loads()
    {
        using var sim = Kit.Load("plate");
        sim.RecordFrames = false;
        sim.LoadScene("plate");
        Assert.False(sim.Sim.RecordFrames);
        sim.RecordFrames = true;
        Assert.True(sim.Sim.RecordFrames);
    }
}

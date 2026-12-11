using System;
using System.Text.Json.Serialization;
using System.Collections.Generic;
using System.IO;

namespace SandSim.Core.Harness;

/// <summary>
/// A named, repeatable test: scene + events + duration + what to record.
/// Saved as JSON (camelCase); see examples under scenarios/.
/// </summary>
public sealed class Scenario
{
    public string Name { get; set; } = "scenario";
    public string Description { get; set; } = "";
    /// <summary>Harness name from HarnessCatalog. Null = the catalog default (or the runner's --harness).</summary>
    public string? Harness { get; set; }
    /// <summary>Scene id to load.</summary>
    public string Scene { get; set; } = "";
    /// <summary>Total sim time to run, s.</summary>
    public double DurationS { get; set; } = 1.0;
    /// <summary>Outer step the runner asks the sim for, s. Null = the sim's SuggestedDt.</summary>
    public double? StepDtS { get; set; }
    /// <summary>How often a CSV row is written, s. Null/0 = every outer step.</summary>
    public double? SampleIntervalS { get; set; }
    /// <summary>Sim times at which PNG snapshots are written. The final time is always added.</summary>
    public List<double> SnapshotTimesS { get; set; } = new();
    /// <summary>Overlays to write at each snapshot. Empty = every supported overlay.</summary>
    public List<OverlayKind> SnapshotOverlays { get; set; } = new();
    /// <summary>Fixed colour ranges per overlay so runs are comparable, e.g. "temperature": [250, 2000].</summary>
    public Dictionary<OverlayKind, double[]> Ranges { get; set; } = new();
    /// <summary>PNG pixels per cell. Null = auto (at least 512 px on the long side, max 8).</summary>
    public int? PngScale { get; set; }
    /// <summary>Also write first/last frame PNGs of each event (for these overlays; empty = Material and Temperature).</summary>
    public bool WriteEventFrames { get; set; } = true;
    /// <summary>Relative tolerance for unexplained energy gain / mass drift.</summary>
    public double AuditRelativeTolerance { get; set; } = 1e-6;
    /// <summary>Events, launched at their AtTimeS.</summary>
    public List<EventSpec> Events { get; set; } = new();

    // ---- v2 (all optional; `run` ignores the bench fields) ----

    /// <summary>What a reviewer should see, in words (qualitative expectation).</summary>
    public string? Expect { get; set; }
    /// <summary>Bench: how aim points are drawn for each hit.</summary>
    public AimSpec? Aim { get; set; }
    /// <summary>Bench: the speed aims to report against (not pass/fail).</summary>
    public BenchTargets? Targets { get; set; }
    /// <summary>Bench: number of sequential hits on one persistent scene (0 = independent hits, each on a freshly loaded scene).</summary>
    public int Battle { get; set; }
    /// <summary>Bench: give up on one hit after this much sim time, s (reported as a timeout).</summary>
    public double MaxSimTimeS { get; set; } = 2.0;

    public static Scenario Load(string path) => SpecJson.Deserialize<Scenario>(File.ReadAllText(path));

    public void Save(string path) => File.WriteAllText(path, SpecJson.Serialize(this));

    public string ToJson() => SpecJson.Serialize(this);
}

/// <summary>Where bench hits are aimed. A rectangle in world metres; each hit draws a point from it.</summary>
public sealed class AimSpec
{
    [JsonPropertyName("xM")] public double XM { get; set; }
    [JsonPropertyName("yM")] public double YM { get; set; }
    [JsonPropertyName("wM")] public double WM { get; set; }
    [JsonPropertyName("hM")] public double HM { get; set; }
    /// <summary>Laser: the beam passes through the drawn point, starting this far back along its direction, m.</summary>
    public double StandoffM { get; set; } = 1.0;
    /// <summary>Projectiles: draw the speed uniformly from [min, max] m/s each hit (null = the template's speed).</summary>
    public double[]? SpeedRangeMs { get; set; }
}

/// <summary>Speed aims for the bench to report against. Missing a target is recorded, never a failure.</summary>
public sealed class BenchTargets
{
    public double? MedianMs { get; set; }
    public double? P95Ms { get; set; }
    public double? CeilingMs { get; set; }
    /// <summary>Battle: total wall time for all hits, ms.</summary>
    public double? BattleTotalMs { get; set; }
}

/// <summary>
/// Drives a harness through a scenario: launches events at their times and
/// splits steps so events and snapshot times are hit exactly. Shared by the
/// runner and the viewer.
/// </summary>
public sealed class ScenarioPlayer
{
    private readonly ISimHarness _sim;
    private readonly List<EventSpec> _pending;
    private readonly List<(EventSpec Spec, int Id, string? Error)> _launched = new();

    public ScenarioPlayer(ISimHarness sim, Scenario scenario, bool loadScene = true)
    {
        _sim = sim;
        Scenario = scenario;
        if (loadScene)
            SceneFiles.Load(sim, scenario.Scene);
        _pending = new List<EventSpec>(scenario.Events);
        _pending.Sort((a, b) => a.AtTimeS.CompareTo(b.AtTimeS));
        LaunchDue();
    }

    public Scenario Scenario { get; }
    public IReadOnlyList<(EventSpec Spec, int Id, string? Error)> Launched => _launched;
    public bool Finished => _sim.SimTime >= Scenario.DurationS - 1e-12;
    public double OuterDt => Scenario.StepDtS is > 0 ? Scenario.StepDtS.Value : _sim.SuggestedDt;

    /// <summary>Time of the next scheduled launch, or +inf.</summary>
    public double NextLaunchTime => _pending.Count > 0 ? _pending[0].AtTimeS : double.PositiveInfinity;

    /// <summary>
    /// Step once, by at most OuterDt and not past <paramref name="stopAt"/>, the
    /// next launch, or the scenario end. Then launch anything now due.
    /// </summary>
    public StepResult StepOnce(double stopAt = double.PositiveInfinity)
    {
        double t = _sim.SimTime;
        double target = Math.Min(Math.Min(t + OuterDt, stopAt), Math.Min(NextLaunchTime, Scenario.DurationS));
        double dt = target - t;
        StepResult r = default;
        if (dt > 1e-15)
            r = _sim.Step(dt);
        LaunchDue();
        return r;
    }

    private void LaunchDue()
    {
        while (_pending.Count > 0 && _pending[0].AtTimeS <= _sim.SimTime + 1e-12)
        {
            var spec = _pending[0];
            _pending.RemoveAt(0);
            _sim.TryLaunchEvent(spec, out int id, out string? err);
            _launched.Add((spec, id, err));
        }
    }
}

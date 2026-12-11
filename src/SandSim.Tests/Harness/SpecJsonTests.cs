using System.IO;
using System.Linq;
using SandSim.Core.Harness;
using Xunit;

namespace SandSim.Tests.Harness;

public class SpecJsonTests
{
    [Fact]
    public void ProjectileSpec_RoundTripsThroughBaseType()
    {
        EventSpec spec = new ProjectileSpec
        {
            Name = "rod", AtTimeS = 0.25, Shape = ProjectileShape.Polygon, RadiusM = 0.02, LengthM = 0.3, WidthM = 0.04,
            Vertices = { new[] { 0.1, 0.0 }, new[] { -0.05, 0.03 }, new[] { -0.05, -0.03 } },
            Material = "aluminium", DensityKgM3 = 2700, MassKg = null, ThicknessM = 0.02,
            SpeedMs = 1200, DirectionDeg = -30, OrientationDeg = 5, SpinRadS = 12,
            Start = StartMode.TimeBeforeTarget, TargetXM = 3, TargetYM = 4, TimeToTargetS = 0.002,
        };
        string json = SpecJson.Serialize(spec);
        Assert.Contains("\"type\": \"projectile\"", json);
        Assert.Contains("\"shape\": \"polygon\"", json);
        Assert.DoesNotContain("massKg", json); // null omitted

        var back = Assert.IsType<ProjectileSpec>(SpecJson.Deserialize<EventSpec>(json));
        Assert.Equal(SpecJson.Serialize<EventSpec>(back), json);
        Assert.Equal(3, back.Vertices.Count);
        Assert.Equal(StartMode.TimeBeforeTarget, back.Start);
        Assert.Equal(2700, back.DensityKgM3);
        Assert.Null(back.MassKg);
    }

    [Fact]
    public void LaserAndBlastSpecs_RoundTrip()
    {
        EventSpec laser = new LaserSpec { Name = "l", OriginXM = 1, OriginYM = 2, DirectionDeg = 90, PowerW = 2e5, BeamWidthM = 0.01, Continuous = true, WavelengthNm = 1064, AbsorptivityHint = 0.3, RangeM = 5 };
        EventSpec blast = new BlastSpec { Name = "b", CenterXM = 4, CenterYM = 5, EnergyJ = 3e6, RadiusM = 0.7, DurationS = 0.001, AtTimeS = 1 };
        foreach (var spec in new[] { laser, blast })
        {
            string json = SpecJson.Serialize(spec);
            var back = SpecJson.Deserialize<EventSpec>(json);
            Assert.Equal(spec.GetType(), back.GetType());
            Assert.Equal(json, SpecJson.Serialize(back));
        }
    }

    [Fact]
    public void Scenario_RoundTrips_WithRangesAndEvents()
    {
        var sc = new Scenario
        {
            Name = "s", Scene = "stub-hull", DurationS = 2, StepDtS = 0.1, SampleIntervalS = 0.5,
            SnapshotTimesS = { 0, 1 }, SnapshotOverlays = { OverlayKind.Temperature, OverlayKind.ComponentId },
            Ranges = { [OverlayKind.Temperature] = new[] { 250.0, 900.0 } },
            Events = { new BlastSpec { AtTimeS = 0.5 }, new LaserSpec { AtTimeS = 1 } },
        };
        string json = sc.ToJson();
        var back = SpecJson.Deserialize<Scenario>(json);
        Assert.Equal(json, back.ToJson());
        Assert.Equal(new[] { 250.0, 900.0 }, back.Ranges[OverlayKind.Temperature]);
        Assert.IsType<BlastSpec>(back.Events[0]);
        Assert.IsType<LaserSpec>(back.Events[1]);
    }

    [Fact]
    public void ExampleScenarios_InRepo_Parse()
    {
        var files = Directory.GetFiles(Path.Combine(TestPaths.RepoRoot, "scenarios"), "*.json", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        foreach (var f in files)
        {
            var sc = Scenario.Load(f);
            Assert.False(string.IsNullOrWhiteSpace(sc.Scene), f);
            Assert.True(sc.DurationS > 0, f);
            Assert.NotEmpty(sc.Events);
        }
        Assert.Contains(files.Select(Path.GetFileName), n => n!.Contains("laser"));
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;
using Xunit;

namespace SandSim.Tests.Harness;

/// <summary>
/// v2 contract checks, run against EVERY harness registered in HarnessCatalog, so a model's adapter gets them
/// once it is registered. They check the plumbing the brief (section 5) requires: official scenes load with their
/// component tags, health is reported per component in 0..1 and never rises, bodies are reported with the spec
/// mass, event frames can be read back, and no launch is refused for its speed or size.
/// They do not check physics; the brief's section 6 tests do. A member a sim does not implement must say so
/// (return false); these tests fail it until it does.
/// </summary>
public class V2ContractTests
{
    public static IEnumerable<object[]> Harnesses() => HarnessCatalog.Names.Select(n => new object[] { n });

    public static IEnumerable<object[]> HarnessesAndScenes() =>
        from n in HarnessCatalog.Names
        from id in new[] { "plate", "hull-box", "free-block", "habitat", "whipple", "monolith", "ship-fighter", "ship-modular", "ship-spaced" }
        select new object[] { n, id };

    private static ISimHarness Load(string harness, string scene)
    {
        var sim = HarnessCatalog.Create(harness);
        SceneFiles.Load(sim, scene, new[] { V2.ScenesDir });
        return sim;
    }

    [Theory]
    [MemberData(nameof(Harnesses))]
    public void Materials_include_every_required_name(string harness)
    {
        using var sim = HarnessCatalog.Create(harness);
        var missing = V2Materials.Missing(sim.Materials.Select(m => m.Name));
        Assert.True(missing.Count == 0, "missing required materials: " + string.Join(", ", missing));
    }

    [Theory]
    [MemberData(nameof(HarnessesAndScenes))]
    public void Official_scene_loads_with_components_and_untouched_health_of_one(string harness, string scene)
    {
        using var sim = HarnessCatalog.Create(harness);
        Assert.True(sim.SupportsSceneSpec, $"{harness}: implement ISimHarness.TryLoadSceneSpec (SupportsSceneSpec is false)");
        var spec = V2.Scenes.Single(s => s.Id == scene);
        Assert.True(sim.TryLoadSceneSpec(spec, out string? err), err);
        Assert.Equal(scene, sim.CurrentSceneId);
        Assert.Equal(0, sim.SimTime);
        // The base grid covers the scene's extent at the base cell size or finer.
        var g = sim.Grid;
        Assert.True(g.CellSizeM <= spec.CellSizeM + 1e-12, "view grid is coarser than the scene's base cell");
        Assert.True(g.Width * g.CellSizeM >= spec.WidthM - 1e-6 && g.Height * g.CellSizeM >= spec.HeightM - 1e-6);
        // Components: every tag in the scene, in order, with cells.
        Assert.Equal(spec.Components.Select(c => c.Tag), sim.Components.OrderBy(c => c.Id).Select(c => c.Tag));
        Assert.All(sim.Components, c => Assert.True(c.InitialCells > 0 && c.InitialMassKg > 0, $"{c.Tag}: no cells or mass"));
        var health = new List<ComponentHealth>();
        Assert.True(sim.ReadComponentHealth(health), "ReadComponentHealth returned false");
        Assert.Equal(sim.Components.Count, health.Count);
        Assert.All(health, h => Assert.True(h.Health >= 1.0 - 1e-9 && h.Health <= 1.0, $"component {h.ComponentId}: untouched health {h.Health}"));
        Assert.True(sim.ReadAudit().MassKg > 0);
        Assert.Equal(StepStatus.Ok, sim.Step(Math.Max(sim.SuggestedDt, 1e-6)).Status);
    }

    [Theory]
    [MemberData(nameof(Harnesses))]
    public void A_hit_reports_bodies_with_the_spec_mass_and_health_that_never_rises(string harness)
    {
        using var sim = Load(harness, "hull-box");
        var spec = new ProjectileSpec
        {
            Name = "slug", Material = "steel", Shape = ProjectileShape.Circle, RadiusM = 0.02, MassKg = 0.05,
            SpeedMs = 300, DirectionDeg = 0, TargetXM = 0.6, TargetYM = 1.2, StartDistanceM = 0.4,
        };
        Assert.True(sim.TryLaunchEvent(spec, out int id, out string? err), err);
        var lastHealth = new Dictionary<int, double>();
        bool sawBody = false;
        double dt = Math.Min(Math.Max(sim.SuggestedDt, 1e-6), 1e-3);
        for (int step = 0; step < 3000; step++)
        {
            Assert.Equal(StepStatus.Ok, sim.Step(dt).Status);
            var bodies = new List<BodyState>();
            if (sim.ReadBodies(bodies) && bodies.Any(b => b.Kind == BodyKind.Projectile))
            {
                sawBody = true;
                var b = bodies.First(x => x.Kind == BodyKind.Projectile);
                Assert.InRange(b.MassKg, 0.05 * 0.95, 0.05 * 1.05); // brief B1: within 5% of the spec mass until contact
            }
            var h = new List<ComponentHealth>();
            Assert.True(sim.ReadComponentHealth(h));
            foreach (var c in h)
            {
                Assert.InRange(c.Health, 0.0, 1.0);
                if (lastHealth.TryGetValue(c.ComponentId, out double prev)) Assert.True(c.Health <= prev + 1e-9, $"component {c.ComponentId} health rose {prev} -> {c.Health}");
                lastHealth[c.ComponentId] = c.Health;
            }
            if (!sim.Events.Any(e => e.Id == id && e.State is EventState.Pending or EventState.Running)) break;
        }
        Assert.True(sawBody, "ReadBodies never reported the projectile while the event was active");
        Assert.True(sim.EventFrameCount(id) >= 1, "no recorded event frames (EventFrameCount)");
        Assert.NotNull(sim.GetEventFrameAt(id, 0));
    }

    [Theory]
    [InlineData(5.0, 0.05)]
    [InlineData(300.0, 0.015)]
    [InlineData(3000.0, 0.01)]
    [InlineData(8000.0, 0.005)]
    [InlineData(15000.0, 0.0025)]
    [InlineData(20000.0, 0.0025)]
    public void No_launch_is_refused_for_its_speed_or_size(double speedMs, double radiusM)
    {
        foreach (string name in HarnessCatalog.Names)
        {
            using var sim = Load(name, "plate");
            var spec = new ProjectileSpec { Name = "p", Material = "steel", RadiusM = radiusM, SpeedMs = speedMs, TargetXM = 1.5, TargetYM = 1.0, StartDistanceM = 0.5 };
            Assert.True(sim.TryLaunchEvent(spec, out _, out string? err), $"{name}: refused {speedMs} m/s, r={radiusM}: {err}");
        }
    }

    [Theory]
    [MemberData(nameof(Harnesses))]
    public void Painted_component_ids_stick_and_zero_means_leave_alone(string harness)
    {
        using var sim = Load(harness, "plate");
        int steel = sim.Materials.First(m => m.Name == "steel").Id;
        sim.Paint(PaintOp.Material(10, 10, 0, steel, componentId: 2));
        var comp = new float[sim.Grid.CellCount];
        Assert.True(sim.ReadOverlay(OverlayKind.ComponentId, comp), "ComponentId overlay not supported");
        Assert.Equal(2, (int)comp[10 * sim.Grid.Width + 10]);
        sim.Paint(PaintOp.Material(10, 10, 0, steel));
        sim.ReadOverlay(OverlayKind.ComponentId, comp);
        Assert.Equal(2, (int)comp[10 * sim.Grid.Width + 10]);
    }

    [Theory]
    [MemberData(nameof(Harnesses))]
    public void Reported_metrics_are_finite_and_use_the_stable_keys(string harness)
    {
        using var sim = Load(harness, "free-block");
        var m = new Dictionary<string, double>();
        sim.ReadMetrics(m);
        foreach (string key in new[] { MetricKeys.MomentumX, MetricKeys.MomentumY, MetricKeys.BondsTotal, MetricKeys.PeakLiveCells })
            if (m.TryGetValue(key, out double v)) Assert.True(double.IsFinite(v), key);
    }
}

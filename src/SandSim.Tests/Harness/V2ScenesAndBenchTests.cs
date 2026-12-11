using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;
using Xunit;

namespace SandSim.Tests.Harness;

internal static class V2
{
    public static string ScenesDir => Path.Combine(TestPaths.RepoRoot, "scenes");
    public static string ScenariosDir => Path.Combine(TestPaths.RepoRoot, "scenarios");
    public static List<SceneSpec> Scenes => SceneFiles.LoadFolder(ScenesDir);
    /// <summary>The official bench and acceptance scenarios (the stub examples under scenarios/stub are not official).</summary>
    public static IEnumerable<string> ScenarioFiles => Directory.GetFiles(ScenariosDir, "*.json", SearchOption.AllDirectories)
        .Where(f => !f.Replace('\\', '/').Contains("/scenarios/stub/"));
    public static string Scenario(string name) => ScenarioFiles.Single(f => Path.GetFileNameWithoutExtension(f) == name);
    public static readonly string[] OfficialIds = { "plate", "hull-box", "free-block", "habitat", "rock-box", "whipple", "monolith", "column", "ship-fighter", "ship-modular", "ship-spaced" };
}

public class SceneSpecTests
{
    [Fact]
    public void Every_official_scene_is_found_and_valid()
    {
        var scenes = V2.Scenes;
        foreach (string id in V2.OfficialIds) Assert.Contains(scenes, s => s.Id == id);
        Assert.Equal(scenes.Count, scenes.Select(s => s.Id).Distinct().Count());
        foreach (var s in scenes)
            Assert.True(s.Validate().Count == 0, $"{s.Id}: {string.Join("; ", s.Validate())}");
    }

    [Fact]
    public void Scenes_use_only_the_required_material_names()
    {
        var allowed = new HashSet<string>(V2Materials.Required, StringComparer.Ordinal);
        foreach (var s in V2.Scenes)
        {
            foreach (var op in s.Ops)
            {
                string? name = op.Op == "gas" ? op.Species : op.Material;
                Assert.True(name != null && allowed.Contains(name), $"{s.Id}: material '{name}' is not on the required list");
            }
            Assert.Contains(s.Exterior, allowed);
        }
    }

    [Fact]
    public void Plate_rasterises_to_exactly_its_cells_and_ship_spaced_keeps_its_thin_bumper()
    {
        var plate = V2.Scenes.Single(s => s.Id == "plate");
        var r = SceneRaster.Rasterize(plate);
        Assert.Equal(150, r.Width);
        Assert.Equal(100, r.Height);
        Assert.Equal(1 * 20, r.SolidCells);
        Assert.Equal(1, r.ComponentInfos.Single().InitialCells / 20);
        var spaced = V2.Scenes.Single(s => s.Id == "ship-spaced");
        var rs = SceneRaster.Rasterize(spaced);
        Assert.Equal(0.04, rs.CellSizeM);
        // The 2 cm bumper is thinner than the 4 cm base cell: the raster still records it (at least one cell thick).
        int bumper = rs.ComponentInfos.Single(c => c.Tag == "bumper").InitialCells;
        Assert.True(bumper > 100, $"bumper cells {bumper}");
        // Coarser raster has fewer cells but the same tags.
        var coarse = SceneRaster.Rasterize(spaced, 0.16);
        Assert.True(coarse.Width < rs.Width);
        Assert.Equal(rs.ComponentInfos.Count, coarse.ComponentInfos.Count);
    }

    [Fact]
    public void Gas_fills_empty_cells_and_never_overwrites_solids()
    {
        var hab = SceneRaster.Rasterize(V2.Scenes.Single(s => s.Id == "habitat"));
        int gas = 0, solidGas = 0;
        for (int i = 0; i < hab.Material.Length; i++)
        {
            if (hab.GasSpecies[i] >= 0) { gas++; if (hab.Material[i] != 0) solidGas++; }
        }
        Assert.True(gas > 3000);
        Assert.Equal(0, solidGas);
    }

    [Fact]
    public void A_bad_scene_is_rejected_with_reasons()
    {
        var bad = SceneSpec.Parse("{\"id\":\"x\",\"widthM\":1,\"heightM\":1,\"cellSizeM\":0.02,\"components\":[],\"ops\":[{\"op\":\"rect\",\"material\":\"unobtainium\",\"component\":\"nope\",\"xM\":0,\"yM\":0,\"wM\":1,\"hM\":1}]}");
        var problems = bad.Validate();
        Assert.True(problems.Count >= 2, string.Join("; ", problems));
    }
}

public class StubV2Tests
{
    [Theory]
    [InlineData("plate")]
    [InlineData("hull-box")]
    [InlineData("habitat")]
    [InlineData("ship-fighter")]
    [InlineData("ship-modular")]
    [InlineData("ship-spaced")]
    public void Stub_loads_official_scenes_natively_with_full_health(string id)
    {
        using var sim = new StubHarness();
        Assert.True(sim.SupportsSceneSpec);
        SceneFiles.Load(sim, id, new[] { V2.ScenesDir });
        var spec = V2.Scenes.Single(s => s.Id == id);
        Assert.Equal(spec.WidthCells, sim.Grid.Width);
        Assert.Equal(spec.HeightCells, sim.Grid.Height);
        Assert.Equal(id, sim.CurrentSceneId);
        Assert.Equal(spec.Components.Count, sim.Components.Count);
        Assert.All(sim.Components, c => Assert.True(c.InitialCells > 0, c.Tag));
        var h = new List<ComponentHealth>();
        Assert.True(sim.ReadComponentHealth(h));
        Assert.Equal(sim.Components.Count, h.Count);
        Assert.All(h, x => Assert.Equal(1.0, x.Health, 6));
        var a = sim.ReadAudit();
        Assert.True(a.MassKg > 0);
        Assert.Equal(StepStatus.Ok, sim.Step(1e-3).Status);
    }

    [Fact]
    public void Stub_health_falls_after_a_hit_and_only_for_the_hit_component()
    {
        using var sim = new StubHarness();
        SceneFiles.Load(sim, "hull-box", new[] { V2.ScenesDir });
        var spec = new ProjectileSpec { Name = "s", Material = "steel", RadiusM = 0.03, SpeedMs = 500, DirectionDeg = 0, TargetXM = 0.6, TargetYM = 1.2, StartDistanceM = 0.3 };
        Assert.True(sim.TryLaunchEvent(spec, out int id, out _));
        for (int i = 0; i < 400 && sim.Events.Any(e => e.Id == id && e.State is EventState.Pending or EventState.Running); i++) sim.Step(1e-3);
        var h = new List<ComponentHealth>();
        sim.ReadComponentHealth(h);
        var tags = sim.Components.ToDictionary(c => c.Id, c => c.Tag);
        double hull = h.Single(x => tags[x.ComponentId] == "hull").Health;
        double equip = h.Single(x => tags[x.ComponentId] == "equipment").Health;
        Assert.True(hull < 1.0, $"hull {hull}");
        Assert.InRange(equip, 0.999, 1.0);
        Assert.All(h, x => Assert.InRange(x.Health, 0.0, 1.0));
    }

    [Fact]
    public void Stub_reports_an_approaching_projectile_as_a_body()
    {
        using var sim = new StubHarness();
        SceneFiles.Load(sim, "plate", new[] { V2.ScenesDir });
        var p = new ProjectileSpec { Name = "s", Material = "steel", RadiusM = 0.02, SpeedMs = 5, DirectionDeg = 0, TargetXM = 1.5, TargetYM = 1.0, StartDistanceM = 0.5 };
        Assert.True(sim.TryLaunchEvent(p, out _, out _));
        sim.Step(0.02);
        var bodies = new List<BodyState>();
        Assert.True(sim.ReadBodies(bodies));
        var b = Assert.Single(bodies);
        Assert.Equal(BodyKind.Projectile, b.Kind);
        Assert.True(b.XM > 1.0 && b.XM < 1.5, $"x {b.XM}");
        Assert.True(b.VxMs > 4.9 && b.VxMs < 5.1);
        Assert.True(b.MassKg > 0);
    }

    [Fact]
    public void Stub_scene_ids_do_not_include_removed_materials_and_has_all_required_names()
    {
        using var sim = new StubHarness();
        var names = sim.Materials.Select(m => m.Name).ToHashSet();
        Assert.Empty(V2Materials.Missing(names));
        Assert.DoesNotContain("sand", names);
    }

    [Fact]
    public void Painted_ops_can_set_components_and_keep_them_when_unspecified()
    {
        using var sim = new StubHarness();
        sim.LoadScene("stub-plate");
        int steel = sim.MaterialId("steel");
        sim.Paint(PaintOp.Material(10, 10, 0, steel, componentId: 7));
        var comp = new float[sim.Grid.CellCount];
        Assert.True(sim.ReadOverlay(OverlayKind.ComponentId, comp));
        Assert.Equal(7, (int)comp[10 * sim.Grid.Width + 10]);
        sim.Paint(PaintOp.Material(10, 10, 0, steel)); // 0 = leave the component alone
        sim.ReadOverlay(OverlayKind.ComponentId, comp);
        Assert.Equal(7, (int)comp[10 * sim.Grid.Width + 10]);
    }
}

public class ScenarioFileTests
{
    [Fact]
    public void Every_v2_scenario_loads_references_a_real_scene_and_aims_inside_it()
    {
        var scenes = V2.Scenes.ToDictionary(s => s.Id);
        var files = V2.ScenarioFiles.ToList();
        Assert.True(files.Count >= 40, "expected the full set of v2 scenarios, got " + files.Count);
        foreach (string f in files)
        {
            var sc = Scenario.Load(f);
            string where = Path.GetFileName(f);
            Assert.True(scenes.TryGetValue(sc.Scene, out var scene), $"{where}: unknown scene '{sc.Scene}'");
            Assert.NotEmpty(sc.Events);
            Assert.Equal(Path.GetFileNameWithoutExtension(f), sc.Name);
            foreach (var ev in sc.Events)
            {
                switch (ev)
                {
                    case ProjectileSpec p when sc.Aim == null:
                        Assert.InRange(p.TargetXM, 0, scene!.WidthM);
                        Assert.InRange(p.TargetYM, 0, scene.HeightM);
                        Assert.True(p.SpeedMs >= 5 && p.SpeedMs <= 20000, $"{where}: speed {p.SpeedMs}");
                        break;
                    case LaserSpec l:
                        Assert.InRange(l.OriginXM, 0, scene!.WidthM);
                        break;
                    case BlastSpec b when sc.Aim == null:
                        Assert.InRange(b.CenterXM, 0, scene!.WidthM);
                        Assert.InRange(b.CenterYM, 0, scene.HeightM);
                        break;
                }
            }
            if (sc.Aim != null)
            {
                var a = sc.Aim;
                Assert.True(a.XM >= 0 && a.XM + a.WM <= scene!.WidthM, $"{where}: aim x outside the scene");
                Assert.True(a.YM >= 0 && a.YM + a.HM <= scene.HeightM, $"{where}: aim y outside the scene");
            }
            if (sc.Aim != null) Assert.NotNull(sc.Targets);
            if (sc.Name.StartsWith("bench-")) Assert.NotNull(sc.Aim);
        }
    }

    [Fact]
    public void Bench_files_cover_every_row_of_the_speed_table()
    {
        var names = V2.ScenarioFiles.Select(Path.GetFileNameWithoutExtension).ToHashSet();
        foreach (string n in new[] { "bench-slow-plate-5ms", "bench-slow-plate-300ms", "bench-slow-fighter-5ms", "bench-slow-fighter-300ms",
                     "kinetic-1kms", "kinetic-3kms", "hyper-8kms", "hyper-15kms",
                     "bench-hyper-spaced-15kms", "laser-1s", "blast-1mj", "battle-100",
                     "p1-sweep-5ms", "p1-sweep-300ms", "p1-sweep-3kms", "p1-sweep-8kms", "p1-sweep-15kms",
                     "p4-whipple-15kms", "p4-monolith-15kms", "p4-whipple-300ms", "p4-monolith-300ms",
                     "k2-1-cryo-slug", "k2-2-cargo-slug", "k2-3-laser-cabin", "k2-4-blast-cargo", "k2-5-bump-fighter",
                     "k2-6-8kms-bay", "k2-6-15kms-bay", "k2-7a-spaced-15kms-belt", "k2-7b-spaced-15kms-nobelt", "k2-7c-spaced-15kms-miss" })
            Assert.Contains(n, names);
        var battle = Scenario.Load(V2.Scenario("battle-100"));
        Assert.Equal(100, battle.Battle);
        Assert.Equal(5000, battle.Targets!.BattleTotalMs);
        Assert.True(battle.Aim!.SpeedRangeMs![1] <= 3000);
        var hyper = Scenario.Load(V2.Scenario("bench-hyper-spaced-15kms"));
        Assert.Equal(150, hyper.Targets!.P95Ms);
    }

    [Fact]
    public void Aim_draws_are_seeded_and_place_each_event_type()
    {
        var sc = Scenario.Load(V2.Scenario("battle-100"));
        var a = new Random(5); var b = new Random(5);
        var e1 = BenchRunner.DrawEvents(sc, a, out double x1, out double y1, out double v1);
        BenchRunner.DrawEvents(sc, b, out double x2, out double y2, out double v2);
        Assert.Equal((x1, y1, v1), (x2, y2, v2));
        Assert.InRange(v1, 1000, 3000);
        Assert.Equal(x1, ((ProjectileSpec)e1[0]).TargetXM);
        Assert.NotEqual(x1, sc.Events[0] is ProjectileSpec p ? p.TargetXM : -1); // the scenario's own event is not mutated

        var laser = Scenario.Load(V2.Scenario("laser-1s"));
        var le = (LaserSpec)BenchRunner.DrawEvents(laser, new Random(1), out double lx, out double ly, out _)[0];
        Assert.Equal(lx, le.OriginXM, 6);
        Assert.Equal(ly + laser.Aim!.StandoffM, le.OriginYM, 6); // beam travels down (-90), so it starts above the aim point
        var blast = Scenario.Load(V2.Scenario("blast-1mj"));
        var be = (BlastSpec)BenchRunner.DrawEvents(blast, new Random(1), out double bx, out double by, out _)[0];
        Assert.Equal((bx, by), (be.CenterXM, be.CenterYM));
    }
}

public class BenchTests
{
    private static BenchOptions Opts(string scenarioFile, string? outDir, int runs = 4, int battle = 0, int parallel = 0, int seed = 3) => new()
    {
        Factory = () => new StubHarness(),
        Scenario = Scenario.Load(V2.Scenario(scenarioFile)),
        LoadScene = (sim, scene) => SceneFiles.Load(sim, scene, new[] { V2.ScenesDir }),
        Runs = runs, Warmup = 1, Seed = seed, Threads = 2, Battle = battle, Parallel = parallel, OutDir = outDir, ModelLabel = "stub",
    };

    [Fact]
    public void Bench_runs_on_the_stub_and_writes_csv_and_json()
    {
        string dir = Path.Combine(Path.GetTempPath(), "bench-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var s = BenchRunner.Run(Opts("kinetic-3kms", dir));
            Assert.Equal(4, s.Runs);
            Assert.Equal(0, s.Failures);
            Assert.True(s.MedianMs > 0 && s.P95Ms >= s.MedianMs && s.MaxMs >= s.P95Ms);
            Assert.True(s.ColdFirstHitMs > 0);
            Assert.True(s.HealthSupported);
            Assert.Equal(3, s.Targets.Count);
            Assert.Equal(2, s.ThreadCap);
            Assert.False(string.IsNullOrEmpty(s.Cpu));
            Assert.Equal(1 + 4, File.ReadAllLines(Path.Combine(dir, "bench.csv")).Length);
            Assert.Contains("\"medianMs\"", File.ReadAllText(Path.Combine(dir, "bench.json")));
            Assert.Contains("hull=", File.ReadAllLines(Path.Combine(dir, "bench.csv"))[1]);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Bench_aim_points_repeat_for_the_same_seed_and_differ_between_seeds()
    {
        string d1 = Path.Combine(Path.GetTempPath(), "bench-a-" + Guid.NewGuid().ToString("N"));
        string d2 = Path.Combine(Path.GetTempPath(), "bench-b-" + Guid.NewGuid().ToString("N"));
        string d3 = Path.Combine(Path.GetTempPath(), "bench-c-" + Guid.NewGuid().ToString("N"));
        try
        {
            BenchRunner.Run(Opts("hyper-8kms", d1, seed: 11));
            BenchRunner.Run(Opts("hyper-8kms", d2, seed: 11));
            BenchRunner.Run(Opts("hyper-8kms", d3, seed: 12));
            string[] Aims(string d) => File.ReadAllLines(Path.Combine(d, "bench.csv")).Skip(1).Select(l => string.Join(",", l.Split(',').Skip(7).Take(2))).ToArray();
            Assert.Equal(Aims(d1), Aims(d2));
            Assert.NotEqual(Aims(d1), Aims(d3));
        }
        finally { foreach (var d in new[] { d1, d2, d3 }) if (Directory.Exists(d)) Directory.Delete(d, true); }
    }

    [Fact]
    public void Battle_mode_runs_sequential_hits_on_one_scene_and_reports_first_and_last()
    {
        var s = BenchRunner.Run(Opts("battle-100", null, battle: 6));
        Assert.Equal("battle", s.Mode);
        Assert.Equal(6, s.Runs);
        Assert.True(s.BattleTotalMs > 0);
        Assert.NotNull(s.BattleFirstHitMs);
        Assert.NotNull(s.BattleLastHitMs);
        Assert.Contains(s.Targets, t => t.Name == "battleTotalMs");
    }

    [Fact]
    public void Parallel_mode_reports_a_batch_time_and_ratio()
    {
        var s = BenchRunner.Run(Opts("kinetic-1kms", null, runs: 3, parallel: 3));
        Assert.Equal(3, s.ParallelInstances);
        Assert.True(s.ParallelBatchMedianMs > 0);
        Assert.True(s.ParallelRatioToSingleP95 > 0);
    }

    [Fact]
    public void A_missed_target_is_recorded_and_is_not_a_failure()
    {
        var o = Opts("bench-slow-plate-300ms", null);
        o.Scenario.Targets = new BenchTargets { MedianMs = 0.000001, P95Ms = 0.000001, CeilingMs = 0.000001 };
        var s = BenchRunner.Run(o);
        Assert.All(s.Targets, t => Assert.False(t.Met));
        Assert.Equal(0, s.Failures);
    }
}

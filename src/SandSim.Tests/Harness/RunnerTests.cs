using System;
using System.IO;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;
using SandSim.Runner;
using Xunit;

namespace SandSim.Tests.Harness;

public class RunnerTests
{
    private static (int W, int H) PngSize(string path)
    {
        byte[] b = File.ReadAllBytes(path);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, b[..8]);
        int w = (b[16] << 24) | (b[17] << 16) | (b[18] << 8) | b[19];
        int h = (b[20] << 24) | (b[21] << 16) | (b[22] << 8) | b[23];
        return (w, h);
    }

    [Fact]
    public void Runner_WritesSnapshotsCsvAndSummary()
    {
        string dir = TestPaths.NewTempDir("runner");
        try
        {
            var sc = new Scenario
            {
                Name = "t", Scene = "stub-hull", DurationS = 0.01, StepDtS = 0.001, SampleIntervalS = 0.002, PngScale = 2,
                SnapshotTimesS = { 0, 0.005 },
                SnapshotOverlays = { OverlayKind.Material, OverlayKind.Temperature, OverlayKind.ChunkDebug },
                Events = { new ProjectileSpec { Name = "slug", TargetXM = 3.2, TargetYM = 4.0, StartDistanceM = 2.5, SpeedMs = 800, RadiusM = 0.05 } },
            };
            using var sim = new StubHarness();
            var summary = ScenarioRunner.Run(sim, sc, dir);

            Assert.True(summary.AuditOk);
            Assert.False(summary.StepFailed);
            Assert.Equal(0.01, summary.FinalSimTimeS, 9);
            foreach (var t in new[] { "t0s", "t0.005s", "t0.01s" })
            foreach (var o in new[] { "material", "temperature", "chunk_debug" })
                Assert.Equal((256 * 2, 160 * 2), PngSize(Path.Combine(dir, "snapshots", $"{o}_{t}.png")));
            Assert.True(File.Exists(Path.Combine(dir, "events", "event1_first_material.png")));
            Assert.True(File.Exists(Path.Combine(dir, "events", "event1_last_temperature.png")));

            var lines = File.ReadAllLines(Path.Combine(dir, "audit.csv"));
            Assert.StartsWith("t_s,mass_kg,energy_j,injected_mass_kg,injected_energy_j", lines[0]);
            Assert.Equal(6, lines.Length - 1); // t = 0, .002, ..., .01
            int flagCol = Array.IndexOf(lines[0].Split(','), "energy_gain_flag");
            Assert.All(lines.Skip(1), l => Assert.Equal("0", l.Split(',')[flagCol]));

            var events = File.ReadAllLines(Path.Combine(dir, "events.csv"));
            Assert.Contains("Settled", events[1]);
            Assert.True(File.Exists(Path.Combine(dir, "summary.json")));
            Assert.Contains("\"massKg\"", File.ReadAllText(Path.Combine(dir, "summary.json"))); // audit struct fields are written
            Assert.True(File.Exists(Path.Combine(dir, "scenario.json")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Runner_RunsEveryExampleScenarioInRepo()
    {
        foreach (var f in Directory.GetFiles(Path.Combine(TestPaths.RepoRoot, "scenarios"), "*.json"))
        {
            var sc = Scenario.Load(f);
            string dir = TestPaths.NewTempDir("example");
            try
            {
                using var sim = HarnessCatalog.Create(sc.Harness);
                var summary = ScenarioRunner.Run(sim, sc, dir);
                Assert.False(summary.StepFailed, f);
                Assert.Empty(summary.LaunchErrors);
                Assert.True(summary.AuditOk, $"{f}: audit flagged");
                Assert.Contains(summary.Files, x => x.EndsWith(".png"));
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }
    }

    [Fact]
    public void PngWriter_WritesValidHeader()
    {
        using var ms = new MemoryStream();
        PngWriter.Write(ms, new byte[3 * 2 * 4], 3, 2);
        string path = Path.Combine(TestPaths.NewTempDir("png"), "x.png");
        File.WriteAllBytes(path, ms.ToArray());
        Assert.Equal((3, 2), PngSize(path));
    }
}

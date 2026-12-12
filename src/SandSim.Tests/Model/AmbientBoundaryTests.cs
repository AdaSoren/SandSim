using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>
/// Ambient-air boundary ("boundary": "ambient" in a v2 scene): outside the grid edges is still air at the edge cells'
/// load state instead of vacuum. An atmosphere then holds at rest and sleeps, while a blast or a projectile still
/// leaves through the edge. Scenes without the field must behave exactly as before.
/// </summary>
public class AmbientBoundaryTests
{
    private readonly ITestOutputHelper _log;
    public AmbientBoundaryTests(ITestOutputHelper log) { _log = log; }

    /// <summary>A 24 x 12 m slab of planet at 0.1 m cells: 3 m of bonded rock, hydrostatic air above (one strip per
    /// cell row, 293 K), uniform gravity. <paramref name="boundary"/>: null (field absent), "exterior" or "ambient".
    /// <paramref name="rightWall"/>: a 1 m rock wall at the right edge (a solid edge to compare with).</summary>
    internal static SceneSpec Atmosphere(string? boundary, bool rightWall = false, double gravity = -9.81)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("{ \"id\": \"ambient-test\", \"description\": \"ambient boundary test\", \"widthM\": 24, \"heightM\": 12, \"cellSizeM\": 0.1,");
        sb.Append(gravity != 0 ? $" \"gravity\": {{ \"kind\": \"uniform\", \"ax\": 0, \"ay\": {gravity.ToString("R", inv)} }}," : " \"gravity\": { \"kind\": \"none\" },");
        sb.Append(" \"exterior\": \"vacuum\", \"defaultTemperatureK\": 293,");
        if (boundary != null) sb.Append($" \"boundary\": \"{boundary}\",");
        sb.Append(" \"components\": [ { \"tag\": \"ground\" } ], \"ops\": [");
        sb.Append(" { \"op\": \"rect\", \"component\": \"ground\", \"material\": \"rock\", \"bond\": \"structure\", \"xM\": 0, \"yM\": 0, \"wM\": 24, \"hM\": 3 }");
        if (rightWall) sb.Append(", { \"op\": \"rect\", \"component\": \"ground\", \"material\": \"rock\", \"bond\": \"structure\", \"xM\": 23, \"yM\": 3, \"wM\": 1, \"hM\": 9 }");
        double H = 287.05 * 293 / 9.81;
        for (int row = 0; row < 90; row++)
        {
            double y = 3 + 0.1 * row, yc = y + 0.05;
            double p = gravity != 0 ? 101325 * Math.Exp(-(yc - 3) / H) : 101325;
            sb.Append($", {{ \"op\": \"gas\", \"species\": \"air\", \"xM\": 0, \"yM\": {y.ToString("R", inv)}, \"wM\": 24, \"hM\": 0.1, \"pressurePa\": {p.ToString("R", inv)}, \"temperatureK\": 293 }}");
        }
        sb.Append(" ] }");
        return SceneSpec.Parse(sb.ToString());
    }

    private static SandSimHarness LoadSpec(SceneSpec spec)
    {
        var h = new SandSimHarness();
        Assert.True(h.TryLoadSceneSpec(spec, out var err), err);
        return h;
    }

    private static double GasMass(Simulation s) { double m = 0; for (int i = 0; i < s.W.N; i++) m += s.Gas.Total[i]; return m; }

    /// <summary>FNV-1a over the bit patterns of the gas and matter state and the audit ledgers.</summary>
    internal static string Fingerprint(Simulation s)
    {
        ulong h = 1469598103934665603UL;
        void Add(ulong v) { for (int k = 0; k < 8; k++) { h ^= (v >> (8 * k)) & 0xff; h *= 1099511628211UL; } }
        void Arr(float[] a) { foreach (float f in a) Add((ulong)BitConverter.SingleToUInt32Bits(f)); }
        Arr(s.Gas.Total); Arr(s.Gas.En); Arr(s.Gas.Mx); Arr(s.Gas.My);
        Arr(s.W.Mass); Arr(s.W.Energy);
        foreach (var b in s.Bodies) { Add((ulong)BitConverter.SingleToUInt32Bits(b.X)); Add((ulong)BitConverter.SingleToUInt32Bits(b.Y)); Add((ulong)BitConverter.SingleToUInt32Bits(b.Vx)); }
        Add((ulong)BitConverter.DoubleToInt64Bits(s.InjMass)); Add((ulong)BitConverter.DoubleToInt64Bits(s.InjEnergy));
        Add((ulong)BitConverter.DoubleToInt64Bits(s.LostEnergy)); Add((ulong)BitConverter.DoubleToInt64Bits(s.InjPx));
        return h.ToString("x16");
    }

    private static string RunVacuumBlast(string? boundary)
    {
        using var sim = LoadSpec(Atmosphere(boundary));
        Assert.True(sim.TryLaunchEvent(new BlastSpec { Name = "b", CenterXM = 21, CenterYM = 5, EnergyJ = 2e5, RadiusM = 0.3, DurationS = 0.001 }, out _, out var e), e);
        for (int k = 0; k < 30; k++) Assert.Equal(StepStatus.Ok, sim.Step(1e-3).Status);
        return Fingerprint(sim.Sim);
    }

    private static string RunHabitatBlast()
    {
        using var sim = Kit.Load("habitat");
        Assert.True(sim.TryLaunchEvent(new BlastSpec { Name = "b", CenterXM = 1.5, CenterYM = 1.0, EnergyJ = 50000, RadiusM = 0.15, DurationS = 0.001 }, out _, out var e), e);
        for (int k = 0; k < 20; k++) Assert.Equal(StepStatus.Ok, sim.Step(5e-4).Status);
        return Fingerprint(sim.Sim);
    }

    // Recorded on ad9bb6f (before the ambient boundary) with this test's fingerprint: vacuum scenes must not change.
    private const string GoldenVacuumAtmosphereBlast = "bfeb167f07479d4e";
    private const string GoldenHabitatBlast = "6acebb905ed56c7a";

    /// <summary>(c) A vacuum-edge scene (no boundary field) gives the same state, bit for bit, as before the ambient
    /// boundary was added; "boundary": "exterior" is the same as leaving it out.</summary>
    [Trait("Speed", "slow")]
    [Fact]
    public void Vacuum_scenes_are_unchanged_bit_for_bit()
    {
        string a = RunVacuumBlast(null), b = RunVacuumBlast("exterior"), c = RunHabitatBlast();
        _log.WriteLine($"vacuum atmosphere blast {a}, explicit exterior {b}, habitat blast {c}");
        Assert.Equal(a, b);
        Assert.Equal(GoldenVacuumAtmosphereBlast, a);
        Assert.Equal(GoldenHabitatBlast, c);
    }

    [Fact]
    public void Scene_field_validates_and_round_trips()
    {
        var amb = Atmosphere("ambient");
        Assert.Empty(amb.Validate());
        Assert.True(amb.AmbientBoundary);
        var back = SceneSpec.Parse(amb.ToJson());
        Assert.Equal("ambient", back.Boundary);
        Assert.True(back.AmbientBoundary);
        Assert.DoesNotContain("AmbientBoundary", amb.ToJson());
        var old = Atmosphere(null);
        Assert.Empty(old.Validate());
        Assert.Null(old.Boundary);
        Assert.DoesNotContain("\"boundary\"", old.ToJson()); // absent stays absent
        Assert.Empty(Atmosphere("exterior").Validate());
        var bad = Atmosphere("periodic");
        Assert.Contains(bad.Validate(), e => e.Contains("boundary"));
        Assert.True(new SandSimHarness().SupportsAmbientBoundary);
    }

    /// <summary>(a) A hydrostatic atmosphere with ambient edges holds at rest: no mass leaves, nothing moves, the gas
    /// tiles go to sleep, and the audit is clean. The same scene with vacuum edges loses a large part of its air.</summary>
    [Trait("Speed", "slow")]
    [Fact]
    public void Ambient_atmosphere_holds_at_rest_and_sleeps()
    {
        using var sim = LoadSpec(Atmosphere("ambient"));
        var s = sim.Sim;
        Assert.True(s.AmbientBoundary);
        _log.WriteLine($"ghost faces: gas {s.AmbientGasFaces}, wall {s.AmbientWallFaces}, vacuum {s.AmbientVacuumFaces}");
        Assert.Equal(2 * 90 + 240, s.AmbientGasFaces); // sides above the ground and the top
        Assert.Equal(2 * 30 + 240, s.AmbientWallFaces); // sides through the rock and the bottom
        var a0 = sim.ReadAudit();
        double m0 = GasMass(s);
        var solid0 = (float[])s.W.Mass.Clone();
        int maxActive = 0;
        for (int k = 0; k < 50; k++)
        {
            Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status);
            maxActive = Math.Max(maxActive, s.ActiveGasTileCount);
        }
        double m1 = GasMass(s), vMax = 0;
        for (int i = 0; i < s.W.N; i++)
            if (s.Gas.Total[i] > 0) vMax = Math.Max(vMax, Math.Sqrt(s.Gas.Mx[i] * s.Gas.Mx[i] + s.Gas.My[i] * s.Gas.My[i]) / s.Gas.Total[i]);
        int moved = 0;
        for (int i = 0; i < s.W.N; i++) if (s.W.Mass[i] != solid0[i]) moved++;
        _log.WriteLine($"ambient: gas {m0:F3} -> {m1:F3} kg ({(m1 / m0 - 1):E2}), max speed {vMax:E2} m/s, active gas tiles max {maxActive} end {s.ActiveGasTileCount}, matter cells changed {moved}, injected mass {s.InjMass:E3} kg");
        Assert.True(Math.Abs(m1 / m0 - 1) < 1e-5, "ambient atmosphere lost or gained air");
        Assert.True(vMax < 0.01, $"air moving at {vMax} m/s");
        Assert.Equal(0, s.ActiveGasTileCount);
        Assert.Equal(0, moved);
        // The rock cut by the side and bottom edges does not radiate to space through the ambient edge (it did at
        // first: the edge columns cooled and drove a convection cell in the air beside them).
        var temp = new float[s.W.N];
        Assert.True(sim.ReadOverlay(OverlayKind.Temperature, temp));
        float tMin = float.MaxValue;
        for (int i = 0; i < s.W.N; i++) if (s.W.Mass[i] > 0) tMin = Math.Min(tMin, temp[i]);
        _log.WriteLine($"coldest matter cell {tMin:F4} K");
        Assert.True(tMin > 292.9998f, $"matter cooled to {tMin} K");
        Kit.AssertAuditClean(sim, a0, _log);

        using var vac = LoadSpec(Atmosphere(null));
        double v0 = GasMass(vac.Sim);
        for (int k = 0; k < 50; k++) Assert.Equal(StepStatus.Ok, vac.Step(0.01).Status);
        double v1 = GasMass(vac.Sim);
        _log.WriteLine($"vacuum edges: gas {v0:F3} -> {v1:F3} kg ({v1 / v0:P1} left)");
        Assert.True(v1 < 0.8 * v0, "the vacuum-edge atmosphere should drain");
    }

    /// <summary>Zero gravity: a uniform air slab with ambient edges also holds (the exterior sink is off).</summary>
    [Fact]
    public void Ambient_air_holds_in_zero_g()
    {
        using var sim = LoadSpec(Atmosphere("ambient", gravity: 0));
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        double m0 = GasMass(s);
        for (int k = 0; k < 20; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status);
        double m1 = GasMass(s);
        _log.WriteLine($"zero g: gas {m0:F3} -> {m1:F3} kg, sink cells {s.GasSinkCells}, active tiles {s.ActiveGasTileCount}");
        Assert.Equal(0, s.GasSinkCells);
        Assert.True(Math.Abs(m1 / m0 - 1) < 1e-5);
        Kit.AssertAuditClean(sim, a0, _log);
    }

    /// <summary>RMS of (p - p0) / p0 over the gas cells of a rectangle (world metres).</summary>
    private static double Disturbance(Simulation s, float[] p0, double x0, double y0, double x1, double y1)
    {
        double sum = 0; int n = 0;
        for (int y = 0; y < s.W.H; y++)
            for (int x = 0; x < s.W.W; x++)
            {
                var (wx, wy) = s.W.Centre(x, y);
                if (wx < x0 || wx > x1 || wy < y0 || wy > y1) continue;
                int i = s.W.Idx(x, y);
                if (p0[i] <= 0) continue;
                double d = (s.GasPressure(i) - p0[i]) / p0[i];
                sum += d * d; n++;
            }
        return n > 0 ? Math.Sqrt(sum / n) : 0;
    }

    private static float[] Pressures(Simulation s)
    {
        var p = new float[s.W.N];
        for (int i = 0; i < s.W.N; i++) p[i] = s.Gas.Total[i] > 0 ? s.GasPressure(i) : 0;
        return p;
    }

    /// <summary>(b) A blast 2.5 m from the right edge (centre x 20.5 m, y 6 m). A probe strip at x 14.5-15.5 m sees the
    /// direct wave (about 10-25 ms) and then whatever comes back from the right (from about 28 ms). With ambient edges
    /// the wave leaves the grid, so little comes back; with a solid rock wall in the same place (x 23-24 m) it is
    /// reflected. The edge region then relaxes to the ambient pressure, and the audit stays clean (mass and energy
    /// crossing the edge are booked as boundary exchange).</summary>
    [Trait("Speed", "slow")]
    [Fact]
    public void Blast_near_an_ambient_edge_leaves_instead_of_reflecting()
    {
        (double direct, double back, double late) Run(bool wall, bool audit)
        {
            using var sim = LoadSpec(Atmosphere("ambient", rightWall: wall));
            var s = sim.Sim;
            var p0 = Pressures(s);
            var a0 = sim.ReadAudit();
            double m0 = GasMass(s);
            double edge = wall ? 23 : 24;
            Assert.True(sim.TryLaunchEvent(new BlastSpec { Name = "b", CenterXM = edge - 2.5, CenterYM = 6, EnergyJ = 2e5, RadiusM = 0.3, DurationS = 0.001 }, out _, out var e), e);
            double direct = 0, back = 0, px = edge - 8.5;
            while (sim.SimTime < 0.045 - 1e-9)
            {
                Assert.Equal(StepStatus.Ok, sim.Step(5e-4).Status);
                double d = Disturbance(s, p0, px - 0.5, 4.5, px + 0.5, 7.5);
                if (sim.SimTime > 0.010 && sim.SimTime < 0.025) direct = Math.Max(direct, d);
                if (sim.SimTime > 0.029) back = Math.Max(back, d);
            }
            while (sim.SimTime < 0.3 - 1e-9) Assert.Equal(StepStatus.Ok, sim.Step(5e-3).Status);
            double late = Disturbance(s, p0, edge - 4, 3, edge, 12);
            _log.WriteLine($"{(wall ? "solid wall " : "ambient edge")}: probe RMS dp/p direct {direct:E3}, coming back {back:E3}; " +
                           $"at 0.3 s near the edge {late:E3}; boundary exchange {-s.InjMass:E3} kg (gas {GasMass(s) - m0:E3} kg)");
            if (audit) Kit.AssertAuditClean(sim, a0, _log);
            return (direct, back, late);
        }
        var amb = Run(false, true);
        var wal = Run(true, false);
        Assert.True(amb.back < 0.5 * wal.back, $"ambient edge sent back {amb.back:E3} vs wall {wal.back:E3}");
        Assert.True(amb.late < 0.01, $"edge region still disturbed: {amb.late:E3}");
    }

    /// <summary>A blast in a sky that has gone to sleep: nothing moves ahead of the blast wave. At 2.5 ms the wave (any
    /// change over 10 Pa) has reached 3.6 m, the same as with the sky kept awake. Before the fix (a coarse time-step
    /// tile next to sleeping gas puts its whole interval's flux into the sleeping cells at once) kPa noise ran ahead
    /// of it as fast as the tiles woke, to 8.7 m.</summary>
    [Fact]
    public void Blast_into_a_sleeping_sky_has_no_precursor()
    {
        using var sim = LoadSpec(Atmosphere("ambient"));
        var s = sim.Sim;
        for (int k = 0; k < 20; k++) Assert.Equal(StepStatus.Ok, sim.Step(0.01).Status);
        Assert.Equal(0, s.ActiveGasTileCount);
        var p0 = Pressures(s);
        Assert.True(sim.TryLaunchEvent(new BlastSpec { Name = "b", CenterXM = 12, CenterYM = 6, EnergyJ = 2e5, RadiusM = 0.3, DurationS = 0.001 }, out _, out var e), e);
        double reach = 0;
        for (int k = 0; k < 25; k++)
        {
            Assert.Equal(StepStatus.Ok, sim.Step(1e-4).Status);
            reach = 0;
            for (int i = 0; i < s.W.N; i++)
            {
                if (p0[i] <= 0 || s.Gas.Total[i] <= 0 || Math.Abs(s.GasPressure(i) - p0[i]) <= 10) continue;
                var (x, y) = s.W.Centre(i % s.W.W, i / s.W.W);
                reach = Math.Max(reach, Math.Sqrt((x - 12) * (x - 12) + (y - 6) * (y - 6)));
            }
        }
        _log.WriteLine($"at 2.5 ms the disturbance reaches {reach:F2} m; {s.ActiveGasTileCount} tiles awake");
        Assert.InRange(reach, 3.0, 4.2);
    }

    /// <summary>The gathered face path (GasGather, off by default) gives the same state, bit for bit, as the scatter at
    /// ambient edges too (M6e keeps the two in step).</summary>
    [Fact]
    public void Ambient_edges_gather_matches_scatter()
    {
        string Run(bool gather)
        {
            var data = SimData.LoadDefault();
            data.Config.GasGather = gather;
            using var sim = new SandSimHarness(data);
            Assert.True(sim.TryLoadSceneSpec(Atmosphere("ambient"), out var err), err);
            Assert.True(sim.TryLaunchEvent(new BlastSpec { Name = "b", CenterXM = 22, CenterYM = 10.5, EnergyJ = 1e5, RadiusM = 0.3, DurationS = 0.001 }, out _, out var e), e);
            for (int k = 0; k < 15; k++) Assert.Equal(StepStatus.Ok, sim.Step(1e-3).Status);
            return Fingerprint(sim.Sim);
        }
        string a = Run(false), b = Run(true);
        _log.WriteLine($"scatter {a}, gather {b}");
        Assert.Equal(a, b);
    }

    /// <summary>(b) A slug fired at the right edge through ambient air leaves the grid (booked as outflow) instead of
    /// stopping or bouncing at the edge.</summary>
    [Fact]
    public void Projectile_leaves_through_an_ambient_edge()
    {
        using var sim = LoadSpec(Atmosphere("ambient"));
        var s = sim.Sim;
        var slug = Kit.Slug(300, 23.5, 6, radius: 0.05, mass: 0.5, startDistance: 1.0);
        Assert.True(sim.TryLaunchEvent(slug, out int id, out var e), e);
        for (int k = 0; k < 40; k++) Assert.Equal(StepStatus.Ok, sim.Step(1e-3).Status);
        double inside = 0;
        foreach (var b in s.Bodies) inside += b.Mass;
        _log.WriteLine($"slug: out through the right edge {s.OutflowRightMass:F4} kg, bodies left in the grid {s.Bodies.Count} ({inside:F4} kg)");
        Assert.True(s.OutflowRightMass > 0.45, "the slug did not leave through the edge");
        Assert.Empty(s.Bodies.Where(b => b.X > 23 && b.Vx < 0)); // nothing bounced back
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>Milestone 3: strength and bodies (brief §6 B4–B9, E1–E4, P1 at 5 and 300 m/s, P2).</summary>
public class M3Tests
{
    private readonly ITestOutputHelper _log;
    public M3Tests(ITestOutputHelper log) { _log = log; }

    private static Scenario Sc(string file) => Scenario.Load(System.IO.Path.Combine(Kit.AcceptDir, file));

    /// <summary>Runs an official scenario's single projectile on its scene for its duration (event to the end, then on).</summary>
    private (SandSimHarness Sim, int Id, AuditTotals A0) RunScenario(string file, double? duration = null)
    {
        var sc = Sc(file);
        var sim = Kit.Load(sc.Scene);
        var a0 = sim.ReadAudit();
        Assert.True(sim.TryLaunchEvent(sc.Events[0], out int id, out string? err), err);
        double dt = sc.StepDtS is double sd && sd > 0 ? sd : 1e-3;
        double t = duration ?? (sc.DurationS > 0 ? sc.DurationS : 0.5);
        // Until the event has settled (plus two steps), or the scenario duration: the free block then drifts off the
        // 2 m grid within a few tenths of a second, so it is measured while it is still in the scene.
        int after = -1;
        while (sim.SimTime < t - 1e-12 && after != 0)
        {
            var r = sim.Step(Math.Min(dt, t - sim.SimTime));
            Assert.True(r.Status == StepStatus.Ok, "step failed: " + sim.Sim.LastError);
            if (after > 0) after--;
            else if (after < 0 && sim.Events.First(e => e.Id == id).State is not (EventState.Pending or EventState.Running)) after = 2;
        }
        return (sim, id, a0);
    }

    private static Body Block(Simulation s) => s.Bodies.OrderByDescending(b => b.Mass).First();

    private void MomentumCase(string file, bool expectThrough)
    {
        var (sim, id, a0) = RunScenario(file);
        using var _ = sim;
        var s = sim.Sim;
        var p = (ProjectileSpec)Sc(file).Events[0];
        var m = Kit.Metrics(sim);
        double pIn = m[MetricKeys.InjectedMomentumX];          // launch (+ m v) minus anything that left the grid
        double px = m[MetricKeys.MomentumX], py = m[MetricKeys.MomentumY];
        double launch = s.LaunchedMomentumX;
        var block = Block(s);
        double pBlock = block.Mass * block.Vx;
        double pOther = launch - pBlock;                          // everything that is not the block, incl. outflow
        double mSlug = s.LaunchedMass;
        double mBlock0 = 0.2 * 0.2 * s.Depth * s.Mats[s.Mats.IdOf("steel")].Density;
        double vMin = (launch - pOther) / (mBlock0 + mSlug);
        double err = Math.Abs(px - pIn) / Math.Abs(launch);
        _log.WriteLine($"{file}: launched p {launch:F4} kg m/s; content px {px:F4} py {py:E2}, injected (net of outflow) {pIn:F4}, " +
                       $"anchor {m["anchor_momentum_x_kgms"]:E2}; error {err:P3}; block mass {block.Mass:F4} kg v ({block.Vx:F4},{block.Vy:E2}) m/s " +
                       $"spin {block.Omega:E3}; momentum not in block {pOther:F4}; bodies {s.Bodies.Count}; " +
                       $"m v/(M+m) = {launch / (mBlock0 + mSlug):F4} m/s; event {sim.Events.First(e => e.Id == id).State}");
        Assert.True(err < 0.01, $"momentum error {err:P3}");
        Assert.True(Math.Abs(py) < 0.01 * Math.Abs(launch), $"spurious y momentum {py:E3}");
        Assert.True(block.Vx > 0, "block did not move");
        Assert.True(block.Vx >= vMin * 0.99, $"block speed {block.Vx:F4} below (m v - ejecta) / (M + m) = {vMin:F4}");
        if (expectThrough)
        {
            // The scenario aims for through-and-out but says to report an embedding instead (a 10 cm steel rod into 20 cm
            // of steel at 3 km/s penetrates about one rod length). Either way the block must be slower than the
            // fully embedded m v / (M + m) when anything leaves, and no faster than it otherwise.
            bool through = pOther > 0.05 * launch;
            _log.WriteLine($"outcome: {(through ? "through-and-out" : "embedded (rod stopped in the block; debris carries " + (pOther / launch).ToString("P1") + " of the momentum)")}");
            Assert.True(block.Vx <= launch / (mBlock0 + mSlug) * (1 + 1e-6), "block faster than the fully embedded case");
        }
        Kit.AssertAuditClean(sim, a0, _log);
    }

    [Fact] public void B4_slug_embeds_or_passes_and_momentum_is_conserved_1000ms() => MomentumCase("b4-momentum-1000ms.json", false);
    [Fact] public void B4_rod_goes_through_and_momentum_is_conserved_3kms() => MomentumCase("b4-momentum-through-3kms.json", true);
    [Fact] public void B4_heavy_slow_striker_moves_the_block_5ms() => MomentumCase("b4-momentum-5ms-heavy.json", false);

    [Fact]
    public void B5_bounce_conserves_momentum_and_loses_energy()
    {
        string file = "b5-bounce-10ms.json";
        var (sim, id, a0) = RunScenario(file);
        using var _ = sim;
        var s = sim.Sim;
        var m = Kit.Metrics(sim);
        double launch = s.LaunchedMomentumX, mSlug = s.LaunchedMass, v0 = 10;
        double px = m[MetricKeys.MomentumX], pIn = m[MetricKeys.InjectedMomentumX];
        double err = Math.Abs(px - pIn) / launch;
        double keBefore = 0.5 * mSlug * v0 * v0;
        double keAfter = s.Bodies.Sum(b => b.KineticEnergy);
        var block = Block(s);
        var ball = s.Bodies.Where(b => b != block).OrderByDescending(b => b.Mass).FirstOrDefault();
        double vBall = ball?.Vx ?? double.NaN;
        double e = ball != null ? (block.Vx - vBall) / v0 : double.NaN;
        double eData = Math.Sqrt(s.Mats[s.Mats.IdOf("steel")].Restitution * s.Mats[s.Mats.IdOf("steel")].Restitution);
        _log.WriteLine($"{file}: momentum error {err:P3}; KE before {keBefore:F4} J, after {keAfter:F4} J; ball v {vBall:F4}, block v {block.Vx:F4} m/s; " +
                       $"restitution measured {e:F3}, data {eData:F3}; bodies {s.Bodies.Count}");
        Assert.True(err < 0.01, $"momentum error {err:P3}");
        Assert.True(keAfter < keBefore, "kinetic energy rose");
        Assert.NotNull(ball);
        Assert.True(Math.Abs(e - eData) < 0.15, $"restitution {e:F3} vs data {eData:F3}");
        Kit.AssertAuditClean(sim, a0, _log);
    }

    [Fact]
    public void B6_off_centre_hit_spins_the_block_and_conserves_angular_momentum()
    {
        string file = "b6-offcentre-1000ms.json";
        var (sim, id, a0) = RunScenario(file);
        using var _ = sim;
        var s = sim.Sim;
        var m = Kit.Metrics(sim);
        // Angular momentum about the origin: content vs injected (launch minus outflow). The same about the block's
        // centre of mass follows from L_cm = L_o - r_cm x P, and P is conserved (B4).
        double l = m[MetricKeys.AngularMomentum], lIn = m["injected_angular_momentum_kgm2s"];
        var block = Block(s);
        double lLaunchCm = s.LaunchedMomentumX * -(1.07 - 1.0); // L about the block centre (y = 1.0) of the incoming slug: (r x p)_z = -dy px
        double err = Math.Abs(l - lIn) / Math.Abs(lLaunchCm);
        double lBlockSpin = block.Inertia * block.Omega;
        _log.WriteLine($"{file}: L content {l:E4}, injected {lIn:E4}, error {err:P3} of the slug's L about the block centre ({lLaunchCm:E4}); " +
                       $"block spin {block.Omega:F4} rad/s, spin L {lBlockSpin:E4}; bodies {s.Bodies.Count}");
        Assert.True(Math.Abs(block.Omega) > 1e-3, "block does not spin");
        Assert.True(Math.Sign(block.Omega) == Math.Sign(lLaunchCm), "spin has the wrong sense");
        Assert.True(err < 0.03, $"angular momentum error {err:P3}");
        Kit.AssertAuditClean(sim, a0, _log);
    }

    // ------------------------------------------------------------------ B7 bonding consistency

    [Fact]
    public void B7_painted_plate_bonds_and_breaks_like_the_loaded_one()
    {
        var spec = SceneFiles.Find("plate", new[] { Kit.ScenesDir })!;
        using var loaded = Kit.Load("plate");
        var empty = SceneFiles.Find("plate", new[] { Kit.ScenesDir })!;
        empty.Ops.Clear();
        using var painted = new SandSimHarness();
        Assert.True(painted.TryLoadSceneSpec(empty, out var err), err);
        var L = loaded.Sim; var P = painted.Sim;
        int al = P.Mats.IdOf("aluminium");
        int n = 0;
        for (int i = 0; i < L.W.N; i++)
            if (L.W.Kind[i] != CellKind.Empty) { n += painted.Paint(PaintOp.Material(i % L.W.W, i / L.W.W, 0, al, L.W.Comp[i])); }
        double bl = Kit.Metrics(loaded)[MetricKeys.BondsTotal], bp = Kit.Metrics(painted)[MetricKeys.BondsTotal];
        double hl = 0, hp = 0;
        foreach (var (h, sim) in new[] { (0, loaded), (1, painted) })
        {
            var slug = Kit.Slug(1000, 1.5, 1.0, radius: 0.01, mass: null, startDistance: 0.3);
            Assert.True(sim.TryLaunchEvent(slug, out int id, out string? e2), e2);
            Kit.RunEvent(sim, id, 1e-4, 0.05);
            double hh = Kit.Health(sim)[1].Health;
            if (h == 0) hl = hh; else hp = hh;
        }
        _log.WriteLine($"painted {n} cells; bonds_total loaded {bl}, painted {bp}; plate health after the same 1 km/s slug: loaded {hl:F4}, painted {hp:F4}");
        Assert.Equal(bl, bp);
        Assert.True(hl < 1, "the slug did no damage");
        Assert.True(Math.Abs(hl - hp) <= 0.02 * hl, $"health {hl:F4} vs {hp:F4}");
    }

    // ------------------------------------------------------------------ B8 / B9 refinement

    private sealed record RefineResult(double FinestM, int PeakLive, int PeakTiles, int TilesWithMatter, int LiveAtEnd, string State,
        bool CompsKept, string CompNote);

    private RefineResult RunRefine(SandSimHarness sim, ProjectileSpec spec, double dt, double maxT)
    {
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        var compMass0 = new Dictionary<int, double>();
        var comp0 = new short[s.W.N];
        int tilesWithMatter = 0;
        var tm = new HashSet<int>();
        for (int i = 0; i < s.W.N; i++)
        {
            comp0[i] = s.W.Comp[i];
            if (s.W.Kind[i] == CellKind.Empty) continue;
            compMass0[s.W.Comp[i]] = compMass0.GetValueOrDefault(s.W.Comp[i]) + s.W.Mass[i];
            tm.Add(s.W.TileOfIndex(i));
        }
        foreach (var b in s.Bodies) for (int k = 0; k < b.Count; k++) compMass0[b.Comp[k]] = compMass0.GetValueOrDefault(b.Comp[k]) + b.M[k];
        tilesWithMatter = tm.Count;
        Assert.True(sim.TryLaunchEvent(spec, out int id, out string? err), err);
        double finest = s.W.Cell; int peakLive = 0, peakTiles = 0;
        Kit.RunEvent(sim, id, dt, maxT, () =>
        {
            var m = Kit.Metrics(sim);
            finest = Math.Min(finest, m["finest_cell_m"]);
            peakLive = Math.Max(peakLive, (int)m[MetricKeys.PeakLiveCells]);
            foreach (var ev in s.Events) peakTiles = Math.Max(peakTiles, ev.PeakTiles);
        });
        // until every event has settled (debris of the hit can raise small follow-on events), then a few more steps
        for (int k = 0, quiet = 0; k < 400 && quiet < 5; k++) { sim.Step(dt); quiet = s.Events.Any(e => e.Active) ? 0 : quiet + 1; }
        int liveEnd = (int)Kit.Metrics(sim)[MetricKeys.LiveCells];
        // Component ids: every component's matter can only shrink (debris keeps its id); no new ids appear.
        var compMass1 = new Dictionary<int, double>();
        for (int i = 0; i < s.W.N; i++) if (s.W.Kind[i] != CellKind.Empty) compMass1[s.W.Comp[i]] = compMass1.GetValueOrDefault(s.W.Comp[i]) + s.W.Mass[i];
        foreach (var b in s.Bodies) for (int k = 0; k < b.Count; k++) compMass1[b.Comp[k]] = compMass1.GetValueOrDefault(b.Comp[k]) + b.M[k];
        bool kept = compMass1.Keys.All(k => k == 0 || compMass0.ContainsKey(k)) && compMass0.Keys.Where(k => k > 0).All(k => compMass1.GetValueOrDefault(k) <= compMass0[k] * (1 + 1e-6)); // float trial: was 1 + 1e-9 (float cell masses round to ~1e-7)
        string note = string.Join(", ", compMass0.Keys.OrderBy(k => k).Select(k => $"comp {k}: {compMass0[k]:F4} -> {compMass1.GetValueOrDefault(k):F4} kg (ratio {compMass1.GetValueOrDefault(k) / compMass0[k]:F9})"));
        Kit.AssertAuditClean(sim, a0, _log);
        return new RefineResult(finest, peakLive, peakTiles, tilesWithMatter, liveEnd, sim.Events.First(e => e.Id == id).State.ToString(), kept, note);
    }

    [Fact]
    public void B8_sub_cell_projectile_is_launched_refined_and_coarsened()
    {
        using var sim = Kit.Load("plate");
        var spec = (ProjectileSpec)Sc("b8-subcell-1500ms.json").Events[0];
        var r = RunRefine(sim, spec, 1e-4, 0.05);
        _log.WriteLine($"b8: 5 mm slug at 1.5 km/s on the 2 cm plate: finest cell {r.FinestM * 1000:F2} mm, peak live cells {r.PeakLive}, " +
                       $"live after handoff {r.LiveAtEnd}, event {r.State}; {r.CompNote}");
        Assert.True(r.FinestM <= 0.0025 + 1e-12, "slug not resolved by refinement");
        Assert.Equal(0, r.LiveAtEnd);
        Assert.True(r.CompsKept, r.CompNote);
    }

    [Fact]
    public void B9_refine_and_coarsen_on_the_plate()
    {
        using var sim = Kit.Load("plate");
        var spec = (ProjectileSpec)Sc("b9-refine-plate-15kms.json").Events[0];
        var r = RunRefine(sim, spec, 5e-5, 0.05);
        _log.WriteLine($"b9 plate: finest cell {r.FinestM * 1000:F2} mm (base 20 mm), peak live cells {r.PeakLive}, peak event tiles {r.PeakTiles} " +
                       $"of {r.TilesWithMatter} tiles with matter, live after handoff {r.LiveAtEnd}, event {r.State}; {r.CompNote}");
        Assert.True(r.FinestM <= 0.0025 + 1e-12, "projectile (5 mm) not resolved");
        Assert.Equal(0, r.LiveAtEnd);
        Assert.True(r.CompsKept, r.CompNote);
    }

    [Trait("Speed", "slow")]
    [Fact]
    public void B9_refine_and_coarsen_on_the_spaced_hull()
    {
        using var sim = Kit.Load("ship-spaced");
        // The bench aim on the dorsal bumper (2 cm thick on a 4 cm grid), from above.
        var spec = Kit.Slug(15000, 10.0, 7.62, dirDeg: -90, radius: 0.01, mass: null, startDistance: 0.7);
        var r = RunRefine(sim, spec, 2e-5, 0.05);
        _log.WriteLine($"b9 spaced hull: finest cell {r.FinestM * 1000:F2} mm (base 40 mm, bumper 20 mm, slug 20 mm), peak live cells {r.PeakLive}, " +
                       $"peak event tiles {r.PeakTiles} of {r.TilesWithMatter} tiles with matter, live after handoff {r.LiveAtEnd}, event {r.State}; {r.CompNote}");
        Assert.True(r.FinestM <= 0.01 + 1e-12, "bumper / projectile not resolved (need <= 10 mm)");
        Assert.Equal(0, r.LiveAtEnd);
        Assert.True(r.CompsKept, r.CompNote);
        Assert.True(r.PeakTiles < 0.1 * r.TilesWithMatter, "the event refined too much of the ship");
    }

    // ------------------------------------------------------------------ E1 thickness, P1, P2

    private static SceneSpec PlateVariant(string material, double thickness)
    {
        var spec = SceneFiles.Find("plate", new[] { Kit.ScenesDir })!;
        spec.Ops[0].Material = material; spec.Ops[0].WM = thickness;
        return spec;
    }

    /// <summary>Fire a steel slug from the left at the plate (front face x = 1.5 m); report the condensed mass that
    /// ended up beyond the back face (more than one cell behind it) and the plate's health.</summary>
    private (double Behind, double Health, double Lost) Shoot(SceneSpec spec, double speed, double radius, double? mass, string tag)
    {
        using var sim = new SandSimHarness();
        Assert.True(sim.TryLoadSceneSpec(spec, out var err), err);
        var s = sim.Sim;
        double back = 1.5 + spec.Ops[0].WM;
        double plateMass0 = Enumerable.Range(0, s.W.N).Where(i => s.W.Comp[i] == 1).Sum(i => s.W.Mass[i]);
        var slug = Kit.Slug(speed, 1.5, 1.0, radius: radius, mass: mass, startDistance: 0.3);
        Assert.True(sim.TryLaunchEvent(slug, out int id, out string? e2), e2);
        // Largest condensed mass seen beyond the back face (more than one cell behind it) at any step, plus what left
        // the grid on that side (fast debris leaves the 3 m grid within the run).
        double behind = 0;
        double Behind()
        {
            double m = 0;
            for (int i = 0; i < s.W.N; i++)
                if (s.W.Kind[i] != CellKind.Empty && s.W.Centre(i % s.W.W, i / s.W.W).X > back + s.W.Cell) m += s.W.Mass[i];
            foreach (var b in s.Bodies) if (b.X > back + s.W.Cell) m += b.Mass;
            for (int i = 0; i < s.P.Count; i++) if (s.P.Alive(i) && s.P.X[i] > back + s.W.Cell) m += s.P.M[i];
            return m + s.OutflowRightMass;
        }
        Kit.RunEvent(sim, id, Math.Min(1e-3, 0.02 / speed), 0.5, () => behind = Math.Max(behind, Behind()));
        for (int k = 0; k < 5; k++) { sim.Step(1e-4); behind = Math.Max(behind, Behind()); }
        double plateMass1 = Enumerable.Range(0, s.W.N).Where(i => s.W.Comp[i] == 1).Sum(i => s.W.Mass[i]);
        double h = Kit.Health(sim)[1].Health;
        string png = Kit.SaveMaterialPng(sim, tag);
        { var mm = Kit.Metrics(sim); _log.WriteLine($"   {tag}: vaporised {mm["vaporised_mass_kg"] * 1000:F2} g, lost energy {mm["energy_lost_j"]:E3} J, bodies {s.Bodies.Count} [{string.Join(" ", s.Bodies.Select(b => $"{b.Mass * 1000:F1}g@({b.X:F2},{b.Y:F2}) v({b.Vx:F0},{b.Vy:F0})"))}], max T {mm["max_temperature_k"]:F0}, peak live {mm[MetricKeys.PeakLiveCells]}, finest {mm["finest_cell_m"] * 1000:F2} mm, gas mass {Enumerable.Range(0, s.W.N).Sum(i => s.Gas.Total[i]) * 1000:F2} g"); }
        _log.WriteLine($"{tag}: {spec.Ops[0].WM * 1000:F0} mm {spec.Ops[0].Material}, {speed} m/s slug r {radius * 1000:F0} mm: mass beyond the back face {behind * 1000:F2} g, " +
                       $"plate health {h:F4}, plate mass left in place {plateMass1 / plateMass0:P2} ({png})");
        return (behind, h, plateMass0 - plateMass1);
    }

    [Fact]
    public void E1_thin_plastic_breaks_where_thick_steel_stops_and_thin_steel_is_penetrated_where_thick_is_not()
    {
        const double v1 = 300, r = 0.01;
        var plastic = Shoot(PlateVariant("plastic", 0.005), v1, r, null, "e1-plastic5mm-300ms");
        var steel20 = Shoot(PlateVariant("steel", 0.02), v1, r, null, "e1-steel20mm-300ms");
        Assert.True(plastic.Behind > 0, "5 mm plastic not broken");
        Assert.True(steel20.Behind == 0, "20 mm steel did not stop the slug");
        const double v2 = 1000;
        var thin = Shoot(PlateVariant("steel", 0.02), v2, r, null, "e1-steel20mm-1kms");
        var thick = Shoot(PlateVariant("steel", 0.10), v2, r, null, "e1-steel100mm-1kms");
        Assert.True(thin.Behind > 0, "2 cm steel not penetrated");
        Assert.True(thick.Behind == 0, "10 cm steel penetrated");
    }

    [Fact]
    public void P1_speed_sweep_5_and_300_ms()
    {
        var res = new List<(double V, double H, int Damaged)>();
        foreach (var file in new[] { "p1-sweep-5ms.json", "p1-sweep-300ms.json" })
        {
            var sc = Sc(file);
            using var sim = Kit.Load(sc.Scene);
            var s = sim.Sim;
            var plate0 = Enumerable.Range(0, s.W.N).Where(i => s.W.Comp[i] == 1).ToList();
            var mass0 = plate0.ToDictionary(i => i, i => s.W.Mass[i]);
            var p = (ProjectileSpec)sc.Events[0];
            Assert.True(sim.TryLaunchEvent(p, out int id, out string? err), err);
            Kit.RunEvent(sim, id, sc.StepDtS ?? 1e-3, sc.DurationS > 0 ? sc.DurationS : 1);
            // Damaged region: plate cells (at load) now missing, moved, changed in mass or carrying damage.
            int dmg = plate0.Count(i => s.W.Kind[i] == CellKind.Empty || s.W.Comp[i] != 1 || Math.Abs(s.W.Mass[i] - mass0[i]) > 1e-9 * mass0[i] || s.W.Damage[i] > 0);
            double h = Kit.Health(sim)[1].Health;
            string png = Kit.SaveMaterialPng(sim, "p1-" + p.SpeedMs + "ms");
            _log.WriteLine($"P1 {p.SpeedMs} m/s: plate health {h:F4}, damaged plate cells {dmg}, frame {png}");
            res.Add((p.SpeedMs, h, dmg));
        }
        Assert.True(res[1].H <= res[0].H, "health rose with speed");
        Assert.True(res[1].Damaged >= res[0].Damaged, "damaged region shrank with speed");
    }

    [Fact]
    public void P2_slow_ball_dents_embeds_or_bounces_without_vapour_or_spall()
    {
        var sc = Sc("p2-slow-ball.json");
        using var sim = Kit.Load(sc.Scene);
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        var p = (ProjectileSpec)sc.Events[0];
        Assert.True(sim.TryLaunchEvent(p, out int id, out string? err), err);
        Kit.RunEvent(sim, id, sc.StepDtS ?? 5e-3, 1.0);
        for (int k = 0; k < 10; k++) sim.Step(5e-3);
        var m = Kit.Metrics(sim);
        double vap = m["vaporised_mass_kg"];
        double back = 1.52;
        double behind = 0;
        for (int i = 0; i < s.W.N; i++)
            if (s.W.Kind[i] != CellKind.Empty && s.W.Centre(i % s.W.W, i / s.W.W).X > back + s.W.Cell) behind += s.W.Mass[i];
        foreach (var b in s.Bodies) if (b.X - b.Radius > back) behind += b.Mass;
        var ball = s.Bodies.OrderByDescending(b => b.Mass).FirstOrDefault();
        double px = m[MetricKeys.MomentumX], pIn = m[MetricKeys.InjectedMomentumX]; // content includes the anchor ledger
        double err2 = Math.Abs(px - pIn) / Math.Abs(s.LaunchedMomentumX);
        string png = Kit.SaveMaterialPng(sim, "p2-slow-ball");
        _log.WriteLine($"P2: vapour {vap:E2} kg, mass beyond the back face {behind:E2} kg, ball v ({ball?.Vx:F3},{ball?.Vy:F3}) m/s, " +
                       $"plate health {Kit.Health(sim)[1].Health:F4}, momentum error {err2:P3} [content {m[MetricKeys.MomentumX]:F4} anchor {m["anchor_momentum_x_kgms"]:F4} injected {pIn:F4} launched {s.LaunchedMomentumX:F4}], frame {png}");
        Assert.Equal(0, vap);
        Assert.Equal(0, behind);
        Assert.True(err2 < 0.01, $"momentum error {err2:P3}");
        Kit.AssertAuditClean(sim, a0, _log);
    }

    // ------------------------------------------------------------------ E2 loose bodies persist

    private static SceneSpec BlockScene(bool gravity) => SceneSpec.Parse($$"""
    {
      "id": "e2-block", "description": "E2: one free steel block{{(gravity ? " above a floor, 1 g" : ", zero G")}}",
      "widthM": 8.0, "heightM": 3.0, "cellSizeM": 0.02, "originXM": 0, "originYM": 0,
      "gravity": {{(gravity ? "{ \"kind\": \"uniform\", \"ax\": 0, \"ay\": -9.81 }" : "{ \"kind\": \"none\" }")}},
      "exterior": "vacuum", "defaultTemperatureK": 293,
      "components": [ { "tag": "crate" }, { "tag": "floor" } ],
      "ops": [
        { "label": "crate", "component": "crate", "xM": 0.9, "yM": 1.4, "wM": 0.2, "hM": 0.2, "material": "steel", "bond": "free", "op": "rect" }
        {{(gravity ? ", { \"label\": \"floor\", \"component\": \"floor\", \"xM\": 0.0, \"yM\": 0.1, \"wM\": 8.0, \"hM\": 0.1, \"material\": \"aluminium\", \"bond\": \"structure\", \"op\": \"rect\" }" : "")}}
      ]
    }
    """);

    [Fact]
    public void E2_freed_crate_keeps_its_velocity_and_spin_in_zero_g()
    {
        // M6c: high fidelity. At the speed default (2 particles across the 16 mm slug) the slug's remains end up
        // touching the spinning crate, whose corner then jams and gives up its spin (see NOTES §4, modified tests).
        using var sim = new SandSimHarness(Kit.HiFi());
        Assert.True(sim.TryLoadSceneSpec(BlockScene(false), out var err), err);
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        // 20 g slug at 100 m/s, 5 cm above the crate's centre line: the crate moves and spins.
        var slug = Kit.Slug(100, 0.9, 1.55, radius: 0.008, mass: 0.02, startDistance: 0.3);
        Assert.True(sim.TryLaunchEvent(slug, out int id, out string? e2), e2);
        Kit.RunEvent(sim, id, 1e-3, 0.5);
        for (int k = 0; k < 10; k++) sim.Step(1e-2);
        var crate = Block(s);
        double t0 = sim.SimTime, vx0 = crate.Vx, vy0 = crate.Vy, w0 = crate.Omega, x0 = crate.X, y0 = crate.Y;
        while (sim.SimTime < t0 + 5.0 - 1e-9) sim.Step(0.02);
        Assert.Contains(crate, s.Bodies);
        double v0 = Math.Sqrt(vx0 * vx0 + vy0 * vy0), v1 = Math.Sqrt(crate.Vx * crate.Vx + crate.Vy * crate.Vy);
        double dist = Math.Sqrt((crate.X - x0) * (crate.X - x0) + (crate.Y - y0) * (crate.Y - y0));
        _log.WriteLine($"E2 zero G: crate {crate.Mass:F3} kg, v ({vx0:F4},{vy0:F4}) -> ({crate.Vx:F4},{crate.Vy:F4}) m/s, spin {w0:F4} -> {crate.Omega:F4} rad/s, " +
                       $"moved {dist:F3} m in 5 s (expected {v0 * 5:F3}), sleeping {crate.Sleeping}");
        Assert.True(v0 > 0.05, "crate not freed / not moving");
        Assert.True(Math.Abs(v1 - v0) <= 0.02 * v0, "speed changed");
        Assert.True(Math.Abs(crate.Omega - w0) <= 0.02 * Math.Abs(w0) + 1e-9, "spin changed");
        Assert.True(Math.Abs(w0) > 1e-3, "no spin from an off-centre hit");
        Assert.True(Math.Abs(dist - v0 * 5) <= 0.02 * v0 * 5, "centre of mass did not move at the velocity it had");
        Kit.AssertAuditClean(sim, a0, _log);
    }

    [Fact]
    public void E2_freed_crate_falls_and_settles_under_gravity()
    {
        using var sim = new SandSimHarness();
        Assert.True(sim.TryLoadSceneSpec(BlockScene(true), out var err), err);
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        var slug = Kit.Slug(100, 0.9, 1.55, radius: 0.008, mass: 0.02, startDistance: 0.3);
        Assert.True(sim.TryLaunchEvent(slug, out int id, out string? e2), e2);
        Kit.RunEvent(sim, id, 1e-3, 0.5);
        var crate = Block(s);
        double y0 = crate.Y;
        int kk = 0;
        while (sim.SimTime < 5.0)
        {
            sim.Step(0.01);
            if (++kk % 10 == 0 && Environment.GetEnvironmentVariable("E2TRACE") == "1")
                _log.WriteLine($"  t {sim.SimTime:F2} y {crate.Y:F3} v ({crate.Vx:F3},{crate.Vy:F3}) w {crate.Omega:F3} ang {crate.Angle:F3} contact {crate.InContact} sleep {crate.Sleeping} ke {crate.KineticEnergy:F3} events {s.Events.Count(e => e.Active)}");
        }
        double v = Math.Sqrt(crate.Vx * crate.Vx + crate.Vy * crate.Vy);
        double bottom = crate.Y - 0.1, floorTop = 0.2;
        _log.WriteLine($"E2 gravity: crate y {y0:F3} -> {crate.Y:F3} m (floor top {floorTop}), speed {v:F4} m/s, spin {crate.Omega:F4}, sleeping {crate.Sleeping}, x {crate.X:F3}");
        Assert.Contains(crate, s.Bodies);
        Assert.True(crate.Y < y0 - 0.5, "crate did not fall");
        Assert.True(v < 0.05 && Math.Abs(crate.Omega) < 0.1, "crate did not settle");
        Assert.True(crate.Y > floorTop && crate.Y < floorTop + 0.2, "crate is not resting on the floor");
        Kit.AssertAuditClean(sim, a0, _log);
    }

    // ------------------------------------------------------------------ E4 strapped crate

    private static void PaintVacuumRect(SandSimHarness sim, double x0, double x1, double y0, double y1)
    {
        var s = sim.Sim;
        for (int i = 0; i < s.W.N; i++)
        {
            if (s.W.Kind[i] == CellKind.Empty) continue;
            var (cx, cy) = s.W.Centre(i % s.W.W, i / s.W.W);
            if (cx >= x0 && cx <= x1 && cy >= y0 && cy <= y1) sim.Paint(PaintOp.Vacuum(i % s.W.W, i / s.W.W, 0));
        }
    }

    /// <summary>
    /// E4 fixture: the cargo bay of ship-modular on its own, scaled down (same 2 cm cells, materials, bond kinds and
    /// layout). An aluminium bay (4 cm walls, inside x 0.24-1.76, y 0.24-1.76) with air at 101 kPa, in zero G with
    /// vacuum outside and 0.8 m of open grid above the roof. Two free plastic crates (0.4 x 0.4 m) sit on one plastic
    /// strap that runs under both, as in the ship: the crates are held static by the strap until the strap is cut.
    /// </summary>
    internal static SceneSpec CargoBayScene() => SceneSpec.Parse("""
    {
      "id": "e4-cargo-bay", "description": "E4: cargo bay with two strapped crates (ship-modular's bay, scaled down)",
      "widthM": 2.0, "heightM": 2.6, "cellSizeM": 0.02, "originXM": 0, "originYM": 0,
      "gravity": { "kind": "none" }, "exterior": "vacuum", "defaultTemperatureK": 293,
      "components": [ { "tag": "hull" }, { "tag": "cargo_crates" }, { "tag": "cargo_straps" } ],
      "ops": [
        { "label": "bay", "component": "hull", "xM": 0.2, "yM": 0.2, "wM": 1.6, "hM": 1.6, "thicknessM": 0.04, "material": "aluminium", "bond": "structure", "op": "shell" },
        { "label": "crate 1", "component": "cargo_crates", "xM": 0.4, "yM": 1.2, "wM": 0.4, "hM": 0.4, "material": "plastic", "bond": "free", "op": "rect" },
        { "label": "crate 2", "component": "cargo_crates", "xM": 1.2, "yM": 1.2, "wM": 0.4, "hM": 0.4, "material": "plastic", "bond": "free", "op": "rect" },
        { "label": "straps", "component": "cargo_straps", "xM": 0.3, "yM": 1.1, "wM": 1.4, "hM": 0.04, "material": "plastic", "bond": "strap", "op": "rect" },
        { "label": "cargo air", "component": "hull", "xM": 0.24, "yM": 0.24, "wM": 1.52, "hM": 1.52, "species": "air", "pressurePa": 101325, "temperatureK": 293, "op": "gas" }
      ]
    }
    """);

    /// <summary>
    /// The roof of the cargo bay is opened over its whole width and the air vents to vacuum through it. With the straps
    /// intact the crates stay static (held by the strap); with the strap cut between them crate 1 is released as a
    /// loose body and the venting air carries it up and out through the hole. Was run on the whole ship-modular map
    /// (11 min for the cut case); the compact bay of <see cref="CargoBayScene"/> checks the same strap-hold rule and
    /// venting drag. E4_T (s) sets the longest run time.
    /// </summary>
    [Trait("Speed", "slow")] // ~5 s each alone, 6-10 s in the full fast set
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void E4_cutting_the_straps_frees_the_crate_and_it_drifts_out_of_the_hole(bool cut)
    {
        const double roofY = 1.8, crateY0 = 1.4, crateHalfH = 0.2, splitX = 1.0;
        using var sim = new SandSimHarness();
        Assert.True(sim.TryLoadSceneSpec(CargoBayScene(), out var err), err);
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        int crateComp = sim.Sim.Spec!.ComponentId("cargo_crates");
        int CrateBodies() => s.Bodies.Count(b => b.Count > 0 && b.Comp[0] == crateComp);
        int crateCells0 = Enumerable.Range(0, s.W.N).Count(i => s.W.Kind[i] != CellKind.Empty && s.W.Comp[i] == crateComp);
        Assert.True(crateCells0 > 0);
        Assert.Equal(0, CrateBodies()); // the strap holds both crates static at load
        // The bay roof opened over its whole inside width (x 0.24-1.76; roof y 1.76-1.80), above both crates.
        PaintVacuumRect(sim, 0.25, 1.75, 1.74, 1.82);
        if (cut) PaintVacuumRect(sim, splitX - 0.05, splitX + 0.05, 1.08, 1.16); // cut the strap between the two crates
        double top = 0, vy = 0;
        Body? crate = null;
        double tMax = double.Parse(Environment.GetEnvironmentVariable("E4_T") ?? "4.0");
        while (sim.SimTime < tMax)
        {
            var r = sim.Step(0.01);
            Assert.True(r.Status == StepStatus.Ok, s.LastError);
            crate ??= s.Bodies.Where(b => b.Count > 0 && b.Comp[0] == crateComp && b.X < splitX).OrderByDescending(b => b.Mass).FirstOrDefault();
            if (crate != null) { top = Math.Max(top, s.Bodies.Contains(crate) ? crate.Y : 99); vy = crate.Vy; }
            if (crate != null && Math.Round(sim.SimTime * 100) % 10 == 0) _log.WriteLine($"   t {sim.SimTime:F2} crate y {crate.Y:F3} vy {crate.Vy:F3} vx {crate.Vx:F3} w {crate.Omega:F3}");
            if (top >= 99 || top - crateHalfH > roofY) break; // its bottom has come out through the roof
        }
        int staticCrate = Enumerable.Range(0, s.W.N).Count(i => s.W.Kind[i] != CellKind.Empty && s.W.Comp[i] == crateComp);
        string png = Kit.SaveMaterialPng(sim, cut ? "e4-cut" : "e4-intact");
        _log.WriteLine($"E4 straps {(cut ? "cut" : "intact")}: crate cells held static {staticCrate} of {crateCells0}, crate bodies {CrateBodies()}, " +
                       $"crate 1 highest centre y {(top >= 99 ? "left the grid" : top.ToString("F3"))} (roof {roofY:F2}, start {crateY0:F2}), t {sim.SimTime:F2} s; frame {png}");
        if (!cut)
        {
            Assert.Equal(crateCells0, staticCrate);
            Assert.Equal(0, CrateBodies());
        }
        else
        {
            Assert.NotNull(crate);
            Assert.True(top >= 99 || (top + crateHalfH > roofY && vy > 0), "crate did not drift out through the hole");
        }
        var a1 = sim.ReadAudit();
        _log.WriteLine($"   mass {a1.MassKg:E6} kg, drift {a1.MassKg - a0.MassKg - (a1.InjectedMassKg - a0.InjectedMassKg):E3} kg; injected {a1.InjectedMassKg - a0.InjectedMassKg:E3} kg; floor removed {s.GasFloorRemoved:E3}, sink {s.GasSinkSwept:E3}, clip unpaid {s.GasClipUnpaid:E3}");
        Kit.AssertAuditClean(sim, a0, _log);
    }

    // ------------------------------------------------------------------ E3 delayed failure

    private static SceneSpec BeamScene() => SceneSpec.Parse("""
    {
      "id": "e3-beam", "description": "E3: a 1 m plastic cantilever (6 cm thick) from an aluminium wall, 1 g, floor below",
      "widthM": 2.4, "heightM": 2.0, "cellSizeM": 0.02, "originXM": 0, "originYM": 0,
      "gravity": { "kind": "uniform", "ax": 0, "ay": -9.81 },
      "exterior": "vacuum", "defaultTemperatureK": 293,
      "components": [ { "tag": "wall" }, { "tag": "beam" }, { "tag": "floor" } ],
      "ops": [
        { "label": "wall", "component": "wall", "xM": 0.4, "yM": 0.1, "wM": 0.2, "hM": 1.7, "material": "aluminium", "bond": "structure", "op": "rect" },
        { "label": "floor", "component": "floor", "xM": 0.0, "yM": 0.0, "wM": 2.4, "hM": 0.1, "material": "aluminium", "bond": "structure", "op": "rect" },
        { "label": "beam", "component": "beam", "xM": 0.6, "yM": 1.2, "wM": 1.0, "hM": 0.06, "material": "plastic", "bond": "structure", "op": "rect" }
      ]
    }
    """);

    private (bool Failed, double FailTime, int NewEvents, double Ratio, double BeamTipY) RunBeam(bool weaken, bool load, double tEnd)
    {
        using var sim = new SandSimHarness();
        Assert.True(sim.TryLoadSceneSpec(BeamScene(), out var err), err);
        var s = sim.Sim;
        var a0 = sim.ReadAudit();
        if (weaken) PaintVacuumRect(sim, 0.62, 0.66, 1.22, 1.27); // cut two of the three rows near the root
        for (int k = 0; k < 20; k++) sim.Step(0.01);              // weakened, not broken: still holding after 0.2 s
        Assert.Equal(0, s.StructuralFailures);
        int ev0 = sim.Events.Count;
        if (load)
        {
            // A 0.4 m steel disc (9.9 kg) is set down on the tip at 1 m/s.
            var blk = Kit.Slug(1.0, 1.4, 1.26, dirDeg: -90, radius: 0.2, mass: null, startDistance: 0.25);
            Assert.True(sim.TryLaunchEvent(blk, out _, out string? e2), e2);
        }
        double failT = double.NaN;
        while (sim.SimTime < tEnd)
        {
            var r = sim.Step(0.01);
            Assert.True(r.Status == StepStatus.Ok, s.LastError);
            if (double.IsNaN(failT) && s.StructuralFailures > 0) failT = sim.SimTime;
        }
        double tipY = double.NaN;
        var beamCells = Enumerable.Range(0, s.W.N).Where(i => s.W.Kind[i] != CellKind.Empty && s.W.Comp[i] == 2).ToList();
        if (beamCells.Count > 0) tipY = beamCells.Max(i => s.W.Centre(i % s.W.W, i / s.W.W).Y);
        var frag = s.Bodies.Where(b => b.Count > 0 && b.Comp[0] == 2).OrderByDescending(b => b.Mass).FirstOrDefault();
        if (frag != null) tipY = frag.Y;
        Kit.SaveMaterialPng(sim, $"e3-{(weaken ? "weak" : "intact")}-{(load ? "loaded" : "unloaded")}");
        Kit.AssertAuditClean(sim, a0, _log);
        int newEvents = sim.Events.Count - ev0 - (load ? 1 : 0);
        return (s.StructuralFailures > 0, failT, newEvents, s.LastStructureRatio, tipY);
    }

    [Fact]
    public void E3_weakened_beam_fails_later_under_load_and_raises_a_new_event()
    {
        var weakLoaded = RunBeam(true, true, 2.0);
        var weakFree = RunBeam(true, false, 2.0);
        var intactLoaded = RunBeam(false, true, 2.0);
        _log.WriteLine($"E3 weakened + load: failed {weakLoaded.Failed} at t {weakLoaded.FailTime:F2} s, new events {weakLoaded.NewEvents}, peak load/capacity {weakLoaded.Ratio:F3}, beam piece y {weakLoaded.BeamTipY:F3}");
        _log.WriteLine($"E3 weakened, no load: failed {weakFree.Failed}, peak load/capacity {weakFree.Ratio:F3}");
        _log.WriteLine($"E3 intact + load: failed {intactLoaded.Failed}, peak load/capacity {intactLoaded.Ratio:F3}");
        Assert.True(weakLoaded.Failed, "weakened, loaded beam did not fail");
        Assert.True(weakLoaded.FailTime > 0.2, "failure was not delayed");
        Assert.True(weakLoaded.NewEvents >= 1, "failure raised no new event");
        Assert.True(weakLoaded.BeamTipY < 1.0, "the broken beam did not fall");
        Assert.False(weakFree.Failed, "weakened beam failed without load");
        Assert.False(intactLoaded.Failed, "intact beam failed under the load");
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using SandSim.Core.Harness;
using SandSim.Core.Materials;

namespace SandSim.Core.Sim;

public sealed partial class Simulation
{
    /// <summary>A refinement corridor: a contact point and direction with the rung wanted along it.</summary>
    internal readonly record struct Corridor(float X, float Y, float Dx, float Dy, float Width, int Rung);
    private readonly Dictionary<int, List<Corridor>> _corridors = new();

    // ------------------------------------------------------------------ launch

    public bool TryLaunch(EventSpec spec, out int eventId, out string? error)
    {
        eventId = -1;
        error = null;
        FlushRebaseline(); // a launch may snapshot the state for replay: take pending paint baselines first
        switch (spec)
        {
            case ProjectileSpec p: return LaunchProjectile(p, out eventId, out error);
            case LaserSpec l: return LaunchLaser(l, out eventId, out error);
            case BlastSpec b: return LaunchBlast(b, out eventId, out error);
            default: error = $"unknown event kind '{spec.Kind}'"; return false;
        }
    }

    private SimEvent NewEvent(EventSpec spec)
    {
        var ev = new SimEvent { Id = NextEventId++, Spec = spec, State = EventState.Pending, T0 = Time, Clock = Time };
        ev.FrameMinInterval = Cfg.FrameMinIntervalS;
        ev.NextFrameTime = Time;
        Events.Add(ev);
        return ev;
    }

    /// <summary>Rung (refinement level) for a projectile of the given smallest extent.</summary>
    internal int RungForExtent(float extentM)
    {
        float want = extentM / Math.Max(1, Cfg.ParticlesAcrossProjectile);
        if (!(want > 0)) return Cfg.MaxRung;
        int k = (int)MathF.Ceiling(MathF.Log2(W.Cell / want) - 1e-4f); // float trial: was 1e-9
        return Math.Clamp(k, 0, Cfg.MaxRung);
    }

    /// <summary>
    /// How close (in cells) a lattice quotient must be to a whole number to count as that whole number (M6g).
    /// The cell size is a float: W.Cell / 2^rung is 0.01f = 0.0099999998 for a 1 cm cell, a little under the decimal
    /// size the scenario gives. A projectile that is a whole number of cells across then divides to just over the integer
    /// (0.02 / 0.01f = 2.0000000447), and the ceiling added a lattice slot: the 1 cm-radius battle slug on a 1 cm
    /// finest cell was a 2 x 2-cell body, a whole-cell rectangle q + 2 slots across. The error is at most about
    /// 6e-8 of the quotient (half a float ulp of the cell size; the outline itself is in doubles), so 1e-4 absorbs it up
    /// to ~1600 cells across (the longest projectile in the scenarios is 80). 1e-4 of a cell is 1 µm on a 1 cm cell, far
    /// below any size a scenario gives, so a real fraction of a cell is never rounded away. Same value as RungForExtent.
    /// The same snap applies to the spacing of the sample points (cell centres tested against the outline): with
    /// ceil(q) + 1 slots, a whole-number extent puts the outer centres exactly on the outline, where the half-open
    /// point-in-polygon rule decides (a whole-cell rectangle gets exactly q cells across; a circle two cells across
    /// gets its centre cell and one of the four on its outline, so the battle slug is 2 cells). Spaced by 0.01f they
    /// land just inside instead (the slug became a 5-cell plus with the slot count alone), so a snapped axis is
    /// sampled at extent / q, the nominal cell. An axis that does not snap is sampled at s, as before.
    /// </summary>
    internal const double LatticeSnapCells = 1e-4;

    /// <summary>Lattice slots along one axis of a projectile of the given extent, ceil(extent / s) + 1, with a quotient
    /// within <see cref="LatticeSnapCells"/> of a whole number taken as that whole number; and the spacing of the sample
    /// points on that axis (extent / q when snapped, else s).</summary>
    internal static int LatticeSlots(double extentM, float cellM, out double sampleM)
    {
        double q = extentM / cellM, r = Math.Round(q);
        sampleM = cellM;
        if (r >= 1 && Math.Abs(q - r) <= LatticeSnapCells) { q = r; sampleM = extentM / r; }
        return Math.Max(1, (int)Math.Ceiling(q) + 1);
    }

    /// <summary>Totals of all projectiles launched (for tests and reports).</summary>
    public float LaunchedMass, LaunchedMomentumX, LaunchedMomentumY;

    private bool LaunchProjectile(ProjectileSpec p, out int eventId, out string? error)
    {
        eventId = -1; error = null;
        int mat = Mats.IdOf(p.Material);
        if (mat <= 0 || Mats[mat].GasMixture != null) { error = $"unknown or non-condensed projectile material '{p.Material}'"; return false; }
        var outline = EventGeometry.LocalOutline(p);
        if (outline.Count < 3) { error = "projectile outline needs at least 3 vertices"; return false; }
        var md = Mats[mat];
        // Float trial: launch geometry comes from the harness in doubles; it stays double here and the body gets floats.
        float massKg = (float)EventGeometry.Mass(p, md.Density, Depth);
        if (!(massKg > 0)) { error = "projectile mass must be positive"; return false; }
        float extent = (float)EventGeometry.MinExtentM(p);
        int rung = RungForExtent(extent);
        float s = W.Cell / (1 << rung);
        var (sx, sy) = EventGeometry.ProjectileStart(p);
        (sx, sy) = StartInsideGrid(p, outline, sx, sy);
        // Lattice aligned with the grid axes, covering the outline. M6g: the raster is done relative to the start point
        // (outline rotated about the origin, sample points as offsets), so it does not depend on where the projectile
        // starts: with absolute coordinates, centres that sit on the outline (whole-cell sizes) fell in or out by the
        // rounding of the start position (the 1 cm battle slug was 1 or 2 cells depending on the aim, on doubles too).
        var rel = EventGeometry.WorldOutline(p, 0, 0);
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var (x, y) in rel) { minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y); }
        // Slot counts and sample spacing with the float-cell snap (LatticeSnapCells).
        int nx = LatticeSlots(maxX - minX, s, out double sampX), ny = LatticeSlots(maxY - minY, s, out double sampY);
        double x0 = sx - (nx * s) / 2.0, yTop = sy + (ny * s) / 2.0;
        // Sample points are nudged by a fixed (0.5, 0.05) x LatticeSnapCells of a cell, so a centre on the outline falls
        // to the same side whatever the rounding of the rotated outline (a -90 degree rotation leaves edges tilted by
        // ~1e-17): on a straight edge the left and bottom edges are in, the right and top ones out.
        double nudgeX = 0.5 * LatticeSnapCells * s, nudgeY = 0.05 * LatticeSnapCells * s;
        var cells = new List<(int, int)>();
        for (int b = 0; b < ny; b++)
            for (int a = 0; a < nx; a++)
            {
                double cx = (a + 0.5 - nx / 2.0) * sampX + nudgeX, cy = (ny / 2.0 - b - 0.5) * sampY + nudgeY;
                if (EventGeometry.PointInPolygon(rel, cx, cy)) cells.Add((a, b));
            }
        if (cells.Count == 0)
        {
            // Smaller than one cell at the finest rung: one cell carries it.
            int a = nx / 2, b = ny / 2;
            cells.Add((a, b));
        }
        var ev = NewEvent(p);
        ev.Rung = rung;
        ev.FinestRung = rung;
        ev.ProjWidth = extent;
        var body = new Body { Id = NextBodyId++, Kind = BodyKind.Projectile, EventId = ev.Id, CellSize = s, Clock = Time };
        body.Tag = body.Id;
        _projTags.Add(body.Tag); // its matter never becomes dust (Simulation.Dust.cs)
        body.Allocate(cells.Count);
        float tK = md.DefaultPlacementK(AmbientK);
        float mCell = massKg / cells.Count;
        float eCell = mCell * md.CondensedEFromT(tK);
        var set = new HashSet<(int, int)>(cells);
        for (int k = 0; k < cells.Count; k++)
        {
            var (a, b) = cells[k];
            body.Ix[k] = a; body.Iy[k] = b;
            body.Mat[k] = (short)mat; body.M[k] = mCell; body.E[k] = eCell; body.PeakT[k] = (float)tK; body.BondScale[k] = 1;
            body.CKind[k] = tK >= md.MeltK ? CellKind.Liquid : CellKind.Solid;
            byte bonds = 0;
            if (body.CKind[k] == CellKind.Solid)
                for (int d = 0; d < 8; d++) if (set.Contains((a + World.DX[d], b + World.DY[d]))) bonds |= (byte)(1 << d);
            body.Bonds[k] = bonds;
        }
        // Lattice origin is the top-left corner (x0, yTop); COM placed from cell masses.
        float msum = 0, lx = 0, ly = 0;
        for (int k = 0; k < body.Count; k++) { msum += body.M[k]; lx += body.M[k] * (body.Ix[k] + 0.5f) * s; ly += body.M[k] * -(body.Iy[k] + 0.5f) * s; }
        lx /= msum; ly /= msum;
        for (int k = 0; k < body.Count; k++) { body.Lx[k] = (body.Ix[k] + 0.5f) * s - lx; body.Ly[k] = -(body.Iy[k] + 0.5f) * s - ly; }
        body.X = (float)(x0 + lx); body.Y = (float)(yTop + ly);
        body.RecomputeMassProperties();
        var (vxd, vyd) = EventGeometry.ProjectileVelocity(p);
        float vx = (float)vxd, vy = (float)vyd;
        body.Vx = vx; body.Vy = vy; body.Omega = (float)p.SpinRadS;
        // Book the input.
        InjMass += body.Mass;
        InjEnergy += body.InternalEnergy + body.KineticEnergy + (HasGravity ? body.Mass * PotentialAt(body.X, body.Y) : 0);
        InjPx += body.Mass * vx; InjPy += body.Mass * vy;
        LaunchedMass += body.Mass; LaunchedMomentumX += body.Mass * vx; LaunchedMomentumY += body.Mass * vy;
        InjL += body.Mass * (body.X * vy - body.Y * vx) + body.Inertia * body.Omega;
        // The background is the scene without this projectile; frames paste the event's crop over it.
        ev.Background = CaptureBackground();
        ev.Owned.Add(body);
        Bodies.Add(body);
        _projectileMass[body.Id] = body.Mass;
        StampBody(body);
        RecordFrame(ev, Time);
        TrimBackgrounds();
        eventId = ev.Id;
        Version++;
        return true;
    }

    // ------------------------------------------------------------------ advancing

    private int[] _pOcc = Array.Empty<int>();
    private int _pOccGen;

    /// <summary>Mark the base cells that hold live event particles (bodies meet an event region only where matter is).</summary>
    internal void BuildParticleOccupancy()
    {
        if (_pOcc.Length != W.N) { _pOcc = new int[W.N]; _pOccGen = 0; }
        if (++_pOccGen == int.MaxValue) { Array.Clear(_pOcc); _pOccGen = 1; }
        for (int i = 0; i < P.Count; i++)
        {
            if ((P.Flags[i] & PFlags.Dead) != 0) continue;
            if (W.CellAt(P.X[i], P.Y[i], out int x, out int y)) _pOcc[W.Idx(x, y)] = _pOccGen;
        }
    }

    internal bool ParticlesIn(int g) => g < _pOcc.Length && _pOcc[g] == _pOccGen;

    private (int SubSteps, float MinDt) AdvanceEvents(double tEnd)
    {
        CompactParticles();
        BuildParticleOccupancy();
        int n = 0;
        float minDt = float.PositiveInfinity;
        for (int e = 0; e < Events.Count; e++)
        {
            var ev = Events[e];
            if (!ev.Active) continue;
            long t0 = Stopwatch.GetTimestamp();
            AdvanceSources(ev, tEnd);
            ev.WallTicks += Stopwatch.GetTimestamp() - t0;
        }
        // Event-owned bodies: while the event solver has particles, bodies move in step with them (to the particle
        // clock after each particle sub-step), so the order of work does not depend on the caller's outer step.
        if (!AnyParticles())
        {
            var (bn, bd) = AdvanceOwnedBodies(tEnd, stopAtParticles: true);
            n += bn; minDt = Math.Min(minDt, bd);
        }
        if (AnyParticles())
        {
            long t0 = Stopwatch.GetTimestamp();
            var (pn, pd) = AdvanceParticles(tEnd);
            n += pn; minDt = Math.Min(minDt, pd);
            long dtk = Stopwatch.GetTimestamp() - t0;
            foreach (var ev in Events) if (ev.Active && ev.Contacted) ev.WallTicks += dtk;
        }
        else PClock = tEnd;
        var (cn, cd) = AdvanceOwnedBodies(tEnd, stopAtParticles: false);
        n += cn; minDt = Math.Min(minDt, cd);
        return (n, minDt);
    }

    /// <summary>Advance every event-owned body to time t (each by its own sub-steps). With stopAtParticles, stop as
    /// soon as a contact has started the event solver (the rest then follow the particle clock).</summary>
    private (int, float) AdvanceOwnedBodies(double t, bool stopAtParticles)
    {
        int n = 0;
        float minDt = float.PositiveInfinity;
        for (int e = 0; e < Events.Count; e++)
        {
            var ev = Events[e];
            if (!ev.Active || ev.Owned.Count == 0) continue;
            long t0 = Stopwatch.GetTimestamp();
            for (int k = 0; k < ev.Owned.Count; k++)
            {
                var b = ev.Owned[k];
                if (b.Clock >= t) continue;
                var (sn, sd) = AdvanceOwnedBody(ev, b, t);
                n += sn; minDt = Math.Min(minDt, sd);
                if (!ev.Owned.Contains(b)) k--; // removed (left the grid, turned into particles)
                if (stopAtParticles && AnyParticles()) break;
            }
            ev.WallTicks += Stopwatch.GetTimestamp() - t0;
            if (stopAtParticles && AnyParticles()) break;
        }
        return (n, minDt);
    }

    /// <summary>
    /// Move an event-owned body on the event clock in sub-steps of at most half a base cell of motion, until the next
    /// sub-step would pass tEnd. On contact: a rigid impulse below the materials' yield velocity, else the event
    /// solver takes over around the contact.
    /// </summary>
    private (int, float) AdvanceOwnedBody(SimEvent ev, Body b, double tEnd)
    {
        int n = 0;
        float minDt = float.PositiveInfinity;
        int guard = 0;
        while (true)
        {
            var (gx, gy) = GravityAt(b.X, b.Y);
            float g = MathF.Sqrt(gx * gx + gy * gy);
            float vmax = b.MaxPointSpeed;
            double remaining = tEnd - b.Clock;
            if (remaining <= 1e-15) break;
            // The sub-step depends on the body's own state only (half a cell of motion), never on the target time:
            // the body lags the target by less than one of its sub-steps instead, so where it meets things does not
            // depend on the caller's outer step.
            float limit = 0.5f * W.Cell;
            float hf = float.PositiveInfinity;
            if (vmax > 1e-12f) hf = limit / vmax;
            if (g > 0) hf = Math.Min(hf, MathF.Sqrt(2 * limit / g));
            // Float trial: the clock advance stays double (a float h = remaining could overshoot tEnd by rounding).
            double h = float.IsPositiveInfinity(hf) ? remaining : hf; // at rest in zero G: nothing to resolve
            if (b.Clock + h > tEnd + 1e-15) break;
            n++; minDt = Math.Min(minDt, (float)h);
            if (++guard > Cfg.MaxEventSubSteps) throw new SimAbortException($"event {ev.Id}: body {b.Id} took more than {Cfg.MaxEventSubSteps} sub-steps");
            bool alive = StepBodyOnce(b, (float)h, ev);
            Trace($"body {b.Id} step");
            b.Clock += h;
            ev.SubSteps++; ev.MinDt = Math.Min(ev.MinDt, (float)h);
            if (!alive) return (n, minDt);
            if (b.EventId != ev.Id || !ev.Owned.Contains(b)) return (n, minDt);
            ev.Clock = Math.Max(ev.Clock, b.Clock);
            MaybeRecordFrame(ev, b.Clock);
        }
        return (n, minDt);
    }

    /// <summary>One sub-step of rigid motion with contact handling. Returns false if the body no longer exists.</summary>
    internal bool StepBodyOnce(Body b, float h, SimEvent? ev)
    {
        UnstampBody(b);
        float ox = b.X, oy = b.Y, oa = b.Angle, ovx = b.Vx, ovy = b.Vy;
        var (gx, gy) = GravityAt(b.X, b.Y);
        // Semi-implicit Euler: never gains energy under uniform gravity (the small loss is booked).
        float pe0 = HasGravity ? b.Mass * PotentialAt(b.X, b.Y) : 0;
        float ke0 = 0.5f * b.Mass * (b.Vx * b.Vx + b.Vy * b.Vy);
        b.Vx += gx * h; b.Vy += gy * h;
        b.X += b.Vx * h; b.Y += b.Vy * h; b.Angle += b.Omega * h;
        b.InContact = false;
        if (BodyOutsideGrid(b))
        {
            // Left the scene: book as outflow.
            if (b.X >= W.OX + W.WM) OutflowRightMass += b.Mass;
            float e = b.InternalEnergy + b.KineticEnergy + (HasGravity ? b.Mass * PotentialAt(b.X, b.Y) : 0);
            InjMass -= b.Mass; InjEnergy -= e;
            InjPx -= b.Mass * b.Vx; InjPy -= b.Mass * b.Vy; InjL -= b.Mass * (b.X * b.Vy - b.Y * b.Vx) + b.Inertia * b.Omega;
            RemoveBody(b);
            return false;
        }
        if (!ClipBodyToGrid(b)) return false;
        var c = FindOverlap(b);
        if (c.Count == 0) { b.JamSteps = 0; b.HeldSteps = 0; if (++b.FreeSinceLift > 2) b.LiftSteps = 0; }
        if (c.Count > 0)
        {
            float mX = b.X, mY = b.Y, mA = b.Angle; // the pose the overlap was found at
            b.X = ox; b.Y = oy; b.Angle = oa;
            b.Vx = ovx; b.Vy = ovy; // gravity of this sub-step is undone with the move (the contact holds the body)
            b.InContact = true;
            _contactSeparating = false;
            bool keep = ResolveBodyContact(b, c, ev);
            if (!keep) return false;
            if (_contactSeparating && TryPivot(b, c, h, mX, mY, mA, ox, oy, oa, ke0 + 0.5f * b.Inertia * b.Omega * b.Omega + pe0))
            {
                b.JamSteps = 0; b.LiftSteps = 0;
            }
            else if (_contactSeparating)
            {
                // Already separating at the contact point, yet the rotated lattice still overlaps (a corner cell
                // swept into the partner by the spin): move without the rotation. The spin's energy becomes heat
                // (rolling friction at the corner); its angular momentum goes to the partner / anchor.
                // M6h: the spin goes to heat in every case here (before: only when the body ended free; a jammed body
                // kept it, which left E2's crate frozen on a corner with a phantom spin of 1.3 rad/s).
                {
                    float kes = 0.5f * b.Inertia * b.Omega * b.Omega;
                    AnchorL += b.Inertia * b.Omega;
                    b.Omega = 0;
                    if (b.Count > 0) b.E[0] += kes;
                }
                float vx1 = ovx + gx * h, vy1 = ovy + gy * h;
                b.X = ox + vx1 * h; b.Y = oy + vy1 * h;
                var ct = FindOverlap(b);
                bool free = ct.Count == 0;
                bool lifted = false;
                if (!free)
                {
                    // Still jammed (two bodies left interpenetrating by a handoff, or a corner on a cell edge):
                    // separate by position only along the contact normal, at most two cells.
                    float sx = c.Sx / c.Count, sy = c.Sy / c.Count;
                    float nx = b.X - sx, ny = b.Y - sy, nl = MathF.Sqrt(nx * nx + ny * ny);
                    if (nl > 1e-12f)
                    {
                        nx /= nl; ny /= nl;
                        // M6h: the contact stops the velocity into it before the lift (before: a lift kept the
                        // velocity, so the body fell straight back into the overlap; battle-100 hit 88, E3). Above the
                        // partners' yield velocity that is an impact and goes to the event solver.
                        b.X = ox; b.Y = oy;
                        if (!StopIntoJam(b, ct, nx, ny, h, ev)) return false;
                    }
                    for (int k = 1; k <= 4 && !free && nl > 1e-12f; k++)
                    {
                        b.X = ox + nx * 0.5f * k * W.Cell; b.Y = oy + ny * 0.5f * k * W.Cell;
                        free = FindOverlap(b).Count == 0;
                        if (free) { vx1 = b.Vx; vy1 = b.Vy; lifted = true; }
                    }
                    // M6h: a lift is a position correction; it may not create energy. Under gravity the potential
                    // energy it gains is paid from the body's kinetic energy (below); a lift that needs more than the
                    // body has is refused, and the body stays where it was, resting in the contact (before: the
                    // energy was created; E3's disc gained 0.97 J per half-cell lift).
                    if (free && lifted && HasGravity)
                    {
                        float dpe = b.Mass * PotentialAt(b.X, b.Y) - pe0;
                        if (dpe > 0.5f * b.Mass * (vx1 * vx1 + vy1 * vy1)) { free = false; lifted = false; LiftsRefused++; }
                    }
                }
                float keRef = 0.5f * b.Mass * (b.Vx * b.Vx + b.Vy * b.Vy); // after the stop (its loss is booked as heat)
                // M6f (battle-100 hit 88): a lift by position keeps the velocity, so a fast body whose velocity takes it
                // straight back into the same overlap can be lifted and fall back for ever: the 1.33 km/s slug (2x2 cells)
                // meets a small body fragment in the roof hole, the contact is "separating", the slug is lifted half a
                // cell, falls back into the fragment two sub-steps later (lift, free, lift, free, ...), and its event
                // never starts: the whole 1 s cap, 820 948 sub-steps. After JamLiftLimit lifts (a free sub-step between
                // two lifts does not break the run, two do) a fast body is handed to the event solver by the M6c jam
                // rule. The limit is far above lift runs that end by themselves (counting lifts as jam steps with the
                // jam rule's 8 changed battle-100 from hit 34 on), so only a loop that does not end is cut.
                // M6h: the stop above removes the cause (hit 88's slug now meets the fragment as an impact on its first
                // lift); the limit is kept as a guard against a loop driven by something else (a partner that keeps
                // pushing back), and JamLiftCuts counts how often it fires.
                if (lifted) b.FreeSinceLift = 0;
                if (free && lifted && Cfg.JamLiftLimit > 0 && ++b.LiftSteps > Cfg.JamLiftLimit && b.MaxPointSpeed > Cfg.FastBodySpeedMs)
                {
                    b.LiftSteps = 0;
                    JamLiftCuts++;
                    b.X = ox; b.Y = oy;
                    return Unjam(b, c, ev);
                }
                if (free)
                {
                    b.Vx = vx1; b.Vy = vy1;
                    if (HasGravity)
                    {
                        float pe1 = b.Mass * PotentialAt(b.X, b.Y), ke1 = 0.5f * b.Mass * (vx1 * vx1 + vy1 * vy1);
                        float gain = (ke1 + pe1) - (keRef + pe0);
                        if (gain > 0) { float kk = Math.Max(0, ke1 - gain), f = ke1 > 0 ? MathF.Sqrt(kk / ke1) : 0; b.Vx *= f; b.Vy *= f; }
                        else LostEnergy += -gain;
                    }
                }
                else
                {
                    b.X = ox; b.Y = oy;
                    // M6h: the body keeps the velocity left after the stop (no spin, nothing into the contact).
                    // M6c: a body that stays jammed (overlapping, yet "separating" at the contact point, and no room
                    // to move) is handed to the event solver as a hard contact after a few sub-steps. Battle hit 48:
                    // the 1.36 km/s slug sat jammed with its full speed for the whole 1 s of the hit.
                    // A slow-layer piece jammed like that comes to rest instead (debris fold: kinetic energy to heat,
                    // momentum to the anchor), which costs nothing.
                    if (++b.JamSteps > 8 && b.MaxPointSpeed > Cfg.FastBodySpeedMs) return Unjam(b, c, ev);
                }
            }
            else { b.JamSteps = 0; b.LiftSteps = 0; }
            // M6h: a body the contact holds where it was (it did not move this sub-step) yet keeps a velocity is not
            // moving: after HeldStopSteps such sub-steps in a row against static matter, a slow body is stopped
            // (perfectly inelastic: kinetic energy to heat, momentum and angular momentum to the anchor). Before, a
            // contact impulse of ~0 each sub-step could hold a body for ever with a phantom velocity (E2 under gravity).
            if (b.X == ox && b.Y == oy && b.Angle == oa && c.StaticCount > 0 && c.StaticCount >= c.OtherBodyCount && W.Kind[c.FirstStatic] != CellKind.Empty)
            {
                if (++b.HeldSteps > HeldStopSteps && b.MaxPointSpeed < Cfg.FastBodySpeedMs && b.KineticEnergy > 0) StopHeld(b, c);
            }
            else b.HeldSteps = 0;
        }
        else if (HasGravity)
        {
            float pe1 = b.Mass * PotentialAt(b.X, b.Y);
            float ke1 = 0.5f * b.Mass * (b.Vx * b.Vx + b.Vy * b.Vy);
            float gain = (ke1 + pe1) - (ke0 + pe0);
            if (gain > 0)
            {
                // Uniform fields give a loss; point fields can give a tiny gain from curvature: take it from the speed.
                float ke = Math.Max(0, ke1 - gain), f = ke1 > 0 ? MathF.Sqrt(ke / ke1) : 0;
                b.Vx *= f; b.Vy *= f;
            }
            else LostEnergy += -gain;
        }
        StampBody(b);
        return true;
    }

    /// <summary>M6c jam rule (moved here from StepBodyOnce in M6f, unchanged): a fast body jammed for more than 8 sub-steps
    /// is handed to the event solver as a hard contact (slow-layer debris comes to rest instead). The body is back at
    /// its sub-step start position and unstamped. Returns StepBodyOnce's result.</summary>
    private bool Unjam(Body b, OverlapInfo c, SimEvent? ev)
    {
        b.JamSteps = 0;
        BodiesUnjammed++;
        if (ev == null && b.EventId == 0 && b.Kind != BodyKind.Projectile)
        {
            if (b.Mass < Cfg.DustMaxMassKg && BodyToDust(b)) return false; // dust instead of a frozen speck (Simulation.Dust.cs)
            FoldBody(b); StampBody(b); return true;
        }
        float jx = c.Sx / c.Count, jy = c.Sy / c.Count;
        var evp = OwnEventNear(ev, b, jx, jy) ?? NewContactEvent(b, "jammed");
        StartParticleMode(evp, b, jx, jy);
        return false;
    }

    /// <summary>
    /// M6h: a slow body resting on a corner under gravity (separating at the contact point, yet its rotated move
    /// overlaps) pivots about that corner instead of losing its spin. Before, the spin always went to heat here, so a
    /// crate tipping over on a corner froze part way (E2 under gravity: at 7 degrees with a phantom velocity on the
    /// float trial; at 17 degrees once the phantom velocity was stopped). The contact point stops (perfectly inelastic,
    /// no slip): angular momentum about the corner, with this sub-step's gravity, is kept, the new spin is
    /// L / (I + m r^2) and the centre moves on the circle about the corner. The impulse goes to the anchored structure
    /// (through the corner, so momentum and angular momentum are kept); the kinetic energy lost is heat. Only against
    /// anchored static matter, for a body slower than FastBodySpeedMs whose contact point moves slower than one cell of
    /// free fall gives (the resting-contact speed of ResolveBodyContact), when the pivoted pose is free and the step
    /// does not gain energy. False: nothing changed.
    /// </summary>
    private bool TryPivot(Body b, OverlapInfo c, float h, float mX, float mY, float mA, float ox, float oy, float oa, float e0)
    {
        if (!HasGravity || c.StaticCount == 0 || c.StaticCount < c.OtherBodyCount || c.LooseStatic || c.RegionCount > 0) return false;
        if (b.Inertia <= 0 || b.Mass <= 0 || b.MaxPointSpeed > Cfg.FastBodySpeedMs) return false;
        // The corner: the overlapping cells' centroid, carried from the pose it was found at back to the start pose.
        float qx = c.Sx / c.Count - mX, qy = c.Sy / c.Count - mY;
        float cm = MathF.Cos(mA), sm = MathF.Sin(mA);
        float lx = cm * qx + sm * qy, ly = -sm * qx + cm * qy;
        float co = MathF.Cos(oa), so = MathF.Sin(oa);
        float pX = ox + co * lx - so * ly, pY = oy + so * lx + co * ly;
        float rx = ox - pX, ry = oy - pY, r2 = rx * rx + ry * ry;
        var (gx, gy) = GravityAt(ox, oy);
        float g = MathF.Sqrt(gx * gx + gy * gy);
        float vgx = b.Vx + gx * h, vgy = b.Vy + gy * h, w = b.Omega;
        float vcx = vgx + w * ry, vcy = vgy - w * rx; // velocity of the corner (r points from the corner to the centre)
        if (vcx * vcx + vcy * vcy >= 2 * g * W.Cell) return false;
        float L = b.Inertia * w + b.Mass * (rx * vgy - ry * vgx);
        float w1 = L / (b.Inertia + b.Mass * r2);
        float v1x = -w1 * ry, v1y = w1 * rx;
        // The pivoted pose.
        float da = w1 * h, cd = MathF.Cos(da), sd = MathF.Sin(da);
        b.X = pX + cd * rx - sd * ry; b.Y = pY + sd * rx + cd * ry; b.Angle = oa + da;
        float kg = 0.5f * b.Mass * (vgx * vgx + vgy * vgy) + 0.5f * b.Inertia * w * w;
        float k1 = 0.5f * b.Mass * (v1x * v1x + v1y * v1y) + 0.5f * b.Inertia * w1 * w1;
        float heat = Math.Max(0, kg - k1);
        float gain = k1 + heat + b.Mass * PotentialAt(b.X, b.Y) - e0;
        if (FindOverlap(b).Count != 0 || gain > k1) { b.X = ox; b.Y = oy; b.Angle = oa; return false; }
        float jx = b.Mass * (v1x - vgx), jy = b.Mass * (v1y - vgy);
        AnchorPx -= jx; AnchorPy -= jy; AnchorL -= pX * jy - pY * jx;
        if (gain > 0)
        {
            // A small gain from the pivot's step (semi-implicit gravity on a circle) comes out of the speed; the
            // momentum that takes goes to the anchor too.
            float f = MathF.Sqrt((k1 - gain) / k1);
            float dvx = v1x * (f - 1), dvy = v1y * (f - 1), dw = w1 * (f - 1);
            AnchorPx -= b.Mass * dvx; AnchorPy -= b.Mass * dvy; AnchorL -= b.Inertia * dw + b.Mass * (b.X * dvy - b.Y * dvx);
            v1x += dvx; v1y += dvy; w1 += dw;
        }
        else LostEnergy += -gain;
        b.Vx = v1x; b.Vy = v1y; b.Omega = w1;
        b.E[c.FirstStaticBodyCell] += 0.5f * heat;
        W.Energy[c.FirstStatic] += 0.5f * heat;
        Pivots++;
        return true;
    }

    /// <summary>M6h: sub-steps in a row a contact may hold a slow body in place before its velocity is stopped (the same
    /// count as the M6c jam rule).</summary>
    internal const int HeldStopSteps = 8;
    public int HeldStops;

    /// <summary>M6h: stop a body held in place against static matter (see StepBodyOnce): velocity and spin to zero,
    /// kinetic energy to heat (half to the body's touching cell, half to the static cell), momentum and angular
    /// momentum to the anchored structure. The body stays awake (sleeping is decided by the slow layer).</summary>
    private void StopHeld(Body b, OverlapInfo c)
    {
        float ke = b.KineticEnergy;
        float px = b.Mass * b.Vx, py = b.Mass * b.Vy;
        AnchorPx += px; AnchorPy += py; AnchorL += b.Inertia * b.Omega + b.X * py - b.Y * px;
        b.Vx = b.Vy = b.Omega = 0;
        b.E[c.FirstStaticBodyCell] += 0.5f * ke;
        W.Energy[c.FirstStatic] += 0.5f * ke;
        b.HeldSteps = 0;
        HeldStops++;
    }

    /// <summary>M6h: jam lifts and stops. JamStops: inelastic stops of the velocity into a jammed contact; JamImpacts:
    /// stops faster than the yield velocity, handed to the event solver; LiftsRefused: lifts that would have gained
    /// more potential energy than the body's kinetic energy; JamLiftCuts: M6f lift loops cut by JamLiftLimit; Pivots:
    /// sub-steps a resting body turned about a corner (TryPivot).</summary>
    public int JamStops, JamImpacts, LiftsRefused, JamLiftCuts, Pivots;

    /// <summary>
    /// M6h: a jammed body (separating at the contact point, yet its move overlaps) meets the partner it overlaps (ct, the
    /// overlap of the move without spin). Along the partner's surface normal (ContactNormal; the lift normal (nx, ny)
    /// where that gives none) the relative velocity into the partner is removed by a perfectly inelastic impulse, and
    /// Coulomb friction acts on the sliding velocity, bounded by mu times (that impulse + the weight the contact
    /// carries this sub-step of length h). Both act through the body's centre (its spin is already zero), with the
    /// reaction on the partner body (on the same line of action) or the anchored structure, so momentum and angular
    /// momentum are kept; the kinetic energy lost is heat, half to each side. If the approach is faster than the
    /// partners' yield velocity it is an impact, as in ResolveBodyContact: the event solver takes it (false; the body
    /// is at its sub-step start position and unstamped). The body is at its sub-step start position when called.
    /// </summary>
    private bool StopIntoJam(Body b, OverlapInfo ct, float nx, float ny, float h, SimEvent? ev)
    {
        if (ct.StaticCount == 0 && ct.OtherBodyCount == 0) return true; // only an event region: left as before
        bool staticPartner = ct.StaticCount >= ct.OtherBodyCount;
        Body? other = staticPartner ? null : FindBody(ct.OtherBody);
        if (!staticPartner && other == null) return true;
        float cx = ct.Sx / ct.Count, cy = ct.Sy / ct.Count;
        // The partner's surface normal at the contact (the lift normal only where the occupancy gives none): the lift
        // normal points from the overlap to the body's centre and is tilted against a floor under a corner.
        var (snx, sny) = ContactNormal(cx, cy, b, other);
        if (snx != 0 || sny != 0) { nx = snx; ny = sny; }
        // The impulse acts on the line through the body's centre along n, at the point of that line nearest the contact.
        float t = (cx - b.X) * nx + (cy - b.Y) * ny;
        float px = b.X + nx * t, py = b.Y + ny * t;
        float vbx = 0, vby = 0, rbx = 0, rby = 0;
        if (other != null)
        {
            rbx = px - other.X; rby = py - other.Y;
            vbx = other.Vx - other.Omega * rby; vby = other.Vy + other.Omega * rbx;
        }
        float vn = (b.Vx - vbx) * nx + (b.Vy - vby) * ny; // < 0: into the partner
        // The weight the contact carries this sub-step (gravity was undone with the move) counts for friction.
        var (gx, gy) = GravityAt(b.X, b.Y);
        float jw = Math.Max(0, -(gx * nx + gy * ny)) * b.Mass * h;
        if (!(vn < 0) && jw <= 0) return true;
        int matA = staticPartner ? b.Mat[ct.FirstStaticBodyCell] : b.Mat[ct.FirstBodyCellForOther];
        int matB = staticPartner ? W.Mat[ct.FirstStatic] : other!.DominantMaterial();
        bool liqA = AllLiquidBody(b), liqB = staticPartner ? W.Kind[ct.FirstStatic] == CellKind.Liquid : AllLiquidBody(other!);
        if (-vn > YieldVelocity(matA, matB, liqA, liqB))
        {
            JamImpacts++;
            var evp = OwnEventNear(ev, b, cx, cy) ?? (other?.EventId > 0 ? FindEvent(other.EventId) : null) ?? NewContactEvent(b, $"jammed {Mats[matA].Name} into {Mats[matB].Name} at {-vn:F0} m/s");
            if (other != null)
            {
                if (other.EventId != 0 && other.EventId != evp.Id && FindEvent(other.EventId) is { } oe && oe.Active) MergeEvents(evp, oe);
                StartParticleMode(evp, other, cx, cy, corridor: false);
            }
            StartParticleMode(evp, b, cx, cy);
            return false;
        }
        float ima = b.Mass > 0 ? 1 / b.Mass : 0, imb = 0, iib = 0;
        if (other != null) { imb = other.Mass > 0 ? 1 / other.Mass : 0; iib = other.Inertia > 0 ? 1 / other.Inertia : 0; }
        float rbn = rbx * ny - rby * nx;
        float kn = ima + imb + rbn * rbn * iib;
        if (!(kn > 0)) return true;
        float jn = vn < 0 ? -vn / kn : 0;
        float keBefore = b.KineticEnergy + (other?.KineticEnergy ?? 0);
        if (jn > 0) ApplyBodyImpulse(b, other, jn * nx, jn * ny, 0, 0, rbx, rby, ima, 0, imb, iib, px, py);
        // Coulomb friction on the sliding velocity, bounded by mu times (stop + weight), through the body's centre (the
        // spin stays zero; the reaction acts on the same line).
        {
            float tx = -ny, ty = nx;
            float qbx = 0, qby = 0;
            if (other != null) { qbx = b.X - other.X; qby = b.Y - other.Y; vbx = other.Vx - other.Omega * qby; vby = other.Vy + other.Omega * qbx; }
            float vt = (b.Vx - vbx) * tx + (b.Vy - vby) * ty;
            float rbt = qbx * ty - qby * tx;
            float kt = ima + imb + rbt * rbt * iib;
            float mu = MathF.Sqrt(Mats[matA].Friction * Mats[matB].Friction);
            float jt = kt > 0 ? Math.Clamp(-vt / kt, -mu * (jn + jw), mu * (jn + jw)) : 0;
            if (jt != 0) ApplyBodyImpulse(b, other, jt * tx, jt * ty, 0, 0, qbx, qby, ima, 0, imb, iib, b.X, b.Y);
        }
        float loss = Math.Max(0, keBefore - (b.KineticEnergy + (other?.KineticEnergy ?? 0)));
        b.E[staticPartner ? ct.FirstStaticBodyCell : ct.FirstBodyCellForOther] += 0.5f * loss;
        if (staticPartner) W.Energy[ct.FirstStatic] += 0.5f * loss;
        else { other!.E[NearestCell(other, cx, cy)] += 0.5f * loss; other.Sleeping = false; other.QuietSteps = 0; }
        JamStops++;
        return true;
    }

    /// <summary>Cells of a body that have left the grid leave the scene (booked as outflow). False if nothing is left.</summary>
    private bool ClipBodyToGrid(Body b)
    {
        float x0 = W.OX, x1 = x0 + W.WM, y0 = W.OY, y1 = y0 + W.HM;
        if (b.X - b.Radius >= x0 && b.X + b.Radius <= x1 && b.Y - b.Radius >= y0 && b.Y + b.Radius <= y1) return true;
        // Approaching from outside (moving toward the grid centre): not clipped, it is still on its way in.
        float gx = 0.5f * (x0 + x1) - b.X, gy = 0.5f * (y0 + y1) - b.Y;
        if (gx * b.Vx + gy * b.Vy > 0 && _projectileMass.ContainsKey(b.Id) && b.Mass >= _projectileMass[b.Id] * (1 - 1e-5f)) return true; // float trial: was 1 - 1e-12
        var keep = new List<int>();
        float c = MathF.Cos(b.Angle), s = MathF.Sin(b.Angle);
        float self = b.CellSize * b.CellSize / 6.0f;
        for (int k = 0; k < b.Count; k++)
        {
            float wx = b.X + c * b.Lx[k] - s * b.Ly[k], wy = b.Y + s * b.Lx[k] + c * b.Ly[k];
            if (wx >= x0 && wx < x1 && wy >= y0 && wy < y1) { keep.Add(k); continue; }
            float vx = b.Vx - b.Omega * (wy - b.Y), vy = b.Vy + b.Omega * (wx - b.X);
            float m = b.M[k];
            float e = b.E[k] + 0.5f * m * (vx * vx + vy * vy) + 0.5f * m * self * b.Omega * b.Omega + (HasGravity ? m * PotentialAt(wx, wy) : 0);
            BookOutflow(m, e, vx, vy, wx, wy);
            InjL -= m * self * b.Omega; // the cell's own spin
        }
        if (keep.Count == b.Count) return true;
        if (keep.Count == 0) { RemoveBody(b); return false; }
        UnstampBody(b);
        // Remaining cells keep their velocities: new COM velocity from the old rigid motion.
        float ox = b.X, oy = b.Y;
        b.Compact(keep);
        b.RecomputeMassProperties();
        b.Vx -= b.Omega * (b.Y - oy); b.Vy += b.Omega * (b.X - ox);
        return true;
    }

    /// <summary>Nothing with mass lives outside the grid (brief §1.2): a projectile whose requested start lies (partly)
    /// outside the grid starts instead where its straight path is first fully inside, half a cell in from the edge,
    /// with the same velocity. If the path never enters the grid the start is left as asked.</summary>
    private (double, double) StartInsideGrid(ProjectileSpec p, List<(double X, double Y)> localOutline, double sx, double sy)
    {
        // Float trial: launch geometry, stays double (harness values).
        double r = 0;
        foreach (var (x, y) in localOutline) r = Math.Max(r, Math.Sqrt(x * x + y * y));
        double m = r + 0.5 * W.Cell;
        double x0 = W.Grid.OriginXM + m, x1 = W.Grid.OriginXM + W.Grid.WidthM - m;
        double y0 = W.Grid.OriginYM + m, y1 = W.Grid.OriginYM + W.Grid.HeightM - m;
        if (sx >= x0 && sx <= x1 && sy >= y0 && sy <= y1) return (sx, sy);
        var (vx, vy) = EventGeometry.ProjectileVelocity(p);
        double v = Math.Sqrt(vx * vx + vy * vy);
        if (v <= 0 || x0 > x1 || y0 > y1) return (sx, sy);
        double dx = vx / v, dy = vy / v;
        // Slab intersection of the ray with the shrunk grid box.
        double tIn = 0, tOut = double.PositiveInfinity;
        void Slab(double s, double d, double lo, double hi)
        {
            if (Math.Abs(d) < 1e-15) { if (s < lo || s > hi) tIn = double.PositiveInfinity; return; }
            double a = (lo - s) / d, b = (hi - s) / d;
            tIn = Math.Max(tIn, Math.Min(a, b)); tOut = Math.Min(tOut, Math.Max(a, b));
        }
        Slab(sx, dx, x0, x1); Slab(sy, dy, y0, y1);
        if (!(tIn <= tOut) || double.IsInfinity(tIn)) return (sx, sy);
        return (sx + dx * tIn, sy + dy * tIn);
    }

    private bool _contactSeparating;

    private bool BodyOutsideGrid(Body b)
    {
        float x0 = W.OX, x1 = x0 + W.WM, y0 = W.OY, y1 = y0 + W.HM;
        float r = b.Radius;
        return b.X + r < x0 || b.X - r > x1 || b.Y + r < y0 || b.Y - r > y1;
    }

    internal void RemoveBody(Body b)
    {
        UnstampBody(b);
        Bodies.Remove(b);
        foreach (var ev in Events) ev.Owned.Remove(b);
    }

    // ------------------------------------------------------------------ stamping and overlap

    internal void StampBody(Body b)
    {
        b.Stamped.Clear();
        float c = MathF.Cos(b.Angle), s = MathF.Sin(b.Angle);
        for (int k = 0; k < b.Count; k++)
        {
            float wx = b.X + c * b.Lx[k] - s * b.Ly[k], wy = b.Y + s * b.Lx[k] + c * b.Ly[k];
            if (!W.CellAt(wx, wy, out int x, out int y)) continue;
            int g = W.Idx(x, y);
            if (W.BodyAt[g] == 0) { W.BodyAt[g] = b.Id; b.Stamped.Add(g); }
            else if (W.BodyAt[g] == b.Id) { }
            else b.Stamped.Add(~g); // shares the cell with another body (overlay shows the heavier)
        }
    }

    internal void UnstampBody(Body b)
    {
        foreach (int g in b.Stamped)
            if (g >= 0 && W.BodyAt[g] == b.Id) W.BodyAt[g] = 0;
        b.Stamped.Clear();
    }

    internal struct OverlapInfo
    {
        public int Count;
        public float Sx, Sy;          // sum of overlapping body-cell positions
        public int StaticCount, FirstStatic, FirstStaticBodyCell;
        public int OtherBody, OtherBodyCount, FirstOtherCell, FirstBodyCellForOther;
        public int RegionEvent, RegionCount;
        public bool LooseStatic;       // touched static matter that is granular, liquid or not anchored
    }

    internal OverlapInfo FindOverlap(Body b)
    {
        var o = new OverlapInfo { FirstStatic = -1, FirstOtherCell = -1 };
        float c = MathF.Cos(b.Angle), s = MathF.Sin(b.Angle);
        for (int k = 0; k < b.Count; k++)
        {
            float wx = b.X + c * b.Lx[k] - s * b.Ly[k], wy = b.Y + s * b.Lx[k] + c * b.Ly[k];
            if (!W.CellAt(wx, wy, out int x, out int y)) continue;
            int g = W.Idx(x, y);
            int owner = W.TileOwner[W.TileOf(x, y)];
            bool hit = false;
            if (owner != 0 && ParticlesIn(g))
            {
                o.RegionEvent = owner; o.RegionCount++; hit = true;
            }
            else if (owner != 0) { }
            else if (W.Kind[g] != CellKind.Empty)
            {
                if (o.StaticCount == 0) { o.FirstStatic = g; o.FirstStaticBodyCell = k; }
                o.StaticCount++; hit = true;
                if (W.Kind[g] != CellKind.Solid || (W.Flags[g] & CellFlags.Anchored) == 0) o.LooseStatic = true;
            }
            else if (W.BodyAt[g] != 0 && W.BodyAt[g] != b.Id)
            {
                if (o.OtherBodyCount == 0) { o.OtherBody = W.BodyAt[g]; o.FirstOtherCell = g; o.FirstBodyCellForOther = k; }
                if (W.BodyAt[g] == o.OtherBody) o.OtherBodyCount++;
                hit = true;
            }
            if (hit) { o.Count++; o.Sx += wx; o.Sy += wy; }
        }
        return o;
    }

    // ------------------------------------------------------------------ contacts

    /// <summary>Velocity below which two materials meet elastically: yield stress over the contact impedance.</summary>
    internal float YieldVelocity(int ma, int mb, bool liquidA = false, bool liquidB = false)
    {
        if (liquidA && liquidB) return float.PositiveInfinity;
        var a = Mats[ma]; var b = Mats[mb];
        float za = liquidA ? a.LiquidDensity * a.LiquidSoundSpeed : a.Impedance, zb = liquidB ? b.LiquidDensity * b.LiquidSoundSpeed : b.Impedance;
        if (za <= 0 || zb <= 0) return 0;
        float zeff = za * zb / (za + zb);
        float y = liquidA ? b.YieldPa : liquidB ? a.YieldPa : Math.Min(a.YieldPa, b.YieldPa);
        return y / zeff;
    }

    /// <summary>
    /// Liquid body a joins liquid body b: its mass and heat go into b's nearest cell of the same material; momentum and
    /// angular momentum are kept; the kinetic energy lost in the merge becomes heat. False (nothing done) if b has no
    /// cell of a's material or the merge would need energy.
    /// </summary>
    private bool MergeLiquidInto(Body a, Body b)
    {
        int mat = a.DominantMaterial();
        for (int k = 0; k < a.Count; k++) if (a.Mat[k] != mat) return false;
        int best = -1; float bd = float.MaxValue;
        for (int k = 0; k < b.Count; k++)
        {
            if (b.Mat[k] != mat) continue;
            var (wx, wy) = b.CellWorld(k);
            float d = (wx - a.X) * (wx - a.X) + (wy - a.Y) * (wy - a.Y);
            if (d < bd) { bd = d; best = k; }
        }
        if (best < 0) return false;
        float ma = a.Mass, mb = b.Mass, m = ma + mb;
        if (ma <= 0 || mb <= 0) return false;
        float ke0 = a.KineticEnergy + b.KineticEnergy;
        float px = ma * a.Vx + mb * b.Vx, py = ma * a.Vy + mb * b.Vy;
        // trial: the merged body
        float bx = b.X, by = b.Y, bvx = b.Vx, bvy = b.Vy, bom = b.Omega, bm = b.M[best];
        // Float trial: angular momentum about b's position, not the world origin (same result, as the momentum is
        // conserved; about the origin a float loses the spin part to cancellation of terms ~ m x v at metres).
        float l = a.Inertia * a.Omega + ma * ((a.X - bx) * a.Vy - (a.Y - by) * a.Vx) + b.Inertia * b.Omega;
        UnstampBody(b);
        b.M[best] += ma;
        b.RecomputeMassProperties();
        float vx = px / m, vy = py / m;
        float om = b.Inertia > 0 ? (l - m * ((b.X - bx) * vy - (b.Y - by) * vx)) / b.Inertia : 0;
        float ke1 = 0.5f * m * (vx * vx + vy * vy) + 0.5f * b.Inertia * om * om;
        if (ke1 > ke0 + 1e-6f * Math.Max(1, ke0)) // float trial: was 1e-12 (double rounding)
        {
            b.M[best] = bm; b.RecomputeMassProperties(); b.X = bx; b.Y = by; b.Vx = bvx; b.Vy = bvy; b.Omega = bom;
            StampBody(b);
            return false;
        }
        b.Vx = vx; b.Vy = vy; b.Omega = om;
        b.E[best] += a.InternalEnergy + (ke0 - ke1);
        for (int k = 0; k < a.Count; k++) b.PeakT[best] = Math.Max(b.PeakT[best], a.PeakT[k]);
        b.Sleeping = false;
        RemoveBody(a);
        StampBody(b);
        LiquidMerges++;
        Version++;
        return true;
    }

    public int LiquidMerges;

    private static bool AllLiquidBody(Body b)
    {
        if (b.Count == 0) return false;
        for (int k = 0; k < b.Count; k++) if (b.CKind[k] != CellKind.Liquid) return false;
        return true;
    }

    /// <summary>Handle a body that would overlap something. Returns false if the body was consumed (became particles).</summary>
    private bool ResolveBodyContact(Body b, OverlapInfo o, SimEvent? ev)
    {
        float cx = o.Sx / o.Count, cy = o.Sy / o.Count;
        // Joining an active event region: the body becomes particles of that event.
        if (o.RegionCount > 0)
        {
            var target = FindEvent(o.RegionEvent);
            if (target != null)
            {
                if (AuditTrace) TraceLog.Add($"JOIN t={Time:E4} pc={PClock:E4} body {b.Id} {b.Kind} m={b.Mass:E3} v=({b.Vx:F1},{b.Vy:F1}) at ({b.X:F3},{b.Y:F3}) clock {b.Clock:E4} cells {o.RegionCount}/{b.Count} ev {b.EventId}->{target.Id}");
                if (ev != null && ev != target && ev.Active) MergeEvents(target, ev);
                StartParticleMode(target, b, cx, cy);
                return false;
            }
        }
        Body? other = null;
        bool staticPartner = o.StaticCount >= o.OtherBodyCount;
        // Spilled liquid rejoins the static matter it touches (a pool, a wall it wets) instead of bouncing or raising
        // an event: in zero G a cloud of slow droplets would otherwise keep the event solver busy for ever.
        if (ev == null && b.EventId == 0 && staticPartner && LiquidBodyRejoins(b)) return false;
        if (!staticPartner) other = FindBody(o.OtherBody);
        // Two drops of the same liquid that touch coalesce (the moving one joins the other).
        if (other != null && ev == null && b.EventId == 0 && other.EventId == 0 && AllLiquidBody(b) && AllLiquidBody(other) && MergeLiquidInto(b, other))
            return false;
        if (staticPartner && o.LooseStatic)
        {
            // Unanchored solids become a body first; granular matter goes to the event solver. A static liquid is met like
            // any partner below: the event solver only if the impact pressure beats the solid side's yield.
            int g = o.FirstStatic;
            if (W.Kind[g] == CellKind.Solid && (W.Flags[g] & CellFlags.Anchored) == 0)
            {
                other = FreeStaticClusterToBody(g);
                staticPartner = other == null;
            }
            else if (W.Kind[g] != CellKind.Liquid)
            {
                var evp = OwnEventNear(ev, b, cx, cy) ?? NewContactEvent(b, $"into loose {W.Kind[g]} {Mats[W.Mat[g]].Name}");
                StartParticleMode(evp, b, cx, cy);
                return false;
            }
        }
        // Contact normal from the partner's occupancy around the contact point.
        var (nx, ny) = ContactNormal(cx, cy, b, other);
        float rax = cx - b.X, ray = cy - b.Y;
        float vax = b.Vx - b.Omega * ray, vay = b.Vy + b.Omega * rax;
        float vbx = 0, vby = 0, rbx = 0, rby = 0;
        if (other != null)
        {
            rbx = cx - other.X; rby = cy - other.Y;
            vbx = other.Vx - other.Omega * rby; vby = other.Vy + other.Omega * rbx;
        }
        float vrx = vax - vbx, vry = vay - vby;
        if (nx == 0 && ny == 0)
        {
            float vr = MathF.Sqrt(vrx * vrx + vry * vry);
            if (vr < 1e-12f) return true;
            nx = -vrx / vr; ny = -vry / vr;
        }
        float vn = vrx * nx + vry * ny; // < 0 approaching
        if (vn >= 0) { _contactSeparating = true; return true; }
        int matA = o.FirstStatic >= 0 && staticPartner ? b.Mat[o.FirstStaticBodyCell] : b.DominantMaterial();
        int matB = staticPartner ? W.Mat[o.FirstStatic] : other!.DominantMaterial();
        if (!staticPartner && other != null && o.FirstBodyCellForOther >= 0) matA = b.Mat[o.FirstBodyCellForOther];
        // A liquid has no strength of its own: against a liquid the event solver is needed only when the impact
        // pressure z_eff v exceeds the solid partner's yield (liquid on liquid: never; the drops merge or rejoin).
        bool liqA = AllLiquidBody(b), liqB = staticPartner ? o.FirstStatic >= 0 && W.Kind[o.FirstStatic] == CellKind.Liquid : other != null && AllLiquidBody(other);
        float vy = YieldVelocity(matA, matB, liqA, liqB);
        if (-vn > vy)
        {
            // Beyond the elastic limit: the event solver resolves the contact cell by cell.
            var evp = OwnEventNear(ev, b, cx, cy) ?? (other?.EventId > 0 ? FindEvent(other.EventId) : null) ?? NewContactEvent(b, $"{Mats[matA].Name} on {Mats[matB].Name} at {-vn:F0} m/s (yield {vy:F1})");
            if (other != null)
            {
                if (other.EventId != 0 && other.EventId != evp.Id && FindEvent(other.EventId) is { } oe && oe.Active) MergeEvents(evp, oe);
                StartParticleMode(evp, other, cx, cy, corridor: false);
            }
            StartParticleMode(evp, b, cx, cy);
            return false;
        }
        // Rigid impulse with restitution and Coulomb friction (both from the material data).
        if (ev != null) MarkContact(ev);
        float e = liqA || liqB ? 0 : MathF.Sqrt(Math.Max(0, Mats[matA].Restitution) * Math.Max(0, Mats[matB].Restitution)); // a liquid does not bounce
        // Resting contact: an approach slower than what one cell of free fall gives does not bounce (otherwise a
        // body on the floor micro-bounces forever at the sub-step scale and never sleeps).
        {
            var (gx0, gy0) = GravityAt(cx, cy);
            float g0 = MathF.Sqrt(gx0 * gx0 + gy0 * gy0);
            if (g0 > 0 && -vn < MathF.Sqrt(2 * g0 * W.Cell)) e = 0;
        }
        float mu = MathF.Sqrt(Mats[matA].Friction * Mats[matB].Friction);
        float ima = b.Mass > 0 ? 1 / b.Mass : 0, iia = b.Inertia > 0 ? 1 / b.Inertia : 0;
        float imb = 0, iib = 0;
        if (other != null) { imb = other.Mass > 0 ? 1 / other.Mass : 0; iib = other.Inertia > 0 ? 1 / other.Inertia : 0; }
        float ran = rax * ny - ray * nx, rbn = rbx * ny - rby * nx;
        float kn = ima + imb + ran * ran * iia + rbn * rbn * iib;
        float jn = -(1 + e) * vn / kn;
        float keBefore = b.KineticEnergy + (other?.KineticEnergy ?? 0);
        // Normal impulse first, then friction on the updated velocities: each one alone can only remove energy.
        ApplyBodyImpulse(b, other, jn * nx, jn * ny, rax, ray, rbx, rby, ima, iia, imb, iib, cx, cy);
        vax = b.Vx - b.Omega * ray; vay = b.Vy + b.Omega * rax;
        if (other != null) { vbx = other.Vx - other.Omega * rby; vby = other.Vy + other.Omega * rbx; }
        vrx = vax - vbx; vry = vay - vby;
        float tx = -ny, ty = nx;
        float vt = vrx * tx + vry * ty;
        float rat = rax * ty - ray * tx, rbt = rbx * ty - rby * tx;
        float kt = ima + imb + rat * rat * iia + rbt * rbt * iib;
        float jt = kt > 0 ? Math.Clamp(-vt / kt, -mu * jn, mu * jn) : 0;
        if (jt != 0) ApplyBodyImpulse(b, other, jt * tx, jt * ty, rax, ray, rbx, rby, ima, iia, imb, iib, cx, cy);
        if (other != null) { other.Sleeping = false; other.QuietSteps = 0; }
        float keAfter = b.KineticEnergy + (other?.KineticEnergy ?? 0);
        float loss = Math.Max(0, keBefore - keAfter);
        // Heat goes to the touching cells of both sides.
        int kb = o.FirstStatic >= 0 && staticPartner ? o.FirstStaticBodyCell : Math.Max(0, o.FirstBodyCellForOther);
        b.E[kb] += 0.5f * loss;
        if (staticPartner) W.Energy[o.FirstStatic] += 0.5f * loss;
        else if (other != null) other.E[NearestCell(other, cx, cy)] += 0.5f * loss;
        return true;
    }

    /// <summary>First contact of an event: it is Running from now on; frames before this one are the approach.</summary>
    internal void MarkContact(SimEvent ev)
    {
        if (ev.Contacted) return;
        ev.Contacted = true;
        ev.State = EventState.Running;
        ev.ContactFrame = CadenceFrames(ev).Count;
    }

    private void ApplyBodyImpulse(Body b, Body? other, float jx, float jy, float rax, float ray, float rbx, float rby,
        float ima, float iia, float imb, float iib, float cx, float cy)
    {
        b.Vx += jx * ima; b.Vy += jy * ima; b.Omega += (rax * jy - ray * jx) * iia;
        if (other != null) { other.Vx -= jx * imb; other.Vy -= jy * imb; other.Omega -= (rbx * jy - rby * jx) * iib; }
        else { AnchorPx -= jx; AnchorPy -= jy; AnchorL -= cx * jy - cy * jx; }
    }

    /// <summary>
    /// The event that owns body b, if the contact at (x, y) is near that event's region; otherwise b leaves the event
    /// (a fragment that flew across the ship makes a new, local event instead of stretching the old one) and null.
    /// </summary>
    private SimEvent? OwnEventNear(SimEvent? ev, Body b, float x, float y)
    {
        if (ev == null || b.EventId != ev.Id || !FarFromRegion(ev, x, y)) return ev;
        ev.Owned.Remove(b);
        b.EventId = 0;
        ev.Related.Add(b.Id);
        return null;
    }

    /// <summary>True if no tile of the event's region lies within EventReachM of (x, y).</summary>
    internal bool FarFromRegion(SimEvent ev, float x, float y)
    {
        if (Cfg.EventReachM <= 0 || ev.Tiles.Count == 0) return false;
        if (!W.CellAt(x, y, out int cx, out int cy)) return true;
        int tx = cx / W.TileSize, ty = cy / W.TileSize;
        int rt = (int)MathF.Ceiling(Cfg.EventReachM / (W.TileSize * W.Cell));
        foreach (int t in ev.Tiles)
        {
            int ux = t % W.TilesX, uy = t / W.TilesX;
            if (Math.Abs(ux - tx) <= rt && Math.Abs(uy - ty) <= rt) return false;
        }
        return true;
    }

    private SimEvent NewContactEvent(Body b, string why)
    {
        // A slow-layer body hit something hard enough to need the event solver: a new event (brief: delayed failures
        // and loose-body impacts raise events).
        var spec = new ProjectileSpec { Name = $"impact of body {b.Id} ({b.Kind}, {b.Count} cells): {why}", Material = Mats[b.DominantMaterial()].Name, SpeedMs = b.Speed };
        var ev = NewEvent(spec);
        ev.Internal = true;
        ev.State = EventState.Running;
        ev.Rung = RungForCellSize(b.CellSize);
        ev.FinestRung = ev.Rung;
        ev.ProjWidth = MathF.Sqrt(b.Count) * b.CellSize;
        ev.Background = CaptureBackground();
        RecordFrame(ev, Time);
        TrimBackgrounds();
        return ev;
    }

    internal int RungForCellSize(float s) => Math.Clamp((int)MathF.Round(MathF.Log2(W.Cell / s)), 0, Cfg.MaxRung);

    internal static int NearestCell(Body b, float x, float y)
    {
        float c = MathF.Cos(b.Angle), s = MathF.Sin(b.Angle);
        int best = 0; float bd = float.MaxValue;
        for (int k = 0; k < b.Count; k++)
        {
            float wx = b.X + c * b.Lx[k] - s * b.Ly[k] - x, wy = b.Y + s * b.Lx[k] + c * b.Ly[k] - y;
            float d = wx * wx + wy * wy;
            if (d < bd) { bd = d; best = k; }
        }
        return best;
    }

    /// <summary>Unit normal pointing from the partner (static matter or another body) towards the body, at a contact point.</summary>
    private (float, float) ContactNormal(float cx, float cy, Body self, Body? other)
    {
        if (!W.CellAt(cx, cy, out int x0, out int y0)) return (0, 0);
        float sx = 0, sy = 0;
        int r = 3;
        // Cells whose centres lie within 2.5 cells of the contact point (a disc centred on the point itself, so a
        // contact on a cell edge or corner does not tilt the normal of a flat face).
        // Float trial: a point on a cell edge has cells exactly 2.5 cells away on both sides; float rounding kept one
        // side and dropped the other (a sideways normal for a head-on hit), so the ring on the boundary is left out.
        float r2 = 2.5f * W.Cell * 2.5f * W.Cell * (1 - 1e-4f);
        for (int y = y0 - r; y <= y0 + r; y++)
            for (int x = x0 - r; x <= x0 + r; x++)
            {
                if (!W.InGrid(x, y)) continue;
                int g = W.Idx(x, y);
                bool occ = other == null ? W.Kind[g] != CellKind.Empty : W.BodyAt[g] == other.Id;
                if (!occ) continue;
                var (wx, wy) = W.Centre(x, y);
                if ((wx - cx) * (wx - cx) + (wy - cy) * (wy - cy) > r2) continue;
                sx += wx - cx; sy += wy - cy;
            }
        float l = MathF.Sqrt(sx * sx + sy * sy);
        // Float trial: a symmetric neighbourhood cancels to ~1e-7 cell in float (was 1e-9 cell, below float rounding,
        // which turned a head-on hit into a sideways graze); a real normal sums to at least about half a cell.
        if (l < 1e-3f * W.Cell) return (0, 0);
        return (-sx / l, -sy / l);
    }

    /// <summary>A resting unanchored solid cluster (bonded group not connected to anchored structure) becomes a body.</summary>
    private Body? FreeStaticClusterToBody(int start)
    {
        var cells = new List<int>();
        var seen = new HashSet<int> { start };
        var stack = new Stack<int>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            int c = stack.Pop();
            if ((W.Flags[c] & CellFlags.Anchored) != 0) return null;
            cells.Add(c);
            int x = c % W.W, y = c / W.W;
            for (int d = 0; d < 8; d++)
            {
                if ((W.Bonds[c] & (1 << d)) == 0) continue;
                int nx = x + World.DX[d], ny = y + World.DY[d];
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (W.Kind[j] == CellKind.Solid && seen.Add(j)) stack.Push(j);
            }
            if (cells.Count > 20000) return null;
        }
        var b = BodyFromCells(cells, BodyKind.Fragment);
        foreach (int c in cells) W.ClearCell(c);
        AddBody(b);
        return b;
    }

    internal SimEvent? FindEvent(int id)
    {
        if (id <= 0) return null;
        foreach (var e in Events) if (e.Id == id) return e;
        return null;
    }

    /// <summary>Fold event 'from' into 'into' (their regions touched).</summary>
    internal void MergeEvents(SimEvent into, SimEvent from)
    {
        if (into == from || !from.Active) return;
        foreach (var b in from.Owned) { b.EventId = into.Id; into.Owned.Add(b); }
        from.Owned.Clear();
        foreach (int t in from.Tiles) { W.TileOwner[t] = into.Id; into.Tiles.Add(t); }
        from.Tiles.Clear();
        for (int i = 0; i < P.Count; i++) if (P.Ev[i] == from.Id) P.Ev[i] = into.Id;
        if (_corridors.TryGetValue(from.Id, out var cs))
        {
            if (!_corridors.TryGetValue(into.Id, out var ci)) _corridors[into.Id] = ci = new List<Corridor>();
            ci.AddRange(cs);
        }
        into.Contacted |= from.Contacted;
        into.FinestRung = Math.Max(into.FinestRung, from.FinestRung);
        from.State = EventState.MergedInto;
        from.MergedInto = into.Id;
        from.TEnd = Time;
        RecordFrame(from, Math.Max(from.Clock, Time));
    }

    // ------------------------------------------------------------------ settling

    private void UpdateEventStates()
    {
        foreach (var ev in Events)
        {
            if (!ev.Active) continue;
            int np = ParticleCountOf(ev.Id);
            if (SimProf.On && Time - ev.T0 > 0.01f && (int)Math.Round(Time * 2000) % 40 == 0)
                Console.Error.WriteLine($"evdiag t={Time:F4} ev {ev.Id} np={np} owned={ev.Owned.Count} pst={ev.ParticleStartTime:E3} pclock={PClock:E3} state={ev.State} contacted={ev.Contacted} tiles={ev.Tiles.Count} internal={ev.Internal} " +
                    string.Join(",", ev.Owned.ConvertAll(b => $"b{b.Id}:{b.Kind}:{b.MaxPointSpeed:F1}m/s:c{b.InContact}")));
            if (ev.Contacted)
            {
                // Once the event's own particle work is done, its bodies (the projectile, fragments) belong to the slow
                // layer, which moves them with the same rigid-body rules; a later hard hit raises a new event.
                bool done = np == 0;
                for (int k = ev.Owned.Count - 1; k >= 0; k--)
                {
                    var b = ev.Owned[k];
                    // (Also once it has left the event's neighbourhood: its next hit is a new, local event.)
                    if (done || b.MaxPointSpeed < Cfg.FastBodySpeedMs && !b.InContact || FarFromRegion(ev, b.X, b.Y))
                    {
                        b.EventId = 0; b.Clock = Time;
                        ev.Related.Add(b.Id);
                        ev.Owned.RemoveAt(k);
                    }
                }
            }
            bool sourceOn = SourceActive(ev);
            if (sourceOn) MaybeRecordSourceFrame(ev);
            if (np == 0 && ev.Owned.Count == 0 && !sourceOn)
            {
                ev.State = EventState.Settled;
                ev.TEnd = Time;
                RecordFrame(ev, Time);
            }
            else ev.State = ev.Contacted || sourceOn && ev.Spec is not ProjectileSpec ? EventState.Running : EventState.Pending;
        }
    }

    internal int ParticleCountOf(int evId)
    {
        int n = 0;
        for (int i = 0; i < P.Count; i++) if (P.Ev[i] == evId && (P.Flags[i] & PFlags.Dead) == 0) n++;
        return n;
    }

    internal bool AnyParticles()
    {
        for (int i = 0; i < P.Count; i++) if ((P.Flags[i] & PFlags.Dead) == 0) return true;
        return false;
    }

    /// <summary>An all-liquid slow-layer body touching static matter slower than LiquidRejoinSpeedMs becomes static liquid
    /// cells where it is (its kinetic energy becomes heat, its momentum goes to the structure). Returns true if it did.</summary>
    private bool LiquidBodyRejoins(Body b)
    {
        if (b.Count == 0 || b.MaxPointSpeed > Cfg.LiquidRejoinSpeedMs) return false;
        for (int k = 0; k < b.Count; k++) if (b.CKind[k] != CellKind.Liquid) return false;
        float ke = b.KineticEnergy, m = b.Mass;
        float c = MathF.Cos(b.Angle), s = MathF.Sin(b.Angle);
        // the body's momentum and angular momentum go to the anchor (as for a particle that settles)
        AnchorPx += m * b.Vx; AnchorPy += m * b.Vy; AnchorL += m * (b.X * b.Vy - b.Y * b.Vx) + b.Inertia * b.Omega;
        for (int k = 0; k < b.Count; k++)
        {
            float wx = b.X + b.Lx[k] * c - b.Ly[k] * s, wy = b.Y + b.Lx[k] * s + b.Ly[k] * c;
            float mk = b.M[k], ek = b.E[k] + (m > 0 ? ke * mk / m : 0);
            if (!W.CellAt(wx, wy, out int x, out int y)) { BookOutflow(mk, ek + (HasGravity ? mk * PotentialAt(wx, wy) : 0), 0, 0, wx, wy); continue; }
            int mat = b.Mat[k];
            float cap = 1.3f * Mats[mat].LiquidDensity * W.CellVolume;
            int target = -1;
            for (int r = 0; r <= 4 && target < 0; r++)
                for (int dy = -r; dy <= r && target < 0; dy++)
                    for (int dx = -r; dx <= r && target < 0; dx++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                        int nx = x + dx, ny = y + dy;
                        if (!W.InGrid(nx, ny)) continue;
                        int j = W.Idx(nx, ny);
                        if (W.TileOwner[W.TileOf(nx, ny)] != 0 || W.BodyAt[j] != 0) continue;
                        if (W.Kind[j] == CellKind.Empty) target = j;
                        else if (W.Mat[j] == mat && W.Kind[j] == CellKind.Liquid && W.Mass[j] + mk <= cap) target = j;
                    }
            if (target < 0) target = W.Idx(x, y);
            if (W.Kind[target] == CellKind.Empty)
            {
                W.Mat[target] = (short)mat; W.Kind[target] = CellKind.Liquid; W.Comp[target] = b.Comp[k];
                W.Mass[target] = 0; W.Energy[target] = 0; W.Damage[target] = 0; W.PeakT[target] = 0;
                W.BondScale[target] = 1; W.Flags[target] = CellFlags.None; W.Vx[target] = 0; W.Vy[target] = 0;
                if (Gas.Total[target] > 0) DisplaceGas(target);
            }
            W.Mass[target] += mk;
            W.Energy[target] += ek;
            W.PeakT[target] = Math.Max(W.PeakT[target], b.PeakT[k]);
            if (HasGravity)
            {
                var (ccx, ccy) = W.Centre(target % W.W, target / W.W);
                W.Energy[target] += mk * (PotentialAt(wx, wy) - PotentialAt(ccx, ccy));
            }
            WakeGas(target);
        }
        LiquidRejoins++;
        RemoveBody(b);
        return true;
    }

    /// <summary>Liquid bodies that rejoined the static matter (diagnostic).</summary>
    public int LiquidRejoins;
}

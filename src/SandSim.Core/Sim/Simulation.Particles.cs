using System;
using System.Collections.Generic;
using SandSim.Core.Harness;
using SandSim.Core.Materials;

namespace SandSim.Core.Sim;

/// <summary>
/// The event solver. Matter in an event region is refined into particles (2^rung per base-cell edge) joined by
/// rigid-plastic bonds. Each sub-step applies pairwise impulses only (bonds and contacts), each of which cancels at
/// most the relative velocity along its normal, so momentum is exact and kinetic energy can only go down; what is lost
/// becomes heat in the two particles. Bond impulses are capped by the material's flow stress times the bond area; a
/// capped bond flows plastically and breaks at the material's failure strain. Pinned particles are anchored structure:
/// infinite mass until the impulse they must absorb in a sub-step exceeds what their own bonds can hold.
/// </summary>
public sealed partial class Simulation
{
    public double PClock;
    public int PStep;

    private readonly Dictionary<int, List<int>> _cellMap = new(); // origin base cell -> particles refined from it
    private byte[] _regionBonds = Array.Empty<byte>();           // base bonds of region cells at activation

    // Scratch lists (reused, no allocation per sub-step).
    private readonly List<int> _dyn = new();
    private readonly List<int> _actBonds = new();
    private int[] _bondStamp = Array.Empty<int>();
    private int _bondStampGen;
    private readonly List<int> _pairI = new(), _pairJ = new();
    private readonly List<int> _newlyFree = new();
    private int[] _hashHead = Array.Empty<int>();
    private int[] _hashNext = Array.Empty<int>();
    private readonly List<int> _cand = new();
    private float[] _yieldV = Array.Empty<float>();

    private byte[] RegionBonds
    {
        get
        {
            if (_regionBonds.Length != W.N) _regionBonds = new byte[W.N];
            return _regionBonds;
        }
    }

    // ------------------------------------------------------------------ starting particle mode

    internal void StartParticleMode(SimEvent ev, Body b, float cx, float cy, bool corridor = true)
    {
        if (!AnyParticles()) PClock = Math.Max(b.Clock, Time);
        MarkContact(ev);
        ev.ImpactSpeed = Math.Max(ev.ImpactSpeed, b.MaxPointSpeed);
        ev.ImpactEnergy = Math.Max(ev.ImpactEnergy, b.KineticEnergy);
        if (double.IsNaN(ev.ParticleStartTime)) ev.ParticleStartTime = PClock;
        if (float.IsNaN(ev.OriginX)) { ev.OriginX = cx; ev.OriginY = cy; }
        if (corridor)
        {
            float sp = b.Speed;
            float dx = sp > 0 ? b.Vx / sp : 0, dy = sp > 0 ? b.Vy / sp : 0;
            int rung = Math.Max(RungForCellSize(b.CellSize), b.Kind == BodyKind.Projectile ? ev.Rung : 0);
            float width = b.Kind == BodyKind.Projectile && ev.ProjWidth > 0 ? ev.ProjWidth : MathF.Sqrt(b.Count) * b.CellSize;
            AddCorridor(ev, new Corridor(cx, cy, dx, dy, width, rung));
            ev.FinestRung = Math.Max(ev.FinestRung, rung);
        }
        if (b.EventId != 0 && b.EventId != ev.Id && FindEvent(b.EventId) is { } other && other.Active) MergeEvents(ev, other);
        BodyToParticles(b, ev);
        RemoveBody(b);
        Trace("body->particles");
        float width2 = corridor ? Math.Max(ev.ProjWidth, MathF.Sqrt(b.Count) * b.CellSize) : 0;
        float r0 = Math.Max(1.5f * W.TileSize * W.Cell, 2 * width2);
        ActivateTilesAround(ev, cx, cy, r0);
        Trace("activate");
        Version++;
    }

    private void AddCorridor(SimEvent ev, Corridor c)
    {
        if (!_corridors.TryGetValue(ev.Id, out var list)) _corridors[ev.Id] = list = new List<Corridor>();
        list.Add(c);
    }

    internal int RungForCell(SimEvent ev, int x, int y)
    {
        if (!_corridors.TryGetValue(ev.Id, out var list)) return 0;
        var (px, py) = W.Centre(x, y);
        int best = 0;
        foreach (var c in list)
        {
            float rx = px - c.X, ry = py - c.Y;
            float t = rx * c.Dx + ry * c.Dy;
            float d;
            if (c.Dx == 0 && c.Dy == 0 || t < -2 * W.Cell) d = MathF.Sqrt(rx * rx + ry * ry);
            else d = Math.Abs(rx * c.Dy - ry * c.Dx);
            float r1 = Math.Max(Cfg.FineCorridorProjectileWidths * c.Width, Cfg.FineCorridorMinM);
            int r = d <= r1 ? c.Rung : c.Rung - (int)MathF.Ceiling(MathF.Log2(d / r1));
            best = Math.Max(best, r);
        }
        return Math.Clamp(best, 0, Cfg.MaxRung);
    }

    // ------------------------------------------------------------------ refinement (activation)

    internal void ActivateTilesAround(SimEvent ev, float x, float y, float radius)
    {
        W.CellAt(x - radius, y + radius, out int x0, out int y0);
        W.CellAt(x + radius, y - radius, out int x1, out int y1);
        x0 = Math.Clamp(x0, 0, W.W - 1); x1 = Math.Clamp(x1, 0, W.W - 1);
        y0 = Math.Clamp(y0, 0, W.H - 1); y1 = Math.Clamp(y1, 0, W.H - 1);
        int tx0 = x0 / W.TileSize, tx1 = x1 / W.TileSize, ty0 = y0 / W.TileSize, ty1 = y1 / W.TileSize;
        for (int ty = ty0; ty <= ty1; ty++)
            for (int tx = tx0; tx <= tx1; tx++)
                EnsureTileActive(ev, ty * W.TilesX + tx);
    }

    internal void EnsureTileActive(SimEvent ev, int t)
    {
        int owner = W.TileOwner[t];
        if (owner == ev.Id) return;
        if (owner != 0)
        {
            var other = FindEvent(owner);
            if (other != null && other.Active) { MergeEvents(ev, other); return; }
        }
        ActivateTile(ev, t);
    }

    private readonly List<int> _newParticles = new();
    private readonly List<int> _bodiesInTile = new();

    private void ActivateTile(SimEvent ev, int t)
    {
        W.TileOwner[t] = ev.Id;
        ev.Tiles.Add(t);
        ev.PeakTiles = Math.Max(ev.PeakTiles, ev.Tiles.Count);
        int tx = t % W.TilesX, ty = t / W.TilesX;
        int xs = tx * W.TileSize, ys = ty * W.TileSize;
        int xe = Math.Min(W.W, xs + W.TileSize), ye = Math.Min(W.H, ys + W.TileSize);
        _newParticles.Clear();
        _bodiesInTile.Clear();
        int firstNew = P.Count;
        var rb = RegionBonds;
        if (Cfg.SleepEnabled)
            for (int y = ys; y < ye; y++)
                for (int x = xs; x < xe; x++) ClassifyPiece(W.Idx(x, y));
        // Particle budget: once the event solver holds many particles, newly reached matter is refined less.
        int live = LiveParticleCount();
        int rungCap = Cfg.ParticleBudget <= 0 || live <= Cfg.ParticleBudget ? Cfg.MaxRung : live <= 2 * Cfg.ParticleBudget ? 1 : 0;
        if (rungCap < Cfg.MaxRung) BudgetCappedTiles++;
        for (int y = ys; y < ye; y++)
            for (int x = xs; x < xe; x++)
            {
                int c = W.Idx(x, y);
                if (W.BodyAt[c] != 0 && !_bodiesInTile.Contains(W.BodyAt[c])) _bodiesInTile.Add(W.BodyAt[c]);
                if (W.Kind[c] == CellKind.Empty) continue;
                rb[c] = W.Bonds[c];
                int rung = Math.Min(rungCap, RungForCell(ev, x, y));
                // A partly filled cell (a feature thinner than the base cell) near the action is refined until its
                // covered part is at least two particles thick.
                if (rung > 0 && W.IsPartial(c))
                {
                    float thin = Math.Min(W.Sub[4 * c + 1] - W.Sub[4 * c], W.Sub[4 * c + 3] - W.Sub[4 * c + 2]);
                    rung = Math.Clamp(Math.Max(rung, (int)MathF.Ceiling(MathF.Log2(2 / Math.Max(thin, 1e-3f)) - 1e-4f)), 0, rungCap);
                    ev.FinestRung = Math.Max(ev.FinestRung, rung);
                }
                CreateCellParticles(ev, c, x, y, rung);
                // Empty the base cell; neighbours outside the region keep their bond bits toward it.
                W.Mat[c] = 0; W.Kind[c] = CellKind.Empty; W.Mass[c] = 0; W.Energy[c] = 0; W.Bonds[c] = 0;
                W.Vx[c] = 0; W.Vy[c] = 0; W.Damage[c] = 0;
            }
        BondNewParticles(firstNew);
        foreach (int id in _bodiesInTile)
        {
            var b = FindBody(id);
            if (b == null) continue;
            if (b.EventId != 0 && b.EventId != ev.Id && FindEvent(b.EventId) is { } oe && oe.Active) MergeEvents(ev, oe);
            int first = P.Count;
            BodyToParticles(b, ev);
            if (Cfg.SleepEnabled && (b.Sleeping || b.MaxPointSpeed <= Cfg.QuietSpeedMs))
                for (int i = first; i < P.Count; i++)
                {
                    if (!Cfg.SleepLiquids && (P.Flags[i] & PFlags.Liquid) != 0) continue;
                    SleepMotion(i); P.Flags[i] |= PFlags.Pinned | PFlags.Asleep;
                }
            RemoveBody(b);
        }
        ev.PeakParticles = Math.Max(ev.PeakParticles, P.Count);
        if (LiveParticleCount() > Cfg.MaxLiveParticles)
            throw new SimAbortException($"event {ev.Id}: refined region exceeds the cap of {Cfg.MaxLiveParticles} live particles");
        _liveDirty = true;
    }

    private int _liveCount;
    private bool _liveDirty = true;
    private int LiveParticleCount()
    {
        if (_liveDirty) { _liveCount = 0; for (int i = 0; i < P.Count; i++) if (P.Alive(i)) _liveCount++; _liveDirty = false; }
        return _liveCount;
    }

    private void CreateCellParticles(SimEvent ev, int c, int x, int y, int rung)
    {
        int k = 1 << rung;
        float s = W.Cell / k;
        float m = W.Mass[c] / (k * k), e = W.Energy[c] / (k * k);
        float left = W.OX + x * W.Cell, top = W.OY + (W.H - y) * W.Cell;
        PFlags f = PFlags.None;
        var kind = W.Kind[c];
        if (kind == CellKind.Liquid) f |= PFlags.Liquid;
        else if (kind == CellKind.Granular) f |= PFlags.Granular;
        else if ((W.Flags[c] & CellFlags.Anchored) != 0) f |= PFlags.Pinned | PFlags.FromAnchored;
        // Unanchored matter at rest: asleep until something reaches it (fragment budget).
        if ((f & PFlags.Pinned) == 0 && Cfg.SleepEnabled && (Cfg.SleepLiquids || (f & PFlags.Liquid) == 0)
            && W.Vx[c] * W.Vx[c] + W.Vy[c] * W.Vy[c] <= Cfg.QuietSpeedMs * Cfg.QuietSpeedMs)
            f |= PFlags.Pinned | PFlags.Asleep;
        if ((W.Flags[c] & CellFlags.Strap) != 0) f |= PFlags.Strap;
        if (!_cellMap.TryGetValue(c, out var list)) _cellMap[c] = list = new List<int>(k * k);
        float jit = Cfg.PositionJitterFraction * s;
        // Partly filled cell: only the fine positions inside its covered rectangle get matter (at least one).
        float sx0 = W.Sub[4 * c], sx1 = W.Sub[4 * c + 1], sy0 = W.Sub[4 * c + 2], sy1 = W.Sub[4 * c + 3];
        bool partial = k > 1 && W.IsPartial(c);
        bool In(int a, int b) { float u = (a + 0.5f) / k, v = (b + 0.5f) / k; return u >= sx0 && u <= sx1 && v >= sy0 && v <= sy1; }
        if (partial)
        {
            int cnt = 0;
            for (int b = 0; b < k; b++) for (int a = 0; a < k; a++) if (In(a, b)) cnt++;
            if (cnt == 0) partial = false; // thinner than one fine particle: spread as before
            else { m = W.Mass[c] / cnt; e = W.Energy[c] / cnt; }
        }
        for (int b = 0; b < k; b++)
            for (int a = 0; a < k; a++)
            {
                if (partial && !In(a, b)) continue;
                int i = P.Add();
                uint h = Hash((uint)c, (uint)(a + 64 * b), 0x9E37u);
                float jx = ((h & 0xFFFF) / 65535.0f * 2 - 1) * jit, jy = (((h >> 16) & 0xFFFF) / 65535.0f * 2 - 1) * jit;
                P.X[i] = left + (a + 0.5f) * s + jx;
                P.Y[i] = top - (b + 0.5f) * s + jy;
                P.Vx[i] = W.Vx[c]; P.Vy[i] = W.Vy[c];
                P.M[i] = m; P.E[i] = e; P.S[i] = (float)s;
                if ((f & PFlags.Asleep) != 0) SleepMotion(i);
                P.Mat[i] = W.Mat[c]; P.Comp[i] = W.Comp[c]; P.Dmg[i] = W.Damage[c]; P.PeakT[i] = W.PeakT[c];
                P.BondScale[i] = W.BondScale[c] > 0 ? W.BondScale[c] : 1f;
                P.Ev[i] = ev.Id; P.Origin[i] = c; P.Flags[i] = f; P.Tag[i] = 0; P.LastContactStep[i] = PStep;
                list.Add(i);
            }
    }

    /// <summary>Bond particles created since firstNew to each other and to still-pinned particles of neighbouring cells.</summary>
    private void BondNewParticles(int firstNew)
    {
        var rb = RegionBonds;
        for (int i = firstNew; i < P.Count; i++)
        {
            if ((P.Flags[i] & (PFlags.Liquid | PFlags.Granular)) != 0) continue;
            int ci = P.Origin[i];
            if (ci < 0) continue;
            int cx = ci % W.W, cy = ci / W.W;
            for (int dyc = -1; dyc <= 1; dyc++)
                for (int dxc = -1; dxc <= 1; dxc++)
                {
                    int nx = cx + dxc, ny = cy + dyc;
                    if (!W.InGrid(nx, ny)) continue;
                    int cj = W.Idx(nx, ny);
                    if (cj != ci)
                    {
                        int d = DirOf(dxc, dyc);
                        if ((rb[ci] & (1 << d)) == 0) continue;
                    }
                    if (!_cellMap.TryGetValue(cj, out var lst)) continue;
                    foreach (int j in lst)
                    {
                        if (j == i || !P.Alive(j)) continue;
                        bool jNew = j >= firstNew;
                        if (jNew && j < i) continue;
                        if ((P.Flags[j] & (PFlags.Liquid | PFlags.Granular)) != 0) continue;
                        if (!jNew && !P.Pinned(j)) continue;
                        TryBondAdjacent(i, j);
                    }
                }
        }
    }

    private static int DirOf(int dx, int dy)
    {
        for (int d = 0; d < 8; d++) if (World.DX[d] == dx && World.DY[d] == dy) return d;
        return -1;
    }

    private void TryBondAdjacent(int i, int j)
    {
        float si = P.S[i], sj = P.S[j];
        float smin = Math.Min(si, sj), half = 0.5f * (si + sj), tol = 0.2f * smin;
        float dx = Math.Abs(P.X[j] - P.X[i]), dy = Math.Abs(P.Y[j] - P.Y[i]);
        float ex = dx - half, ey = dy - half;
        bool diag;
        if (Math.Abs(ex) < tol && ey < -tol) diag = false;
        else if (Math.Abs(ey) < tol && ex < -tol) diag = false;
        else if (Math.Abs(ex) < tol && Math.Abs(ey) < tol) diag = true;
        else return;
        if (Bonded(i, j)) return;
        AddBond(i, j, diag, smin);
    }

    internal bool Bonded(int i, int j)
    {
        int o = i * ParticleSet.MaxBondsPerParticle;
        for (int k = 0; k < ParticleSet.MaxBondsPerParticle; k++)
        {
            int bk = P.BondSlots[o + k];
            if (bk < 0) continue;
            if (B.Alive[bk] && (B.A[bk] == j || B.B[bk] == j)) return true;
        }
        return false;
    }

    internal void AddBond(int i, int j, bool diag, float sharedLen)
    {
        int oi = FreeSlot(i), oj = FreeSlot(j);
        if (oi < 0 || oj < 0) return; // a particle with a full bond table: rare at rung boundaries, the pair stays unbonded
        PStructVersion++;
        float dx = P.X[j] - P.X[i], dy = P.Y[j] - P.Y[i];
        float len = (float)MathF.Sqrt(dx * dx + dy * dy);
        float area = (float)((diag ? Cfg.DiagonalBondAreaFraction : Cfg.AxialBondAreaFraction) * sharedLen * Depth);
        var md = Mats[P.Mat[i]];
        uint h = Hash((uint)(P.X[i] * 1e5f + P.X[j] * 3e5f), (uint)(P.Y[i] * 1e5f + P.Y[j] * 3e5f), (uint)P.Origin[i]);
        float u = ((h & 0xFFFFFF) + 0.5f) / 16777216.0f;
        float mod = Math.Max(1, md.WeibullModulus);
        float w = MathF.Pow(-MathF.Log(u), 1.0f / mod) / MathF.Exp(LogGamma(1 + 1.0f / mod));
        w = Math.Clamp(w, 0.3f, 2.0f);
        int k = B.Add(i, j, len, area, (float)w);
        P.BondSlots[oi] = k; P.BondSlots[oj] = k;
        P.NBond[i]++; P.NBond[j]++;
        P.NBond0[i]++; P.NBond0[j]++;
    }

    private int FreeSlot(int i)
    {
        int o = i * ParticleSet.MaxBondsPerParticle;
        for (int k = 0; k < ParticleSet.MaxBondsPerParticle; k++)
        {
            int bk = P.BondSlots[o + k];
            if (bk < 0 || !B.Alive[bk]) return o + k;
        }
        return -1;
    }

    /// <summary>A rigid body becomes particles of an event, on its own lattice, keeping its internal bonds.</summary>
    internal void BodyToParticles(Body b, SimEvent ev)
    {
        float c = MathF.Cos(b.Angle), s = MathF.Sin(b.Angle);
        int first = P.Count;
        var index = new Dictionary<(int, int), int>(b.Count);
        float sumMr2 = 0;
        for (int k = 0; k < b.Count; k++) sumMr2 += b.M[k] * (b.Lx[k] * b.Lx[k] + b.Ly[k] * b.Ly[k]);
        // Particles carry no spin of their own: keep the body's angular momentum exactly by scaling the rotational
        // velocity, paying the (small) extra kinetic energy out of the body's heat.
        float omega = b.Omega;
        float extraKe = 0;
        // (Only when the particles' own lever arms can carry the spin; a body whose cells all sit near its centre of
        // mass, e.g. one cell, would need an enormous orbital speed: it is treated like a single cell below.)
        if (sumMr2 > 0.5f * b.Inertia && b.Omega != 0)
        {
            omega = b.Omega * b.Inertia / sumMr2;
            extraKe = 0.5f * sumMr2 * omega * omega - 0.5f * b.Inertia * b.Omega * b.Omega;
        }
        else if (b.Omega != 0)
        {
            // A single cell cannot carry spin: its spin energy becomes heat and its spin angular momentum is booked as lost.
            extraKe = -0.5f * b.Inertia * b.Omega * b.Omega;
            InjL -= b.Inertia * b.Omega;
        }
        float eInt = b.InternalEnergy;
        for (int k = 0; k < b.Count; k++)
        {
            int i = P.Add();
            float rx = c * b.Lx[k] - s * b.Ly[k], ry = s * b.Lx[k] + c * b.Ly[k];
            P.X[i] = b.X + rx; P.Y[i] = b.Y + ry;
            P.Vx[i] = b.Vx - omega * ry; P.Vy[i] = b.Vy + omega * rx;
            P.M[i] = b.M[k];
            P.E[i] = b.E[k] - (eInt > 0 ? extraKe * b.E[k] / eInt : 0);
            P.S[i] = (float)b.CellSize;
            P.Mat[i] = b.Mat[k]; P.Comp[i] = b.Comp[k]; P.Dmg[i] = b.Damage[k]; P.PeakT[i] = b.PeakT[k];
            P.BondScale[i] = b.BondScale[k] > 0 ? b.BondScale[k] : 1f;
            P.Ev[i] = ev.Id; P.Origin[i] = -1; P.Tag[i] = b.Tag != 0 ? b.Tag : b.Id; P.LastContactStep[i] = PStep;
            PFlags f = PFlags.None;
            if (b.CKind[k] == CellKind.Liquid) f |= PFlags.Liquid;
            else if (b.CKind[k] == CellKind.Granular) f |= PFlags.Granular;
            if ((b.Flags[k] & CellFlags.Strap) != 0) f |= PFlags.Strap;
            P.Flags[i] = f;
            index[(b.Ix[k], b.Iy[k])] = i;
        }
        for (int k = 0; k < b.Count; k++)
        {
            for (int d = 0; d < 4; d++)
            {
                if ((b.Bonds[k] & (1 << d)) == 0) continue;
                if (!index.TryGetValue((b.Ix[k] + World.DX[d], b.Iy[k] + World.DY[d]), out int j)) continue;
                int i = index[(b.Ix[k], b.Iy[k])];
                AddBond(i, j, World.IsDiagonal(d), b.CellSize);
            }
        }
        ev.PeakParticles = Math.Max(ev.PeakParticles, P.Count);
        _liveDirty = true;
        if (AuditTrace)
        {
            float pe = 0;
            for (int i = first; i < P.Count; i++) pe += P.E[i] + 0.5f * P.M[i] * (P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
            TraceLog.Add($"body->particles {b.Id} n={b.Count} body total {b.InternalEnergy + b.KineticEnergy} -> particles {pe}; v=({b.Vx},{b.Vy}) w={b.Omega} I={b.Inertia} sumMr2={sumMr2}");
        }
    }

    // ------------------------------------------------------------------ stepping

    private (int, float) AdvanceParticles(double tEnd)
    {
        int n = 0;
        float minDt = float.PositiveInfinity;
        while (true)
        {
            if (!AnyParticles()) { PClock = Math.Max(PClock, tEnd); break; }
            long q0 = System.Diagnostics.Stopwatch.GetTimestamp();
            float h = ParticleDt();
            Prof(0, ref q0);
            if (float.IsPositiveInfinity(h))
            {
                // Nothing moves: every particle is pinned. Settle now.
                HandoffAll(force: true);
                continue;
            }
            if (PClock + h > tEnd + 1e-15f) break;
            _lastH = h;
            ParticleSubstep(h);
            q0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Trace("particle substep");
            PClock += h;
            AdvanceOwnedBodies(PClock, stopAtParticles: false);
            Prof(1, ref q0);
            n++;
            minDt = Math.Min(minDt, h);
            foreach (var ev in Events)
            {
                if (!ev.Active || ev.Tiles.Count == 0 && ParticleCountOfCached(ev.Id) == 0) continue;
                ev.SubSteps++;
                ev.MinDt = Math.Min(ev.MinDt, h);
                ev.Clock = Math.Max(ev.Clock, PClock);
                MaybeRecordFrame(ev, PClock);
            }
            Prof(2, ref q0);
            if (PStep % Math.Max(1, Cfg.ClusterCheckEvery) == 0) { CheckClusters(); Trace("cluster check"); }
            Prof(3, ref q0);
            if (PStatEnv && PStep % 1000 == 0)
            {
                int v1 = 0, v10 = 0, v100 = 0, free = 0, slowLiq = 0, slowHeld = 0, slowVap = 0, slowGran = 0;
                var mats = new Dictionary<string, int>();
                foreach (int i in _dyn)
                {
                    float v = MathF.Sqrt(P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
                    if (v < 1) v1++; else if (v < 10) v10++; else if (v < 100) v100++;
                    if (P.NBond[i] == 0) free++;
                    if (v < 10)
                    {
                        if ((P.Flags[i] & PFlags.Liquid) != 0) slowLiq++;
                        if ((P.Flags[i] & PFlags.Vapour) != 0) slowVap++;
                        if ((P.Flags[i] & PFlags.Granular) != 0) slowGran++;
                        if (i < _heldTouch.Length && PStep - _heldTouch[i] <= 2 * Cfg.ClusterCheckEvery) slowHeld++;
                        string mn = Mats[P.Mat[i]].Name; mats.TryGetValue(mn, out int q); mats[mn] = q + 1;
                    }
                }
                Console.Error.WriteLine($"pstat-slow liq={slowLiq} vap={slowVap} gran={slowGran} heldTouch={slowHeld} mats={string.Join(",", mats)}");
                Console.Error.WriteLine($"pstat-v <1:{v1} <10:{v10} <100:{v100} unbonded:{free} slept={ParticlesSlept} woken={ParticlesWoken} big={_bigAsleep.Count}/{_bigCells.Count} Pcount={P.Count} events={Events.FindAll(e => e.Active).Count}");
            }
            if (PStatEnv && PStep % 1000 == 0)
                Console.Error.WriteLine($"pstat t={PClock * 1e3:F4}ms h={h:E2} live={LiveParticleCount()} dyn={_dyn.Count} bonds={_actBonds.Count} pairs={_pairI.Count} vmax={_pVmax:F0} lim=({Mats[P.Mat[_hArg]].Name},s={P.S[_hArg]:E2},liq={(P.Flags[_hArg] & PFlags.Liquid) != 0}) step={PStep} wall={Environment.TickCount64 - _pstatT0}ms cand={(UseCContacts ? _cgridCand : _cand.Count)} hold={_holdCalls} capped={BudgetCappedTiles} prof=[{string.Join(",", Array.ConvertAll(_prof, x => (x * 1000 / System.Diagnostics.Stopwatch.Frequency).ToString()))}]");
            if (n > Cfg.MaxEventSubSteps)
                throw new SimAbortException($"event solver took more than {Cfg.MaxEventSubSteps} sub-steps in one call (runaway)");
        }
        CompactParticlesIfNeeded();
        return (n, minDt);
    }

    private static readonly bool PStatEnv = Environment.GetEnvironmentVariable("SANDSIM_PSTAT") == "1";
    private int _hArg;
    private readonly long[] _prof = new long[14];
    private void Prof(int k, ref long t0)
    {
        if (!PStatEnv && !SimProf.On) return;
        long t = System.Diagnostics.Stopwatch.GetTimestamp();
        _prof[k] += t - t0;
        SimProf.AddTicks(10 + k, t - t0);
        t0 = t;
    }
    private static readonly long _pstatT0 = Environment.TickCount64;

    private int ParticleCountOfCached(int ev)
    {
        for (int i = 0; i < P.Count; i++) if (P.Ev[i] == ev && P.Alive(i)) return 1;
        return 0;
    }

    private float ParticleDt()
    {
        float best = float.PositiveInfinity, vmax = 0;
        for (int i = 0; i < P.Count; i++)
        {
            var f = P.Flags[i];
            if ((f & (PFlags.Dead | PFlags.Pinned)) != 0) continue;
            var md = Mats[P.Mat[i]];
            float c = ((f & PFlags.Liquid) != 0 ? md.LiquidSoundSpeed : md.SoundSpeed) * Cfg.SoundSpeedStepFactor;
            float v = MathF.Sqrt(P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
            float h = P.S[i] / (v + c);
            if (h < best) { best = h; _hArg = i; }
            if (v > vmax) vmax = v;
        }
        _pVmax = vmax;
        return best * Cfg.Cfl;
    }

    private void ParticleSubstep(float h)
    {
        PStep++;
        long q0 = System.Diagnostics.Stopwatch.GetTimestamp();
        BuildParticleOccupancy(); // current, so nothing that reads it depends on the caller's outer step
        Prof(4, ref q0);
        // Dynamic particles and the bonds that touch them.
        if (UseCSolve) CollectDynC(); // C core (Simulation.NativeSolve.cs)
        else
        {
            _dyn.Clear();
            for (int i = 0; i < P.Count; i++) if ((P.Flags[i] & (PFlags.Dead | PFlags.Pinned)) == 0) _dyn.Add(i);
            CollectActiveBonds();
        }
        if (_heldTouch.Length < P.Count) Array.Resize(ref _heldTouch, Math.Max(P.Count, 2 * _heldTouch.Length));
        Prof(5, ref q0);
        // External field.
        if (HasGravity)
            foreach (int i in _dyn)
            {
                var (gx, gy) = GravityAt(P.X[i], P.Y[i]);
                P.Vx[i] += gx * h; P.Vy[i] += gy * h;
            }
        FindContacts(h);
        Prof(6, ref q0);
        if (UseCSolve) { SolveSubstepC(h, ref q0); goto drift; } // C core (Simulation.NativeSolve.cs)
        for (int k = 0; k < _actBonds.Count; k++) PrepareBond(_actBonds[k], h);
        Trace("gravity+contacts found");
        Prof(7, ref q0);
        for (int i = 0; i < P.Count; i++) { P.AbsX[i] = 0; P.AbsY[i] = 0; }
        int iters = Math.Max(1, Cfg.BondIterations);
        PartitionConstraints();
        for (int it = 0; it < iters; it++)
        {
            float e0 = AuditTrace || TraceLite ? PEnergy() : 0;
            long qb = PStatEnv || SimProf.On ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            float e1;
            if (_stripsOn)
            {
                // Strips first (in parallel; they share no particle), then the constraints across strip edges.
                SolveStrips(h, it == 0);
                Prof(12, ref qb);
                for (int n = 0; n < _bBonds.Count; n++) SolveBond(_bBonds[n], h);
                e1 = AuditTrace || TraceLite ? PEnergy() : 0;
                for (int n = 0; n < _bPairs.Count; n++) { int p = _bPairs[n]; SolveContact(_pairI[p], _pairJ[p], h, it == 0); }
                Prof(13, ref qb);
            }
            else
            {
                for (int k = 0; k < _actBonds.Count; k++) SolveBond(_actBonds[k], h);
                Prof(12, ref qb);
                e1 = AuditTrace || TraceLite ? PEnergy() : 0;
                for (int p = 0; p < _pairI.Count; p++) SolveContact(_pairI[p], _pairJ[p], h, it == 0);
                Prof(13, ref qb);
            }
            if (AuditTrace || TraceLite)
            {
                float e2 = PEnergy(), tol = TraceLite ? 1 : 1e-6f;
                if (e1 - e0 > tol) TraceLog.Add($"step {PStep} bonds it{it}: +{e1 - e0:E3}");
                if (e2 - e1 > tol) TraceLog.Add($"step {PStep} contacts it{it}: +{e2 - e1:E3}");
            }
            // Newly released particles join the dynamic set for the rest of the sub-step.
            if (_newlyFree.Count > 0)
            {
                foreach (int i in _newlyFree)
                {
                    _dyn.Add(i);
                    int before = _actBonds.Count;
                    AddBondsOf(i);
                    for (int k = before; k < _actBonds.Count; k++)
                    {
                        PrepareBond(_actBonds[k], h);
                        if (_stripsOn) _bBonds.Add(_actBonds[k]);
                    }
                }
                _newlyFree.Clear();
            }
        }
        drift:
        Prof(8, ref q0);
        // Drift.
        foreach (int i in _dyn)
        {
            if ((P.Flags[i] & PFlags.Pinned) != 0) continue;
            P.X[i] += P.Vx[i] * h; P.Y[i] += P.Vy[i] * h;
        }
        Trace("solve+drift");
        PostSubstep();
        Trace("bond failure, phase change, regions");
        Prof(9, ref q0);
    }

    private float PEnergy()
    {
        float e = 0;
        for (int i = 0; i < P.Count; i++) if (P.Alive(i)) e += P.E[i] + 0.5f * P.M[i] * (P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
        return e;
    }

    private void CollectActiveBonds()
    {
        if (_bondStamp.Length < B.Count) Array.Resize(ref _bondStamp, Math.Max(B.Count, _bondStamp.Length * 2));
        _bondStampGen++;
        if (_bondStampGen == int.MaxValue) { Array.Clear(_bondStamp); _bondStampGen = 1; }
        _actBonds.Clear();
        foreach (int i in _dyn) AddBondsOf(i);
    }

    private void AddBondsOf(int i)
    {
        if (_bondStamp.Length < B.Count) Array.Resize(ref _bondStamp, Math.Max(B.Count, _bondStamp.Length * 2));
        int o = i * ParticleSet.MaxBondsPerParticle;
        for (int s = 0; s < ParticleSet.MaxBondsPerParticle; s++)
        {
            int k = P.BondSlots[o + s];
            if (k < 0 || !B.Alive[k] || _bondStamp[k] == _bondStampGen) continue;
            _bondStamp[k] = _bondStampGen;
            _actBonds.Add(k);
            B.Acc[k] = 0;
        }
    }

    // ---- contacts

    private static long CellKey(long ix, long iy) => (ix * 73856093L) ^ (iy * 19349663L);

    private void FindContacts(float h)
    {
        _pairI.Clear(); _pairJ.Clear();
        if (_dyn.Count == 0) return;
        float sk = Cfg.ContactSkin;
        if (sk > 0)
        {
            // M6c: Verlet neighbour list. Pairs within rc + skin·(si + sj) are listed at a build and re-used while every
            // particle listed as dynamic has moved (plus its reach this step) less than skin·s since: the contacts found
            // are then exactly those a fresh search finds. Rebuilt when particles or bonds change.
            if (!VerletValid(h)) { BuildVerlet(sk); VerletBuilds++; } else VerletReuses++;
            long qf = System.Diagnostics.Stopwatch.GetTimestamp();
            FilterVerlet(h);
            Prof(11, ref qf);
            return;
        }
        FindContactsCore(h, 0, _pairI, _pairJ);
    }

    // ---- Verlet neighbour list (M6c)
    private int[] _vlStamp = Array.Empty<int>();
    private float[] _vlX0 = Array.Empty<float>(), _vlY0 = Array.Empty<float>();
    private int _vlGen, _vlVer = -1, _vlCount = -1;
    private ParticleSet? _vlP;
    private readonly List<int> _vlI = new(), _vlJ = new(), _vlDyn = new();
    /// <summary>Bumped whenever bonds are made or broken or particles are re-indexed (the neighbour list is then stale).</summary>
    internal int PStructVersion;
    public long VerletBuilds, VerletReuses;

    private bool VerletValid(float h)
    {
        if (_vlP != P || _vlCount != P.Count) { SimProf.AddTicks(35, 0); return false; }
        if (_vlVer != PStructVersion) { SimProf.AddTicks(36, 0); return false; }
        float sk = Cfg.ContactSkin;
        foreach (int i in _dyn) if (_vlStamp[i] != _vlGen) { SimProf.AddTicks(37, 0); return false; }
        foreach (int i in _vlDyn)
        {
            float dx = P.X[i] - _vlX0[i], dy = P.Y[i] - _vlY0[i];
            float v = (P.Flags[i] & PFlags.Pinned) != 0 ? 0 : Math.Abs(P.Vx[i]) + Math.Abs(P.Vy[i]);
            float room = sk * P.S[i] - v * h;
            if (room <= 0 || dx * dx + dy * dy >= room * room) { SimProf.AddTicks(38, 0); return false; }
        }
        SimProf.AddTicks(39, 0);
        return true;
    }

    private void BuildVerlet(float sk)
    {
        _vlI.Clear(); _vlJ.Clear(); _vlDyn.Clear();
        if (++_vlGen == int.MaxValue) { Array.Clear(_vlStamp); _vlGen = 1; }
        if (_vlStamp.Length < P.Count)
        {
            int cap = Math.Max(P.Count, _vlStamp.Length * 2);
            Array.Resize(ref _vlStamp, cap); Array.Resize(ref _vlX0, cap); Array.Resize(ref _vlY0, cap);
        }
        foreach (int i in _dyn) { _vlStamp[i] = _vlGen; _vlX0[i] = P.X[i]; _vlY0[i] = P.Y[i]; _vlDyn.Add(i); }
        FindContactsCore(0, sk, _vlI, _vlJ);
        _vlP = P; _vlVer = PStructVersion; _vlCount = P.Count;
    }

    private void FilterVerlet(float h)
    {
        int n = _vlI.Count;
        if (UseCContacts) { PairsC(PcFilter, n, h, 0, _pairI, _pairJ, Workers > 1 && n >= 8192); return; } // C core
        float cf = Cfg.ContactFraction;
        void Run(int a, int b, List<int> oi, List<int> oj)
        {
            for (int p = a; p < b; p++)
            {
                int i = _vlI[p], j = _vlJ[p];
                var fi = P.Flags[i]; var fj = P.Flags[j];
                if (((fi | fj) & PFlags.Dead) != 0) continue;
                if ((fi & fj & PFlags.Pinned) != 0) continue;
                float dx = P.X[j] - P.X[i], dy = P.Y[j] - P.Y[i];
                float rc = 0.5f * (P.S[i] + P.S[j]) * cf;
                float vrel = Math.Abs(P.Vx[j] - P.Vx[i]) + Math.Abs(P.Vy[j] - P.Vy[i]);
                float lim = rc + vrel * h;
                if (dx * dx + dy * dy >= lim * lim) continue;
                if ((fi & PFlags.Pinned) != 0) { oi.Add(j); oj.Add(i); } else { oi.Add(i); oj.Add(j); }
            }
        }
        if (Workers > 1 && n >= 8192)
        {
            int chunks = Math.Min(64, Workers * 4);
            while (_chunkI.Count < chunks) { _chunkI.Add(new List<int>()); _chunkJ.Add(new List<int>()); }
            System.Threading.Tasks.Parallel.For(0, chunks, _par, c =>
            {
                var oi = _chunkI[c]; var oj = _chunkJ[c];
                oi.Clear(); oj.Clear();
                Run((int)((long)n * c / chunks), (int)((long)n * (c + 1) / chunks), oi, oj);
            });
            for (int c = 0; c < chunks; c++) { _pairI.AddRange(_chunkI[c]); _pairJ.AddRange(_chunkJ[c]); }
        }
        else Run(0, n, _pairI, _pairJ);
    }

    /// <summary>Hash search for contact pairs of the dynamic particles; skin &gt; 0 lists pairs within rc + skin·(si+sj)
    /// regardless of speed (h = 0), for the Verlet list.</summary>
    private void FindContactsCore(float h, float skin, List<int> outPI, List<int> outPJ)
    {
        if (UseCContacts)
        {
            long qg = System.Diagnostics.Stopwatch.GetTimestamp();
            if (FindContactsGridC(h, skin, outPI, outPJ)) { Prof(11, ref qg); return; } // C core (Simulation.Native.cs)
        }
        // Candidates: dynamic particles and pinned particles on a free or damaged surface near them.
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue, smax = 0, vmax = 0;
        foreach (int i in _dyn)
        {
            minX = Math.Min(minX, P.X[i]); maxX = Math.Max(maxX, P.X[i]);
            minY = Math.Min(minY, P.Y[i]); maxY = Math.Max(maxY, P.Y[i]);
            smax = Math.Max(smax, P.S[i]);
            vmax = Math.Max(vmax, Math.Abs(P.Vx[i]) + Math.Abs(P.Vy[i]));
        }
        float reach = 2 * smax * (1 + skin) + vmax * h + W.Cell;
        minX -= reach; maxX += reach; minY -= reach; maxY += reach;
        long q0 = System.Diagnostics.Stopwatch.GetTimestamp();
        _cand.Clear();
        // Size classes (factor-2 bins): each class gets its own hash grid with cells as big as its largest particle,
        // so a fine particle next to coarse ones does not scan hundreds of tiny cells (and vice versa).
        if (_pClass.Length < P.Count)
        {
            int cap = Math.Max(P.Count, _pClass.Length * 2);
            _pClass = new sbyte[cap]; _pcx = new long[cap]; _pcy = new long[cap];
        }
        Array.Clear(_classH); Array.Clear(_classCount); Array.Clear(_classV);
        for (int i = 0; i < P.Count; i++)
        {
            var f = P.Flags[i];
            if ((f & PFlags.Dead) != 0) continue;
            if ((f & PFlags.Pinned) != 0 && P.NBond[i] >= 8 && P.NBond[i] >= P.NBond0[i]) continue;
            float x = P.X[i], y = P.Y[i];
            if (x < minX || x > maxX || y < minY || y > maxY) continue;
            _cand.Add(i);
            int k = Math.Clamp(Math.ILogB(4 * W.Cell / P.S[i]), 0, NClasses - 1);
            _pClass[i] = (sbyte)k;
            _classH[k] = Math.Max(_classH[k], P.S[i]);
            _classCount[k]++;
            if ((f & PFlags.Pinned) == 0) _classV[k] = Math.Max(_classV[k], Math.Abs(P.Vx[i]) + Math.Abs(P.Vy[i]));
        }
        if (_cand.Count == 0) return;
        int size = 1;
        while (size < 2 * _cand.Count) size <<= 1;
        int mask = size - 1;
        if (_hashHead.Length < size) _hashHead = new int[size];
        Array.Fill(_hashHead, -1, 0, size);
        if (_hashNext.Length < P.Count) _hashNext = new int[Math.Max(P.Count, _hashNext.Length * 2)];
        foreach (int i in _cand)
        {
            int k = _pClass[i];
            float hc = _classH[k];
            long ix = (long)MathF.Floor(P.X[i] / hc), iy = (long)MathF.Floor(P.Y[i] / hc);
            _pcx[i] = ix; _pcy[i] = iy;
            int slot = (int)(ClassKey(ix, iy, k) & mask);
            _hashNext[i] = _hashHead[slot];
            _hashHead[slot] = i;
        }
        Prof(10, ref q0);
        _hashMask = mask;
        int nd = _dyn.Count;
        if (UseCContacts) PairsC(PcSearch, nd, h, skin, outPI, outPJ, Workers > 1 && nd >= 1024); // C core (Simulation.Native.cs)
        else if (Workers > 1 && nd >= 1024)
        {
            // Parallel over fixed chunks of the dynamic list; the chunks' pairs are joined in order, so the pair list
            // (and everything after it) is the same as on one thread.
            int chunks = Math.Min(64, Workers * 4);
            while (_chunkI.Count < chunks) { _chunkI.Add(new List<int>()); _chunkJ.Add(new List<int>()); }
            System.Threading.Tasks.Parallel.For(0, chunks, _par, c =>
            {
                var oi = _chunkI[c]; var oj = _chunkJ[c];
                oi.Clear(); oj.Clear();
                int a = (int)((long)nd * c / chunks), b = (int)((long)nd * (c + 1) / chunks);
                for (int n = a; n < b; n++) SearchPairs(_dyn[n], h, skin, oi, oj);
            });
            for (int c = 0; c < chunks; c++) { outPI.AddRange(_chunkI[c]); outPJ.AddRange(_chunkJ[c]); }
        }
        else
            foreach (int i in _dyn) SearchPairs(i, h, skin, outPI, outPJ);
        Prof(11, ref q0);
    }

    private int _hashMask;
    private long _holdCalls;
    private readonly List<List<int>> _chunkI = new(), _chunkJ = new();

    private void SearchPairs(int i, float h, float skin, List<int> outI, List<int> outJ)
    {
        float cf = Cfg.ContactFraction;
        int mask = _hashMask;
        float si = P.S[i];
        float vi = Math.Abs(P.Vx[i]) + Math.Abs(P.Vy[i]);
        for (int k = 0; k < NClasses; k++)
        {
            if (_classCount[k] == 0) continue;
            float hc = _classH[k];
            float rq = 0.5f * (si + hc) * cf + skin * (si + hc) + (vi + _classV[k]) * h;
            int r = (int)MathF.Ceiling(rq / hc);
            long cx = (long)MathF.Floor(P.X[i] / hc), cy = (long)MathF.Floor(P.Y[i] / hc);
            for (long yy = cy - r; yy <= cy + r; yy++)
                for (long xx = cx - r; xx <= cx + r; xx++)
                {
                    int slot = (int)(ClassKey(xx, yy, k) & mask);
                    for (int j = _hashHead[slot]; j >= 0; j = _hashNext[j])
                    {
                        if (j == i) continue;
                        // The hash may hold other cells (or classes) in the same slot: check.
                        if (_pcx[j] != xx || _pcy[j] != yy || _pClass[j] != k) continue;
                        bool jDyn = (P.Flags[j] & PFlags.Pinned) == 0;
                        if (jDyn && j < i) continue; // dynamic pairs once
                        float dx = P.X[j] - P.X[i], dy = P.Y[j] - P.Y[i];
                        float rc = 0.5f * (si + P.S[j]) * cf;
                        float vrel = Math.Abs(P.Vx[j] - P.Vx[i]) + Math.Abs(P.Vy[j] - P.Vy[i]);
                        float lim = rc + skin * (si + P.S[j]) + vrel * h;
                        if (dx * dx + dy * dy >= lim * lim) continue;
                        if (Bonded(i, j)) continue;
                        outI.Add(i); outJ.Add(j);
                    }
                }
        }
    }


    private const int NClasses = 12;
    private sbyte[] _pClass = Array.Empty<sbyte>();
    private long[] _pcx = Array.Empty<long>(), _pcy = Array.Empty<long>();
    private readonly float[] _classH = new float[NClasses], _classV = new float[NClasses];
    private readonly int[] _classCount = new int[NClasses];
    private static long ClassKey(long ix, long iy, int k) => (ix * 73856093L) ^ (iy * 19349663L) ^ (k * 83492791L);

    private float PairYieldVelocity(int ma, int mb)
    {
        int n = Mats.Count;
        if (_yieldV.Length != n * n)
        {
            _yieldV = new float[n * n];
            for (int a = 0; a < n; a++) for (int b = 0; b < n; b++) _yieldV[a * n + b] = a == 0 || b == 0 ? 0 : YieldVelocity(a, b);
        }
        return _yieldV[ma * n + mb];
    }

    private void SolveContact(int i, int j, float h, bool firstIter)
    {
        float wi = P.InvMass(i), wj = P.InvMass(j);
        if (wi + wj == 0) return;
        // A liquid particle inside a body of liquid or next to held matter (a tank wall) counts as resting: liquid
        // particles sit a little apart, so they seldom "touch" in the contact sense below. A slow mass of stored liquid
        // then sleeps as a whole (it is below the speed at which it could damage a solid).
        bool li = (P.Flags[i] & PFlags.Liquid) != 0, lj = (P.Flags[j] & PFlags.Liquid) != 0;
        if (li && (wj == 0 || lj)) _heldTouch[i] = PStep;
        if (lj && (wi == 0 || li)) _heldTouch[j] = PStep;
        float dx = P.X[j] - P.X[i], dy = P.Y[j] - P.Y[i];
        float d = MathF.Sqrt(dx * dx + dy * dy);
        float nx, ny;
        if (d < 1e-12f)
        {
            float rvx = P.Vx[i] - P.Vx[j], rvy = P.Vy[i] - P.Vy[j], rv = MathF.Sqrt(rvx * rvx + rvy * rvy);
            if (rv < 1e-12f) return;
            nx = rvx / rv; ny = rvy / rv;
        }
        else { nx = dx / d; ny = dy / d; }
        float rc = Cfg.ContactFraction * 0.5f * (P.S[i] + P.S[j]);
        float gap = d - rc;
        float vn = (P.Vx[j] - P.Vx[i]) * nx + (P.Vy[j] - P.Vy[i]) * ny;
        float target;
        bool touching = gap <= 0;
        if (!touching) target = -gap / h;
        else
        {
            float e = 0;
            if (-vn < PairYieldVelocity(P.Mat[i], P.Mat[j]))
                e = MathF.Sqrt(Math.Max(0, Mats[P.Mat[i]].Restitution * Mats[P.Mat[j]].Restitution));
            target = Math.Max(0, -e * vn);
        }
        if (vn >= target) return;
        float J = (target - vn) / (wi + wj);
        if (wi == 0 && TryRelease(i, -J * nx, -J * ny, h)) { wi = P.InvMass(i); J = (target - vn) / (wi + wj); }
        if (wj == 0 && TryRelease(j, J * nx, J * ny, h)) { wj = P.InvMass(j); J = (target - vn) / (wi + wj); }
        ApplyPair(i, j, -J * nx, -J * ny, wi, wj);
        float loss = -0.5f * J * (vn + target);
        if (touching)
        {
            // Only an impact counts as contact for settling (pieces drifting together at the same speed do not).
            if (-vn > Cfg.SettleSpeedMs) { P.LastContactStep[i] = PStep; P.LastContactStep[j] = PStep; }
            // Pressed against held matter (structure, or matter at rest): may be put to sleep against it.
            if (wj == 0 && i < _heldTouch.Length) _heldTouch[i] = PStep;
            if (wi == 0 && j < _heldTouch.Length) _heldTouch[j] = PStep;
            // Coulomb friction, capped by the normal impulse of this pass.
            float mu = MathF.Sqrt(Mats[P.Mat[i]].Friction * Mats[P.Mat[j]].Friction);
            float tx = -ny, ty = nx;
            float vt = (P.Vx[j] - P.Vx[i]) * tx + (P.Vy[j] - P.Vy[i]) * ty;
            float jt = Math.Clamp(-vt / (wi + wj), -mu * J, mu * J);
            if (jt != 0)
            {
                ApplyPair(i, j, -jt * tx, -jt * ty, wi, wj);
                loss += -(jt * vt + 0.5f * jt * jt * (wi + wj));
            }
        }
        if (loss > 0) { P.E[i] += 0.5f * loss; P.E[j] += 0.5f * loss; }
    }

    /// <summary>Apply impulse (ix, iy) to i and the opposite to j; pinned ends book theirs to the anchor ledger.</summary>
    private void ApplyPair(int i, int j, float ix, float iy, float wi, float wj)
    {
        if (wi > 0) { P.Vx[i] += ix * wi; P.Vy[i] += iy * wi; }
        else
        {
            P.AbsX[i] += ix; P.AbsY[i] += iy;
            var c = _tctx;
            if (c == null) { AnchorPx += ix; AnchorPy += iy; AnchorL += P.X[i] * iy - P.Y[i] * ix; }
            else { c.Px += ix; c.Py += iy; c.L += P.X[i] * iy - P.Y[i] * ix; }
        }
        if (wj > 0) { P.Vx[j] -= ix * wj; P.Vy[j] -= iy * wj; }
        else
        {
            P.AbsX[j] -= ix; P.AbsY[j] -= iy;
            var c = _tctx;
            if (c == null) { AnchorPx -= ix; AnchorPy -= iy; AnchorL -= P.X[j] * iy - P.Y[j] * ix; }
            else { c.Px -= ix; c.Py -= iy; c.L -= P.X[j] * iy - P.Y[j] * ix; }
        }
    }

    /// <summary>A pinned particle asked to absorb (jx, jy) more this sub-step: released if that exceeds its hold.</summary>
    private bool TryRelease(int i, float jx, float jy, float h)
    {
        float ax = P.AbsX[i] + jx, ay = P.AbsY[i] + jy;
        float need = MathF.Sqrt(ax * ax + ay * ay);
        if ((P.Flags[i] & PFlags.Asleep) != 0)
        {
            float wake = (P.Flags[i] & PFlags.Liquid) != 0 ? Cfg.LiquidWakeSpeedMs : Cfg.WakeSpeedMs;
            if (need <= wake * P.M[i]) return false; // too weak to move it: the frame takes it
            // Structure that came to rest again answers like structure; loose matter wakes whole.
            if ((P.Flags[i] & PFlags.FromAnchored) == 0)
            {
                var c = _tctx;
                if (c == null) { if (WakeAsleepPiece(i)) return true; }
                else if (!KnownBig(i))
                {
                    // In a parallel strip: the piece may reach other strips, so it is woken after this pass.
                    c.WakeReq.Add(i);
                    return false;
                }
            }
            // A big piece answers like structure (below).
        }
        if (need <= HoldCapacity(i) * h) return false;
        P.Flags[i] &= ~(PFlags.Pinned | PFlags.Asleep);
        (_tctx?.NewlyFree ?? _newlyFree).Add(i);
        return true;
    }

    // ------------------------------------------------------------------ parallel strips (bond and contact passes)

    private sealed class StripCtx
    {
        public readonly List<int> Bonds = new(), Pairs = new(), NewlyFree = new(), WakeReq = new();
        public float Px, Py, L;
    }

    [ThreadStatic] private static StripCtx? _tctx;
    private const int NStrips = 8;
    private readonly StripCtx[] _strips = { new(), new(), new(), new(), new(), new(), new(), new() };
    private readonly List<int> _bBonds = new(), _bPairs = new();
    private bool _stripsOn;
    private bool _stripAlongX;

    /// <summary>
    /// Split this sub-step's bonds and contacts into NStrips strips across the moving particles (along the wider axis,
    /// edges at the particles' quantiles so the strips hold similar work): a constraint whose two particles sit in one
    /// strip belongs to it; the rest are solved after the strips, in order. Inside a strip the only reads outside the
    /// strip are neighbours' pinned flags (holding capacity), taken from a snapshot made here. The split depends only on
    /// positions, not on the worker count, so results are the same on any number of threads.
    /// </summary>
    private void PartitionConstraints()
    {
        _stripsOn = false;
        foreach (var c in _strips) { c.Bonds.Clear(); c.Pairs.Clear(); }
        _bBonds.Clear(); _bPairs.Clear();
        if (Cfg.StripSolveMinParticles <= 0 || _dyn.Count < Cfg.StripSolveMinParticles) return;
        float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
        foreach (int i in _dyn)
        {
            minX = Math.Min(minX, P.X[i]); maxX = Math.Max(maxX, P.X[i]);
            minY = Math.Min(minY, P.Y[i]); maxY = Math.Max(maxY, P.Y[i]);
        }
        _stripAlongX = maxX - minX >= maxY - minY;
        float a0 = _stripAlongX ? minX : minY, ext = _stripAlongX ? maxX - minX : maxY - minY;
        if (!(ext > 0)) return;
        const int nb = 512;
        Array.Clear(_stripHist);
        float inv = nb / ext;
        foreach (int i in _dyn)
        {
            float c = _stripAlongX ? P.X[i] : P.Y[i];
            _stripHist[Math.Min(nb - 1, (int)((c - a0) * inv))]++;
        }
        _stripEdge[0] = a0 - 1e-3f * W.Cell; // float trial: was 1e-9 m, below float spacing at metres
        int acc = 0, sIdx = 1, n = _dyn.Count;
        for (int b = 0; b < nb && sIdx < NStrips; b++)
        {
            acc += _stripHist[b];
            while (sIdx < NStrips && acc >= (long)n * sIdx / NStrips) _stripEdge[sIdx++] = a0 + (b + 1) / inv;
        }
        while (sIdx < NStrips) _stripEdge[sIdx++] = a0 + ext;
        _stripEdge[NStrips] = a0 + ext + 1e-3f * W.Cell;
        _stripsOn = true;
        if (_pinSnap.Length < P.Count) _pinSnap = new bool[Math.Max(P.Count, 2 * _pinSnap.Length)];
        for (int i = 0; i < P.Count; i++) _pinSnap[i] = (P.Flags[i] & PFlags.Pinned) != 0;
        for (int m = 0; m < _actBonds.Count; m++)
        {
            int k = _actBonds[m];
            int sa = StripOf(B.A[k]);
            if (sa >= 0 && sa == StripOf(B.B[k])) _strips[sa].Bonds.Add(k); else _bBonds.Add(k);
        }
        for (int p = 0; p < _pairI.Count; p++)
        {
            int sa = StripOf(_pairI[p]);
            if (sa >= 0 && sa == StripOf(_pairJ[p])) _strips[sa].Pairs.Add(p); else _bPairs.Add(p);
        }
    }

    private readonly int[] _stripHist = new int[512];
    private readonly float[] _stripEdge = new float[NStrips + 1];
    private bool[] _pinSnap = Array.Empty<bool>();

    private int StripOf(int i)
    {
        float c = _stripAlongX ? P.X[i] : P.Y[i];
        if (!(c >= _stripEdge[0]) || c >= _stripEdge[NStrips]) return -1;
        int s = 0;
        while (s < NStrips - 1 && c >= _stripEdge[s + 1]) s++;
        return s;
    }

    private void SolveStrips(float h, bool firstIter)
    {
        PairYieldVelocity(0, 0); // build the lazy table before the threads read it
        void Run(int s)
        {
            var c = _strips[s];
            _tctx = c;
            try
            {
                foreach (int k in c.Bonds) SolveBond(k, h);
                foreach (int p in c.Pairs) SolveContact(_pairI[p], _pairJ[p], h, firstIter);
            }
            finally { _tctx = null; }
        }
        if (Workers > 1) System.Threading.Tasks.Parallel.For(0, NStrips, _par, Run);
        else for (int s = 0; s < NStrips; s++) Run(s);
        // Merge in strip order (so sums and lists do not depend on the threads).
        foreach (var c in _strips)
        {
            AnchorPx += c.Px; AnchorPy += c.Py; AnchorL += c.L;
            c.Px = 0; c.Py = 0; c.L = 0;
            _newlyFree.AddRange(c.NewlyFree);
            c.NewlyFree.Clear();
        }
        foreach (var c in _strips)
        {
            foreach (int i in c.WakeReq)
                if ((P.Flags[i] & PFlags.Asleep) != 0) WakeAsleepPiece(i);
            c.WakeReq.Clear();
        }
    }

    private bool FarFromOrigin(int i)
    {
        if (!Cfg.SleepEnabled || Cfg.EventReachM <= 0) return false;
        var ev = FindEvent(P.Ev[i]);
        if (ev == null || float.IsNaN(ev.OriginX)) return false;
        float dx = P.X[i] - ev.OriginX, dy = P.Y[i] - ev.OriginY, r = 1.5f * Cfg.EventReachM;
        return dx * dx + dy * dy > r * r;
    }

    private bool KnownBig(int i) => _bigAsleep.Contains(i) || P.Origin[i] >= 0 && _bigCells.Contains(P.Origin[i]);

    // ------------------------------------------------------------------ fragment budget: sleep and wake

    private readonly HashSet<int> _bigAsleep = new();
    private readonly HashSet<int> _pieceDone = new(), _bigCells = new();
    private readonly List<int> _pieceCells = new();

    /// <summary>
    /// Size the unanchored piece of structure that holds cell c (cells joined by bonds), once per event, while all of
    /// it is still in the grid. Cells of a piece bigger than WakeWholeMaxAreaM2 are remembered: their asleep particles
    /// answer a hit like structure instead of waking the whole piece.
    /// </summary>
    private void ClassifyPiece(int c)
    {
        if (W.Kind[c] != CellKind.Solid || (W.Flags[c] & CellFlags.Anchored) != 0 || _pieceDone.Contains(c)) return;
        _pieceCells.Clear(); _wakeStack.Clear();
        _pieceDone.Add(c); _wakeStack.Push(c);
        while (_wakeStack.Count > 0)
        {
            int a = _wakeStack.Pop();
            _pieceCells.Add(a);
            int x = a % W.W, y = a / W.W;
            for (int d = 0; d < 8; d++)
            {
                if ((W.Bonds[a] & (1 << d)) == 0) continue;
                int nx = x + World.DX[d], ny = y + World.DY[d];
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (W.Kind[j] != CellKind.Solid || (W.Flags[j] & CellFlags.Anchored) != 0 || !_pieceDone.Add(j)) continue;
                _wakeStack.Push(j);
            }
        }
        if (_pieceCells.Count * W.Cell * W.Cell > Cfg.WakeWholeMaxAreaM2)
            foreach (int a in _pieceCells) _bigCells.Add(a);
    }
    private readonly List<int> _wakeList = new();
    private readonly Stack<int> _wakeStack = new();
    public long ParticlesSlept, ParticlesWoken, BudgetCappedTiles;

    /// <summary>Stop a particle: its kinetic energy becomes heat, its momentum goes to the ship frame (as at handoff).</summary>
    private void SleepMotion(int i)
    {
        float m = P.M[i], vx = P.Vx[i], vy = P.Vy[i];
        if (vx == 0 && vy == 0) return;
        P.E[i] += 0.5f * m * (vx * vx + vy * vy);
        AnchorPx += m * vx; AnchorPy += m * vy; AnchorL += m * (P.X[i] * vy - P.Y[i] * vx);
        P.Vx[i] = 0; P.Vy[i] = 0;
    }

    /// <summary>
    /// Wake the asleep piece (asleep particles joined by intact bonds) that holds i, if it is small enough to answer
    /// as a whole. Returns false for a big piece (remembered, so later hits do not search it again).
    /// </summary>
    private bool WakeAsleepPiece(int i)
    {
        if (_bigAsleep.Contains(i) || P.Origin[i] >= 0 && _bigCells.Contains(P.Origin[i])) return false;
        _wakeList.Clear(); _wakeStack.Clear();
        float area = 0, maxArea = Cfg.WakeWholeMaxAreaM2;
        P.Flags[i] &= ~PFlags.Asleep; // visited mark (restored for a big piece)
        _wakeStack.Push(i);
        bool big = false;
        while (_wakeStack.Count > 0)
        {
            int a = _wakeStack.Pop();
            _wakeList.Add(a);
            area += (float)P.S[a] * P.S[a];
            if (area > maxArea) { big = true; break; }
            int o = a * ParticleSet.MaxBondsPerParticle;
            for (int s = 0; s < ParticleSet.MaxBondsPerParticle; s++)
            {
                int k = P.BondSlots[o + s];
                if (k < 0 || !B.Alive[k]) continue;
                int j = B.A[k] == a ? B.B[k] : B.A[k];
                if ((P.Flags[j] & PFlags.Asleep) == 0 || (P.Flags[j] & PFlags.FromAnchored) != 0) continue;
                if (_bigAsleep.Contains(j) || P.Origin[j] >= 0 && _bigCells.Contains(P.Origin[j])) { big = true; break; }
                P.Flags[j] &= ~PFlags.Asleep;
                _wakeStack.Push(j);
            }
            if (big) break;
        }
        if (big)
        {
            foreach (int a in _wakeList) { P.Flags[a] |= PFlags.Asleep; _bigAsleep.Add(a); }
            foreach (int a in _wakeStack) { P.Flags[a] |= PFlags.Asleep; _bigAsleep.Add(a); }
            _wakeStack.Clear();
            return false;
        }
        foreach (int a in _wakeList)
        {
            P.Flags[a] &= ~PFlags.Pinned;
            P.LastContactStep[a] = PStep;
            _newlyFree.Add(a);
        }
        ParticlesWoken += _wakeList.Count;
        return true;
    }

    private int[] _heldTouch = Array.Empty<int>();

    /// <summary>Carry the sleep bookkeeping through a compaction (old index -> new index, -1 = dropped).</summary>
    private void RemapSleepState(int[] map)
    {
        for (int i = 0; i < map.Length && i < _heldTouch.Length; i++)
        {
            int m = map[i];
            if (m >= 0 && m != i) _heldTouch[m] = _heldTouch[i];
        }
        if (_bigAsleep.Count > 0)
        {
            var old = new List<int>(_bigAsleep);
            _bigAsleep.Clear();
            foreach (int i in old) if (i < map.Length && map[i] >= 0) _bigAsleep.Add(map[i]);
        }
    }

    private bool TouchedHeld(List<int> members)
    {
        int window = 2 * Cfg.ClusterCheckEvery;
        foreach (int i in members)
            if (i < _heldTouch.Length && _heldTouch[i] > 0 && PStep - _heldTouch[i] <= window) return true;
        return false;
    }

    private float[] _harmV = Array.Empty<float>(), _harmVL = Array.Empty<float>();
    private float HarmV(int i) => (P.Flags[i] & PFlags.Liquid) != 0 ? _harmVL[P.Mat[i]] : _harmV[P.Mat[i]];
    private bool[] _matSolid = Array.Empty<bool>();

    /// <summary>
    /// Per material: the slowest impact speed at which a piece of it yields any solid material now in the event
    /// (stress Z_eff v reaches the weaker yield). Below it a fragment cannot do secondary damage.
    /// </summary>
    private void HarmlessSpeeds()
    {
        int n = Mats.Count;
        if (_harmV.Length != n) { _harmV = new float[n]; _harmVL = new float[n]; _matSolid = new bool[n]; }
        Array.Clear(_matSolid);
        for (int i = 0; i < P.Count; i++)
            if ((P.Flags[i] & (PFlags.Dead | PFlags.Liquid | PFlags.Vapour)) == 0) _matSolid[P.Mat[i]] = true;
        for (int a = 0; a < n; a++)
        {
            float v = float.PositiveInfinity, vl = float.PositiveInfinity;
            for (int b = 1; b < n; b++)
            {
                if (!_matSolid[b] || Mats[b].YieldPa <= 0) continue;
                float y = PairYieldVelocity(a, b);
                if (y > 0) v = Math.Min(v, y);
                // A liquid piece (a splash) loads the solid it hits through the liquid's own impedance.
                float yl = a == 0 ? 0 : YieldVelocity(a, b, liquidA: true);
                if (yl > 0) vl = Math.Min(vl, yl);
            }
            _harmV[a] = float.IsPositiveInfinity(v) ? 0 : v * Cfg.HarmlessYieldFraction;
            _harmVL[a] = float.IsPositiveInfinity(vl) ? 0 : vl * Cfg.LiquidHarmlessYieldFraction;
        }
    }

    private float HarmlessV2(List<int> members)
    {
        float v = float.PositiveInfinity;
        int last = -1;
        foreach (int i in members)
        {
            int m = P.Mat[i] | ((P.Flags[i] & PFlags.Liquid) != 0 ? 1 << 20 : 0);
            if (m == last) continue;
            last = m;
            v = Math.Min(v, HarmV(i));
        }
        return float.IsPositiveInfinity(v) ? 0 : v * v;
    }

    /// <summary>
    /// In a piece that is still partly moving: members slower than their sleep speed whose bonded neighbours are all
    /// slow or held as well go to sleep (the edge of a hole stops being stepped while the petal tips still fly).
    /// </summary>
    private void SleepSlowMembers(List<int> members, float sleep2)
    {
        foreach (int i in members)
        {
            if ((P.Flags[i] & PFlags.Pinned) != 0) continue;
            if (!Cfg.SleepLiquids && (P.Flags[i] & PFlags.Liquid) != 0) continue;
            float hv = HarmV(i);
            float lim = Math.Max(sleep2, hv * hv);
            if (P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i] >= lim) continue;
            bool ok = true;
            int o = i * ParticleSet.MaxBondsPerParticle;
            for (int s = 0; s < ParticleSet.MaxBondsPerParticle && ok; s++)
            {
                int k = P.BondSlots[o + s];
                if (k < 0 || !B.Alive[k]) continue;
                int j = B.A[k] == i ? B.B[k] : B.A[k];
                if ((P.Flags[j] & PFlags.Pinned) != 0) continue;
                if (P.Vx[j] * P.Vx[j] + P.Vy[j] * P.Vy[j] >= lim) ok = false;
            }
            if (!ok) continue;
            SleepMotion(i);
            P.Flags[i] |= PFlags.Pinned | PFlags.Asleep;
            ParticlesSlept++;
        }
    }

    /// <summary>Put a cluster's moving members to sleep (see SleepMotion).</summary>
    private void SleepCluster(List<int> members)
    {
        foreach (int i in members)
        {
            if ((P.Flags[i] & PFlags.Pinned) != 0) continue;
            if (!Cfg.SleepLiquids && (P.Flags[i] & PFlags.Liquid) != 0) continue;
            SleepMotion(i);
            P.Flags[i] |= PFlags.Pinned | PFlags.Asleep;
            ParticlesSlept++;
        }
    }

    /// <summary>Force (N) with which a pinned particle is held: its bonds to fixed matter at the material's yield stress.</summary>
    private float HoldCapacity(int i)
    {
        var md = Mats[P.Mat[i]];
        float scale = md.StrengthScale(md.TemperatureFromE(P.E[i] / P.M[i])) * P.BondScale[i];
        float cap = 0;
        int o = i * ParticleSet.MaxBondsPerParticle;
        for (int s = 0; s < ParticleSet.MaxBondsPerParticle; s++)
        {
            int k = P.BondSlots[o + s];
            if (k < 0 || !B.Alive[k]) continue;
            int j = B.A[k] == i ? B.B[k] : B.A[k];
            if (!(_tctx != null ? _pinSnap[j] : P.Pinned(j))) continue;
            cap += md.YieldPa * B.Area[k] * B.Weib[k];
        }
        // Bonds to static cells outside the region, through the faces of its origin cell.
        int c = P.Origin[i];
        if (c >= 0)
        {
            int cx = c % W.W, cy = c / W.W;
            float left = W.OX + cx * W.Cell, top = W.OY + (W.H - cy) * W.Cell;
            float s0 = P.S[i];
            bool atW = P.X[i] - left < s0, atE = left + W.Cell - P.X[i] < s0, atN = top - P.Y[i] < s0, atS = P.Y[i] - (top - W.Cell) < s0;
            byte rb = RegionBonds[c];
            for (int d = 0; d < 8; d++)
            {
                if ((rb & (1 << d)) == 0) continue;
                int nx = cx + World.DX[d], ny = cy + World.DY[d];
                if (!W.InGrid(nx, ny) || W.TileOwner[W.TileOf(nx, ny)] != 0) continue;
                bool face = (World.DX[d] == 0 || (World.DX[d] > 0 ? atE : atW)) && (World.DY[d] == 0 || (World.DY[d] > 0 ? atS : atN));
                if (!face) continue;
                float frac = World.IsDiagonal(d) ? Cfg.DiagonalBondAreaFraction : Cfg.AxialBondAreaFraction;
                cap += md.YieldPa * frac * s0 * Depth;
            }
        }
        return cap * scale;
    }

    // ---- bonds

    /// <summary>Capacities are fixed for the whole sub-step (heating inside the iterations must not shrink them under
    /// the impulse already accumulated, or a bond could push back and create energy).</summary>
    private void PrepareBond(int k, float h)
    {
        int i = B.A[k], j = B.B[k];
        float dx = P.X[j] - P.X[i], dy = P.Y[j] - P.Y[i];
        var (capT, capC) = BondCaps(k, i, j, MathF.Sqrt(dx * dx + dy * dy));
        B.CapT[k] = capT * h; B.CapC[k] = capC * h;
        B.Acc[k] = 0; B.Yielded[k] = false;
    }

    private void SolveBond(int k, float h)
    {
        int i = B.A[k], j = B.B[k];
        float wi = P.InvMass(i), wj = P.InvMass(j);
        if (wi + wj == 0) return;
        float dx = P.X[j] - P.X[i], dy = P.Y[j] - P.Y[i];
        float L = MathF.Sqrt(dx * dx + dy * dy);
        if (L < 1e-12f) return;
        float nx = dx / L, ny = dy / L;
        float vrel = (P.Vx[j] - P.Vx[i]) * nx + (P.Vy[j] - P.Vy[i]) * ny;
        if (vrel == 0) return;
        float capT = B.CapT[k], capC = B.CapC[k];
        float acc = B.Acc[k];
        float jneed = vrel / (wi + wj);
        float J = Math.Clamp(acc + jneed, -capC, capT) - acc;
        // Release a pinned end whose hold this load exceeds; it then answers with its own mass.
        if (wi == 0 && TryRelease(i, J * nx, J * ny, h) || wj == 0 && TryRelease(j, -J * nx, -J * ny, h))
        {
            wi = P.InvMass(i); wj = P.InvMass(j);
            jneed = vrel / (wi + wj);
            J = Math.Clamp(acc + jneed, -capC, capT) - acc;
        }
        // Never against the relative motion (keeps every bond impulse dissipative).
        if (jneed > 0) J = Math.Clamp(J, 0, jneed); else J = Math.Clamp(J, jneed, 0);
        if (Math.Abs(J) < Math.Abs(jneed) * (1 - 1e-9f)) B.Yielded[k] = true;
        if (J == 0) return;
        B.Acc[k] = acc + J;
        ApplyPair(i, j, J * nx, J * ny, wi, wj);
        float loss = J * vrel - 0.5f * J * J * (wi + wj);
        if (loss > 0) { P.E[i] += 0.5f * loss; P.E[j] += 0.5f * loss; }
    }

    /// <summary>Tension and compression capacity (N) of a bond: flow stress (yield hardening toward the tensile strength
    /// with strain), softened by temperature, times the bond area and its Weibull factor.</summary>
    private (float T, float C) BondCaps(int k, int i, int j, float L)
    {
        var mi = Mats[P.Mat[i]]; var mj = Mats[P.Mat[j]];
        var md = mi.YieldPa <= mj.YieldPa ? mi : mj;
        float ti = mi.TemperatureFromE(P.E[i] / P.M[i]), tj = mj.TemperatureFromE(P.E[j] / P.M[j]);
        float scale = Math.Min(mi.StrengthScale(ti), mj.StrengthScale(tj)) * Math.Min(P.BondScale[i], P.BondScale[j]);
        float strain = L / B.LOrig[k] - 1;
        float hard = Math.Clamp(Math.Abs(strain) / Math.Max(1e-6f, md.FailureStrain), 0, 1);
        float flowT = md.YieldPa + (md.TensilePa - md.YieldPa) * hard;
        float a = B.Area[k] * B.Weib[k] * scale;
        float comp = Math.Max(md.CompressivePa, md.YieldPa);
        // Compression stiffens as the bond is crushed (the lattice cannot pass through itself).
        float crush = strain < 0 ? 1 / Math.Max(0.05f, 1 + strain * 2) : 1;
        return (flowT * a, comp * a * crush);
    }

    // ---- after the sub-step: strain, phase, leaving the grid, growth

    private void PostSubstep()
    {
        // Bonds: strain to failure; molten ends let go.
        if (UseCSolve) BondFailuresC(); // C core (Simulation.NativeSolve.cs)
        else
        for (int n = 0; n < _actBonds.Count; n++)
        {
            int k = _actBonds[n];
            if (!B.Alive[k]) continue;
            int i = B.A[k], j = B.B[k];
            float dx = P.X[j] - P.X[i], dy = P.Y[j] - P.Y[i];
            float strain = MathF.Sqrt(dx * dx + dy * dy) / B.LOrig[k] - 1;
            var mi = Mats[P.Mat[i]]; var mj = Mats[P.Mat[j]];
            float ef = Math.Min(mi.FailureStrain, mj.FailureStrain) * B.Weib[k];
            bool fail = strain > ef || strain < -Math.Min(0.5f, 3 * ef) || strain > 1.0f;
            if (!fail && ((P.Flags[i] | P.Flags[j]) & PFlags.Liquid) != 0) fail = true;
            if (fail) BreakBond(k);
        }
        var x0 = W.OX; var y0 = W.OY;
        float x1 = x0 + W.WM, y1 = y0 + W.HM;
        if (UseCSolve) { PostParticlesC(x0, y0, x1, y1); return; } // C core (Simulation.NativeSolve.cs)
        foreach (int i in _dyn)
        {
            if ((P.Flags[i] & PFlags.Dead) != 0) continue;
            float x = P.X[i], y = P.Y[i];
            if (x < x0 || x >= x1 || y < y0 || y >= y1)
            {
                float ke = 0.5f * P.M[i] * (P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
                BookOutflow(P.M[i], P.E[i] + ke + (HasGravity ? P.M[i] * PotentialAt(x, y) : 0), P.Vx[i], P.Vy[i], x, y);
                KillParticle(i);
                continue;
            }
            PhaseChange(i);
            if ((P.Flags[i] & PFlags.Dead) != 0) continue;
            GrowRegionNear(i);
        }
    }

    internal void BreakBond(int k)
    {
        if (!B.Alive[k]) return;
        B.Alive[k] = false;
        PStructVersion++;
        int i = B.A[k], j = B.B[k];
        P.NBond[i]--; P.NBond[j]--;
        BondsBroken++;
        float h0 = W.Cell;
        foreach (int p in new[] { i, j })
        {
            float w = (P.S[p] / h0) * (P.S[p] / h0);
            int c = P.Comp[p];
            if (c > 0 && c < CompBrokenBondWeight.Length) CompBrokenBondWeight[c] += w;
            if (P.NBond0[p] > 0) P.Dmg[p] = Math.Min(1f, P.Dmg[p] + 1f / P.NBond0[p]);
        }
    }

    /// <summary>
    /// Drop dead particles and broken bonds while events stay active (the set is otherwise only emptied when every event
    /// has handed off, so a long blast or a busy battle would keep every particle it ever made). Order is kept, so the
    /// result does not change; called between outer steps, when no particle index is held anywhere but the particle
    /// and bond tables and the cell map.
    /// </summary>
    private void CompactParticles()
    {
        int n = P.Count;
        if (n < Cfg.CompactMinParticles) return;
        int live = 0;
        for (int i = 0; i < n; i++) if ((P.Flags[i] & PFlags.Dead) == 0) live++;
        if (n - live < Cfg.CompactDeadFraction * n || live == n) return;
        var map = new int[n];
        int j = 0;
        for (int i = 0; i < n; i++)
        {
            if ((P.Flags[i] & PFlags.Dead) != 0) { map[i] = -1; continue; }
            if (j != i) P.MoveTo(i, j);
            map[i] = j++;
        }
        P.Count = j;
        PStructVersion++;
        RemapSleepState(map);
        var bmap = new int[B.Count];
        int bj = 0;
        for (int k = 0; k < B.Count; k++)
        {
            int a = map[B.A[k]], b = map[B.B[k]];
            if (!B.Alive[k] || a < 0 || b < 0) { bmap[k] = -1; continue; }
            if (bj != k) B.MoveTo(k, bj);
            B.A[bj] = a; B.B[bj] = b;
            bmap[k] = bj++;
        }
        B.Count = bj;
        for (int q = 0; q < j * ParticleSet.MaxBondsPerParticle; q++)
        {
            int k = P.BondSlots[q];
            if (k >= 0) P.BondSlots[q] = bmap[k];
        }
        var empty = new List<int>();
        foreach (var (cell, list) in _cellMap)
        {
            int w = 0;
            for (int r = 0; r < list.Count; r++) { int m = map[list[r]]; if (m >= 0) list[w++] = m; }
            list.RemoveRange(w, list.Count - w);
            if (w == 0) empty.Add(cell);
        }
        foreach (int c in empty) _cellMap.Remove(c);
        P.ShrinkTo(Math.Max(1024, 2 * P.Count));
        B.ShrinkTo(Math.Max(4096, 2 * B.Count));
        _bondStamp = Array.Empty<int>(); _bondStampGen = 1;
        _liveDirty = true;
        ParticleCompactions++;
    }

    public int ParticleCompactions;

    private void KillParticle(int i)
    {
        int o = i * ParticleSet.MaxBondsPerParticle;
        for (int s = 0; s < ParticleSet.MaxBondsPerParticle; s++)
        {
            int k = P.BondSlots[o + s];
            if (k >= 0 && B.Alive[k]) BreakBond(k);
        }
        P.Flags[i] = PFlags.Dead;
        P.M[i] = 0; P.E[i] = 0; P.Vx[i] = 0; P.Vy[i] = 0;
        _liveDirty = true;
    }

    /// <summary>Melting releases bonds; past the boiling plateau the vapour fraction leaves for the gas field.</summary>
    private void PhaseChange(int i)
    {
        var md = Mats[P.Mat[i]];
        float m = P.M[i];
        if (m <= 0) return;
        float e = P.E[i] / m;
        float t = md.TemperatureFromE(e);
        if (t > P.PeakT[i]) P.PeakT[i] = (float)t;
        if (e > md.EBoilStart && HoldVapour(i))
        {
            if ((P.Flags[i] & PFlags.Vapour) == 0)
            {
                P.Flags[i] |= PFlags.Vapour | PFlags.Liquid;
                P.Flags[i] &= ~(PFlags.Pinned | PFlags.Asleep);
                int ob = i * ParticleSet.MaxBondsPerParticle;
                for (int s = 0; s < ParticleSet.MaxBondsPerParticle; s++)
                {
                    int k = P.BondSlots[ob + s];
                    if (k >= 0 && B.Alive[k]) BreakBond(k);
                }
            }
            return;
        }
        P.Flags[i] &= ~PFlags.Vapour;
        if (e > md.EBoilStart)
        {
            float f = md.LatentVapour > 0 ? Math.Min(1, (e - md.EBoilStart) / md.LatentVapour) : 1;
            float mv = f * m;
            float vx = P.Vx[i], vy = P.Vy[i];
            float ke = 0.5f * mv * (vx * vx + vy * vy);
            if (f >= 1 - 1e-6f) // float trial: was 1 - 1e-12 (which is 1 in float); avoid ~1e-7-mass leftovers
            {
                InjectHitVapour(i, m, P.E[i], vx, vy);
                VaporisedMass += m;
                KillParticle(i);
                return;
            }
            float eVap = mv * md.EBoilEnd;
            InjectHitVapour(i, mv, eVap, vx, vy);
            VaporisedMass += mv;
            P.M[i] = m - mv;
            P.E[i] = P.M[i] * md.EBoilStart;
            e = md.EBoilStart;
        }
        if ((P.Flags[i] & PFlags.Liquid) == 0 && md.LiquidFraction(e) >= 0.5f)
        {
            P.Flags[i] |= PFlags.Liquid;
            P.Flags[i] &= ~(PFlags.Pinned | PFlags.Asleep);
            int o = i * ParticleSet.MaxBondsPerParticle;
            for (int s = 0; s < ParticleSet.MaxBondsPerParticle; s++)
            {
                int k = P.BondSlots[o + s];
                if (k >= 0 && B.Alive[k]) BreakBond(k);
            }
        }
        else if ((P.Flags[i] & PFlags.Liquid) != 0 && md.LiquidFraction(e) < 0.5f)
            P.Flags[i] &= ~PFlags.Liquid; // refrozen droplet: an unbonded solid piece
    }

    public float VaporisedMass;

    /// <summary>A boiling particle stays a (vapour) particle while it is in contact or has matter within two base cells
    /// ahead of it, so a vaporised hypervelocity projectile still delivers its momentum to what it hits.</summary>
    private bool HoldVapour(int i)
    {
        float vx = P.Vx[i], vy = P.Vy[i];
        float v = MathF.Sqrt(vx * vx + vy * vy);
        // Only a fast debris cloud is held as particles; slow boil-off (a cryogen warmed in place) is gas at once.
        if (Cfg.SleepEnabled && v < Cfg.VapourHoldMinSpeedMs) return false;
        if (PStep - P.LastContactStep[i] < Cfg.VapourHoldSteps) return true;
        if (v < 1e-6f) return false;
        W.CellAt(P.X[i], P.Y[i], out int ox, out int oy);
        for (int k = 1; k <= 4; k++)
        {
            float d = 0.5f * k * W.Cell;
            if (!W.CellAt(P.X[i] + vx / v * d, P.Y[i] + vy / v * d, out int x, out int y)) return false;
            if (x == ox && y == oy) continue;
            int c = W.Idx(x, y);
            if (W.Kind[c] != CellKind.Empty || W.BodyAt[c] != 0) return true;
            if (ParticlesIn(c) && W.TileOwner[W.TileOf(x, y)] != 0) return true;
        }
        return false;
    }

    /// <summary>A moving particle next to static matter outside the region pulls that matter's tile into the event.</summary>
    private void GrowRegionNear(int i)
    {
        if (!W.CellAt(P.X[i], P.Y[i], out int cx, out int cy)) return;
        int ev = P.Ev[i];
        float v2 = P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i];
        // A liquid only carries the event into new tiles while it flows fast: the slow push of a pressure wave through a
        // full tank does not pull the whole tank into the event (its far side stays in the slow layer).
        if ((P.Flags[i] & PFlags.Liquid) != 0 && v2 < Cfg.LiquidGrowSpeedMs * Cfg.LiquidGrowSpeedMs) return;
        int reach = 1 + (int)Math.Min(3, MathF.Sqrt(v2) * 1e-4f); // fast particles look a little further ahead
        // Fast path: the look-ahead box lies in tiles this event already owns (the box spans at most 2 x 2 tiles).
        {
            int xa = Math.Max(0, cx - reach), xb = Math.Min(W.W - 1, cx + reach), ya = Math.Max(0, cy - reach), yb = Math.Min(W.H - 1, cy + reach);
            if (W.TileOwner[W.TileOf(xa, ya)] == ev && W.TileOwner[W.TileOf(xb, ya)] == ev
                && W.TileOwner[W.TileOf(xa, yb)] == ev && W.TileOwner[W.TileOf(xb, yb)] == ev) return;
        }
        for (int dy = -reach; dy <= reach; dy++)
            for (int dx = -reach; dx <= reach; dx++)
            {
                int x = cx + dx, y = cy + dy;
                if (!W.InGrid(x, y)) continue;
                int t = W.TileOf(x, y);
                if (W.TileOwner[t] == ev) continue;
                int c = W.Idx(x, y);
                if (W.Kind[c] == CellKind.Empty && W.BodyAt[c] == 0 && W.TileOwner[t] == 0) continue;
                var e = FindEvent(ev);
                if (e != null) EnsureTileActive(e, t);
            }
    }

    // ------------------------------------------------------------------ clusters, settling and handoff

    private int[] _uf = Array.Empty<int>();
    private bool AllLiquid(List<int> members)
    {
        foreach (int i in members) if ((P.Flags[i] & PFlags.Liquid) == 0) return false;
        return true;
    }

    private int Find(int a) { while (_uf[a] != a) { _uf[a] = _uf[_uf[a]]; a = _uf[a]; } return a; }

    /// <summary>
    /// Group dynamic particles into clusters by intact bonds. Free clusters (not attached to pinned structure) that have
    /// not touched anything for a while become rigid bodies; if everything left is at rest, the event hands off.
    /// </summary>
    private void CheckClusters()
    {
        int n = P.Count;
        if (_uf.Length < n) _uf = new int[Math.Max(n, _uf.Length * 2)];
        for (int i = 0; i < n; i++) _uf[i] = i;
        for (int k = 0; k < B.Count; k++)
        {
            if (!B.Alive[k]) continue;
            int a = Find(B.A[k]), b = Find(B.B[k]);
            if (a != b) _uf[a] = b;
        }
        var clusters = new Dictionary<int, ClusterInfo>();
        for (int i = 0; i < n; i++)
        {
            if (!P.Alive(i) || (P.Flags[i] & PFlags.Vapour) != 0) continue;
            int r = Find(i);
            if (!clusters.TryGetValue(r, out var ci)) { ci = new ClusterInfo(); clusters[r] = ci; }
            ci.Members.Add(i);
            if (P.Pinned(i)) ci.Pinned = true;
            float v2 = P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i];
            ci.MaxV2 = Math.Max(ci.MaxV2, v2);
            // Recent: within 2 cluster checks, or within the time this particle needs to cross two base cells.
            float window = Math.Max(2 * Cfg.ClusterCheckEvery, _lastH > 0 ? 2 * W.Cell / (MathF.Sqrt(v2) + 1e-9f) / _lastH : 0);
            if (PStep - P.LastContactStep[i] < window) ci.RecentContact = true;
        }
        float impact = 0;
        foreach (var ev in Events) if (ev.Active) impact = Math.Max(impact, ev.ImpactSpeed);
        float settle = Math.Max(Cfg.SettleSpeedMs, Cfg.SettleFractionOfImpact * impact);
        float quiet2 = Cfg.QuietSpeedMs * Cfg.QuietSpeedMs, settle2 = settle * settle;
        bool allQuiet = true;
        var toBody = new List<ClusterInfo>();
        float sleep2 = Cfg.SleepSpeedMs * Cfg.SleepSpeedMs;
        if (Cfg.SleepEnabled) HarmlessSpeeds();
        foreach (var ci in clusters.Values)
        {
            // Pieces too slow to damage anything they can reach stop being stepped (fragment budget). Only a piece
            // held by structure, or pressed against held matter, may sleep: its momentum then goes where it would go
            // anyway (the ship frame). Free pieces touching only free pieces keep theirs.
            if (Cfg.SleepEnabled && (ci.Pinned || TouchedHeld(ci.Members)))
            {
                if (ci.MaxV2 < Math.Max(sleep2, HarmlessV2(ci.Members))) { SleepCluster(ci.Members); continue; }
                if (ci.Pinned || ci.RecentContact) SleepSlowMembers(ci.Members, sleep2);
            }
            // Held by the structure, or resting against something: settled once slow.
            if (ci.Pinned || ci.RecentContact)
            {
                if (ci.MaxV2 > settle2) allQuiet = false;
                continue;
            }
            // Free and touching nothing: a rigid body from now on (unless it is not moving at all). Fast molten droplets
            // stay particles: a melt has no strength, and merging the droplets that share a cell into one rigid body
            // would average away the spread of the spray (the debris cloud behind a bumper).
            // (Not a droplet that has flown far from where its event began: it would drag the event's region with it.)
            if (ci.MaxV2 > quiet2 && !(ci.MaxV2 > Cfg.DropletKeepSpeedMs * Cfg.DropletKeepSpeedMs && AllLiquid(ci.Members) && !FarFromOrigin(ci.Members[0]))) toBody.Add(ci);
        }
        if (DebugClusters && PStep % 2048 == 0)
            foreach (var ci in clusters.Values)
            {
                int i0 = ci.Members[0];
                TraceLog.Add($"pc={PClock:E3} cluster n={ci.Members.Count} pinned={ci.Pinned} contact={ci.RecentContact} vmax={Math.Sqrt(ci.MaxV2):F2} at ({P.X[i0]:F3},{P.Y[i0]:F3}) flags={P.Flags[i0]} s={P.S[i0]}");
            }
        foreach (var group in MergeSharingCells(toBody)) { ClusterToBody(group); Trace("cluster->body"); }
        // Settle when nothing moves any more, or force it when an event has been in particle mode for too long
        // with only slow motion left.
        bool force = false;
        float eImpact = 0; double tStart = double.PositiveInfinity;
        foreach (var ev in Events)
        {
            if (!ev.Active) continue;
            // M6c: particles can join an event after a handoff without a new contact (a tile it still owns is
            // activated again); start its particle clock then, so the time cap applies (battle hit 48 ran 1 s).
            if (double.IsNaN(ev.ParticleStartTime))
            {
                if (ParticleCountOfCached(ev.Id) == 0) continue;
                ev.ParticleStartTime = PClock;
            }
            if (PClock - ev.ParticleStartTime > Cfg.EventMaxParticleTimeS) force = true;
            eImpact += ev.ImpactEnergy; tStart = Math.Min(tStart, ev.ParticleStartTime);
        }
        // M6c: end early once the particles keep less than a small fraction of the impact's kinetic energy (what is
        // left is slow debris and spray; it becomes bodies or settles, as at any handoff).
        if (!force && Cfg.EventEndEnergyFraction > 0 && eImpact > 0 && PClock - tStart > Cfg.EventEndMinTimeS)
        {
            float ke = 0;
            foreach (int i in _dyn) ke += 0.5f * P.M[i] * (P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
            if (ke < Cfg.EventEndEnergyFraction * eImpact) { force = true; EventsEndedByEnergy++; }
        }
        if (allQuiet || force) HandoffAll(force);
    }

    public int EventsEndedByEnergy;
    public long VapourCapped;
    public bool DebugClusters;
    private float _lastH;

    /// <summary>Free clusters that share a view cell travel together: they become one body (one id per cell).</summary>
    private List<List<int>> MergeSharingCells(List<ClusterInfo> list)
    {
        var result = new List<List<int>>();
        if (list.Count == 0) return result;
        var parent = new int[list.Count];
        for (int k = 0; k < parent.Length; k++) parent[k] = k;
        int F(int a) { while (parent[a] != a) a = parent[a] = parent[parent[a]]; return a; }
        var owner = new Dictionary<int, int>();
        for (int k = 0; k < list.Count; k++)
        {
            // Liquid (a spray of slow droplets) merges by tile into blobs: one rigid body per droplet would leave
            // thousands of tiny bodies drifting in zero G. Solid pieces merge only when they share a view cell.
            bool liquid = AllLiquid(list[k].Members);
            foreach (int i in list[k].Members)
            {
                if (!W.CellAt(P.X[i], P.Y[i], out int x, out int y)) continue;
                int c = liquid ? -1 - W.TileOf(x, y) : W.Idx(x, y);
                if (owner.TryGetValue(c, out int o)) { int a = F(o), b = F(k); if (a != b) parent[a] = b; }
                else owner[c] = k;
            }
        }
        var groups = new Dictionary<int, List<int>>();
        for (int k = 0; k < list.Count; k++)
        {
            int r = F(k);
            if (!groups.TryGetValue(r, out var g)) groups[r] = g = new List<int>();
            g.AddRange(list[k].Members);
        }
        result.AddRange(groups.Values);
        return result;
    }

    private sealed class ClusterInfo
    {
        public readonly List<int> Members = new();
        public bool Pinned, RecentContact;
        public float MaxV2;
    }

    /// <summary>Free cluster -> rigid body owned by its event. Momentum and angular momentum are kept exactly; the
    /// kinetic energy of relative motion (and any mismatch from the lattice) goes to heat.</summary>
    private void ClusterToBody(List<int> members)
    {
        if (members.Count == 0) return;
        if (Cfg.DustMaxMassKg > 0 && ClusterToDust(members)) { Trace("cluster->dust"); return; } // light pieces: dust (Simulation.Dust.cs)
        int ev = P.Ev[members[0]];
        float m = 0, px = 0, py = 0, cxm = 0, cym = 0, ke = 0, eint = 0;
        float smin = float.MaxValue;
        foreach (int i in members)
        {
            float mi = P.M[i];
            m += mi; px += mi * P.Vx[i]; py += mi * P.Vy[i]; cxm += mi * P.X[i]; cym += mi * P.Y[i];
            ke += 0.5f * mi * (P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
            eint += P.E[i];
            smin = Math.Min(smin, P.S[i]);
        }
        if (m <= 0) return;
        float cx = cxm / m, cy = cym / m;
        float L = 0;
        foreach (int i in members) L += P.M[i] * ((P.X[i] - cx) * (P.Vy[i] - py / m) - (P.Y[i] - cy) * (P.Vx[i] - px / m));
        float s = smin;
        var cells = new Dictionary<(int, int), int>();
        var body = new Body { Id = NextBodyId++, CellSize = s, Clock = PClock, EventId = ev };
        var lists = new List<(int ix, int iy, int mat, short comp, float m, float e, float dmg, float pk, float bs, CellKind kind, CellFlags fl)>();
        var particleCell = new Dictionary<int, int>();
        foreach (int i in members)
        {
            int ix = (int)MathF.Floor((P.X[i] - cx) / s), iy = (int)MathF.Floor(-(P.Y[i] - cy) / s);
            if (!cells.TryGetValue((ix, iy), out int k))
            {
                k = lists.Count;
                cells[(ix, iy)] = k;
                var kind = (P.Flags[i] & PFlags.Liquid) != 0 ? CellKind.Liquid : (P.Flags[i] & PFlags.Granular) != 0 ? CellKind.Granular : CellKind.Solid;
                lists.Add((ix, iy, P.Mat[i], P.Comp[i], 0, 0, 0, 0, P.BondScale[i], kind, (P.Flags[i] & PFlags.Strap) != 0 ? CellFlags.Strap : CellFlags.None));
            }
            var c = lists[k];
            c.m += P.M[i]; c.e += P.E[i]; c.dmg = Math.Max(c.dmg, P.Dmg[i]); c.pk = Math.Max(c.pk, P.PeakT[i]);
            lists[k] = c;
            particleCell[i] = k;
        }
        int minIx = int.MaxValue, minIy = int.MaxValue;
        foreach (var c in lists) { minIx = Math.Min(minIx, c.ix); minIy = Math.Min(minIy, c.iy); }
        body.Allocate(lists.Count);
        for (int k = 0; k < lists.Count; k++)
        {
            var c = lists[k];
            body.Ix[k] = c.ix - minIx; body.Iy[k] = c.iy - minIy;
            body.Mat[k] = (short)c.mat; body.Comp[k] = c.comp; body.M[k] = c.m; body.E[k] = c.e;
            body.Damage[k] = c.dmg; body.PeakT[k] = c.pk; body.BondScale[k] = c.bs; body.CKind[k] = c.kind; body.Flags[k] = c.fl;
        }
        // Body bonds where any particle bond joins two lattice cells.
        var lookup = new Dictionary<(int, int), int>();
        for (int k = 0; k < body.Count; k++) lookup[(body.Ix[k], body.Iy[k])] = k;
        foreach (int i in members)
        {
            int o = i * ParticleSet.MaxBondsPerParticle;
            for (int sl = 0; sl < ParticleSet.MaxBondsPerParticle; sl++)
            {
                int bk = P.BondSlots[o + sl];
                if (bk < 0 || !B.Alive[bk]) continue;
                int j = B.A[bk] == i ? B.B[bk] : B.A[bk];
                if (!particleCell.TryGetValue(j, out int kj)) continue;
                int ki = particleCell[i];
                if (ki == kj) continue;
                int ddx = body.Ix[kj] - body.Ix[ki], ddy = body.Iy[kj] - body.Iy[ki];
                if (Math.Abs(ddx) > 1 || Math.Abs(ddy) > 1) continue;
                int d = DirOf(ddx, ddy);
                body.Bonds[ki] |= (byte)(1 << d);
                body.Bonds[kj] |= (byte)(1 << World.Opp(d));
            }
        }
        // Lattice frame: (ix + 0.5) s - lx0 relative to the particles' COM.
        float lxc = 0, lyc = 0;
        for (int k = 0; k < body.Count; k++) { lxc += body.M[k] * (body.Ix[k] + minIx + 0.5f) * s; lyc += body.M[k] * -(body.Iy[k] + minIy + 0.5f) * s; }
        lxc /= m; lyc /= m;
        for (int k = 0; k < body.Count; k++)
        {
            body.Lx[k] = (body.Ix[k] + minIx + 0.5f) * s - lxc;
            body.Ly[k] = -(body.Iy[k] + minIy + 0.5f) * s - lyc;
        }
        body.RecomputeMassProperties();
        // The body's centre of mass is the particles' centre of mass (the lattice shape is snapped around it), so the
        // momentum, the angular momentum about the origin and the potential energy carry over exactly.
        body.X = cx; body.Y = cy; body.Angle = 0;
        body.Vx = px / m; body.Vy = py / m;
        body.Omega = body.Inertia > 0 ? L / body.Inertia : 0;
        // Particles snapped onto fewer lattice cells can leave the body with far less inertia than the cluster had;
        // its spin must not take more energy than the cluster's motion had (the spin is capped, the angular
        // momentum it cannot carry goes to the anchor ledger, so the momentum metric still balances).
        float keLin = 0.5f * m * (body.Vx * body.Vx + body.Vy * body.Vy);
        if (body.Inertia > 0 && 0.5f * body.Inertia * body.Omega * body.Omega > Math.Max(0, ke - keLin))
        {
            float w = Math.Sign(body.Omega) * MathF.Sqrt(2 * Math.Max(0, ke - keLin) / body.Inertia);
            AnchorL += (body.Omega - w) * body.Inertia;
            body.Omega = w;
        }
        float keBody = body.KineticEnergy;
        float dE = ke - keBody; // >= 0 normally: relative motion becomes heat; if negative it is paid from heat
        float eBody = eint + dE;
        float scaleE = eint > 0 ? eBody / eint : 1;
        for (int k = 0; k < body.Count; k++) body.E[k] *= scaleE;
        // Identity: the largest piece carrying a projectile tag keeps the projectile's id.
        int tag = 0; float tagMass = 0;
        var tagMasses = new Dictionary<int, float>();
        foreach (int i in members) if (P.Tag[i] != 0) { tagMasses.TryGetValue(P.Tag[i], out float tm); tagMasses[P.Tag[i]] = tm + P.M[i]; }
        foreach (var kv in tagMasses) if (kv.Value > tagMass) { tagMass = kv.Value; tag = kv.Key; }
        if (tag != 0 && tagMass > 0.5f * m && FindBody(tag) == null && !TagInUseByOtherParticles(tag, members))
        {
            body.Id = tag;
            body.Kind = IsProjectileTag(tag) ? BodyKind.Projectile : BodyKind.Loose;
        }
        else body.Kind = body.Count <= 1 ? BodyKind.Debris : BodyKind.Fragment;
        body.Tag = body.Id;
        if (AuditTrace) TraceLog.Add($"cluster->body n={members.Count} cells={body.Count} m={m} ke={ke} eint={eint} keBody={keBody} eBody={body.InternalEnergy} total {ke + eint} -> {keBody + body.InternalEnergy}, v=({body.Vx},{body.Vy}) w={body.Omega} I={body.Inertia}");
        foreach (int i in members) { P.Flags[i] = PFlags.Dead; P.M[i] = 0; P.E[i] = 0; }
        _liveDirty = true;
        Bodies.Add(body);
        StampBody(body);
        var e = FindEvent(ev);
        if (e != null && e.Active) e.Owned.Add(body); else body.EventId = 0;
    }

    private bool IsProjectileTag(int tag) => _projectileMass.ContainsKey(tag);

    private bool TagInUseByOtherParticles(int tag, List<int> members)
    {
        var set = new HashSet<int>(members);
        for (int i = 0; i < P.Count; i++) if (P.Alive(i) && P.Tag[i] == tag && !set.Contains(i)) return true;
        return false;
    }

    /// <summary>Deposit every particle back on the base grid (coarsening), rebuild base bonds from the particle bonds,
    /// re-anchor what is still joined to the structure, and release the region.</summary>
    private void HandoffAll(bool force)
    {
        // Moving free clusters (not held by anchored structure) become bodies first, whatever their contacts: a free
        // block pushed to a few m/s by a fast hit is "slow" against the impact speed but must keep its momentum.
        for (int i = 0; i < P.Count; i++)
            if (P.Alive(i) && (P.Flags[i] & PFlags.Vapour) != 0) ReleaseVapourParticle(i);
        CheckClustersForBodies();
        var cellOf = new int[P.Count];
        var touched = new HashSet<int>();
        var compMass = new Dictionary<(int cell, int comp), float>();
        for (int i = 0; i < P.Count; i++)
        {
            cellOf[i] = -1;
            if (!P.Alive(i)) continue;
            int c = DepositParticle(i, touched);
            cellOf[i] = c;
            if (c >= 0)
            {
                compMass.TryGetValue((c, P.Comp[i]), out float cm);
                compMass[(c, P.Comp[i])] = cm + P.M[i];
            }
        }
        // Component of a deposited cell: the one with most mass in it.
        var bestComp = new Dictionary<int, (int comp, float m)>();
        foreach (var kv in compMass)
        {
            if (!bestComp.TryGetValue(kv.Key.cell, out var bc) || kv.Value > bc.m) bestComp[kv.Key.cell] = (kv.Key.comp, kv.Value);
        }
        foreach (var kv in bestComp) W.Comp[kv.Key] = (short)kv.Value.comp;
        // Base bonds inside the region from surviving particle bonds.
        var regionCells = new HashSet<int>(touched);
        foreach (var ev in Events)
            foreach (int t in ev.Tiles)
            {
                int tx = t % W.TilesX, ty = t / W.TilesX;
                for (int y = ty * W.TileSize; y < Math.Min(W.H, ty * W.TileSize + W.TileSize); y++)
                    for (int x = tx * W.TileSize; x < Math.Min(W.W, tx * W.TileSize + W.TileSize); x++)
                        regionCells.Add(W.Idx(x, y));
            }
        foreach (int c in regionCells) if (W.Kind[c] != CellKind.Solid) W.Bonds[c] = 0; else W.Bonds[c] = 0;
        for (int k = 0; k < B.Count; k++)
        {
            if (!B.Alive[k]) continue;
            int a = B.A[k], b = B.B[k];
            if (a >= cellOf.Length || b >= cellOf.Length) continue;
            int ca = cellOf[a], cb = cellOf[b];
            if (ca < 0 || cb < 0 || ca == cb) continue;
            if (W.Kind[ca] != CellKind.Solid || W.Kind[cb] != CellKind.Solid) continue;
            int dx = cb % W.W - ca % W.W, dy = cb / W.W - ca / W.W;
            if (Math.Abs(dx) > 1 || Math.Abs(dy) > 1) continue;
            W.SetBond(ca, DirOf(dx, dy), true);
        }
        // Edges of the region: bonds to outside cells survive where the cell still holds its own pinned matter.
        var pinnedOwn = new HashSet<int>();
        for (int i = 0; i < P.Count; i++)
            if (P.Alive(i) && P.Pinned(i) && (P.Flags[i] & PFlags.Asleep) == 0 && cellOf[i] == P.Origin[i] && cellOf[i] >= 0) pinnedOwn.Add(cellOf[i]);
        var rb = RegionBonds;
        foreach (int c in regionCells)
        {
            int x = c % W.W, y = c / W.W;
            for (int d = 0; d < 8; d++)
            {
                int nx = x + World.DX[d], ny = y + World.DY[d];
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (regionCells.Contains(j)) continue;
                bool outsideHas = (W.Bonds[j] & (1 << World.Opp(d))) != 0;
                if (!outsideHas) continue;
                if (W.Kind[c] == CellKind.Solid && W.Kind[j] == CellKind.Solid && pinnedOwn.Contains(c)) W.SetBond(c, d, true);
                else
                {
                    W.Bonds[j] &= (byte)~(1 << World.Opp(d));
                    int cj = W.Comp[j];
                    if (cj > 0 && cj < CompBrokenBondWeight.Length) CompBrokenBondWeight[cj] += 1;
                }
            }
        }
        // Anchoring: flood from region cells that hold pinned matter or are bonded to anchored cells outside.
        var anchored = new HashSet<int>();
        var stack = new Stack<int>();
        foreach (int c in regionCells)
        {
            if (W.Kind[c] != CellKind.Solid) continue;
            bool seed = pinnedOwn.Contains(c);
            if (!seed)
            {
                int x = c % W.W, y = c / W.W;
                for (int d = 0; d < 8 && !seed; d++)
                {
                    if ((W.Bonds[c] & (1 << d)) == 0) continue;
                    int j = W.Idx(x + World.DX[d], y + World.DY[d]);
                    if (!regionCells.Contains(j) && (W.Flags[j] & CellFlags.Anchored) != 0) seed = true;
                }
            }
            if (seed && anchored.Add(c)) stack.Push(c);
        }
        while (stack.Count > 0)
        {
            int c = stack.Pop();
            int x = c % W.W, y = c / W.W;
            for (int d = 0; d < 8; d++)
            {
                if ((W.Bonds[c] & (1 << d)) == 0) continue;
                int j = W.Idx(x + World.DX[d], y + World.DY[d]);
                if (regionCells.Contains(j) && W.Kind[j] == CellKind.Solid && anchored.Add(j)) stack.Push(j);
            }
        }
        foreach (int c in regionCells)
        {
            if (W.Kind[c] == CellKind.Empty) continue;
            if (anchored.Contains(c)) W.Flags[c] |= CellFlags.Anchored;
            else W.Flags[c] &= ~CellFlags.Anchored;
        }
        // Release the region.
        foreach (var ev in Events)
        {
            foreach (int t in ev.Tiles) W.TileOwner[t] = 0;
            ev.Tiles.Clear();
            if (_corridors.ContainsKey(ev.Id)) _corridors.Remove(ev.Id);
            ev.ParticleStartTime = float.NaN;
            ev.OriginX = float.NaN; ev.OriginY = float.NaN;
        }
        P.Clear(); B.Clear(); _cellMap.Clear(); _bigAsleep.Clear(); _pieceDone.Clear(); _bigCells.Clear(); Array.Clear(_heldTouch);
        Trace("handoff");
        _topologyVersion++;
        foreach (int c in regionCells) GasWakeCell(c);
        _liveDirty = true;
        Version++;
    }

    /// <summary>All of a vapour particle goes into the gas field with its mass, energy and momentum.</summary>

    /// <summary>Vapour of mass m (internal energy eInt, velocity v) from particle i into the gas field, or out of the grid.
    /// M6c (speed): it enters no faster than VapourMaxSpeedMs and no hotter than VapourMaxTempK; the momentum taken off
    /// goes to the anchor, the energy is booked as lost (radiated by the hot plume). Fast hot vapour set the gas step of
    /// every hit (~1 us). A realism trade; off when the caps are 0.</summary>
    private void InjectHitVapour(int i, float m, float eInt, float vx, float vy, bool withPotential = false)
    {
        float sp = MathF.Sqrt(vx * vx + vy * vy), vcap = Cfg.VapourMaxSpeedMs;
        if (vcap > 0 && sp > vcap)
        {
            float k = vcap / sp, dvx = vx * (1 - k), dvy = vy * (1 - k);
            AnchorPx += m * dvx; AnchorPy += m * dvy; AnchorL += P.X[i] * m * dvy - P.Y[i] * m * dvx;
            LostEnergy += 0.5f * m * (sp * sp - vcap * vcap);
            vx *= k; vy *= k;
            VapourCapped++;
        }
        var md = Mats[P.Mat[i]];
        if (Cfg.VapourMaxTempK > 0 && md.CvGas > 0)
        {
            float eMax = m * (md.CvGas * Cfg.VapourMaxTempK + md.GasH0);
            if (eInt > eMax) { LostEnergy += eInt - eMax; eInt = eMax; VapourCapped++; }
        }
        float eTot = eInt + 0.5f * m * (vx * vx + vy * vy);
        if (!AddVapour(P.X[i], P.Y[i], P.Mat[i], m, eTot, m * vx, m * vy))
            BookOutflow(m, eTot + (withPotential && HasGravity ? m * PotentialAt(P.X[i], P.Y[i]) : 0), vx, vy, P.X[i], P.Y[i]);
    }

    private void ReleaseVapourParticle(int i)
    {
        float m = P.M[i];
        InjectHitVapour(i, m, P.E[i], P.Vx[i], P.Vy[i], withPotential: true);
        VaporisedMass += m;
        KillParticle(i);
    }

    private void CheckClustersForBodies()
    {
        int n = P.Count;
        if (_uf.Length < n) _uf = new int[Math.Max(n, _uf.Length * 2)];
        for (int i = 0; i < n; i++) _uf[i] = i;
        for (int k = 0; k < B.Count; k++)
        {
            if (!B.Alive[k]) continue;
            int a = Find(B.A[k]), b = Find(B.B[k]);
            if (a != b) _uf[a] = b;
        }
        var clusters = new Dictionary<int, ClusterInfo>();
        for (int i = 0; i < n; i++)
        {
            if (!P.Alive(i) || (P.Flags[i] & PFlags.Vapour) != 0) continue;
            int r = Find(i);
            if (!clusters.TryGetValue(r, out var ci)) { ci = new ClusterInfo(); clusters[r] = ci; }
            ci.Members.Add(i);
            if (P.Pinned(i)) ci.Pinned = true;
            ci.MaxV2 = Math.Max(ci.MaxV2, P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
        }
        float settle2 = Cfg.SettleSpeedMs * Cfg.SettleSpeedMs;
        // Cells holding a stored liquid (one that is liquid at room temperature: water, cryogens) in particle form.
        _liqCells.Clear();
        for (int i = 0; i < n; i++)
            if (P.Alive(i) && StoredLiquidParticle(i) && W.CellAt(P.X[i], P.Y[i], out int lx, out int ly)) _liqCells.Add(W.Idx(lx, ly));
        foreach (var ci in clusters.Values)
            if (!ci.Pinned && ci.MaxV2 > settle2 && CanBecomeBody(ci.Members) && !RejoinsAsLiquid(ci)) ClusterToBody(ci.Members);
    }

    private readonly HashSet<int> _liqCells = new();

    private bool StoredLiquidParticle(int i) => (P.Flags[i] & PFlags.Liquid) != 0 && Mats[P.Mat[i]].MeltK < 290;

    /// <summary>
    /// At handoff, a stored liquid (water, a cryogen) slower than <see cref="SimConfig.LiquidRejoinSpeedMs"/> that sits in
    /// the bulk of its liquid (at least 5 of the 9 base cells around it hold liquid particles) or against static matter
    /// is deposited as liquid cells where it is, like a liquid body that touches static matter (LiquidBodyRejoins): its
    /// kinetic energy becomes heat, its momentum goes to the structure. Otherwise the sloshing contents of a struck
    /// tank became thousands of one-cell bodies (k2-1: 8450), and the next small impact in the tank took them all into
    /// its event, cell by cell, until it covered the whole tank. Isolated spray still becomes bodies.
    /// </summary>
    private bool RejoinsAsLiquid(ClusterInfo ci)
    {
        if (ci.MaxV2 > Cfg.LiquidRejoinSpeedMs * Cfg.LiquidRejoinSpeedMs) return false;
        foreach (int i in ci.Members) if (!StoredLiquidParticle(i)) return false;
        int i0 = ci.Members[0];
        if (!W.CellAt(P.X[i0], P.Y[i0], out int x, out int y)) return false;
        int liq = 0;
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                int nx = x + dx, ny = y + dy;
                if (!W.InGrid(nx, ny)) continue;
                int c = W.Idx(nx, ny);
                if (W.Kind[c] != CellKind.Empty && (dx != 0 || dy != 0)) return true; // against static matter
                if (_liqCells.Contains(c)) liq++;
            }
        return liq >= 5;
    }

    private bool CanBecomeBody(List<int> members) => true;

    /// <summary>Put one particle's matter into the base cell under it (or the nearest cell with room). Returns the cell.</summary>
    private int DepositParticle(int i, HashSet<int> touched)
    {
        float m = P.M[i];
        float ke = 0.5f * m * (P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
        float e = P.E[i] + ke; // residual motion becomes heat
        if (!W.CellAt(P.X[i], P.Y[i], out int x, out int y))
        {
            BookOutflow(m, e + (HasGravity ? m * PotentialAt(P.X[i], P.Y[i]) : 0) - 0 * ke, P.Vx[i], P.Vy[i], P.X[i], P.Y[i]);
            return -1;
        }
        var kind = (P.Flags[i] & PFlags.Liquid) != 0 ? CellKind.Liquid : (P.Flags[i] & PFlags.Granular) != 0 ? CellKind.Granular : CellKind.Solid;
        int mat = P.Mat[i];
        float cap = 1.3f * (kind == CellKind.Liquid ? Mats[mat].LiquidDensity : Mats[mat].Density) * W.CellVolume;
        int target = -1;
        for (int r = 0; r <= 4 && target < 0; r++)
        {
            for (int dy = -r; dy <= r && target < 0; dy++)
                for (int dx = -r; dx <= r && target < 0; dx++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                    int nx = x + dx, ny = y + dy;
                    if (!W.InGrid(nx, ny)) continue;
                    int c = W.Idx(nx, ny);
                    int owner = W.TileOwner[W.TileOf(nx, ny)];
                    if (owner != 0 && owner != P.Ev[i]) continue;
                    if (W.BodyAt[c] != 0) continue;
                    if (W.Kind[c] == CellKind.Empty) target = c;
                    else if (W.Mat[c] == mat && W.Kind[c] == kind && W.Mass[c] + m <= cap) target = c;
                }
        }
        if (target < 0) target = W.Idx(x, y); // no room nearby: merge here (mass and energy kept)
        float gasShift = 0;
        if (W.Kind[target] == CellKind.Empty)
        {
            W.Mat[target] = (short)mat; W.Kind[target] = kind; W.Comp[target] = P.Comp[i];
            W.Mass[target] = 0; W.Energy[target] = 0; W.Damage[target] = 0; W.PeakT[target] = 0;
            W.BondScale[target] = P.BondScale[i]; W.Flags[target] = (P.Flags[i] & PFlags.Strap) != 0 ? CellFlags.Strap : CellFlags.None;
            W.Vx[target] = 0; W.Vy[target] = 0;
            // Gas in the cell moves to a free neighbour (it cannot share a cell with condensed matter).
            gasShift = Gas.Total[target];
            if (gasShift > 0) DisplaceGas(target);
        }
        float mOld = W.Mass[target];
        W.Mass[target] = mOld + m;
        W.Energy[target] += e;
        W.Damage[target] = (float)((W.Damage[target] * mOld + P.Dmg[i] * m) / Math.Max(1e-30f, mOld + m));
        W.PeakT[target] = Math.Max(W.PeakT[target], P.PeakT[i]);
        if (HasGravity)
        {
            // Potential energy difference between the particle position and the cell centre is settled through heat.
            var (ccx, ccy) = W.Centre(target % W.W, target / W.W);
            W.Energy[target] += m * (PotentialAt(P.X[i], P.Y[i]) - PotentialAt(ccx, ccy));
        }
        if (kind is CellKind.Granular or CellKind.Liquid) { W.Vx[target] = 0; W.Vy[target] = 0; }
        // Its residual momentum is taken up by the structure it joins (the ship frame).
        AnchorPx += m * P.Vx[i]; AnchorPy += m * P.Vy[i]; AnchorL += m * (P.X[i] * P.Vy[i] - P.Y[i] * P.Vx[i]);
        touched.Add(target);
        return target;
    }

    private void CompactParticlesIfNeeded()
    {
        if (P.Count < 2048) return;
        int alive = LiveParticleCount();
        if (alive > P.Count / 2) return;
        // Rebuild without dead particles; remap bonds.
        var map = new int[P.Count];
        var np = new ParticleSet();
        np.EnsureCapacity(alive + 16);
        for (int i = 0; i < P.Count; i++)
        {
            map[i] = -1;
            if (!P.Alive(i)) continue;
            int j = np.Add();
            map[i] = j;
            np.X[j] = P.X[i]; np.Y[j] = P.Y[i]; np.Vx[j] = P.Vx[i]; np.Vy[j] = P.Vy[i]; np.M[j] = P.M[i]; np.E[j] = P.E[i];
            np.S[j] = P.S[i]; np.Dmg[j] = P.Dmg[i]; np.PeakT[j] = P.PeakT[i]; np.BondScale[j] = P.BondScale[i];
            np.Mat[j] = P.Mat[i]; np.Comp[j] = P.Comp[i]; np.Tag[j] = P.Tag[i]; np.Ev[j] = P.Ev[i]; np.Origin[j] = P.Origin[i];
            np.Flags[j] = P.Flags[i]; np.NBond0[j] = P.NBond0[i]; np.LastContactStep[j] = P.LastContactStep[i];
        }
        var nb = new BondSet();
        for (int k = 0; k < B.Count; k++)
        {
            if (!B.Alive[k]) continue;
            int a = map[B.A[k]], b = map[B.B[k]];
            if (a < 0 || b < 0) continue;
            int o = a * ParticleSet.MaxBondsPerParticle, q = b * ParticleSet.MaxBondsPerParticle;
            int sa = -1, sb = -1;
            for (int s = 0; s < ParticleSet.MaxBondsPerParticle; s++) { if (np.BondSlots[o + s] < 0) { sa = o + s; break; } }
            for (int s = 0; s < ParticleSet.MaxBondsPerParticle; s++) { if (np.BondSlots[q + s] < 0) { sb = q + s; break; } }
            if (sa < 0 || sb < 0) continue;
            int nk = nb.Add(a, b, B.LOrig[k], B.Area[k], B.Weib[k]);
            np.BondSlots[sa] = nk; np.BondSlots[sb] = nk;
            np.NBond[a]++; np.NBond[b]++;
        }
        foreach (var kv in _cellMap)
        {
            var lst = kv.Value;
            for (int n = lst.Count - 1; n >= 0; n--) { int m = map[lst[n]]; if (m < 0) lst.RemoveAt(n); else lst[n] = m; }
        }
        RemapSleepState(map);
        P = np; B = nb;
        PStructVersion++;
        _liveDirty = true;
    }

    // ------------------------------------------------------------------ helpers

    internal static uint Hash(uint a, uint b, uint c)
    {
        uint h = a * 0x9E3779B1u ^ (b + 0x7F4A7C15u) * 0x85EBCA77u ^ (c + 0x165667B1u) * 0xC2B2AE3Du;
        h ^= h >> 15; h *= 0x2C1B3C6Du; h ^= h >> 12; h *= 0x297A2D39u; h ^= h >> 15;
        return h;
    }

    private static float LogGamma(float x)
    {
        // Lanczos approximation (g = 7, n = 9).
        float[] c = { 0.99999999999980993f, 676.5203681218851f, -1259.1392167224028f, 771.32342877765313f, -176.61502916214059f,
            12.507343278686905f, -0.13857109526572012f, 9.9843695780195716e-6f, 1.5056327351493116e-7f };
        if (x < 0.5f) return MathF.Log(MathF.PI / Math.Abs(MathF.Sin(MathF.PI * x))) - LogGamma(1 - x);
        x -= 1;
        float a = c[0];
        float t = x + 7.5f;
        for (int i = 1; i < 9; i++) a += c[i] / (x + i);
        return 0.5f * MathF.Log(2 * MathF.PI) + (x + 0.5f) * MathF.Log(t) - t + MathF.Log(a);
    }
}

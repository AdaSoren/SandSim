using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SandSim.Core.Materials;
using SandSim.Core.Native;

namespace SandSim.Core.Sim;

/// <summary>
/// Suspended dust and smoke (particulate species of the gas field; see MaterialDef.Particulate).
///
/// Dust is carried by the gas flow like any species (the gas step does that), but adds no pressure. Once per outer step
/// (after chemistry) this file:
///  1. condenses metal / rock vapour that has cooled below its boiling point into dust of the same material (mass and
///     the cell's total energy unchanged: the latent heat warms the cell);
///  2. lets every dust species settle along the local gravity relative to the gas, at its settle speed (upwind,
///     at most 45% of a cell per sub-step; mass, momentum and energy move with it, and the potential energy it loses
///     becomes heat of the cell it falls into);
///  3. where the cell the dust settles into is condensed matter (a surface), and the gas there is not blowing up
///     faster than the dust falls, the dust leaves the gas and goes into a settled-dust bed of the cell above the
///     surface (its momentum to the surface: the anchor ledger; its kinetic energy to heat). A bed that holds a full
///     rubble cell's mass becomes a real loose rubble cell (CellKind.Granular, no bonds) of the dust's source material;
///     a bed whose support disappears is lifted back into the gas.
/// Beds are per-cell arrays allocated on first use; a scene without dust pays one check of the species list per step.
/// The settling arithmetic runs in C (ss_dust_settle, switch CDust) or in DustSettleCs, with the same floats.
/// </summary>
public sealed partial class Simulation
{
    // Settled-dust beds (lazily allocated; length 0 until dust first settles).
    private float[] _bedM = Array.Empty<float>(), _bedE = Array.Empty<float>();
    private short[] _bedMat = Array.Empty<short>();
    private readonly List<int> _bedCells = new();
    /// <summary>Body tags of projectiles: a piece holding projectile matter stays a rigid body (an intact slug that went
    /// through a plate is not dust), whatever its mass.</summary>
    private readonly HashSet<int> _projTags = new();

    /// <summary>Dust metrics since load: fragment and body matter turned into dust, vapour condensed into dust, dust
    /// settled into beds, rubble cells made from beds, dust lifted back from unsupported beds (kg / count).</summary>
    public float DustFromFragmentsKg, DustCondensedKg, DustSettledKg, DustResuspendedKg;
    public int DustRubbleCells, DustFragments;
    /// <summary>Calls of the C settling kernel (tests check it ran).</summary>
    public long CDustCalls;

    /// <summary>Total dust mass suspended in the gas (kg).</summary>
    public double SuspendedDustKg()
    {
        double m = 0;
        for (int s = 0; s < Gas.Species.Count; s++)
        {
            if (!Mats[Gas.Species[s]].Particulate) continue;
            var a = Gas.Rho[s];
            for (int i = 0; i < a.Length; i++) m += a[i];
        }
        return m;
    }

    /// <summary>Mass held in settled-dust beds (not yet rubble), kg.</summary>
    public double BedDustKg()
    {
        double m = 0;
        foreach (int c in _bedCells) m += _bedM[c];
        return m;
    }

    private void DustReset()
    {
        _bedM = Array.Empty<float>(); _bedE = Array.Empty<float>(); _bedMat = Array.Empty<short>(); _bedCells.Clear();
        DustFromFragmentsKg = DustCondensedKg = DustSettledKg = DustResuspendedKg = 0;
        DustRubbleCells = DustFragments = 0;
        _projTags.Clear();
    }

    /// <summary>Settle speed of dust material md under 1 g (m/s).</summary>
    public float DustSettleSpeed(MaterialDef md)
    {
        if (md.SettleSpeedMs > 0) return md.SettleSpeedMs;
        float k = Math.Clamp(md.Density / 2700f, 0.1f, 4f);
        return Cfg.DustSettleSpeedMs * k;
    }

    /// <summary>Can matter of material mat become dust? (It has a dust twin and dust is on.)</summary>
    private bool Dustable(int mat) => Cfg.DustMaxMassKg > 0 && mat > 0 && mat < Mats.Count && Mats[mat].DustId > 0;

    /// <summary>Put mass m of material mat (its dust twin) at world point (x, y) into the gas field: internal energy eInt
    /// (condensed reference, J), momentum (px, py). The cell under the point, or the nearest cell that holds gas (out to
    /// 3 cells). Outside the grid the matter is booked as outflow (as vapour is). Returns false if it left the grid.</summary>
    internal bool AddDust(float x, float y, int mat, float m, float eInt, float px, float py)
    {
        var md = Mats[mat];
        int dust = md.Particulate ? mat : md.DustId;
        float ke = m > 0 ? 0.5f * (px * px + py * py) / m : 0;
        if (dust <= 0 || !W.CellAt(x, y, out int cx, out int cy))
        {
            BookOutflow(m, eInt + ke + (HasGravity ? m * PotentialAt(x, y) : 0), m > 0 ? px / m : 0, m > 0 ? py / m : 0, x, y);
            return false;
        }
        int c = W.Idx(cx, cy);
        if (!GasOpenRaw(c))
        {
            int best = -1;
            for (int r = 1; r <= 3 && best < 0; r++)
                for (int dy = -r; dy <= r && best < 0; dy++)
                    for (int dx = -r; dx <= r; dx++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r || !W.InGrid(cx + dx, cy + dy)) continue;
                        int j = W.Idx(cx + dx, cy + dy);
                        if (GasOpenRaw(j)) { best = j; break; }
                    }
            if (best >= 0) c = best;
        }
        // Potential energy: the matter moves from (x, y) to the cell centre; the difference is heat (exact audit).
        float e = eInt + ke;
        if (HasGravity) { var (gx, gy) = W.Centre(c % W.W, c / W.W); e += m * (PotentialAt(x, y) - PotentialAt(gx, gy)); }
        int slot = Gas.Slot(dust);
        Gas.Rho[slot][c] += m;
        Gas.Total[c] += m;
        Gas.En[c] += e;
        Gas.Mx[c] += px; Gas.My[c] += py;
        WakeGas(c);
        return true;
    }

    /// <summary>Add dust of material mat (a source or a dust material) at density kgPerM3 and temperature tK to every
    /// open gas cell whose centre is in the rectangle (metres), at rest. Booked as injected. Returns the mass added.</summary>
    public float AddDustRect(double xM, double yM, double wM, double hM, int mat, double kgPerM3, double tK)
    {
        var md = Mats[mat];
        int dust = md.Particulate ? mat : md.DustId;
        if (dust <= 0) throw new ArgumentException($"{md.Name} has no dust material");
        var dd = Mats[dust];
        int slot = Gas.Slot(dust);
        float added = 0;
        for (int i = 0; i < W.N; i++)
        {
            if (!GasOpenRaw(i)) continue;
            var (cx, cy) = W.Centre(i % W.W, i / W.W);
            if (cx < xM || cx > xM + wM || cy < yM || cy > yM + hM) continue;
            float m = (float)kgPerM3 * W.CellVolume;
            float e = m * dd.GasEFromT((float)tK);
            Gas.Rho[slot][i] += m; Gas.Total[i] += m; Gas.En[i] += e;
            InjMass += m; InjEnergy += e; added += m;
            WakeGas(i);
        }
        Version++;
        return added;
    }

    /// <summary>A small piece (fragment cluster or body) becomes dust: each part goes into the gas cell under it with its
    /// own mass, internal energy and momentum. Returns false (nothing done) if a part has no dust material.</summary>
    private bool ClusterToDust(List<int> members)
    {
        float m = 0;
        foreach (int i in members) { m += P.M[i]; if (!Dustable(P.Mat[i]) || _projTags.Contains(P.Tag[i])) return false; }
        if (m <= 0 || m >= Cfg.DustMaxMassKg) return false;
        foreach (int i in members)
        {
            float mi = P.M[i];
            AddDust(P.X[i], P.Y[i], P.Mat[i], mi, P.E[i], mi * P.Vx[i], mi * P.Vy[i]);
            KillParticle(i);
        }
        DustFromFragmentsKg += m; DustFragments++;
        return true;
    }

    /// <summary>A small loose body becomes dust (cells at their world positions, with the body's point velocities).
    /// Removes the body. Returns false if a cell's material has no dust or it is too heavy.</summary>
    private bool BodyToDust(Body b)
    {
        if (b.Mass >= Cfg.DustMaxMassKg || b.Kind == Harness.BodyKind.Projectile || b.EventId != 0) return false;
        for (int k = 0; k < b.Count; k++) if (b.M[k] > 0 && !Dustable(b.Mat[k])) return false;
        RemoveBody(b);
        for (int k = 0; k < b.Count; k++)
        {
            float mk = b.M[k];
            if (mk <= 0) continue;
            var (wx, wy) = b.CellWorld(k);
            float vx = b.Vx - b.Omega * (wy - b.Y), vy = b.Vy + b.Omega * (wx - b.X);
            AddDust(wx, wy, b.Mat[k], mk, b.E[k], mk * vx, mk * vy);
        }
        // Angular momentum: the spin about the body's centre (inertia of its lattice) is not carried by point masses
        // at the cell centres; the difference goes to the anchor ledger (it is tiny: a few cells).
        float lBody = b.Inertia * b.Omega, lPts = 0;
        for (int k = 0; k < b.Count; k++)
        {
            var (wx, wy) = b.CellWorld(k);
            float rx = wx - b.X, ry = wy - b.Y;
            lPts += b.M[k] * (rx * rx + ry * ry) * b.Omega;
        }
        AnchorL += lBody - lPts;
        DustFromFragmentsKg += b.Mass; DustFragments++;
        return true;
    }

    // ------------------------------------------------------------------ the step

    [NoDeepCopy] private int[] _dsCell = Array.Empty<int>(), _dsTx = Array.Empty<int>(), _dsTy = Array.Empty<int>();
    [NoDeepCopy] private byte[] _dsMode = Array.Empty<byte>(), _dsWake = Array.Empty<byte>();
    [NoDeepCopy] private float[] _dsFx = Array.Empty<float>(), _dsFy = Array.Empty<float>(), _dsPhx = Array.Empty<float>(), _dsPhy = Array.Empty<float>();
    [NoDeepCopy] private float[] _dsGux = Array.Empty<float>(), _dsGuy = Array.Empty<float>(), _dsW = Array.Empty<float>();
    [NoDeepCopy] private float[] _dsDepM = Array.Empty<float>(), _dsDepE = Array.Empty<float>(), _dsDepPx = Array.Empty<float>(), _dsDepPy = Array.Empty<float>();
    [NoDeepCopy] private float[] _dsDm = Array.Empty<float>(), _dsDpx = Array.Empty<float>(), _dsDpy = Array.Empty<float>(), _dsDe = Array.Empty<float>();
    /// <summary>Most a dust species may move per settling sub-step, as a fraction of a cell.</summary>
    private const float DustMaxFraction = 0.45f;

    /// <summary>One dust step of length h (after chemistry): condensation, settling, deposition, beds.</summary>
    private void StepDust(float h)
    {
        if (h <= 0) return;
        int ns = Gas.Species.Count;
        bool any = false;
        for (int s = 0; s < ns; s++)
        {
            var md = Mats[Gas.Species[s]];
            if (md.Particulate) any = true;
            else if (Cfg.DustCondense && md.DustId > 0 && md.BoilK >= Cfg.DustCondenseMinBoilK) { long c0 = SimProf.Now(); CondenseVapour(s); SimProf.Add(75, c0); any = true; }
        }
        if (!any && _bedCells.Count == 0) return;
        long t0 = SimProf.Now();
        CacheSpeciesConstants();
        if (HasGravity)
            for (int s = 0; s < Gas.Species.Count; s++)
                if (Mats[Gas.Species[s]].Particulate) SettleSpecies(s, h);
        long b0 = SimProf.Now();
        CheckBeds();
        SimProf.Add(74, b0);
        SimProf.Add(70, t0);
    }

    /// <summary>Vapour of species slot s that has cooled below its boiling point becomes dust of the same material, as
    /// much as brings the cell back up to the boiling point (the latent heat is released into the cell; En unchanged).</summary>
    private void CondenseVapour(int s)
    {
        var md = Mats[Gas.Species[s]];
        var dd = Mats[md.DustId];
        var a = Gas.Rho[s];
        float tb = md.BoilK;
        float de = md.GasEFromT(tb) - dd.GasEFromT(tb); // energy released per kg condensed at the boiling point
        if (de <= 0) return;
        int d = -1;
        for (int i = 0; i < a.Length; i++)
        {
            int skip = a.AsSpan(i).IndexOfAnyExcept(0f);
            if (skip < 0) break;
            i += skip;
            float mv = a[i];
            if (mv <= 0) continue;
            float t = GasTemperature(i);
            if (!(t < tb)) continue;
            float cv = 0;
            for (int q = 0; q < Gas.Species.Count; q++) { float ms = Gas.Rho[q][i]; if (ms > 0) cv += ms * Mats[Gas.Species[q]].CvGas; }
            float dm = Math.Min(mv, cv * (tb - t) / de);
            if (!(dm > 0)) continue;
            if (d < 0) d = Gas.Slot(md.DustId);
            a[i] = mv - dm;
            Gas.Rho[d][i] += dm;
            float tot = 0;
            for (int q = 0; q < Gas.Species.Count; q++) tot += Gas.Rho[q][i];
            Gas.Total[i] = tot;
            DustCondensedKg += dm;
            WakeGas(i);
        }
    }

    /// <summary>Room for n listed cells, keeping the entries already listed (before the optimisation pass it grew
    /// without copying, so a listing that outgrew the scratch dropped the cells it had listed).</summary>
    private void EnsureDustScratch(int n)
    {
        if (_dsDm.Length != W.N) { _dsDm = new float[W.N]; _dsDpx = new float[W.N]; _dsDpy = new float[W.N]; _dsDe = new float[W.N]; }
        if (_dsCell.Length >= n) return;
        int k = Math.Max(n, _dsCell.Length * 2);
        Array.Resize(ref _dsCell, k); Array.Resize(ref _dsTx, k); Array.Resize(ref _dsTy, k); Array.Resize(ref _dsMode, k); Array.Resize(ref _dsWake, k);
        Array.Resize(ref _dsFx, k); Array.Resize(ref _dsFy, k); Array.Resize(ref _dsPhx, k); Array.Resize(ref _dsPhy, k);
        Array.Resize(ref _dsGux, k); Array.Resize(ref _dsGuy, k); Array.Resize(ref _dsW, k);
        Array.Resize(ref _dsDepM, k); Array.Resize(ref _dsDepE, k); Array.Resize(ref _dsDepPx, k); Array.Resize(ref _dsDepPy, k);
    }

    /// <summary>Gravity per cell for the dust listing, under point gravity (a square root and two divisions per cell
    /// otherwise): |g|, its unit vector and the potential at the cell centre, the same floats GravityAt and PotentialAt
    /// give. Rebuilt when the grid or the gravity changes. Uniform gravity needs no table (constants, see DustPrepare).</summary>
    [NoDeepCopy] private float[] _dgG = Array.Empty<float>(), _dgUx = Array.Empty<float>(), _dgUy = Array.Empty<float>(), _dgPhi = Array.Empty<float>();
    [NoDeepCopy] private (int N, float OX, float OY, float Cell, float GcX, float GcY, float Gmag) _dgKey;
    /// <summary>Per-chunk counts and largest move fractions of the parallel dust listing.</summary>
    [NoDeepCopy] private int[] _dsChunkStart = Array.Empty<int>();
    [NoDeepCopy] private float[] _dsChunkMax = Array.Empty<float>();
    /// <summary>Tiles whose 3 x 3 neighbourhood the settling pass has already woken (stamp _dsWakeGen).</summary>
    [NoDeepCopy] private int[] _dsWakeStamp = Array.Empty<int>();
    private int _dsWakeGen;

    private bool DustPointTable()
    {
        if (GravKind != Harness.GravityKind.Point) return false;
        var key = (W.N, W.OX, W.OY, W.Cell, GcX, GcY, Gmag);
        if (_dgPhi.Length == W.N && _dgKey == key) return true;
        int n = W.N;
        if (_dgPhi.Length != n) { _dgG = new float[n]; _dgUx = new float[n]; _dgUy = new float[n]; _dgPhi = new float[n]; }
        Parallel.For(0, W.H, _par, y =>
        {
            for (int x = 0; x < W.W; x++)
            {
                int i = y * W.W + x;
                var (cx, cy) = W.Centre(x, y);
                var (gx, gy) = GravityAt(cx, cy);
                float g = MathF.Sqrt(gx * gx + gy * gy);
                _dgG[i] = g; _dgUx[i] = gx / g; _dgUy[i] = gy / g; _dgPhi[i] = PotentialAt(cx, cy);
            }
        });
        _dgKey = key;
        return true;
    }

    /// <summary>Potential at the centre of cell (x, y), as PotentialAt(W.Centre(x, y)).</summary>
    private float DustPhi(int x, int y, bool table)
    {
        if (table) return _dgPhi[y * W.W + x];
        var (cx, cy) = W.Centre(x, y);
        return PotentialAt(cx, cy);
    }

    /// <summary>List the cells holding dust of slot s with their settling targets for a sub-step of length hs. Returns
    /// the count and the largest move fraction. Cells are listed in index order; the grid is cut into fixed chunks
    /// that are counted, then filled, in parallel (each chunk writes its own slice of the list, so the list is the
    /// same as one serial pass).</summary>
    private int DustPrepare(int s, float hs, float w1, out float maxFrac)
    {
        var a = Gas.Rho[s];
        int len = a.Length;
        bool table = DustPointTable();
        // Uniform gravity (or none): the same for every cell (GravityAt does not depend on the point).
        float g0 = 0, ux0 = 0, uy0 = 0;
        if (!table)
        {
            var (gx, gy) = GravityAt(0, 0);
            g0 = MathF.Sqrt(gx * gx + gy * gy); ux0 = gx / g0; uy0 = gy / g0;
        }
        int chunks = Workers > 1 && len >= 1 << 16 ? Math.Min(Workers * 8, len >> 12) : 1;
        if (_dsChunkStart.Length < chunks + 1) { _dsChunkStart = new int[chunks + 1]; _dsChunkMax = new float[chunks]; }
        int span = (len + chunks - 1) / chunks;
        var starts = _dsChunkStart;
        // Pass 1 (parallel only): count the listed cells of each chunk (dust present and gravity there). One thread lists
        // in a single pass and grows the scratch as it goes.
        void Count(int q)
        {
            int lo = q * span, hi = Math.Min(len, lo + span), k = 0;
            for (int i = lo; i < hi; i++)
            {
                int skip = a.AsSpan(i, hi - i).IndexOfAnyExcept(0f);
                if (skip < 0) break;
                i += skip;
                if (a[i] <= 0) continue;
                float g = table ? _dgG[i] : g0;
                if (g <= 0) continue;
                k++;
            }
            starts[q + 1] = k;
        }
        bool serial = chunks == 1;
        starts[0] = 0;
        maxFrac = 0;
        if (!serial)
        {
            Parallel.For(0, chunks, _par, Count);
            for (int q = 0; q < chunks; q++) starts[q + 1] += starts[q];
            if (starts[chunks] == 0) return 0;
            EnsureDustScratch(starts[chunks]);
        }
        float inv = hs / W.Cell;
        // Pass 2: fill each chunk's slice.
        void Fill(int q)
        {
            int lo = q * span, hi = Math.Min(len, lo + span), k = starts[q];
            float mf = 0;
            for (int i = lo; i < hi; i++)
            {
                int skip = a.AsSpan(i, hi - i).IndexOfAnyExcept(0f);
                if (skip < 0) break;
                i += skip;
                if (a[i] <= 0) continue;
                float g = table ? _dgG[i] : g0;
                if (g <= 0) continue;
                if (serial) EnsureDustScratch(k + 1);
                int x = i % W.W, y = i / W.W;
                float w = w1 * (g / 9.80665f);
                float ux = table ? _dgUx[i] : ux0, uy = table ? _dgUy[i] : uy0;
                _dsCell[k] = i; _dsGux[k] = ux; _dsGuy[k] = uy; _dsW[k] = w;
                _dsFx[k] = w * Math.Abs(ux) * inv; _dsFy[k] = w * Math.Abs(uy) * inv;
                float phiC = DustPhi(x, y, table);
                byte mode = 0;
                _dsTx[k] = _dsTy[k] = -1; _dsPhx[k] = _dsPhy[k] = 0;
                if (Math.Abs(ux) > 1e-6f)
                {
                    int nx = x + (ux > 0 ? 1 : -1);
                    mode |= DustTarget(i, nx, y, phiC, table, out _dsTx[k], out _dsPhx[k]);
                }
                if (Math.Abs(uy) > 1e-6f)
                {
                    int ny = y + (uy < 0 ? 1 : -1); // grid y grows downward, world y up
                    mode |= (byte)(DustTarget(i, x, ny, phiC, table, out _dsTy[k], out _dsPhy[k]) << 2);
                }
                _dsMode[k] = mode;
                _dsDepM[k] = _dsDepE[k] = _dsDepPx[k] = _dsDepPy[k] = 0; _dsWake[k] = 0;
                mf = Math.Max(mf, _dsFx[k] + _dsFy[k]);
                k++;
            }
            _dsChunkMax[q] = mf;
            if (serial) starts[1] = k;
        }
        if (serial) Fill(0); else Parallel.For(0, chunks, _par, Fill);
        for (int q = 0; q < chunks; q++) maxFrac = Math.Max(maxFrac, _dsChunkMax[q]);
        return starts[chunks];
    }

    /// <summary>The move fractions of the n listed cells for a sub-step of length hs (the listing is otherwise
    /// unchanged while nothing has settled: the first sub-step reuses the listing that chose the sub-step count).</summary>
    private void DustRescale(int n, float hs)
    {
        float inv = hs / W.Cell;
        for (int k = 0; k < n; k++)
        {
            float w = _dsW[k];
            _dsFx[k] = w * Math.Abs(_dsGux[k]) * inv; _dsFy[k] = w * Math.Abs(_dsGuy[k]) * inv;
        }
    }

    /// <summary>Wake the gas round cell c (GasWakeCell wakes the 3 x 3 tiles round c's tile), once per tile per pass.</summary>
    private void DustWake(int c)
    {
        int t = W.TileOfIndex(c);
        if (_dsWakeStamp[t] == _dsWakeGen) return;
        _dsWakeStamp[t] = _dsWakeGen;
        WakeGas(c);
    }

    /// <summary>Settling target (nx, ny) of dust in cell c: 1 open gas (move), 2 condensed matter (deposit), 0 none
    /// (grid edge, a body).</summary>
    private byte DustTarget(int c, int nx, int ny, float phiC, bool table, out int j, out float dphi)
    {
        j = -1; dphi = 0;
        if (!W.InGrid(nx, ny)) return 0;
        int t = W.Idx(nx, ny);
        if (GasOpenRaw(t))
        {
            j = t;
            if (HasGravity) dphi = phiC - DustPhi(nx, ny, table);
            return 1;
        }
        if (W.Kind[t] != CellKind.Empty && W.BodyAt[t] == 0 && W.BodyAt[c] == 0) { j = t; return 2; }
        return 0;
    }

    private void SettleSpecies(int s, float h)
    {
        var md = Mats[Gas.Species[s]];
        float w1 = DustSettleSpeed(md);
        if (w1 <= 0) return;
        long l0 = SimProf.Now();
        int n = DustPrepare(s, h, w1, out float maxFrac);
        SimProf.Add(71, l0);
        if (n == 0) return;
        int nsub = maxFrac > DustMaxFraction ? (int)MathF.Ceiling(maxFrac / DustMaxFraction) : 1;
        float hs = h / nsub;
        if (nsub > 1) DustRescale(n, hs);
        int src = md.DustSource;
        for (int sub = 0; sub < nsub; sub++)
        {
            l0 = SimProf.Now();
            if (sub > 0) n = DustPrepare(s, hs, w1, out _);
            SimProf.Add(71, l0);
            if (n == 0) break;
            l0 = SimProf.Now();
            if (UseCDust) DustSettleC(s, n); else DustSettleCs(s, n);
            SimProf.Add(72, l0); l0 = SimProf.Now();
            int ntl = W.TilesX * W.TilesY;
            if (_dsWakeStamp.Length != ntl) { _dsWakeStamp = new int[ntl]; _dsWakeGen = 0; }
            if (++_dsWakeGen == int.MaxValue) { Array.Clear(_dsWakeStamp); _dsWakeGen = 1; }
            for (int k = 0; k < n; k++)
            {
                int c = _dsCell[k];
                if (_dsWake[k] != 0) { DustWake(c); if (_dsTx[k] >= 0 && (_dsMode[k] & 3) == 1) DustWake(_dsTx[k]); if (_dsTy[k] >= 0 && (_dsMode[k] >> 2) == 1) DustWake(_dsTy[k]); }
                float dm = _dsDepM[k];
                if (dm <= 0) continue;
                var (cx, cy) = W.Centre(c % W.W, c / W.W);
                float px = _dsDepPx[k], py = _dsDepPy[k];
                AnchorPx += px; AnchorPy += py; AnchorL += cx * py - cy * px;
                AddToBed(c, src, dm, _dsDepE[k]);
                DustSettledKg += dm;
            }
            SimProf.Add(73, l0);
        }
    }

    /// <summary>The settling arithmetic for the n listed cells of slot s (C# path; ss_dust_settle is the same in C).</summary>
    private void DustSettleCs(int s, int n)
    {
        var rs = Gas.Rho[s];
        int ns = Gas.Species.Count;
        float wakeRel = Cfg.GasSleepRelTol;
        float cvS = _spCv[s], h0S = _spH0[s];
        for (int k = 0; k < n; k++)
        {
            int c = _dsCell[k];
            float m = rs[c];
            if (m <= 0) continue;
            float tot = Gas.Total[c];
            float u = Gas.Mx[c] / tot, v = Gas.My[c] / tot;
            float cv = 0, h0 = 0;
            for (int q = 0; q < ns; q++)
            {
                float ms = Gas.Rho[q][c];
                if (ms <= 0) continue;
                cv += ms * _spCv[q]; h0 += ms * _spH0[q];
            }
            float ke2 = 0.5f * (u * u + v * v);
            float ein = Gas.En[c] - tot * ke2 - h0;
            float t = cv > 0 ? Math.Max(0f, ein / cv) : 0f;
            float e1 = h0S + cvS * t + ke2;
            float vg = u * _dsGux[k] + v * _dsGuy[k];
            int ax = _dsMode[k] & 3, ay = (_dsMode[k] >> 2) & 3;
            bool down = vg + _dsW[k] > 0;
            if (ax == 2 && !down) ax = 0;
            if (ay == 2 && !down) ay = 0;
            float qx = ax != 0 ? _dsFx[k] * m : 0f, qy = ay != 0 ? _dsFy[k] * m : 0f;
            float qq = qx + qy;
            if (!(qq > 0)) continue;
            _dsDm[c] -= qq; _dsDpx[c] -= qq * u; _dsDpy[c] -= qq * v; _dsDe[c] -= qq * e1;
            if (ax == 1) { int j = _dsTx[k]; _dsDm[j] += qx; _dsDpx[j] += qx * u; _dsDpy[j] += qx * v; _dsDe[j] += qx * e1 + qx * _dsPhx[k]; }
            else if (ax == 2) { _dsDepM[k] += qx; _dsDepE[k] += qx * e1; _dsDepPx[k] += qx * u; _dsDepPy[k] += qx * v; }
            if (ay == 1) { int j = _dsTy[k]; _dsDm[j] += qy; _dsDpx[j] += qy * u; _dsDpy[j] += qy * v; _dsDe[j] += qy * e1 + qy * _dsPhy[k]; }
            else if (ay == 2) { _dsDepM[k] += qy; _dsDepE[k] += qy * e1; _dsDepPx[k] += qy * u; _dsDepPy[k] += qy * v; }
            if (qq > wakeRel * tot) _dsWake[k] = 1;
        }
        for (int k = 0; k < n; k++)
        {
            DustApply(rs, _dsCell[k]);
            if (_dsTx[k] >= 0) DustApply(rs, _dsTx[k]);
            if (_dsTy[k] >= 0) DustApply(rs, _dsTy[k]);
        }
    }

    private void DustApply(float[] rs, int i)
    {
        float dm = _dsDm[i], dpx = _dsDpx[i], dpy = _dsDpy[i], de = _dsDe[i];
        if (dm == 0 && dpx == 0 && dpy == 0 && de == 0) return;
        float r = rs[i] + dm;
        rs[i] = r > 0 ? r : 0;
        float tot = 0; // the total stays the exact sum of the species (as the gas step keeps it)
        for (int q = 0; q < Gas.Species.Count; q++) tot += Gas.Rho[q][i];
        Gas.Total[i] = tot;
        Gas.Mx[i] += dpx; Gas.My[i] += dpy; Gas.En[i] += de;
        _dsDm[i] = 0; _dsDpx[i] = 0; _dsDpy[i] = 0; _dsDe[i] = 0;
    }

    /// <summary>Wake every gas tile that holds gas (tests that edit the gas arrays directly).</summary>
    public void WakeAllGasPublic() => WakeAllGas();

    private bool UseCDust => Cfg.CDust && CNative.Available;

    /// <summary>The settling arithmetic in C (ss_dust_settle): the same floats as DustSettleCs.</summary>
    private unsafe void DustSettleC(int s, int n)
    {
        int ns = Gas.Species.Count;
        float** buf = stackalloc float*[Math.Max(ns, 1)];
        var pin = new PinnedSpecies();
        try
        {
            pin.Pin(Gas.Rho, buf);
            fixed (float* tot = Gas.Total, mx = Gas.Mx, my = Gas.My, en = Gas.En, spcv = _spCv, spr = _spR, sph0 = _spH0)
            fixed (int* cell = _dsCell, tx = _dsTx, ty = _dsTy)
            fixed (byte* mode = _dsMode, wake = _dsWake)
            fixed (float* fx = _dsFx, fy = _dsFy, phx = _dsPhx, phy = _dsPhy, gux = _dsGux, guy = _dsGuy, w = _dsW)
            fixed (float* dm = _dsDm, dpx = _dsDpx, dpy = _dsDpy, de = _dsDe)
            fixed (float* depm = _dsDepM, depe = _dsDepE, deppx = _dsDepPx, deppy = _dsDepPy)
            {
                var g = new CNative.Gas { Ns = ns, Rho = pin.Ptrs, Total = tot, Mx = mx, My = my, En = en, SpCv = spcv, SpR = spr, SpH0 = sph0 };
                var a = new CNative.DustArgs
                {
                    Slot = s, N = n, Cell = cell, Tx = tx, Ty = ty, Mode = mode, Fx = fx, Fy = fy, Phx = phx, Phy = phy,
                    Gux = gux, Guy = guy, W = w, Dm = dm, Dpx = dpx, Dpy = dpy, De = de,
                    DepM = depm, DepE = depe, DepPx = deppx, DepPy = deppy, Wake = wake, WakeRel = Cfg.GasSleepRelTol,
                };
                int rc = CNative.ss_dust_settle(&g, &a);
                CDustCalls++;
                if (rc != 0) throw new InvalidOperationException($"ss_dust_settle returned {rc}");
            }
        }
        finally { pin.Dispose(); }
    }

    /// <summary>Can every cell of body b become dust?</summary>
    private bool DustableBody(Body b)
    {
        if (b.Kind == Harness.BodyKind.Projectile || b.EventId != 0) return false;
        for (int k = 0; k < b.Count; k++) if (b.M[k] > 0 && !Dustable(b.Mat[k])) return false;
        return true;
    }

    // ------------------------------------------------------------------ beds

    private void AddToBed(int c, int mat, float m, float e)
    {
        if (_bedM.Length != W.N) { _bedM = new float[W.N]; _bedE = new float[W.N]; _bedMat = new short[W.N]; }
        if (_bedM[c] <= 0) { _bedCells.Add(c); _bedMat[c] = (short)mat; _bedM[c] = 0; _bedE[c] = 0; }
        else if (_bedMat[c] != mat && m > _bedM[c]) _bedMat[c] = (short)mat; // mixed beds take the larger material
        _bedM[c] += m; _bedE[c] += e;
    }

    /// <summary>Full beds become rubble cells; beds whose cell is no longer open gas, or that lost their support, give
    /// their matter back (to the cell's own matter or to the gas).</summary>
    private void CheckBeds()
    {
        if (_bedCells.Count == 0) return;
        for (int k = _bedCells.Count - 1; k >= 0; k--)
        {
            int c = _bedCells[k];
            float m = _bedM[c];
            if (m <= 0) { RemoveBedAt(k); continue; }
            int mat = _bedMat[c];
            var md = Mats[mat];
            if (!GasOpenRaw(c))
            {
                // Something condensed (or a body) is in the cell now: same material joins it, else back to the gas.
                if (W.Kind[c] != CellKind.Empty && W.Mat[c] == mat && W.BodyAt[c] == 0) { W.Mass[c] += m; W.Energy[c] += _bedE[c]; ClearBed(c); RemoveBedAt(k); continue; }
                Resuspend(c); RemoveBedAt(k); continue;
            }
            if (!Supported(c)) { Resuspend(c); RemoveBedAt(k); continue; }
            float full = md.Density * md.GranularPacking * W.CellVolume * Cfg.DustBedFillFraction;
            if (m >= full) { BedToRubble(c); RemoveBedAt(k); }
        }
    }

    private void RemoveBedAt(int k) { int last = _bedCells.Count - 1; _bedCells[k] = _bedCells[last]; _bedCells.RemoveAt(last); }
    private void ClearBed(int c) { _bedM[c] = 0; _bedE[c] = 0; _bedMat[c] = 0; }

    /// <summary>Is there condensed matter next to cell c in the direction of gravity (x or y component)?</summary>
    private bool Supported(int c)
    {
        int x = c % W.W, y = c / W.W;
        var (cx, cy) = W.Centre(x, y);
        var (gx, gy) = GravityAt(cx, cy);
        float g = MathF.Sqrt(gx * gx + gy * gy);
        if (g <= 0) return true; // no gravity: a bed stays where it formed
        if (Math.Abs(gx) > 1e-6f * g) { int nx = x + (gx > 0 ? 1 : -1); if (W.InGrid(nx, y) && W.Kind[W.Idx(nx, y)] != CellKind.Empty) return true; }
        if (Math.Abs(gy) > 1e-6f * g) { int ny = y + (gy < 0 ? 1 : -1); if (W.InGrid(x, ny) && W.Kind[W.Idx(x, ny)] != CellKind.Empty) return true; }
        return false;
    }

    /// <summary>Bed of cell c back into the gas of c (at rest).</summary>
    private void Resuspend(int c)
    {
        float m = _bedM[c], e = _bedE[c];
        int mat = _bedMat[c];
        ClearBed(c);
        if (m <= 0) return;
        var (x, y) = W.Centre(c % W.W, c / W.W);
        AddDust(x, y, mat, m, e, 0, 0);
        DustResuspendedKg += m;
    }

    /// <summary>A full bed becomes a loose rubble cell of its material in cell c (the gas still in c moves to the nearest
    /// open cell). Mass, energy and position (so potential energy) are kept.</summary>
    private void BedToRubble(int c)
    {
        float m = _bedM[c], e = _bedE[c];
        int mat = _bedMat[c];
        ClearBed(c);
        if (Gas.Total[c] > 0) DisplaceGas(c);
        W.SetFull(c);
        W.Mat[c] = (short)mat; W.Kind[c] = CellKind.Granular; W.Comp[c] = 0; W.Mass[c] = m; W.Energy[c] = e;
        W.Bonds[c] = 0; W.Flags[c] = CellFlags.None; W.Damage[c] = 0; W.BondScale[c] = 1;
        W.Vx[c] = 0; W.Vy[c] = 0;
        W.PeakT[c] = Mats[mat].TemperatureFromE(m > 0 ? e / m : 0);
        if (Gas.Total[c] > 0)
        {
            // Nowhere for the gas to go: it stays and shares the cell (counted), as DisplaceGas does.
        }
        DustRubbleCells++;
        Version++;
        WakeGas(c);
    }

    /// <summary>Mass, energy (incl. potential at the cell centre) of the settled-dust beds, for Totals().</summary>
    private (double M, double E) BedTotals()
    {
        double m = 0, e = 0;
        bool grav = HasGravity;
        foreach (int c in _bedCells)
        {
            float bm = _bedM[c];
            if (bm <= 0) continue;
            m += bm; e += _bedE[c];
            if (grav) { var (cx, cy) = W.Centre(c % W.W, c / W.W); e += bm * PotentialAt(cx, cy); }
        }
        return (m, e);
    }
}

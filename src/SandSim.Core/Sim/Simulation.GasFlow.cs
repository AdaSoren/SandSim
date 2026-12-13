using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;

namespace SandSim.Core.Sim;

/// <summary>
/// Compressible multi-species gas on the base grid: finite-volume HLLE (first order, unsplit), positivity-preserving
/// wave speeds (vacuum fronts use the escape speed), reflecting walls at condensed cells, bodies and live event
/// particles, open (vacuum) grid edges with booked outflow, gravity with an energy-exact potential term, and sleeping
/// 4x4 tiles so gas at rest costs nothing.
/// </summary>
public sealed partial class Simulation
{
    private bool[] _gasActive = Array.Empty<bool>();
    private int[] _gasQuiet = Array.Empty<int>();
    /// <summary>Primitive variables of a gas cell for the current sub-step (M6d: one record per cell, so a face reads one
    /// or two cache lines per cell instead of one per variable). H holds gamma; S the entropy function T rho^(1-gamma).</summary>
    private struct GasPrimRec { public float Rho, U, V, P, C, H, T, T0, Phi, S; public int Stamp; }
    [NoDeepCopy] private GasPrimRec[] _gp = Array.Empty<GasPrimRec>();
    [NoDeepCopy] private byte[] _inflow = Array.Empty<byte>(); // per cell: bit f set if mass came in through face f (E,S,W,N) this sub-step
    private int _gPrimGen;
    [NoDeepCopy] private float[] _dMx = Array.Empty<float>(), _dMy = Array.Empty<float>(), _dEn = Array.Empty<float>();
    private readonly List<float[]> _dRho = new();
    [NoDeepCopy] private int[] _dStamp = Array.Empty<int>();
    private int _dGen;
    private readonly List<int> _activeTiles = new();
    public double GasClock;
    public long GasCellUpdates;
    public int ActiveGasTileCount { get { int n = 0; foreach (bool a in _gasActive) if (a) n++; return n; } }
    public bool GasTileActive(int t) => t < _gasActive.Length && _gasActive[t];

    private void EnsureGasArrays()
    {
        int n = W.N;
        if (_gp.Length != n)
        {
            _gp = new GasPrimRec[n];
            _inflow = new byte[n]; _dMx = new float[n]; _dMy = new float[n]; _dEn = new float[n]; _dStamp = new int[n];
            _dRho.Clear();
        }
        while (_dRho.Count < Gas.Species.Count) _dRho.Add(new float[n]);
        int nt = W.TilesX * W.TilesY;
        if (_gasActive.Length != nt) { _gasActive = new bool[nt]; _gasQuiet = new int[nt]; }
    }

    private void GasWakeCell(int i)
    {
        if (W == null) return;
        EnsureGasArrays();
        int x = i % W.W, y = i / W.W;
        int tx = x / W.TileSize, ty = y / W.TileSize;
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                int ax = tx + dx, ay = ty + dy;
                if (ax < 0 || ay < 0 || ax >= W.TilesX || ay >= W.TilesY) continue;
                int t = ay * W.TilesX + ax;
                _gasActive[t] = true; _gasQuiet[t] = 0;
            }
    }

    /// <summary>Wake every tile with gas (after load, paint or anything that changes the walls broadly).</summary>
    internal void WakeAllGas()
    {
        EnsureGasArrays();
        for (int i = 0; i < W.N; i++) if (Gas.Total[i] > 0) GasWakeCell(i);
    }

    /// <summary>Can gas be in / flow through cell c right now? (M6d: inside a gas step the answer is read from a per-cell
    /// cache: walls, bodies and event particles do not move during the gas step.)</summary>
    private bool GasOpen(int c) => _openOn ? _openC[c] != 0 : GasOpenRaw(c);
    [NoDeepCopy] private byte[] _openC = Array.Empty<byte>();
    private bool _openOn;

    private void BuildOpenCache()
    {
        if (_openC.Length != W.N) _openC = new byte[W.N];
        if (UseCGasCells) { BuildOpenCacheC(); _openOn = true; return; } // C core (Simulation.Native.cs)
        int w = W.W, h = W.H;
        System.Threading.Tasks.Parallel.For(0, Math.Min(Workers, 8), _par, k =>
        {
            int y0 = h * k / Math.Min(Workers, 8), y1 = h * (k + 1) / Math.Min(Workers, 8);
            for (int c = y0 * w, ce = y1 * w; c < ce; c++) _openC[c] = GasOpenRaw(c) ? (byte)1 : (byte)0;
        });
        _openOn = true;
    }

    private bool GasOpenRaw(int c)
    {
        if (W.Kind[c] != CellKind.Empty || W.BodyAt[c] != 0) return false;
        if (W.TileOwner[W.TileOfIndex(c)] != 0 && ParticlesIn(c)) return false;
        return true;
    }

    private void GasPrim(int c)
    {
        ref var g = ref _gp[c];
        if (g.Stamp == _gPrimGen) return;
        g.Stamp = _gPrimGen;
        float m = Gas.Total[c];
        float cv = 0, r = 0, h0 = 0;
        if (m <= 0 || !GasOpen(c)) { g.Rho = 0; g.U = 0; g.V = 0; g.P = 0; g.C = 0; g.H = 0; g.T = 0; g.S = 0; g.T0 = float.NegativeInfinity; return; }
        float v = W.CellVolume;
        float u = Gas.Mx[c] / m, w = Gas.My[c] / m;
        for (int s = 0; s < Gas.Species.Count; s++)
        {
            float ms = Gas.Rho[s][c];
            if (ms <= 0) continue;
            cv += ms * _spCv[s]; r += ms * _spR[s]; h0 += ms * _spH0[s];
        }
        float ein = Gas.En[c] - 0.5f * m * (u * u + w * w) - h0;
        float t = cv > 0 ? Math.Max(ein / cv, 1.0f) : 1.0f; // floor for the wave speed only; energy is not changed
        float rho = m / v;
        float p = r / v * t;
        float gamma = (cv + r) / cv;
        g.Rho = rho; g.U = u; g.V = w; g.P = p; g.T = t;
        float phi = 0;
        if (HasGravity) { var (wx, wy) = W.Centre(c % W.W, c / W.W); phi = PotentialAt(wx, wy); }
        g.Phi = phi;
        // Bernoulli constant per kg (cp T + v^2/2 + phi): constant along steady adiabatic flow, never raised by it
        g.T0 = ((cv + r) * t + 0.5f * m * (u * u + w * w)) / m + phi;
        g.C = MathF.Sqrt(gamma * p / rho);
        g.H = (cv + r) / cv; // store gamma
        g.S = t * MathF.Pow(rho, 1 - g.H); // entropy function T rho^(1-gamma), for FrontClamp
    }

    /// <summary>Per-tile accumulators (summed in tile order afterwards, so results do not depend on threading).</summary>
    private sealed class GasAcc
    {
        public double InjMass, InjEnergy, InjPx, InjPy, InjL, AnchorPx, AnchorPy, AnchorL, Lost;
        public int Updates;
        public readonly List<(int Body, int Cell, float Jx, float Jy, float Fx, float Fy)> Pushes = new();
        public void Clear() { InjMass = InjEnergy = InjPx = InjPy = InjL = AnchorPx = AnchorPy = AnchorL = Lost = 0; Updates = 0; Pushes.Clear(); }
    }
    private GasAcc[] _tileAcc = Array.Empty<GasAcc>();
    [NoDeepCopy] private List<(int Cell, int Species, float Deficit)>[] _tileClips = Array.Empty<List<(int, int, float)>>();
    /// <summary>Gas mass that zeroing over-drained cells would have created, repaid from neighbours / left unpaid (kg).</summary>
    /// <summary>Gas pushes on light free bodies that were limited (see the push loop in StepGas).</summary>
    public int GasPushesCapped;
    public bool LogCaps;
    public readonly List<string> CapLog = new();
    private readonly HashSet<int> _capLogged = new();
    public float GasClipRepaid, GasClipUnpaid;

    /// <summary>
    /// A cell driven below zero is set to zero, which creates mass; that mass is taken back from the same species in
    /// the nearest cells that hold it (ring by ring out to 3 cells, at most half of what each holds), so mass is
    /// conserved. Each donor gives a parcel: its share of the donor's energy and momentum goes too (booked as lost
    /// energy and on the anchor), so the donor's temperature and velocity do not change. (Leaving the energy behind
    /// heated the donors, which drained faster, which made more deficits: it ran away in k2-1.)
    /// </summary>
    private void RepayGasClips()
    {
        foreach (int t in _primTiles)
        {
            var list = _tileClips[t];
            foreach (var (c, sp, d) in list)
            {
                if (!float.IsFinite(d) || d <= 0) continue;
                float rem = d;
                int x = c % W.W, y = c / W.W;
                for (int r = 1; r <= 3 && rem > 0; r++)
                {
                    float avail = 0;
                    for (int dy = -r; dy <= r; dy++)
                        for (int dx = -r; dx <= r; dx++)
                        {
                            if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r || !W.InGrid(x + dx, y + dy)) continue;
                            int j = W.Idx(x + dx, y + dy);
                            if (!GasOpen(j) || (_gNode.Length > 0 && _gNode[j] >= 0)) continue;
                            if (Gas.Rho[sp][j] > 0) avail += 0.5f * Gas.Rho[sp][j];
                        }
                    if (avail <= 0) continue;
                    float take = Math.Min(rem, avail), f = take / avail;
                    for (int dy = -r; dy <= r; dy++)
                        for (int dx = -r; dx <= r; dx++)
                        {
                            if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r || !W.InGrid(x + dx, y + dy)) continue;
                            int j = W.Idx(x + dx, y + dy);
                            if (!GasOpen(j) || (_gNode.Length > 0 && _gNode[j] >= 0) || Gas.Rho[sp][j] <= 0) continue;
                            float q = f * 0.5f * Gas.Rho[sp][j];
                            // A parcel: its share of the donor's energy and momentum goes with it (the donor keeps its
                            // temperature and velocity), booked as lost energy and onto the anchor.
                            float fr = Gas.Total[j] > 0 ? q / Gas.Total[j] : 0;
                            float pe = Math.Max(0, Gas.En[j] * fr), px = Gas.Mx[j] * fr, py = Gas.My[j] * fr;
                            Gas.Rho[sp][j] -= q; Gas.Total[j] -= q;
                            Gas.En[j] -= pe; Gas.Mx[j] -= px; Gas.My[j] -= py;
                            LostEnergy += pe;
                            var (pcx, pcy) = W.Centre(j % W.W, j / W.W);
                            AnchorPx += px; AnchorPy += py; AnchorL += pcx * py - pcy * px;
                            WakeGas(j);
                        }
                    rem -= take;
                }
                GasClipRepaid += d - rem;
                GasClipUnpaid += rem;
            }
            list.Clear();
        }
    }
    private readonly List<int> _primTiles = new();
    private int[] _primTileStamp = Array.Empty<int>();
    private int _primTileGen;
    private readonly List<int>[] _colourTiles = { new(), new(), new(), new() };
    private float[] _tileSmax = Array.Empty<float>();

    /// <summary>Worker cap from SANDSIM_THREADS (default 6), read at load.</summary>
    public int Workers = 6;
    private ParallelOptions _par = new() { MaxDegreeOfParallelism = 6 };
    internal void ReadWorkerCap()
    {
        var env = Environment.GetEnvironmentVariable("SANDSIM_THREADS");
        Workers = int.TryParse(env, out int t) && t > 0 ? t : 6;
        _par = new ParallelOptions { MaxDegreeOfParallelism = Workers };
    }

    /// <summary>M6e: persistent gas workers (null: Parallel.ForEach), made at the start of a gas step.</summary>
    [NoDeepCopy] private GasWorkerPool? _pool;
    [NoDeepCopy] private string? _poolKey;

    /// <summary>Make (or keep) the gas worker pool for this gas step. None when GasPool is off or there is one thread
    /// (then nothing is pinned either). The pool is remade when SANDSIM_THREADS, GasPinCpus or GasPoolSpinUs change.
    /// GasPinCpus (off by default: no measured gain) is parsed here; StepGas pins the calling thread to its first
    /// entry for the step and restores it afterwards, and the workers pin themselves when they start.</summary>
    private void EnsurePool()
    {
        if (!Cfg.GasPool || Workers <= 1) { _pool = null; return; }
        string key = Workers + "|" + Cfg.GasPinCpus + "|" + Cfg.GasPoolSpinUs;
        if (_pool != null && _poolKey == key) return;
        _pool = new GasWorkerPool(Workers, GasWorkerPool.ParseCpuList(Cfg.GasPinCpus), Cfg.GasPoolSpinUs);
        _poolKey = key;
    }

    /// <summary>Run body(tile) for every tile of the list: on the caller alone for one thread or fewer than 8 tiles,
    /// else on the persistent pool when there is one (GasPool), else Parallel.ForEach. Same chunk size either way.</summary>
    private void ForTiles(List<int> tiles, Action<int> body)
    {
        if (Workers <= 1 || tiles.Count < 8) { foreach (int t in tiles) body(t); return; }
        if (_pool != null) { _pool.For(tiles, Math.Max(4, tiles.Count / (Workers * 4)), body); return; }
        Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, tiles.Count, Math.Max(4, tiles.Count / (Workers * 4))), _par,
            range => { for (int k = range.Item1; k < range.Item2; k++) body(tiles[k]); });
    }

    private (int x0, int y0, int x1, int y1) TileRect(int t)
    {
        int tx = t % W.TilesX, ty = t / W.TilesX;
        int x0 = tx * W.TileSize, y0 = ty * W.TileSize;
        return (x0, y0, Math.Min(W.W, x0 + W.TileSize), Math.Min(W.H, y0 + W.TileSize));
    }

    /// <summary>Advance the gas field from GasClock to tEnd.</summary>
    /// <summary>M6d: per-species gas constants (cv, R, h0), cached at the start of each gas step (the material
    /// properties are computed ones: R is a division, h0 a chain of products).</summary>
    [NoDeepCopy] private float[] _spCv = Array.Empty<float>(), _spR = Array.Empty<float>(), _spH0 = Array.Empty<float>();

    private void CacheSpeciesConstants()
    {
        int ns = Gas.Species.Count;
        if (_spCv.Length < ns) { _spCv = new float[ns + 8]; _spR = new float[ns + 8]; _spH0 = new float[ns + 8]; }
        for (int s = 0; s < ns; s++) { var md = Mats[Gas.Species[s]]; _spCv[s] = md.CvGas; _spR[s] = md.GasR; _spH0[s] = md.GasH0; }
    }

    private (int, float) StepGas(double tEnd)
    {
        EnsureGasArrays();
        CacheSpeciesConstants();
        if (Cfg.GasOpenCache) BuildOpenCache();
        EnsurePool();
        _pool?.PinCaller();
        try { return StepGasCached(tEnd); }
        finally { _openOn = false; _pool?.UnpinCaller(); }
    }

    private (int, float) StepGasCached(double tEnd)
    {
        int nt = _gasActive.Length;
        if (_tileAcc.Length != nt)
        {
            _tileAcc = new GasAcc[nt]; for (int t = 0; t < nt; t++) _tileAcc[t] = new GasAcc();
            _tileClips = new List<(int, int, float)>[nt]; for (int t = 0; t < nt; t++) _tileClips[t] = new();
            _primTileStamp = new int[nt]; _tileSmax = new float[nt];
        }
        int n = 0;
        float minDt = float.PositiveInfinity;
        int guard = 0;
        double gt0 = GasClock;
        long q0 = System.Diagnostics.Stopwatch.GetTimestamp();
        BuildGasNodes();
        GasPhaseTicks[0] += System.Diagnostics.Stopwatch.GetTimestamp() - q0;
        long[]? ph0 = SimProf.On ? (long[])GasPhaseTicks.Clone() : null;
        long[]? lv0 = SimProf.On ? (long[])GasLevelHist.Clone() : null;
        long ts0 = GasTileSteps, cy0 = GasCycles;
        try { return StepGasInner(tEnd, nt, ref n, ref minDt, ref guard); }
        finally
        {
            long z0 = SimProf.Now(); FinishGasNodes(gt0, tEnd); SimProf.Add(58, z0);
            z0 = SimProf.Now(); PushSlowBodies((float)(tEnd - gt0)); SimProf.Add(59, z0);
            z0 = SimProf.Now(); SweepThinGas(); SimProf.Add(60, z0);
            if (ph0 != null && lv0 != null)
            {
                for (int k = 0; k < 8; k++) { SimProf.AddTicks(40 + k, GasPhaseTicks[k] - ph0[k]); System.Threading.Interlocked.Add(ref SimProf.N[48 + k], GasLevelHist[k] - lv0[k]); }
                System.Threading.Interlocked.Add(ref SimProf.N[56], GasTileSteps - ts0); System.Threading.Interlocked.Add(ref SimProf.N[57], GasCycles - cy0);
            }
        }
    }

    /// <summary>_activeTiles = the active tiles in index order (claude-v2-c: a vectorised skip over the inactive ones;
    /// the same list as the loop it replaces).</summary>
    private void CollectActiveTiles(int nt)
    {
        _activeTiles.Clear();
        var act = System.Runtime.InteropServices.MemoryMarshal.AsBytes(_gasActive.AsSpan(0, nt));
        for (int t = 0; t < nt; t++)
        {
            int skip = act.Slice(t).IndexOfAnyExcept((byte)0);
            if (skip < 0) break;
            t += skip;
            _activeTiles.Add(t);
        }
    }

    private (int, float) StepGasInner(double tEnd, int nt, ref int n, ref float minDt, ref int guard)
    {
        long z1 = SimProf.Now();
        // Event regions open and close cells to gas as particles move (GasOpen), so gas there may have been held while
        // its tile slept: wake every event tile that holds gas (the sleeping-face balance assumes gas at rest).
        // claude-v2-c: the tiles with an owner, found by a vectorised skip over the free ones (same tiles, same order).
        var owners = W.TileOwner.AsSpan(0, nt);
        for (int t = 0; t < nt; t++)
        {
            int skip = owners.Slice(t).IndexOfAnyExcept(0);
            if (skip < 0) break;
            t += skip;
            if (_gasActive[t] || W.TileOwner[t] == 0) continue;
            var (x0, y0, x1, y1) = TileRect(t);
            bool any = false;
            for (int y = y0; y < y1 && !any; y++)
                for (int x = x0; x < x1; x++) if (Gas.Total[y * W.W + x] > 0) { any = true; break; }
            if (any) { _gasActive[t] = true; _gasQuiet[t] = 0; }
        }
        SimProf.Add(61, z1);
        while (GasClock < tEnd - 1e-15)
        {
            CollectActiveTiles(nt);
            if (_activeTiles.Count == 0) { GasClock = tEnd; break; }
            // One cycle. Local time stepping: every active tile gets a level L (it steps H / 2^L) from its own CFL
            // limit, so thin fast gas at a vacuum front or hot vapour next to an impact does not set the step of the
            // whole field. Levels of neighbouring tiles differ by at most one.
            long q1 = System.Diagnostics.Stopwatch.GetTimestamp();
            StampThinSinks(_activeTiles);
            PrepareSubstep(nt, all: true);
            GasPhaseTicks[1] += System.Diagnostics.Stopwatch.GetTimestamp() - q1;
            q1 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_tileLevel.Length != nt) _tileLevel = new int[nt];
            double hRem = tEnd - GasClock; // float trial: the cycle length that lands on tEnd stays double
            int lMax = Cfg.GasRk2 ? 0 : Math.Max(0, Cfg.GasLtsLevels);
            float hMin = float.PositiveInfinity, hMaxT = 0;
            foreach (int t in _activeTiles)
            {
                float sm = _tileSmax[t];
                int tx = t % W.TilesX, ty = t / W.TilesX;
                for (int k2 = 1; k2 < 5; k2++)
                {
                    int ax = tx + (k2 == 1 ? 1 : k2 == 2 ? -1 : 0), ay = ty + (k2 == 3 ? 1 : k2 == 4 ? -1 : 0);
                    if (ax < 0 || ay < 0 || ax >= W.TilesX || ay >= W.TilesY) continue;
                    int a = ay * W.TilesX + ax;
                    if (_gasActive[a] || (_tileCore.Length > 0 && _tileCore[a])) sm = Math.Max(sm, _tileSmax[a]);
                }
                float ht = sm > 0 ? Cfg.GasCfl * W.Cell / sm : float.PositiveInfinity;
                _tileH[t] = ht;
                hMin = Math.Min(hMin, ht); if (!float.IsPositiveInfinity(ht)) hMaxT = Math.Max(hMaxT, ht);
            }
            // Coarseness m: a tile steps hMin * 2^m (the finest tiles step exactly the global CFL step hMin);
            // neighbours differ by at most one; the cycle is as long as the coarsest tile's step (or what is left).
            int mFit = lMax;
            if (float.IsPositiveInfinity(hMin)) mFit = 0;
            else while (mFit > 0 && (double)hMin * (1 << mFit) > hRem * (1 + 1e-12)) mFit--;
            foreach (int t in _activeTiles)
            {
                int m = 0;
                if (!float.IsPositiveInfinity(hMin)) while (m < mFit && hMin * (2 << m) <= _tileH[t]) m++;
                // Ambient scenes (the sky sleeps under gravity): a tile next to sleeping gas steps at the finest level.
                // A coarse tile puts its whole interval's flux through the face into the sleeping cells at once,
                // with no answer from them until they wake; next to a blast front that made kPa noise that ran
                // ahead of the front as fast as the tiles woke (2.5–10 km/s). Vacuum scenes are unchanged.
                if (m > 0 && _ambOn && NextToSleepingGas(t)) m = 0;
                _tileLevel[t] = m; // coarseness for now
            }
            for (int pass = 0; pass < lMax; pass++)
            {
                bool ch = false;
                foreach (int t in _activeTiles)
                {
                    int tx = t % W.TilesX, ty = t / W.TilesX, m = _tileLevel[t];
                    for (int k2 = 1; k2 < 5; k2++)
                    {
                        int ax = tx + (k2 == 1 ? 1 : k2 == 2 ? -1 : 0), ay = ty + (k2 == 3 ? 1 : k2 == 4 ? -1 : 0);
                        if (ax < 0 || ay < 0 || ax >= W.TilesX || ay >= W.TilesY) continue;
                        int a = ay * W.TilesX + ax;
                        if (_gasActive[a] && _tileLevel[a] + 1 < m) m = _tileLevel[a] + 1;
                    }
                    if (m != _tileLevel[t]) { _tileLevel[t] = m; ch = true; }
                }
                if (!ch) break;
            }
            if (SimProf.On && GasCycles % 25 == 0 && !float.IsPositiveInfinity(hMin)) GasStepDiag(hMin);
            int mCyc = 0;
            foreach (int t in _activeTiles) mCyc = Math.Max(mCyc, _tileLevel[t]);
            double H = float.IsPositiveInfinity(hMin) ? hRem : Math.Min(hRem, (double)hMin * (1 << mCyc));
            foreach (int t in _activeTiles) _tileLevel[t] = mCyc - _tileLevel[t]; // level: 0 coarsest, mCyc finest
            int lCyc = mCyc;
            _ltsCycle = lCyc;
            int nf = 1 << lCyc;
            GasCycles++; GasLevelHist[lCyc]++;
            float hf = (float)(H / nf);
            GasPhaseTicks[3] += System.Diagnostics.Stopwatch.GetTimestamp() - q1;
            if (++guard > 2_000_000) throw new SimAbortException("gas solver runaway");
            for (int k = 0; k < nf; k++)
            {
                _ltsK = k;
                if (k > 0)
                {
                    CollectActiveTiles(nt);
                    if (_activeTiles.Count == 0) break;
                    long q2 = System.Diagnostics.Stopwatch.GetTimestamp();
                    PrepareSubstep(nt, all: false);
                    GasPhaseTicks[2] += System.Diagnostics.Stopwatch.GetTimestamp() - q2;
                }
                GasSubstep(hf);
                GasTileSteps += _dueTiles.Count;
                n++; minDt = Math.Min(minDt, hf);
            }
            GasClock += H;
        }
        return (n, minDt);
    }

    /// <summary>Developer aid (SANDSIM_PROF): which cell sets the finest gas step.</summary>
    private void GasStepDiag(float hMin)
    {
        float best = 0; int bc = -1; bool vac = false;
        foreach (int t in _activeTiles)
        {
            if (_tileSmax[t] <= 0 || Cfg.GasCfl * W.Cell / _tileSmax[t] > hMin * 1.0001f) continue;
            var (x0, y0, x1, y1) = TileRect(t);
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int c = y * W.W + x;
                    if (_gp[c].Rho < Cfg.GasMinDensity) continue;
                    float sp = Math.Abs(_gp[c].U) + Math.Abs(_gp[c].V) + _gp[c].C * 1.5f;
                    bool nv = _gp[c].H > 1 && NextToVacuum(c, x, y);
                    if (nv) sp = Math.Max(sp, Math.Abs(_gp[c].U) + Math.Abs(_gp[c].V) + _gp[c].C / Math.Max(_gp[c].H - 1, EscapeMinGm1));
                    if (sp > best) { best = sp; bc = c; vac = nv; }
                }
        }
        // tiles by coarseness (0 = finest) and by their densest cell
        var byM = new int[8]; var byRho = new int[5]; int ext = 0;
        foreach (int t in _activeTiles)
        {
            byM[Math.Min(7, _tileLevel[t])]++;
            var (x0, y0, x1, y1) = TileRect(t);
            float rm = 0; bool ex = false;
            for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++) { int c = y * W.W + x; rm = Math.Max(rm, _gp[c].Rho); if (_gasExt.Length == W.N && _gasExt[c]) ex = true; }
            byRho[rm < 1e-3f ? 0 : rm < 1e-2f ? 1 : rm < 1e-1f ? 2 : rm < 1 ? 3 : 4]++;
            if (ex) ext++;
        }
        Console.Error.WriteLine($"gastiles m=[{string.Join(",", byM)}] rhomax<1e-3,1e-2,1e-1,1,more=[{string.Join(",", byRho)}] exterior={ext}");
        if (bc < 0) { Console.Error.WriteLine($"gasdiag h={hMin:E2} (set by a node or neighbour tile)"); return; }
        string sp0 = "";
        for (int q = 0; q < Gas.Species.Count; q++) if (Gas.Rho[q][bc] > 0.1f * Gas.Total[bc]) sp0 += Mats[Gas.Species[q]].Name + " ";
        Console.Error.WriteLine($"gasdiag t={GasClock * 1e3:F3}ms h={hMin:E2} active={_activeTiles.Count} cell=({bc % W.W},{bc / W.W}) u=({_gp[bc].U:F0},{_gp[bc].V:F0}) c={_gp[bc].C:F0} T={_gp[bc].T:F0} rho={_gp[bc].Rho:E2} vacuum={vac} speed={best:F0} species={sp0}owner={W.TileOwner[W.TileOf(bc % W.W, bc / W.W)]}");
    }

    [NoDeepCopy] private int[] _tileLevel = Array.Empty<int>();
    [NoDeepCopy] private float[] _tileH = Array.Empty<float>();
    private int _ltsCycle, _ltsK;
    /// <summary>Diagnostics: gas cycles, tile steps (tiles computing faces, summed over fine sub-steps), cycles by depth.</summary>
    public long GasCycles, GasTileSteps;
    /// <summary>Profile: node build, cycle prep, sub-step prep, levels, faces, apply, pushes+node absorb, finish (ticks).</summary>
    public readonly long[] GasPhaseTicks = new long[8];
    public readonly long[] GasLevelHist = new long[8];
    private readonly List<int> _dueTiles = new();

    /// <summary>Steps of a tile's interval at the finest level of this cycle.</summary>
    private int TileSpan(int t) => 1 << (_ltsCycle - Math.Min(_tileLevel[t], _ltsCycle));
    private bool TileDue(int t) => _ltsK % TileSpan(t) == 0;
    private bool TileEnds(int t) => (_ltsK + 1) % TileSpan(t) == 0;

    /// <summary>Tiles that compute faces this fine sub-step (all active at the start of a cycle), the tiles whose cells
    /// can be read or written (those, tiles ending their interval, and their 4 neighbours), node refresh, primitives
    /// and per-tile wave speeds.</summary>
    private void PrepareSubstep(int nt, bool all)
    {
        if (_tileH.Length != nt) { _tileH = new float[nt]; }
        if (_tileLevel.Length != nt) _tileLevel = new int[nt];
        _dueTiles.Clear();
        _primTileGen++;
        _primTiles.Clear();
        foreach (int t in _activeTiles)
        {
            bool due = all || TileDue(t);
            if (due) _dueTiles.Add(t);
            else if (TileEnds(t) && _primTileStamp[t] != _primTileGen) { _primTileStamp[t] = _primTileGen; _primTiles.Add(t); }
            if (!due) continue;
            int tx = t % W.TilesX, ty = t / W.TilesX;
            for (int k = 0; k < 5; k++)
            {
                int ax = tx + (k == 1 ? 1 : k == 2 ? -1 : 0), ay = ty + (k == 3 ? 1 : k == 4 ? -1 : 0);
                if (ax < 0 || ay < 0 || ax >= W.TilesX || ay >= W.TilesY) continue;
                int a = ay * W.TilesX + ax;
                if (_primTileStamp[a] == _primTileGen) continue;
                _primTileStamp[a] = _primTileGen; _primTiles.Add(a);
            }
        }
        RefreshNodeCells();
        _gPrimGen++;
        float rhoVac = Cfg.GasMinDensity;
        // M6e: the sub-step's save pass (start state, per-tile accumulators) is done here, in the same loop (the
        // sub-step that follows uses the same prim tiles, and nothing between changes the gas).
        bool save = Cfg.GasPool, rk2 = Cfg.GasRk2;
        if (save) EnsureStageArrays();
        _savedInPrep = save;
        int ns = Gas.Species.Count;
        // Primitive variables for every cell that can be read, and the wave speeds (cycle start: the levels).
        if (UseCGasCells && _openOn && !rk2)
        {
            if (save) foreach (int t in _primTiles) { _tileAcc[t].Clear(); _tileAccFinal[t].Clear(); }
            GasCellsC(GcPrep, _primTiles, all, save, 0, 0); // C core (Simulation.Native.cs)
            return;
        }
        ForTiles(_primTiles, t =>
        {
            var (x0, y0, x1, y1) = TileRect(t);
            float smax = 0;
            bool act = _gasActive[t] || (_tileCore.Length > 0 && _tileCore[t]); // node cells next to resolved gas set the step too
            if (save) { _tileAcc[t].Clear(); _tileAccFinal[t].Clear(); }
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int c = y * W.W + x;
                    GasPrim(c);
                    _inflow[c] = 0;
                    if (save)
                    {
                        _u0Mx[c] = Gas.Mx[c]; _u0My[c] = Gas.My[c]; _u0En[c] = Gas.En[c]; _u0Tot[c] = Gas.Total[c];
                        if (rk2)
                        {
                            for (int q = 0; q < ns; q++) _u0Rho[q][c] = Gas.Rho[q][c];
                            _p0T[c] = _gp[c].T; _p0Rho[c] = _gp[c].Rho; _p0H[c] = _gp[c].H; _p0S[c] = _gp[c].S;
                        }
                    }
                    if (!all || !act || _gp[c].Rho < rhoVac) continue; // trace gas does not flow on its own (see Riemann)
                    float sp = Math.Abs(_gp[c].U) + Math.Abs(_gp[c].V) + _gp[c].C * 1.5f;
                    // a vacuum neighbour can be reached at the escape speed 2c/(gamma-1) (gamma-1 floored, see EscapeMinGm1)
                    float g = _gp[c].H;
                    if (g > 1 && NextToVacuum(c, x, y)) sp = Math.Max(sp, Math.Abs(_gp[c].U) + Math.Abs(_gp[c].V) + _gp[c].C / Math.Max(g - 1, EscapeMinGm1));
                    if (sp > smax) smax = sp;
                }
            if (all) _tileSmax[t] = smax;
        });
    }

    // Stage storage for the two-stage (SSP-RK2, Heun) update: the state and the primitive variables at the start.
    [NoDeepCopy] private float[] _u0Mx = Array.Empty<float>(), _u0My = Array.Empty<float>(), _u0En = Array.Empty<float>();
    private readonly List<float[]> _u0Rho = new();
    [NoDeepCopy] private float[] _p0T = Array.Empty<float>(), _p0Rho = Array.Empty<float>(), _p0H = Array.Empty<float>(), _p0S = Array.Empty<float>();
    [NoDeepCopy] private float[] _u0Tot = Array.Empty<float>();
    /// <summary>Start-of-step primitives as FrontClamp reads them: the saved copies (two stages) or the live arrays.</summary>
    private bool _f0Rk2;
    private float F0T(int j) => _f0Rk2 ? _p0T[j] : _gp[j].T;
    private float F0Rho(int j) => _f0Rk2 ? _p0Rho[j] : _gp[j].Rho;
    private float F0H(int j) => _f0Rk2 ? _p0H[j] : _gp[j].H;
    private float F0S(int j) => _f0Rk2 ? _p0S[j] : _gp[j].S;
    [NoDeepCopy] private int[] _anyStamp = Array.Empty<int>();
    private int _anyGen;
    private GasAcc[] _tileAccFinal = Array.Empty<GasAcc>();

    /// <summary>
    /// One gas sub-step: two forward-Euler stages blended (SSP-RK2): U1 = U0 + h L(U0), U = (U0 + U1 + h L(U1)) / 2.
    /// The second stage lets the low-Mach HLLC run with little dissipation without the explicit-Euler instability.
    /// </summary>
    private bool _savedInPrep;

    private void EnsureStageArrays()
    {
        int ns = Gas.Species.Count, n = W.N;
        while (_dRho.Count < ns) _dRho.Add(new float[n]);
        while (_u0Rho.Count < ns) _u0Rho.Add(new float[n]);
        if (_u0Mx.Length != n)
        {
            _u0Mx = new float[n]; _u0My = new float[n]; _u0En = new float[n];
            _p0T = new float[n]; _p0Rho = new float[n]; _p0H = new float[n]; _p0S = new float[n]; _anyStamp = new int[n];
        }
        if (_u0Tot.Length != n) _u0Tot = new float[n];
        if (_tileAccFinal.Length != _tileAcc.Length) { _tileAccFinal = new GasAcc[_tileAcc.Length]; for (int t = 0; t < _tileAccFinal.Length; t++) _tileAccFinal[t] = new GasAcc(); }
    }

    private void GasSubstep(float h)
    {
        int ns = Gas.Species.Count, n = W.N;
        EnsureStageArrays();
        if (++_anyGen == int.MaxValue) { Array.Clear(_anyStamp); _anyGen = 1; }
        float area = W.Cell * Depth;
        bool rk2 = Cfg.GasRk2;
        // Save the start state and its primitives (cells that can be touched: the prim tiles). M6c: with one stage
        // (the default) only the totals are needed, and the start primitives are the live ones (nothing recomputes
        // them before the finish pass reads them), so the per-species and primitive copies are skipped.
        // M6e: done in the primitive pass (PrepareSubstep) when GasPool is on.
        if (!_savedInPrep) foreach (int t in _primTiles) { _tileAcc[t].Clear(); _tileAccFinal[t].Clear(); }
        if (!_savedInPrep) ForTiles(_primTiles, t =>
        {
            var (x0, y0, x1, y1) = TileRect(t);
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int c = y * W.W + x;
                    _u0Mx[c] = Gas.Mx[c]; _u0My[c] = Gas.My[c]; _u0En[c] = Gas.En[c]; _u0Tot[c] = Gas.Total[c];
                    if (!rk2) continue;
                    for (int sp = 0; sp < ns; sp++) _u0Rho[sp][c] = Gas.Rho[sp][c];
                    _p0T[c] = _gp[c].T; _p0Rho[c] = _gp[c].Rho; _p0H[c] = _gp[c].H; _p0S[c] = _gp[c].S;
                }
        });
        _f0Rk2 = rk2;
        // M6e gathered faces (Simulation.GasGather.cs): off by default (GasGather = false) because it measured 5–9%
        // slower at 6 threads and 8–16% at 1 than the coloured scatter below, with the same results to the last bit.
        // On (SANDSIM_CFG="GasGather=True"), faces write per-cell side slots and the apply loop gathers them.
        bool gather = _gatherOn = Cfg.GasGather && GatherFits();
        if (gather) EnsureGatherArrays();
        else
        {
            foreach (var l in _colourTiles) l.Clear();
            foreach (int t in _dueTiles) _colourTiles[(t % W.TilesX & 1) + 2 * (t / W.TilesX & 1)].Add(t);
        }
        if (_dDone.Length != n) _dDone = new int[n];
        if (_tileClips.Length != _tileAcc.Length) { _tileClips = new List<(int, int, float)>[_tileAcc.Length]; for (int t = 0; t < _tileClips.Length; t++) _tileClips[t] = new(); }
        int nStages = Cfg.GasRk2 ? 2 : 1;
        float sw = 1.0f / nStages; // weight of each stage's fluxes in the result
        for (int stage = 0; stage < nStages; stage++)
        {
            if (stage == 1)
            {
                _gPrimGen++;
                ForTiles(_primTiles, t =>
                {
                    var (x0, y0, x1, y1) = TileRect(t);
                    for (int y = y0; y < y1; y++)
                        for (int x = x0; x < x1; x++) GasPrim(y * W.W + x);
                });
            }
            _dGen++;
            if (_dGen == int.MaxValue) { Array.Clear(_dStamp); Array.Clear(_dDone); Array.Clear(_slot); _dGen = 1; }
            long q4 = System.Diagnostics.Stopwatch.GetTimestamp();
            bool simd = Cfg.GasSimd && Vector.IsHardwareAccelerated;
            // M6e: faces write per-cell side slots (no shared writes), so all due tiles run in one loop.
            if (gather) { _slotsDirty = true; ForTiles(_dueTiles, t => FaceTile(t, h, area, simd)); }
            // Faces, in 4 colours of tiles: tiles of one colour are two apart, so no two write the same cell.
            else if (UseCGasFaces) foreach (var list in _colourTiles) FaceTilesC(list, h, area, simd); // C core (Simulation.Native.cs)
            else foreach (var list in _colourTiles) ForTiles(list, t => FaceTile(t, h, area, simd));
            GasPhaseTicks[4] += System.Diagnostics.Stopwatch.GetTimestamp() - q4; q4 = System.Diagnostics.Stopwatch.GetTimestamp();
            // Euler step of this stage (the second stage then blends with the start state).
            bool last = stage == 1;
            if (!gather && nStages == 1 && UseCGasCells && _openOn) GasCellsC(GcApply, _primTiles, false, false, 0, 0); // C core
            else ForTiles(_primTiles, t =>
            {
                var (x0, y0, x1, y1) = TileRect(t);
                for (int y = y0; y < y1; y++)
                    for (int x = x0; x < x1; x++)
                    {
                        int c = y * W.W + x;
                        if (gather) GatherCell(c, x);
                        bool now = _dStamp[c] > _dDone[c];
                        // a cell of an active tile takes its changes at the end of its tile's interval
                        if (now && _gasActive[t] && !TileEnds(t)) now = false;
                        if (!now && !(last && _anyStamp[c] == _anyGen)) continue;
                        if (now) _dDone[c] = _dGen;
                        _anyStamp[c] = _anyGen;
                        float tot = 0;
                        for (int sp = 0; sp < ns; sp++)
                        {
                            float v = Gas.Rho[sp][c] + (now ? _dRho[sp][c] : 0);
                            if (last) v = 0.5f * (_u0Rho[sp][c] + v);
                            if (v < 0 && !(_gNode.Length > 0 && _gNode[c] >= 0))
                            {
                                // Over-drained (a cell of a coarser tile frozen while a finer neighbour draws on it, thin
                                // fast gas): zero it and repay the mass this creates from its neighbours (below). A node
                                // cell's outflow is taken from its whole node, so it may go below zero here.
                                _tileClips[t].Add((c, sp, -v));
                                v = 0;
                            }
                            Gas.Rho[sp][c] = v; tot += v; _dRho[sp][c] = 0;
                        }
                        Gas.Total[c] = tot;
                        float mx = Gas.Mx[c] + (now ? _dMx[c] : 0), my = Gas.My[c] + (now ? _dMy[c] : 0), en = Gas.En[c] + (now ? _dEn[c] : 0);
                        if (last) { mx = 0.5f * (_u0Mx[c] + mx); my = 0.5f * (_u0My[c] + my); en = 0.5f * (_u0En[c] + en); }
                        Gas.Mx[c] = mx; Gas.My[c] = my; Gas.En[c] = en;
                        _dMx[c] = _dMy[c] = _dEn[c] = 0;
                    }
            });
            _slotsDirty = false; // the gather cleared every slot it read (every written slot's cell was touched)
            GasPhaseTicks[5] += System.Diagnostics.Stopwatch.GetTimestamp() - q4;
            RepayGasClips();
        }
        long q6 = System.Diagnostics.Stopwatch.GetTimestamp();
        // Pushes on free bodies (serial: several tiles may push one body); each stage's impulse counts half.
        foreach (int t in _primTiles)
            foreach (var (bid, g, jx, jy, fx, fy) in _tileAcc[t].Pushes)
            {
                if (FindBody(bid) is not { } b || b.EventId != 0) continue;
                float ke0 = b.KineticEnergy;
                float ix = sw * jx, iy = sw * jy;
                // Backstop for very light bodies (a sliver of boiled-off liquid; k2-1 once pushed 34 ug of LH2 to
                // 6000 km/s): the wall flux is explicit, so one sub-step's impulse could carry it past any speed the
                // gas can follow. It may be pushed up to the gas's own speed plus its escape speed into vacuum
                // (2c/(gamma-1), 5c for gamma 1.4); the rest of the impulse goes to the anchor, as for a fixed wall.
                float jn = MathF.Sqrt(ix * ix + iy * iy);
                if (jn > 0 && Gas.Total[g] > 0)
                {
                    float tot = Gas.Total[g], nx = ix / jn, ny = iy / jn;
                    float ug = MathF.Sqrt(Gas.Mx[g] * Gas.Mx[g] + Gas.My[g] * Gas.My[g]) / tot;
                    float cg = MathF.Sqrt(Math.Max(0, 1.67f * GasPressure(g) * W.CellVolume / tot));
                    float room = Math.Max(0, ug + 5 * cg - (b.Vx * nx + b.Vy * ny)) * b.Mass;
                    if (jn > room)
                    {
                        float keep = room / jn, rx = ix * (1 - keep), ry = iy * (1 - keep);
                        AnchorPx += rx; AnchorPy += ry; AnchorL += fx * ry - fy * rx;
                        ix *= keep; iy *= keep;
                        GasPushesCapped++;
                        if (LogCaps && CapLog.Count < 300 && _capLogged.Add(b.Id))
                            CapLog.Add($"t={GasClock:E4} capped push on body {b.Id} {b.Kind} cells {b.Count} {(b.Count > 0 ? Mats[b.Mat[0]].Name : "")} {(b.Count > 0 ? b.CKind[0].ToString() : "")} m={b.Mass:E3} v=({b.Vx:E2},{b.Vy:E2}) vn={b.Vx * nx + b.Vy * ny:E2} jn={jn:E2} room={room:E2} gas tot={tot:E2} ug={ug:E2} cg={cg:E2} p={GasPressure(g):E2} T={GasTemperature(g):E2}");
                    }
                }
                b.Vx += ix / b.Mass; b.Vy += iy / b.Mass;
                b.Omega += ((fx - b.X) * iy - (fy - b.Y) * ix) / Math.Max(b.Inertia, 1e-30f);
                Gas.En[g] -= b.KineticEnergy - ke0; // the body's kinetic energy is paid by the gas cell
            }
        // Node cells: what crossed their faces goes into their node (they are not clamped or woken).
        if (_gasNodes.Count > 0) AbsorbNodeFluxes();
        GasPhaseTicks[6] += System.Diagnostics.Stopwatch.GetTimestamp() - q6; q6 = System.Diagnostics.Stopwatch.GetTimestamp();
        // Finish, per tile: sleep bookkeeping and the bounds.
        float tol = Cfg.GasSleepRelTol;
        // Ambient scenes under gravity: a rounding-noise floor for the sleep test (SimConfig.GasSleepAmbientTol).
        float aTol = _ambOn && HasGravity ? Cfg.GasSleepAmbientTol : 0;
        var qf = _quietFlag;
        if (UseCGasCells && _openOn) GasCellsC(GcFinish, _primTiles, false, false, h, aTol); // C core (Simulation.Native.cs)
        else ForTiles(_primTiles, t =>
        {
            var acc = _tileAccFinal[t];
            var (x0, y0, x1, y1) = TileRect(t);
            bool changed = false;
            float aImp = aTol > 0 ? aTol * area * h * TileSpan(t) : 0;
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int c = y * W.W + x;
                    if (_anyStamp[c] != _anyGen) continue;
                    if (_gNode.Length > 0 && _gNode[c] >= 0) continue;
                    acc.Updates++;
                    float m0 = _u0Tot[c];
                    float tot = Gas.Total[c];
                    float dE = Gas.En[c] - _u0En[c];
                    float change = Math.Abs(tot - m0) / Math.Max(tot, 1e-30f) + Math.Abs(dE) / Math.Max(Math.Abs(Gas.En[c]), 1e-30f);
                    // velocity change per sub-step also keeps a tile awake (slow buoyant flow changes mass and energy
                    // only at second order)
                    float dMom = Math.Abs(Gas.Mx[c] - _u0Mx[c]) + Math.Abs(Gas.My[c] - _u0My[c]);
                    if (dMom > Cfg.GasSleepSpeedTol * Math.Max(tot, 1e-30f) && (aTol <= 0 || dMom > aImp * _gp[c].P)) changed = true;
                    if (tot <= 0) { Gas.Mx[c] = Gas.My[c] = 0; if (Gas.En[c] != 0) { acc.Lost += Gas.En[c]; Gas.En[c] = 0; } continue; }
                    if (change > tol && (aTol <= 0 || change > aTol)) changed = true;
                    FrontClamp(c, acc);
                }
            if (changed) { qf[t] = false; }
        });
        foreach (int t in _primTiles)
        {
            var a = _tileAcc[t];   // fluxes of all stages, each weighted
            InjMass += sw * a.InjMass; InjEnergy += sw * a.InjEnergy; InjPx += sw * a.InjPx; InjPy += sw * a.InjPy; InjL += sw * a.InjL;
            AnchorPx += sw * a.AnchorPx; AnchorPy += sw * a.AnchorPy; AnchorL += sw * a.AnchorL; LostEnergy += sw * a.Lost;
            var f = _tileAccFinal[t];
            AnchorPx += f.AnchorPx; AnchorPy += f.AnchorPy; AnchorL += f.AnchorL; LostEnergy += f.Lost;
            GasCellUpdates += f.Updates;
            if (!qf[t] && !_gasActive[t] && !(_tileCore.Length > 0 && _tileCore[t]))
            {
                _gasActive[t] = true; _gasQuiet[t] = 0;
                _tileLevel[t] = _ltsCycle; _wokeNow.Add(t); // joins at the finest level of this cycle
            }
        }
        // Sleep tiles that did not change (at the end of their interval only: a coarse tile mid-interval has changes pending).
        foreach (int t in _primTiles)
        {
            if (!_gasActive[t]) { qf[t] = true; continue; }
            if (_wokeNow.Contains(t)) continue;
            if (!TileEnds(t)) continue;
            if (qf[t]) { if (++_gasQuiet[t] > 8) _gasActive[t] = false; }
            else _gasQuiet[t] = 0;
            qf[t] = true;
        }
        _wokeNow.Clear();
        GasPhaseTicks[7] += System.Diagnostics.Stopwatch.GetTimestamp() - q6;
    }

    [NoDeepCopy] private int[] _dDone = Array.Empty<int>();
    private readonly HashSet<int> _wokeNow = new();

    /// <summary>Does an active tile share an edge with a sleeping tile that holds gas along that edge?</summary>
    private bool NextToSleepingGas(int t)
    {
        int tx = t % W.TilesX, ty = t / W.TilesX, ts = W.TileSize;
        for (int k = 0; k < 4; k++)
        {
            int ax = tx + (k == 0 ? 1 : k == 1 ? -1 : 0), ay = ty + (k == 2 ? 1 : k == 3 ? -1 : 0);
            if (ax < 0 || ay < 0 || ax >= W.TilesX || ay >= W.TilesY) continue;
            int a = ay * W.TilesX + ax;
            if (_gasActive[a]) continue;
            // the edge cells of the neighbour that face this tile
            int ex = k == 0 ? ax * ts : k == 1 ? Math.Min(W.W, ax * ts + ts) - 1 : -1;
            int ey = k == 2 ? ay * ts : k == 3 ? Math.Min(W.H, ay * ts + ts) - 1 : -1;
            for (int s = 0; s < ts; s++)
            {
                int x = ex >= 0 ? ex : ax * ts + s, y = ey >= 0 ? ey : ay * ts + s;
                if (x < W.W && y < W.H && Gas.Total[y * W.W + x] > 0) return true;
            }
        }
        return false;
    }

    /// <summary>Does tile t compute the face it shares with tile tn (each face once, by the finer side)?</summary>
    private bool FaceMine(int t, int tn, bool eastOrSouth)
        => !_gasActive[tn] || _tileLevel[t] > _tileLevel[tn] || (eastOrSouth && _tileLevel[t] == _tileLevel[tn]);

    private bool[] _quietFlagArr = Array.Empty<bool>();
    private bool[] _quietFlag
    {
        get
        {
            if (_quietFlagArr.Length != _gasActive.Length) { _quietFlagArr = new bool[_gasActive.Length]; Array.Fill(_quietFlagArr, true); }
            return _quietFlagArr;
        }
    }

    /// <summary>Floor on gamma - 1 in the vacuum escape speed 2c/(gamma-1). Every real gas here has gamma - 1 of 0.157
    /// or more (ceramic vapour), so the floor changes nothing for them. A cell that is nearly all dust with a trace of
    /// gas has gamma just above 1: the formula then gives ~1e6 m/s for a front carrying almost no mass, and the gas
    /// sub-step collapsed (100k sub-steps per hit). With the floor such a cell escapes at no more than 20c.</summary>
    internal const float EscapeMinGm1 = 0.1f;

    private bool NextToVacuum(int c, int x, int y)
    {
        for (int d = 0; d < 8; d += 2)
        {
            int nx = x + World.DX[d], ny = y + World.DY[d];
            if (!W.InGrid(nx, ny)) { if (AmbKindAt(x, y, World.DX[d], World.DY[d]) != AmbVacuum) continue; return true; }
            int j = nx + ny * W.W;
            if ((Gas.Total[j] * (1 / W.CellVolume) < Cfg.GasMinDensity || IsSink(j)) && GasOpen(j)) return true;
        }
        return false;
    }

    private void Touch(int c) => _dStamp[c] = _dGen;

    /// <summary>No spurious heating at a front expanding into vacuum: a thin or front cell may not be hotter than the
    /// hottest static temperature around it before the step (expansion only cools); any excess is booked as lost
    /// energy. Elsewhere compression heating (sound, shocks) is physical and kept. Uses only pre-step neighbour data.</summary>
    private void FrontClamp(int c, GasAcc acc)
    {
        float m = Gas.Total[c];
        int x = c % W.W, y = c / W.W;
        float rhoMax = 0, tMax = 0, sMaxT = 0; // sMaxT: max of T rho^(1-gamma) (entropy function)
        bool front = false;
        for (int d = 0; d < 8; d += 2)
        {
            int nx = x + World.DX[d], ny = y + World.DY[d];
            if (!W.InGrid(nx, ny))
            {
                byte ak = AmbKindAt(x, y, World.DX[d], World.DY[d]);
                if (ak == AmbVacuum) { front = true; continue; }
                if (ak == AmbWall) continue;
                // ambient gas beyond the edge: a neighbour at its load state
                ref var ag = ref _amb[AmbIndex(x, y, World.DX[d], World.DY[d])];
                rhoMax = Math.Max(rhoMax, ag.RhoC); tMax = Math.Max(tMax, ag.T);
                if (ag.RhoC >= Cfg.GasMinDensity && (_inflow[c] & (1 << (d >> 1))) != 0) sMaxT = Math.Max(sMaxT, ag.S);
                continue;
            }
            int j = W.Idx(nx, ny);
            if (_gp[j].Stamp == _gPrimGen)
            {
                if (!GasOpen(j)) continue;
                if (F0Rho(j) <= 0) { front = true; continue; }
                rhoMax = Math.Max(rhoMax, F0Rho(j)); tMax = Math.Max(tMax, F0T(j));
                // entropy bound from upwind neighbours only (entropy travels with the gas)
                if (F0Rho(j) >= Cfg.GasMinDensity && (_inflow[c] & (1 << (d >> 1))) != 0) sMaxT = Math.Max(sMaxT, F0S(j));
            }
            else if (GasOpen(j) && Gas.Total[j] <= 0) front = true; // outside the sub-step's tiles: not written now
        }
        if (_gp[c].Stamp == _gPrimGen) { tMax = Math.Max(tMax, F0T(c)); if (F0Rho(c) > 0) sMaxT = Math.Max(sMaxT, F0S(c)); }
        float cv = 0, h0 = 0;
        for (int s = 0; s < Gas.Species.Count; s++)
        {
            float ms = Gas.Rho[s][c];
            if (ms <= 0) continue;
            cv += ms * _spCv[s]; h0 += ms * _spH0[s];
        }
        float ke = 0.5f * (Gas.Mx[c] * Gas.Mx[c] + Gas.My[c] * Gas.My[c]) / m;
        // Positivity of internal energy: a negative value is taken from the cell's own kinetic energy.
        float ein = Gas.En[c] - ke - h0;
        float floorE = cv * 1.0f;
        if (ein < floorE && ke > 0)
        {
            float take = Math.Min(ke, floorE - ein);
            float f = MathF.Sqrt((ke - take) / ke);
            acc.AnchorPx += Gas.Mx[c] * (1 - f); acc.AnchorPy += Gas.My[c] * (1 - f);
            Gas.Mx[c] *= f; Gas.My[c] *= f;
            ke -= take;
        }
        if (tMax <= 0) return;
        float rho = m / W.CellVolume;
        float tNow = (Gas.En[c] - ke - h0) / cv;
        float tCap = float.PositiveInfinity;
        bool thin = front || rho < 0.05f * rhoMax;
        // (1) No new temperature maximum without compression: the gas step may not make a cell hotter than the hottest
        // of itself and its neighbours before the step, times the isentropic factor (rho_new / rho_old)^(gamma - 1)
        // when the cell is being compressed. Sound, stagnation, shocks fed from hot gas and convected heat pass;
        // first-order heating at walls, corners and expansion fronts does not. (Heat sources act outside the gas
        // step and raise the cell's own value.)
        if (_gp[c].Stamp == _gPrimGen && F0Rho(c) > 0)
        {
            float f = rho / F0Rho(c);
            float g1 = F0H(c) - 1;
            // and not above the hottest neighbour state compressed isentropically to this density (no entropy
            // above the neighbourhood's: compression cycles cannot ratchet the temperature up)
            bool hasS = sMaxT > 0;
            float sCap = hasS ? sMaxT * MathF.Pow(rho, g1) : 0;
            if (!(f > 1)) tCap = hasS ? Math.Min(tMax, sCap) : tMax;
            // Compressed: tMax * f^(g1) is at least tMax (f > 1, g1 >= 0, tMax > 0), so the power is not needed
            // where the cap is then decided by tMax or sCap anyway (a thin or front cell, (2) below, or sCap <= tMax).
            // Same floats as computing it.
            else if (g1 >= 0 && (thin || (hasS && sCap <= tMax))) tCap = hasS ? sCap : tMax;
            else
            {
                tCap = tMax * MathF.Pow(f, g1);
                if (hasS) tCap = Math.Min(tCap, sCap);
            }
        }
        // (2) A thin or front cell (expanding into vacuum) no hotter than the hottest static temperature around it.
        if (thin) tCap = Math.Min(tCap, tMax);
        if (float.IsPositiveInfinity(tCap)) return;
        tCap = Math.Max(tCap, Math.Min(tNow, 1.0f));
        float eMax = h0 + cv * tCap + ke;
        if (Gas.En[c] > eMax) { acc.Lost += Gas.En[c] - eMax; Gas.En[c] = eMax; }
    }

    /// <summary>The faces a due tile computes this sub-step. key: the scatter's order of the face (colour of this tile,
    /// cell in the tile, face E/S/W/N), used by the gather (M6e) to add a cell's slots in the same order.</summary>
    private void FaceTile(int t, float h, float area, bool simd)
    {
        var acc = _tileAcc[t];
        var (x0, y0, x1, y1) = TileRect(t);
        float ht = h * TileSpan(t); // this tile's own step (local time stepping)
        var fb = simd ? FaceBatchForThread() : null;
        int ts = W.TileSize;
        int kb = ((t % W.TilesX & 1) + 2 * (t / W.TilesX & 1)) * ts * ts * 4;
        long qq = SimProf.Now();
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int c = y * W.W + x;
                int key = kb + ((y - y0) * ts + (x - x0)) * 4;
                // Each face once, by the finer of its two tiles (at its step; the coarser side is frozen
                // until its own interval ends): east and south inside the tile and toward an equal or
                // coarser or sleeping tile; west and north toward a coarser or sleeping tile.
                // (M6d: with SIMD the faces are listed, then computed in batches and applied in this order.)
                if (x < x1 - 1 || x == W.W - 1 || FaceMine(t, W.TileOf(x + 1, y), true)) { if (fb != null) QueueFace(fb, c, x, y, 1, 0, key); else Face(c, x, y, 1, 0, ht, area, acc, key); }
                if (y < y1 - 1 || y == W.H - 1 || FaceMine(t, W.TileOf(x, y + 1), true)) { if (fb != null) QueueFace(fb, c, x, y, 0, 1, key + 1); else Face(c, x, y, 0, 1, ht, area, acc, key + 1); }
                if (x == x0 && (x == 0 || FaceMine(t, W.TileOf(x - 1, y), false))) { if (fb != null) QueueFace(fb, c, x, y, -1, 0, key + 2); else Face(c, x, y, -1, 0, ht, area, acc, key + 2); }
                if (y == y0 && (y == 0 || FaceMine(t, W.TileOf(x, y - 1), false))) { if (fb != null) QueueFace(fb, c, x, y, 0, -1, key + 3); else Face(c, x, y, 0, -1, ht, area, acc, key + 3); }
                // Gravity enters through the hydrostatic face terms in Riemann() / WallFlux() (well
                // balanced); E + m*phi is kept exact by the face potential terms.
            }
        if (SimProf.On) SimProf.AddTicks(64, SimProf.Now() - qq);
        if (fb != null) FlushFaces(fb, ht, area, acc);
    }

    /// <summary>Flux through the face between cell c and its neighbour in direction (dx, dy).</summary>
    private void Face(int c, int x, int y, int dx, int dy, float h, float area, GasAcc acc, int key)
    {
        int nx = x + dx, ny = y + dy;
        bool cOpen = GasOpen(c);
        bool inGrid = W.InGrid(nx, ny);
        int j = inGrid ? W.Idx(nx, ny) : -1;
        // Ambient boundary: a gas or wall ghost beyond the edge (Simulation.Ambient.cs); a vacuum ghost falls through.
        if (!inGrid && _ambOn && AmbientFace(c, x, y, dx, dy, cOpen, h, area, acc, key)) return;
        if (cOpen && IsSink(c))
        {
            // c is exterior (a sink): the face is an open edge for the gas cell on the other side.
            if (inGrid && GasOpen(j) && !IsSink(j) && Gas.Total[j] > 0)
            {
                GasPrim(j);
                Riemann(j, -1, -dx, dy, h, area, nx, ny, -dx, -dy, acc, key);
            }
            return;
        }
        bool edge = !inGrid || (GasOpen(j) && IsSink(j));
        if (edge) j = -1;
        bool jOpen = !edge && GasOpen(j);
        if (!cOpen && !jOpen) return;
        if (!cOpen && edge) return;
        float mc = cOpen ? Gas.Total[c] : 0, mj = jOpen ? Gas.Total[j] : 0;
        if (mc <= 0 && mj <= 0) return;
        // Orient so that L -> R is +normal; normal n = (dx, dy) in grid coordinates (grid y down, world y up).
        float nwx = dx, nwy = -dy; // world-frame normal
        if (cOpen && (edge || jOpen))
        {
            // Gas-gas or gas-exterior (vacuum) face.
            GasPrim(c);
            if (!edge) GasPrim(j);
            Riemann(c, edge ? -1 : j, nwx, nwy, h, area, x, y, dx, dy, acc, key);
        }
        else
        {
            // Wall on one side.
            int g = cOpen ? c : j;
            int wcell = cOpen ? j : c;
            float sx = cOpen ? nwx : -nwx, sy = cOpen ? nwy : -nwy; // normal from gas into the wall
            GasPrim(g);
            WallFlux(g, wcell, sx, sy, h, area, acc, cOpen ? SideOf(dx, dy) : SideOf(-dx, -dy), key);
        }
        // A cell in a sleeping tile gets only this face (its other faces are not computed this sub-step). Give it
        // back its own outflow through this face, so a sleeping region that is uniform or at rest stays balanced.
        if (jOpen && !_gasActive[W.TileOfIndex(j)]) SleepingFaceBalance(j, -nwx, -nwy, h * area, SideOf(-dx, -dy), key);
    }

    /// <summary>Add the physical flux of cell j's own state out through a face with outward normal n (times A h).
    /// side: the face as a side of j (for the gather slots).</summary>
    private void SleepingFaceBalance(int j, float nx, float ny, float k, int side, int key)
    {
        float rho = _gp[j].Rho;
        if (rho < Cfg.GasMinDensity) return;
        float V = W.CellVolume;
        float un = _gp[j].U * nx + _gp[j].V * ny, p = _gp[j].P;
        float fm = rho * un * k;
        if (_gatherOn)
        {
            SlotPost(j * 4 + side, key, (rho * un * _gp[j].U + p * nx) * k, (rho * un * _gp[j].V + p * ny) * k, (Gas.En[j] / V + p) * un * k, fm);
            return;
        }
        Touch(j);
        _dMx[j] += (rho * un * _gp[j].U + p * nx) * k;
        _dMy[j] += (rho * un * _gp[j].V + p * ny) * k;
        _dEn[j] += (Gas.En[j] / V + p) * un * k;
        float tot = Gas.Total[j];
        for (int s = 0; s < Gas.Species.Count; s++) _dRho[s][j] += fm * Gas.Rho[s][j] / tot;
    }

    private void Riemann(int l, int r, float nx, float ny, float h, float area, int x, int y, int dx, int dy, GasAcc acc, int key)
    {
        int ns = Gas.Species.Count;
        float rhoL = _gp[l].Rho, uL = _gp[l].U * nx + _gp[l].V * ny, tL = -_gp[l].U * ny + _gp[l].V * nx, pL = _gp[l].P, cL = _gp[l].C, gL = _gp[l].H;
        float rhoR = 0, uR = 0, tR = 0, pR = 0, cR = 0, gR = gL;
        if (r >= 0) { rhoR = _gp[r].Rho; uR = _gp[r].U * nx + _gp[r].V * ny; tR = -_gp[r].U * ny + _gp[r].V * nx; pR = _gp[r].P; cR = _gp[r].C; gR = _gp[r].H; }
        else if (r <= -2)
        {
            // ambient ghost (r = -2 - ghost index): still air, already at the face height (Simulation.Ambient.cs)
            ref var ag = ref _amb[-2 - r];
            rhoR = ag.Rho; pR = ag.P; cR = ag.C; gR = ag.H;
        }
        if (rhoL <= 0 && rhoR <= 0) return;
        // Hydrostatic reconstruction: both states are carried isothermally to the face height, the flux is taken
        // between those, and each cell gets back the difference between its own pressure and its face pressure.
        float phiL = 0, phiR = 0, phiF = 0;
        var (cxL, cyL) = W.Centre(x, y);
        float fx = cxL + 0.5f * W.Cell * nx, fy = cyL + 0.5f * W.Cell * ny;
        float sclL = 1, sclR = 1, pLc = pL, pRc = pR;
        if (HasGravity)
        {
            phiL = _gp[l].Phi; phiF = PotentialAt(fx, fy);
            if (r >= 0) phiR = _gp[r].Phi;
            if (pL > 0) { float ps = Math.Max(pL + rhoL * (phiL - phiF), 0.01f * pL); sclL = ps / pL; pL = ps; rhoL *= sclL; }
            if (r >= 0 && pR > 0) { float ps = Math.Max(pR + rhoR * (phiR - phiF), 0.01f * pR); sclR = ps / pR; pR = ps; rhoR *= sclR; }
        }
        // Trace gas (below the vacuum density) is treated as vacuum: it does not expand on its own and two trace cells
        // exchange nothing. It still moves when denser gas pushes into it. Mass stays exact.
        float rv = Cfg.GasMinDensity;
        if (rhoL < rv && rhoR < rv) return;
        float V = W.CellVolume;
        float EL = Gas.En[l] / V * sclL, ER = r >= 0 ? Gas.En[r] / V * sclR : r <= -2 ? _amb[-2 - r].E : 0;
        if (r != -1 && rhoL >= rv && rhoR >= rv && Cfg.GasLowMach)
        {
            float guR = r >= 0 ? _gp[r].U : 0, gvR = r >= 0 ? _gp[r].V : 0; // a ghost is at rest
            // Low-Mach velocity reconstruction (Thornber et al. 2008): the jump of the normal velocity at the face is
            // scaled by z = min(1, Ma). Upwind schemes otherwise damp slow flow like a viscosity of ~c dx (buoyant
            // plumes cannot form); the pressure-jump dissipation that couples pressure and velocity is kept.
            float ma = Math.Max(MathF.Sqrt(_gp[l].U * _gp[l].U + _gp[l].V * _gp[l].V) / Math.Max(cL, 1e-9f),
                                 MathF.Sqrt(guR * guR + gvR * gvR) / Math.Max(cR, 1e-9f));
            float z = Math.Min(1.0f, ma);
            // only in smooth low-speed flow (buoyancy, sound): not across shocks, vapour fronts or strong jumps
            bool smooth = ma < 0.3f && Math.Abs(pL - pR) < 0.05f * Math.Max(pL, pR) && Math.Abs(uL - uR) < 0.1f * Math.Min(cL, cR);
            if (z < 1 && smooth)
            {
                float um = 0.5f * (uL + uR), du = 0.5f * z * (uL - uR);
                float uLn = um + du, uRn = um - du;
                EL += 0.5f * rhoL * (uLn * uLn - uL * uL); ER += 0.5f * rhoR * (uRn * uRn - uR * uR);
                uL = uLn; uR = uRn;
            }
        }
        float sL, sR;
        // wave speeds: a trace side counts as vacuum (its own sound speed is not trusted and not in the time step)
        // (dust: a cell of pure particulate has no pressure, gamma 1 and c 0; it escapes at its own speed only)
        if (rhoR < rv) { sL = uL - cL; sR = uL + (gL > 1 ? 2 * cL / Math.Max(gL - 1, EscapeMinGm1) : 0); }
        else if (rhoL < rv) { sL = uR - (gR > 1 ? 2 * cR / Math.Max(gR - 1, EscapeMinGm1) : 0); sR = uR + cR; }
        else
        {
            // Davis / Einfeldt estimates.
            float sq = MathF.Sqrt(rhoL), sqr = MathF.Sqrt(rhoR);
            float ur = (sq * uL + sqr * uR) / (sq + sqr);
            float cr = MathF.Sqrt((sq * cL * cL + sqr * cR * cR) / (sq + sqr) + 0.5f * sq * sqr / ((sq + sqr) * (sq + sqr)) * (uR - uL) * (uR - uL));
            sL = Math.Min(uL - cL, ur - cr); sR = Math.Max(uR + cR, ur + cr);
        }
        // Fluxes (per area per time) of mass, normal momentum, tangential momentum and energy. HLLC between two gas
        // states (keeps contact waves: heat and species are not smeared across a still interface, so buoyant plumes
        // can form); HLLE next to trace gas or vacuum, where it is positivity preserving.
        float fm, fn, ft, fe;
        float wL = 0, wR = 0, wD = 0; // HLLE weights: F = wL F_L + wR F_R + wD (U_R - U_L)
        int hllcSide = 0;              // HLLC: +1 left state upwind, -1 right state upwind (species follow it)
        float mL = rhoL * uL, mR = rhoR * uR;
        float ssc = 0;
        if (Cfg.GasHllc && r != -1 && rhoL >= rv && rhoR >= rv && sL < sR)
        {
            float dl = rhoL * (sL - uL), dr = rhoR * (sR - uR), den = dl - dr;
            if (den != 0)
            {
                ssc = (pR - pL + uL * dl - uR * dr) / den;
                if (ssc > sL && ssc < sR) hllcSide = ssc >= 0 ? 1 : -1;
            }
        }
        if (hllcSide != 0)
        {
            bool left = hllcSide > 0;
            float rk = left ? rhoL : rhoR, uk = left ? uL : uR, pk = left ? pL : pR, ek = left ? EL : ER, tk = left ? tL : tR;
            float sk = left ? sL : sR;
            float mk = rk * uk;
            fm = mk; fn = mk * uk + pk; fe = uk * (ek + pk);
            if ((left && sL < 0) || (!left && sR > 0))
            {
                float rs = rk * (sk - uk) / (sk - ssc);
                // (dust: nearly pure dust has ~no pressure or sound speed and sk may equal uk in float; rs is then 0 and
                // so is this term, not 0 * inf)
                float es = rs * (ek / rk + (ssc - uk) * (ssc + (sk != uk ? pk / (rk * (sk - uk)) : 0)));
                float skl = sk;
                fm += skl * (rs - rk); fn += skl * (rs * ssc - mk); fe += skl * (es - ek);
            }
            ft = fm * tk;
        }
        else
        {
            if (sL >= 0) wL = 1;
            else if (sR <= 0) wR = 1;
            else { float inv = 1 / (sR - sL); wL = sR * inv; wR = -sL * inv; wD = sL * sR * inv; }
            fm = wL * mL + wR * mR + wD * (rhoR - rhoL);
            fn = wL * (mL * uL + pL) + wR * (mR * uR + pR) + wD * (rhoR * uR - rhoL * uL);
            ft = wL * mL * tL + wR * mR * tR + wD * (rhoR * tR - rhoL * tL);
            fe = wL * uL * (EL + pL) + wR * uR * (ER + pR) + wD * (ER - EL);
        }
        float k = h * area;
        float dm = fm * k, dpn = fn * k, dpt = ft * k, de = fe * k;
        if (_gatherOn)
        {
            RiemannToSlots(l, r, nx, ny, dx, dy, k, dm, dpn, dpt, de, pL, pLc, pR, pRc, phiL, phiR, phiF, fx, fy,
                fm, hllcSide, wL, wR, wD, mL, mR, rhoL, rhoR, acc, key);
            return;
        }
        if (r >= 0)
        {
            // face index from l: E(1,0)=0, S(0,1)=1, W(-1,0)=2, N(0,-1)=3
            int fl = dx == 1 ? 0 : dy == 1 ? 1 : dx == -1 ? 2 : 3;
            if (dm > 0) _inflow[r] |= (byte)(1 << ((fl + 2) & 3)); else if (dm < 0) _inflow[l] |= (byte)(1 << fl);
        }
        else if (r <= -2 && dm < 0) _inflow[l] |= (byte)(1 << (dx == 1 ? 0 : dy == 1 ? 1 : dx == -1 ? 2 : 3)); // in from the ambient
        // Back to world frame.
        float dpx = dpn * nx - dpt * ny, dpy = dpn * ny + dpt * nx;
        // Potential: mass moving across the face changes potential energy (kept exact via the face potential).
        // Hydrostatic correction (the gravity force on each cell): (p_face - p_cell) n A h.
        float corrL = (pL - pLc) * k, corrR = r >= 0 ? (pR - pRc) * k : 0;
        _dMx[l] += corrL * nx; _dMy[l] += corrL * ny;   // outward normal of L is +n
        if (r >= 0) { _dMx[r] -= corrR * nx; _dMy[r] -= corrR * ny; } // outward normal of R is -n
        Touch(l);
        float totL = Gas.Total[l], totR = r >= 0 ? Gas.Total[r] : r <= -2 ? 1 : 0; // a ghost: mass fractions
        float invL = totL > 1e-30f ? 1 / totL : 0, invR = totR > 1e-30f ? 1 / totR : 0;
        for (int s = 0; s < ns; s++)
        {
            var arr = Gas.Rho[s];
            float al = arr[l], ar = r >= 0 ? arr[r] : r <= -2 ? AmbY(s, -2 - r) : 0;
            if (al == 0 && ar == 0) continue; // species in neither cell (M6c: hits add many species)
            float yl = al != 0 ? al * invL : 0, yr = ar != 0 ? ar * invR : 0; // dust: a cell of denormal total (< 1e-30 kg) gives 0, not 0 * inf
            float fs = hllcSide > 0 ? fm * yl * k : hllcSide < 0 ? fm * yr * k
                : (wL * mL * yl + wR * mR * yr + wD * (rhoR * yr - rhoL * yl)) * k;
            _dRho[s][l] -= fs;
            if (r >= 0) _dRho[s][r] += fs;
        }
        _dMx[l] -= dpx; _dMy[l] -= dpy; _dEn[l] -= de + dm * (phiF - phiL);
        if (r >= 0)
        {
            Touch(r);
            _dMx[r] += dpx; _dMy[r] += dpy; _dEn[r] += de - dm * (phiR - phiF);
        }
        else
        {
            // Out of the grid into the exterior vacuum, or exchanged with the ambient air (either sign): boundary exchange.
            acc.InjMass -= dm; acc.InjEnergy -= de + dm * phiF;
            acc.InjPx -= dpx; acc.InjPy -= dpy; acc.InjL -= fx * dpy - fy * dpx;
        }
    }

    /// <summary>Reflecting wall: only pressure (and the reflected momentum) crosses; the wall takes the impulse.</summary>
    private void WallFlux(int g, int wcell, float nx, float ny, float h, float area, GasAcc acc, int side, int key)
    {
        float rho = _gp[g].Rho;
        if (rho <= 0) return;
        float un = _gp[g].U * nx + _gp[g].V * ny, p = _gp[g].P, c = _gp[g].C;
        var (cx, cy) = W.Centre(g % W.W, g / W.W);
        float fx = cx + 0.5f * W.Cell * nx, fy = cy + 0.5f * W.Cell * ny;
        float pc = p;
        if (HasGravity && p > 0)
        {
            // hydrostatic reconstruction to the wall face (see Riemann)
            float ps = Math.Max(p + rho * (_gp[g].Phi - PotentialAt(fx, fy)), 0.01f * p);
            rho *= ps / p; p = ps;
        }
        int bid = wcell >= 0 && wcell < W.N ? W.BodyAt[wcell] : 0;
        // Only a free body in the slow layer moves under the push; a body that belongs to a running event is moved
        // by the event and is a fixed wall for the gas until it is released.
        Body? pushed = bid != 0 && FindBody(bid) is { } fb && !fb.Sleeping && fb.EventId == 0 && !SlowGasBody(fb) ? fb : null;
        // (A slow body is a fixed wall here; it takes the pressure integral over all its faces once per gas step,
        // PushSlowBodies.)
        // A receding wall: the mirror state is taken in the wall's frame, so a body moving away from the gas feels
        // less pressure, and none once it recedes faster than the gas can follow. (A body advancing into the gas keeps
        // the wall-at-rest flux: in its frame the flux scales with the body's speed, which the gas time step does not
        // see, and a 2 km/s fragment in thin cold gas made the explicit update overshoot to NaN in k2-1.)
        if (pushed != null)
        {
            float uw = (pushed.Vx - pushed.Omega * (fy - pushed.Y)) * nx + (pushed.Vy + pushed.Omega * (fx - pushed.X)) * ny;
            if (uw > 0) un -= uw;
        }
        float s = Math.Abs(un) + c;
        // HLLE between the state and its mirror: normal momentum flux p + rho un^2 + s rho un.
        float fn = p + rho * un * un + s * rho * un;
        if (fn < 0) fn = 0;
        float j = fn * h * area;
        float corr = (p - pc) * h * area;
        if (_gatherOn) WallToSlot(g, side, key, -(j * nx - corr * nx), -(j * ny - corr * ny));
        else
        {
            Touch(g);
            _dMx[g] -= j * nx - corr * nx; _dMy[g] -= j * ny - corr * ny;
        }
        // The change of the gas kinetic energy from this impulse stays in the gas as heat (E unchanged) for a wall at
        // rest. A free body takes the impulse; the gas pays the body's kinetic energy change (in the push loop).
        if (pushed != null)
            acc.Pushes.Add((bid, g, j * nx, j * ny, fx, fy)); // a free body is pushed (applied after the face pass)
        else
        {
            acc.AnchorPx += j * nx; acc.AnchorPy += j * ny; acc.AnchorL += fx * j * ny - fy * j * nx;
        }
    }
}

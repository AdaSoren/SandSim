using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SandSim.Core.Harness;
using SandSim.Core.Native;

namespace SandSim.Core.Sim;

/// <summary>
/// The C core (claude-v2-c): pinning and parameter blocks for the C kernels, and the thermal step that uses them.
/// Each kernel has a SimConfig switch (CThermal, ...); off, or without libsandsim_c, the C# code runs unchanged.
/// </summary>
public sealed unsafe partial class Simulation
{
    /// <summary>Which C kernels ran at least once in this simulation (metrics: c_thermal ...).</summary>
    public long CThermalSteps, CLooseSteps;

    // Per-material arrays for the kernels (the derived energies come from the MaterialDef getters: same floats).
    [NoDeepCopy] private float[] _nmCpS = Array.Empty<float>(), _nmCpL = Array.Empty<float>(), _nmCv = Array.Empty<float>(),
        _nmMelt = Array.Empty<float>(), _nmBoil = Array.Empty<float>(), _nmLf = Array.Empty<float>(), _nmEms = Array.Empty<float>(),
        _nmEme = Array.Empty<float>(), _nmEbs = Array.Empty<float>(), _nmEbe = Array.Empty<float>(), _nmCond = Array.Empty<float>(),
        _nmLCond = Array.Empty<float>(), _nmPack = Array.Empty<float>(), _nmEmis = Array.Empty<float>(), _nmLv = Array.Empty<float>(),
        _nmMolar = Array.Empty<float>();

    private void EnsureNativeMats()
    {
        int n = Mats.Count;
        if (_nmCpS.Length == n) return;
        _nmCpS = new float[n]; _nmCpL = new float[n]; _nmCv = new float[n]; _nmMelt = new float[n]; _nmBoil = new float[n];
        _nmLf = new float[n]; _nmEms = new float[n]; _nmEme = new float[n]; _nmEbs = new float[n]; _nmEbe = new float[n];
        _nmCond = new float[n]; _nmLCond = new float[n]; _nmPack = new float[n]; _nmEmis = new float[n]; _nmLv = new float[n];
        _nmMolar = new float[n];
        for (int i = 0; i < n; i++)
        {
            var md = Mats[i];
            _nmCpS[i] = md.CpSolid; _nmCpL[i] = md.CpLiquid; _nmCv[i] = md.CvGas; _nmMelt[i] = md.MeltK; _nmBoil[i] = md.BoilK;
            _nmLf[i] = md.LatentFusion; _nmEms[i] = md.EMeltStart; _nmEme[i] = md.EMeltEnd; _nmEbs[i] = md.EBoilStart;
            _nmEbe[i] = md.EBoilEnd; _nmCond[i] = md.Conductivity; _nmLCond[i] = md.LiquidConductivity;
            _nmPack[i] = md.GranularPacking; _nmEmis[i] = md.Emissivity; _nmLv[i] = md.LatentVapour; _nmMolar[i] = md.MolarMass;
        }
    }

    /// <summary>Pins the per-species gas arrays for one call; builds the float** the C side reads.</summary>
    private ref struct PinnedSpecies
    {
        private GCHandle[]? _h;
        public float** Ptrs;
        public void Pin(List<float[]> rho, float** buf)
        {
            _h = new GCHandle[rho.Count];
            for (int s = 0; s < rho.Count; s++) { _h[s] = GCHandle.Alloc(rho[s], GCHandleType.Pinned); buf[s] = (float*)_h[s].AddrOfPinnedObject(); }
            Ptrs = buf;
        }
        public void Dispose() { if (_h != null) foreach (var h in _h) if (h.IsAllocated) h.Free(); }
    }

    private CNative.World NativeWorld(short* mat, byte* kind, float* mass, float* energy, float* peak, int* body, int* owner, int* tidx) => new()
    {
        W = W.W, H = W.H, N = W.N, TileSize = W.TileSize, TilesX = W.TilesX, TilesY = W.TilesY,
        Cell = W.Cell, Depth = W.Depth, CellVolume = W.CellVolume,
        Mat = mat, Kind = kind, Mass = mass, Energy = energy, PeakT = peak, BodyAt = body, TileOwner = owner, TileIdx = tidx,
    };

    // ------------------------------------------------------------------ thermal

    [NoDeepCopy] private float[] _ntT = Array.Empty<float>(), _ntDE = Array.Empty<float>(), _ntK = Array.Empty<float>(),
        _ntC = Array.Empty<float>(), _ntQE = Array.Empty<float>(), _ntQS = Array.Empty<float>();
    [NoDeepCopy] private byte[] _ntFlag = Array.Empty<byte>();
    [NoDeepCopy] private int[] _ntCand = Array.Empty<int>();
    [NoDeepCopy] private byte[] _ambKindBytes = Array.Empty<byte>();
    private readonly SortedSet<int> _phaseExtra = new();

    private bool UseCThermal => Cfg.CThermal && CNative.Available;

    /// <summary>ThermalSubstep on the C core: conduction, gas-solid exchange and radiation in C (bit-identical to the
    /// C# loop, see native/src/thermal.c), then PhaseChanges in C# over the cells that can change phase or exchange
    /// vapour (the C side lists them; the others do nothing in PhaseChanges).</summary>
    private void ThermalSubstepC(float dt)
    {
        int n = W.N;
        if (_ntT.Length != n)
        {
            _ntT = new float[n]; _ntDE = new float[n]; _ntK = new float[n]; _ntC = new float[n]; _ntQE = new float[n]; _ntQS = new float[n];
            _ntFlag = new byte[n]; _ntCand = new int[n];
        }
        EnsureNativeMats();
        EnsureGasArrays();
        CacheSpeciesConstants();
        if (_ambOn && _ambKindBytes.Length != _amb.Length)
        {
            _ambKindBytes = new byte[_amb.Length];
            for (int k = 0; k < _amb.Length; k++) _ambKindBytes[k] = _amb[k].Kind;
        }
        var prm = new CNative.ThermalParams
        {
            Dt = dt, GasSolidHtcArea = Cfg.GasSolidHeatTransferWm2K * (W.Cell * Depth), LiquidWallHtc = Cfg.LiquidWallHtcWm2K,
            AmbientRadiationK = Cfg.AmbientRadiationK, WakeFloor = _ambOn && HasGravity ? Cfg.GasSleepAmbientTol : 0,
            Threads = Math.Max(1, Workers),
        };
        CNative.ThermalOut o;
        int ns = Gas.Species.Count;
        float** rhoBuf = stackalloc float*[Math.Max(1, ns)];
        var pin = new PinnedSpecies();
        try
        {
            pin.Pin(Gas.Rho, rhoBuf);
            fixed (short* mat = W.Mat) fixed (CellKind* kindp = W.Kind)
            fixed (float* mass = W.Mass, energy = W.Energy, peak = W.PeakT)
            fixed (int* body = W.BodyAt, owner = W.TileOwner, tidx = W.TileIdx)
            fixed (float* tot = Gas.Total, mx = Gas.Mx, my = Gas.My, en = Gas.En, spcv = _spCv, spr = _spR, sph0 = _spH0)
            fixed (bool* act = _gasActive) fixed (int* quiet = _gasQuiet)
            fixed (byte* sees = _seesSpace, amb = _ambKindBytes)
            fixed (float* cps = _nmCpS, cpl = _nmCpL, cv = _nmCv, melt = _nmMelt, boil = _nmBoil, lf = _nmLf, ems = _nmEms, eme = _nmEme,
                ebs = _nmEbs, ebe = _nmEbe, cond = _nmCond, lcond = _nmLCond, pack = _nmPack, emis = _nmEmis, lv = _nmLv, molar = _nmMolar)
            fixed (float* st = _ntT, sde = _ntDE, sk = _ntK, sc = _ntC, sqe = _ntQE, sqs = _ntQS)
            fixed (byte* sflag = _ntFlag) fixed (int* scand = _ntCand)
            {
                byte* kind = (byte*)kindp;
                var w = NativeWorld(mat, kind, mass, energy, peak, body, owner, tidx);
                var m = new CNative.Mats
                {
                    Count = Mats.Count, CpSolid = cps, CpLiquid = cpl, CvGas = cv, MeltK = melt, BoilK = boil, LatentFusion = lf,
                    EMeltStart = ems, EMeltEnd = eme, EBoilStart = ebs, EBoilEnd = ebe, Conductivity = cond, LiquidConductivity = lcond,
                    GranularPacking = pack, Emissivity = emis,
                };
                var g = new CNative.Gas { Ns = ns, Rho = pin.Ptrs, Total = tot, Mx = mx, My = my, En = en, SpCv = spcv, SpR = spr, SpH0 = sph0 };
                var s = new CNative.ThermalScratch { T = st, DE = sde, K = sk, C = sc, QE = sqe, QS = sqs, Flag = sflag, Candidates = scand };
                if (CNative.ss_thermal_prepare(&w, &m, &g, &prm, &s, &o) != 0) throw new InvalidOperationException("ss_thermal_prepare failed");
                if (o.Condensed == 0 && o.AnyGas == 0) return;
                UpdateSeesSpace();
                o.LostEnergy = LostEnergy;
                fixed (byte* sees2 = _seesSpace) fixed (int* spIdx = Gas.SpeciesIndex)
                {
                    var tiles = new CNative.GasTiles { Active = (byte*)act, Quiet = quiet };
                    if (CNative.ss_thermal_run(&w, &m, &g, &tiles, sees2, _ambOn ? amb : null, lv, molar, spIdx, &prm, &s, &o) != 0)
                        throw new InvalidOperationException("ss_thermal_run failed");
                }
            }
        }
        finally { pin.Dispose(); }
        LostEnergy = o.LostEnergy;
        CThermalSteps++;
        PhaseChangesC(o.NCandidates);
    }

    // ------------------------------------------------------------------ gas faces

    [NoDeepCopy] private double[] _ngAcc = Array.Empty<double>();
    [NoDeepCopy] private byte[] _ngSkip = Array.Empty<byte>();
    [NoDeepCopy] private int[] _ngTiles = Array.Empty<int>();
    private readonly List<int> _ngRest = new();
    public long CGasTiles, CGasTilesSkipped;

    /// <summary>The C face kernel takes the scatter path with the open-cell cache (the gather stays in C#).</summary>
    private bool UseCGasFaces => Cfg.CGas && _openOn && !_gatherOn && CNative.Available;

    /// <summary>FaceTile for every tile of one colour: in C (native/src/gas_faces.c, same floats), except tiles with a
    /// rigid body next to them (a free body takes a push), which go through the C# FaceTile. Tiles of one colour
    /// never write the same cell, so the split does not change the result.</summary>
    private void FaceTilesC(List<int> list, float h, float area, bool simd)
    {
        int nt = list.Count;
        if (nt == 0) return;
        if (_ngTiles.Length < nt) { int cap = Math.Max(nt, 2 * _ngTiles.Length); _ngTiles = new int[cap]; _ngSkip = new byte[cap]; _ngAcc = new double[8 * cap]; }
        for (int q = 0; q < nt; q++)
        {
            int t = list[q];
            _ngTiles[q] = t;
            var a = _tileAcc[t];
            int o = 8 * q;
            _ngAcc[o] = a.InjMass; _ngAcc[o + 1] = a.InjEnergy; _ngAcc[o + 2] = a.InjPx; _ngAcc[o + 3] = a.InjPy; _ngAcc[o + 4] = a.InjL;
            _ngAcc[o + 5] = a.AnchorPx; _ngAcc[o + 6] = a.AnchorPy; _ngAcc[o + 7] = a.AnchorL;
        }
        int ns = Gas.Species.Count;
        float** rhoBuf = stackalloc float*[Math.Max(1, ns)];
        float** dRhoBuf = stackalloc float*[Math.Max(1, ns)];
        var pin = new PinnedSpecies();
        var pinD = new PinnedSpecies();
        try
        {
            pin.Pin(Gas.Rho, rhoBuf);
            pinD.Pin(_dRho, dRhoBuf);
            fixed (byte* open = _openC) fixed (bool* sink = _gasSink) fixed (int* thin = _thinStamp)
            fixed (bool* act = _gasActive) fixed (int* lvl = _tileLevel, tidx = W.TileIdx, body = W.BodyAt)
            fixed (GasPrimRec* gp = _gp)
            fixed (float* tot = Gas.Total, mx = Gas.Mx, my = Gas.My, en = Gas.En)
            fixed (float* dmx = _dMx, dmy = _dMy, den = _dEn) fixed (int* dst = _dStamp) fixed (byte* infl = _inflow)
            fixed (AmbGhost* amb = _amb) fixed (float* ambY = _ambY)
            fixed (int* tiles = _ngTiles) fixed (double* acc = _ngAcc) fixed (byte* skip = _ngSkip)
            {
                var g = new CNative.Gas { Ns = ns, Rho = pin.Ptrs, Total = tot, Mx = mx, My = my, En = en };
                var c = new CNative.GasFaceCtx
                {
                    W = W.W, H = W.H, TileSize = W.TileSize, TilesX = W.TilesX, TilesY = W.TilesY,
                    Cell = W.Cell, Depth = Depth, CellVolume = W.CellVolume, OX = W.OX, OY = W.OY,
                    Open = open, Sink = _gasSink.Length > 0 ? (byte*)sink : null, ThinStamp = _thinStamp.Length == W.N ? thin : null, ThinGen = _thinGen,
                    Active = (byte*)act, TileLevel = lvl, TileIdx = tidx, BodyAt = body, LtsCycle = _ltsCycle,
                    Gp = gp, Gas = &g, DMx = dmx, DMy = dmy, DEn = den, DRho = pinD.Ptrs, DStamp = dst, DGen = _dGen, Inflow = infl,
                    Amb = _ambOn ? amb : null, AmbY = ambY, AmbNs = _ambNs, AmbOn = _ambOn ? 1 : 0,
                    Grav = NativeGravity(), HasGravity = HasGravity ? 1 : 0, GasMinDensity = Cfg.GasMinDensity,
                    LowMach = Cfg.GasLowMach ? 1 : 0, Hllc = Cfg.GasHllc ? 1 : 0,
                };
                if (CNative.ss_gas_faces(&c, tiles, nt, h, acc, skip, Math.Max(1, Workers)) != 0) throw new InvalidOperationException("ss_gas_faces failed");
            }
        }
        finally { pin.Dispose(); pinD.Dispose(); }
        _ngRest.Clear();
        for (int q = 0; q < nt; q++)
        {
            int t = _ngTiles[q];
            if (_ngSkip[q] != 0) { _ngRest.Add(t); continue; }
            var a = _tileAcc[t];
            int o = 8 * q;
            a.InjMass = _ngAcc[o]; a.InjEnergy = _ngAcc[o + 1]; a.InjPx = _ngAcc[o + 2]; a.InjPy = _ngAcc[o + 3]; a.InjL = _ngAcc[o + 4];
            a.AnchorPx = _ngAcc[o + 5]; a.AnchorPy = _ngAcc[o + 6]; a.AnchorL = _ngAcc[o + 7];
        }
        CGasTiles += nt - _ngRest.Count; CGasTilesSkipped += _ngRest.Count;
        if (_ngRest.Count > 0) ForTiles(_ngRest, t => FaceTile(t, h, area, simd));
    }

    // ------------------------------------------------------------------ loose matter

    [NoDeepCopy] private float[] _nlKeys = Array.Empty<float>();
    [NoDeepCopy] private int[] _nlArr = Array.Empty<int>(), _nlPrev = Array.Empty<int>(), _nlSorted = Array.Empty<int>();
    private int _nlPrevCnt = -1;
    private CNative.Gravity _nlPrevGrav;
    public long CLooseSortsCached;
    private bool UseCLoose => Cfg.CLoose && CNative.Available;

    private CNative.Gravity NativeGravity() => new()
    {
        Kind = GravKind switch { GravityKind.Uniform => 1, GravityKind.Point => 2, _ => 0 },
        Gx = Gx, Gy = Gy, GcX = GcX, GcY = GcY, Gmag = Gmag,
    };

    /// <summary>StepLoose on the C core (native/src/loose.c): the scan, .NET's sort order and the serial move loop.</summary>
    private int StepLooseC(float dt)
    {
        int n = W.N;
        if (_nlKeys.Length != n || _nlPrev.Length != n) { _nlKeys = new float[n]; _nlArr = new int[n]; _nlPrev = new int[n]; _nlSorted = new int[n]; _nlPrevCnt = -1; }
        EnsureGasArrays();
        var gr = NativeGravity();
        var io = new CNative.LooseIo { AnchorPx = AnchorPx, AnchorPy = AnchorPy, InjL = InjL, MovedGen = _movedGen };
        int ns = Gas.Species.Count;
        float** rhoBuf = stackalloc float*[Math.Max(1, ns)];
        var pin = new PinnedSpecies();
        try
        {
            pin.Pin(Gas.Rho, rhoBuf);
            fixed (short* mat = W.Mat, comp = W.Comp) fixed (CellKind* kindp = W.Kind) fixed (CellFlags* flagp = W.Flags)
            fixed (byte* bonds = W.Bonds)
            fixed (float* mass = W.Mass, energy = W.Energy, peak = W.PeakT, dmg = W.Damage, bs = W.BondScale, vx = W.Vx, vy = W.Vy)
            fixed (int* body = W.BodyAt, owner = W.TileOwner, tidx = W.TileIdx)
            fixed (float* tot = Gas.Total, mx = Gas.Mx, my = Gas.My, en = Gas.En)
            fixed (bool* act = _gasActive) fixed (int* quiet = _gasQuiet)
            fixed (float* travel = _travel, keys = _nlKeys) fixed (int* stamp = _movedStamp, arr = _nlArr, prev = _nlPrev, sorted = _nlSorted)
            {
                var w = NativeWorld(mat, (byte*)kindp, mass, energy, peak, body, owner, tidx);
                var x = new CNative.WorldExt
                {
                    MatW = mat, Comp = comp, Damage = dmg, BondScale = bs, Vx = vx, Vy = vy, Flags = (byte*)flagp, Bonds = bonds, OX = W.OX, OY = W.OY,
                };
                var g = new CNative.Gas { Ns = ns, Rho = pin.Ptrs, Total = tot, Mx = mx, My = my, En = en };
                var tiles = new CNative.GasTiles { Active = (byte*)act, Quiet = quiet };
                var s = new CNative.LooseScratch { Travel = travel, MovedStamp = stamp, Keys = keys, Arr = arr, Prev = prev, Sorted = sorted, PrevCnt = _nlPrevCnt, PrevGrav = _nlPrevGrav };
                if (CNative.ss_loose_step(&w, &x, &g, &tiles, &gr, dt, Math.Max(1, Workers), &s, &io) != 0)
                    throw new InvalidOperationException("ss_loose_step failed");
                _nlPrevCnt = s.PrevCnt; _nlPrevGrav = s.PrevGrav;
                if (io.SortCached != 0) CLooseSortsCached++;
            }
        }
        finally { pin.Dispose(); }
        CLooseSteps++;
        if (io.Listed == 0) return 0;
        AnchorPx = io.AnchorPx; AnchorPy = io.AnchorPy; InjL = io.InjL; _movedGen = io.MovedGen;
        if (io.Moves > 0) { Version++; _topologyVersion++; }
        return io.Moves;
    }

    /// <summary>PhaseChanges over the C kernel's candidate cells, in index order, with the same body as the C# loop.
    /// A cell emptied by evaporation opens a face for its east and south neighbours (visited later in the C# loop),
    /// so those join the walk if they were condensed at the start.</summary>
    private void PhaseChangesC(int nc)
    {
        bool anyLiquid = false;
        var extra = _phaseExtra;
        extra.Clear();
        var cand = _ntCand;
        int k = 0;
        while (true)
        {
            int nextC = k < nc ? cand[k] : int.MaxValue;
            int nextE = extra.Count > 0 ? extra.Min : int.MaxValue;
            if (nextC == int.MaxValue && nextE == int.MaxValue) break;
            int i;
            if (nextE < nextC) { i = nextE; extra.Remove(i); }
            else { i = nextC; k++; if (nextE == nextC) extra.Remove(nextE); }
            if (W.Mass[i] <= 0) continue;
            var md = Mats[W.Mat[i]];
            float e = W.Energy[i] / W.Mass[i];
            float lf = md.LiquidFraction(e);
            if (W.Kind[i] == CellKind.Solid && lf >= 0.5f) Melt(i);
            else if (W.Kind[i] == CellKind.Liquid && lf < 0.5f) Freeze(i);
            if (W.Mass[i] > 0 && W.Kind[i] == CellKind.Liquid && md.LatentVapour > 0) anyLiquid = true;
            SurfaceExchange(i);
            if (W.Mass[i] <= 0)
            {
                int x = i % W.W;
                if (x + 1 < W.W && (_ntFlag[i + 1] & 1) != 0) extra.Add(i + 1);
                if (i + W.W < W.N && (_ntFlag[i + W.W] & 1) != 0) extra.Add(i + W.W);
            }
        }
        if (!anyLiquid) return;
        // BulkBoil reads only the liquid cells of the condensed list (both of its loops skip the others).
        _condensed.Clear();
        for (int i = 0; i < W.N; i++)
            if ((_ntFlag[i] & 1) != 0 && W.Kind[i] == CellKind.Liquid && W.Mass[i] > 0) _condensed.Add(i);
        BulkBoil();
    }

    // ------------------------------------------------------------------ gas cell passes (native/src/gas_cells.c)

    /// <summary>The per-cell gas passes on the C core: the open cache, the primitive pass of PrepareSubstep, the
    /// single-stage Euler update and the finish pass (sleep test, FrontClamp). Two stages (GasRk2) and the gathered
    /// faces (GasGather) stay on the C# loops.</summary>
    private bool UseCGasCells => Cfg.CGas && !Cfg.GasRk2 && CNative.Available;
    public long CGasCellPasses;
    [NoDeepCopy] private int[] _ncTiles = Array.Empty<int>(), _ncUpd = Array.Empty<int>();
    [NoDeepCopy] private double[] _ncAcc = Array.Empty<double>();
    [NoDeepCopy] private byte[] _ncChanged = Array.Empty<byte>();

    private void BuildOpenCacheC()
    {
        fixed (CellKind* kindp = W.Kind) fixed (int* body = W.BodyAt, owner = W.TileOwner, tidx = W.TileIdx)
        fixed (int* pocc = _pOcc) fixed (byte* open = _openC)
        {
            var w = NativeWorld(null, (byte*)kindp, null, null, null, body, owner, tidx);
            if (CNative.ss_gas_open_cache(&w, _pOcc.Length > 0 ? pocc : null, _pOcc.Length, _pOccGen, open, Math.Max(1, Workers)) != 0)
                throw new InvalidOperationException("ss_gas_open_cache failed");
        }
    }

    private const int GcPrep = 0, GcApply = 1, GcFinish = 2;

    /// <summary>Runs one gas cell pass over the tiles (in list order). prep: all/save as PrepareSubstep; finish: h.</summary>
    private void GasCellsC(int mode, List<int> list, bool all, bool save, float h, float aTol)
    {
        int nt = list.Count;
        if (nt == 0) return;
        if (_ncTiles.Length < nt)
        {
            int cap = Math.Max(nt, 2 * _ncTiles.Length);
            _ncTiles = new int[cap]; _ncUpd = new int[cap]; _ncAcc = new double[3 * cap]; _ncChanged = new byte[cap];
        }
        for (int q = 0; q < nt; q++) _ncTiles[q] = list[q];
        if (mode == GcFinish)
            for (int q = 0; q < nt; q++)
            {
                var f = _tileAccFinal[list[q]];
                _ncAcc[3 * q] = f.AnchorPx; _ncAcc[3 * q + 1] = f.AnchorPy; _ncAcc[3 * q + 2] = f.Lost;
            }
        int ns = Gas.Species.Count;
        float** rhoBuf = stackalloc float*[Math.Max(1, ns)];
        float** dRhoBuf = stackalloc float*[Math.Max(1, ns)];
        var pin = new PinnedSpecies();
        var pinD = new PinnedSpecies();
        var clips = new CNative.GasClipBuf();
        try
        {
            pin.Pin(Gas.Rho, rhoBuf);
            pinD.Pin(_dRho, dRhoBuf);
            fixed (byte* open = _openC) fixed (bool* sink = _gasSink) fixed (int* thin = _thinStamp)
            fixed (bool* act = _gasActive, core = _tileCore) fixed (int* lvl = _tileLevel)
            fixed (GasPrimRec* gp = _gp)
            fixed (float* tot = Gas.Total, mx = Gas.Mx, my = Gas.My, en = Gas.En)
            fixed (float* spcv = _spCv, spr = _spR, sph0 = _spH0)
            fixed (float* u0mx = _u0Mx, u0my = _u0My, u0en = _u0En, u0tot = _u0Tot)
            fixed (float* dmx = _dMx, dmy = _dMy, den = _dEn) fixed (int* dst = _dStamp, ddone = _dDone, anys = _anyStamp, gnode = _gNode)
            fixed (byte* infl = _inflow) fixed (AmbGhost* amb = _amb) fixed (float* smax = _tileSmax)
            fixed (int* tiles = _ncTiles, upd = _ncUpd) fixed (double* acc = _ncAcc) fixed (byte* chg = _ncChanged)
            {
                var g = new CNative.Gas { Ns = ns, Rho = pin.Ptrs, Total = tot, Mx = mx, My = my, En = en, SpCv = spcv, SpR = spr, SpH0 = sph0 };
                var c = new CNative.GasCellsCtx
                {
                    W = W.W, H = W.H, TileSize = W.TileSize, TilesX = W.TilesX, TilesY = W.TilesY,
                    Cell = W.Cell, Depth = Depth, CellVolume = W.CellVolume, OX = W.OX, OY = W.OY,
                    Open = open, Sink = _gasSink.Length > 0 ? (byte*)sink : null, ThinStamp = _thinStamp.Length == W.N ? thin : null, ThinGen = _thinGen,
                    Active = (byte*)act, TileCore = _tileCore.Length > 0 ? (byte*)core : null, TileLevel = lvl, LtsCycle = _ltsCycle, LtsK = _ltsK,
                    Gp = gp, PrimGen = _gPrimGen, Gas = &g, Inflow = infl,
                    U0Mx = u0mx, U0My = u0my, U0En = u0en, U0Tot = u0tot,
                    DMx = dmx, DMy = dmy, DEn = den, DRho = pinD.Ptrs, DStamp = dst, DDone = ddone, DGen = _dGen,
                    AnyStamp = anys, AnyGen = _anyGen, GNode = _gNode.Length > 0 ? gnode : null,
                    Amb = _ambOn ? amb : null, Grav = NativeGravity(), HasGravity = HasGravity ? 1 : 0,
                    GasMinDensity = Cfg.GasMinDensity, SleepRelTol = Cfg.GasSleepRelTol, SleepAmbientTol = aTol, SleepSpeedTol = Cfg.GasSleepSpeedTol,
                };
                int threads = Math.Max(1, Workers), rc;
                if (mode == GcPrep) rc = CNative.ss_gas_prep(&c, tiles, nt, all ? 1 : 0, save ? 1 : 0, smax, threads);
                else if (mode == GcApply) rc = CNative.ss_gas_apply(&c, tiles, nt, &clips, threads);
                else rc = CNative.ss_gas_finish(&c, tiles, nt, h, acc, upd, chg, threads);
                if (rc != 0) throw new InvalidOperationException($"ss_gas cell pass {mode} failed ({rc})");
            }
            if (mode == GcApply)
                for (int k = 0; k < clips.N; k++)
                {
                    var cl = clips.P[k];
                    _tileClips[list[cl.TilePos]].Add((cl.Cell, cl.Species, cl.Deficit));
                }
        }
        finally { pin.Dispose(); pinD.Dispose(); if (clips.P != null) CNative.ss_gas_clip_buf_free(&clips); }
        if (mode == GcFinish)
        {
            var qf = _quietFlag;
            for (int q = 0; q < nt; q++)
            {
                int t = list[q];
                var f = _tileAccFinal[t];
                f.AnchorPx = _ncAcc[3 * q]; f.AnchorPy = _ncAcc[3 * q + 1]; f.Lost = _ncAcc[3 * q + 2];
                f.Updates += _ncUpd[q];
                if (_ncChanged[q] != 0) qf[t] = false;
            }
        }
        CGasCellPasses++;
    }
}

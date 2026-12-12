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

    public long CGasTiles, CGasTilesSkipped;
    // The context of the face pass in progress (a stack struct of FaceTilesC, valid while it runs ForTiles).
    [NoDeepCopy] private IntPtr _nfCtx;
    private float _nfH, _nfArea;
    private bool _nfSimd;
    [NoDeepCopy] private Action<int>? _nfBody;

    /// <summary>The C face kernel takes the scatter path with the open-cell cache (the gather stays in C#).</summary>
    private bool UseCGasFaces => Cfg.CGas && _openOn && !_gatherOn && CNative.Available;

    /// <summary>FaceTile for every tile of one colour: in C (native/src/gas_faces.c, same floats), except tiles with a
    /// rigid body next to them (a free body takes a push), which go through the C# FaceTile. Tiles of one colour
    /// never write the same cell, so the split does not change the result. ForTiles (the gas worker pool) spreads
    /// the tiles and C is called per tile on one thread: no OpenMP team for the many small sub-step lists.</summary>
    private void FaceTilesC(List<int> list, float h, float area, bool simd)
    {
        int nt = list.Count;
        if (nt == 0) return;
        long skipped0 = CGasTilesSkipped;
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
                _nfCtx = (IntPtr)(&c); _nfH = h; _nfArea = area; _nfSimd = simd;
                try { ForTiles(list, _nfBody ??= FaceTileC); }
                finally { _nfCtx = IntPtr.Zero; }
            }
        }
        finally { pin.Dispose(); pinD.Dispose(); }
        CGasTiles += nt - (CGasTilesSkipped - skipped0);
    }

    /// <summary>One tile of FaceTilesC (on a gas worker): C, or the C# FaceTile when a body is next to the tile.</summary>
    private void FaceTileC(int t)
    {
        var a = _tileAcc[t];
        double* acc = stackalloc double[8];
        acc[0] = a.InjMass; acc[1] = a.InjEnergy; acc[2] = a.InjPx; acc[3] = a.InjPy; acc[4] = a.InjL;
        acc[5] = a.AnchorPx; acc[6] = a.AnchorPy; acc[7] = a.AnchorL;
        byte skip = 0;
        int tt = t;
        if (CNative.ss_gas_faces((CNative.GasFaceCtx*)_nfCtx, &tt, 1, _nfH, acc, &skip, 1) != 0) throw new InvalidOperationException("ss_gas_faces failed");
        if (skip != 0) { System.Threading.Interlocked.Increment(ref CGasTilesSkipped); FaceTile(t, _nfH, _nfArea, _nfSimd); return; }
        a.InjMass = acc[0]; a.InjEnergy = acc[1]; a.InjPx = acc[2]; a.InjPy = acc[3]; a.InjL = acc[4];
        a.AnchorPx = acc[5]; a.AnchorPy = acc[6]; a.AnchorL = acc[7];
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
            if (md.CharFraction > 0) { Pyrolyse(i); continue; } // wood: chars instead of melting (Simulation.Fuels.cs)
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
    // The context of the cell pass in progress (a stack struct of GasCellsC, valid while it runs ForTiles).
    [NoDeepCopy] private IntPtr _ncCtx, _ncSmax;
    private int _ncAll, _ncSave;
    private float _ncH;
    [NoDeepCopy] private Action<int>? _ncPrepBody, _ncApplyBody, _ncFinishBody;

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
        if (list.Count == 0) return;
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
            fixed (bool* act = _gasActive, core = _tileCore) fixed (int* lvl = _tileLevel)
            fixed (GasPrimRec* gp = _gp)
            fixed (float* tot = Gas.Total, mx = Gas.Mx, my = Gas.My, en = Gas.En)
            fixed (float* spcv = _spCv, spr = _spR, sph0 = _spH0)
            fixed (float* u0mx = _u0Mx, u0my = _u0My, u0en = _u0En, u0tot = _u0Tot)
            fixed (float* dmx = _dMx, dmy = _dMy, den = _dEn) fixed (int* dst = _dStamp, ddone = _dDone, anys = _anyStamp, gnode = _gNode)
            fixed (byte* infl = _inflow) fixed (AmbGhost* amb = _amb) fixed (float* smax = _tileSmax)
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
                _ncCtx = (IntPtr)(&c); _ncSmax = (IntPtr)smax; _ncAll = all ? 1 : 0; _ncSave = save ? 1 : 0; _ncH = h;
                try
                {
                    if (mode == GcPrep) ForTiles(list, _ncPrepBody ??= PrepTileC);
                    else if (mode == GcApply) ForTiles(list, _ncApplyBody ??= ApplyTileC);
                    else ForTiles(list, _ncFinishBody ??= FinishTileC);
                }
                finally { _ncCtx = IntPtr.Zero; _ncSmax = IntPtr.Zero; }
            }
        }
        finally { pin.Dispose(); pinD.Dispose(); }
        CGasCellPasses++;
    }

    private void PrepTileC(int t)
    {
        int tt = t;
        if (CNative.ss_gas_prep((CNative.GasCellsCtx*)_ncCtx, &tt, 1, _ncAll, _ncSave, (float*)_ncSmax, 1) != 0)
            throw new InvalidOperationException("ss_gas_prep failed");
    }

    private void ApplyTileC(int t)
    {
        int tt = t;
        var clips = new CNative.GasClipBuf();
        try
        {
            if (CNative.ss_gas_apply((CNative.GasCellsCtx*)_ncCtx, &tt, 1, &clips, 1) != 0) throw new InvalidOperationException("ss_gas_apply failed");
            if (clips.N > 0)
            {
                var l = _tileClips[t];
                for (int k = 0; k < clips.N; k++) l.Add((clips.P[k].Cell, clips.P[k].Species, clips.P[k].Deficit));
            }
        }
        finally { if (clips.P != null) CNative.ss_gas_clip_buf_free(&clips); }
    }

    private void FinishTileC(int t)
    {
        var f = _tileAccFinal[t];
        double* acc = stackalloc double[3];
        acc[0] = f.AnchorPx; acc[1] = f.AnchorPy; acc[2] = f.Lost;
        int tt = t, upd = 0;
        byte chg = 0;
        if (CNative.ss_gas_finish((CNative.GasCellsCtx*)_ncCtx, &tt, 1, _ncH, acc, &upd, &chg, 1) != 0) throw new InvalidOperationException("ss_gas_finish failed");
        f.AnchorPx = acc[0]; f.AnchorPy = acc[1]; f.Lost = acc[2];
        f.Updates += upd;
        if (chg != 0) _quietFlagArr[t] = false;
    }

    // ------------------------------------------------------------------ event-solver contacts (native/src/contacts.c)

    private bool UseCContacts => Cfg.CContacts && CNative.Available;
    public long CContactCalls;
    [NoDeepCopy] private int[][] _ncpI = Array.Empty<int[]>(), _ncpJ = Array.Empty<int[]>();
    [NoDeepCopy] private int[] _ncpCount = Array.Empty<int>();

    private const int PcSearch = 0, PcFilter = 1;

    /// <summary>The pair search of FindContactsCore (mode PcSearch, over _dyn, with the hash just built) or FilterVerlet
    /// (PcFilter, over the Verlet list) in C. Same chunks as the C# loops, joined in order, so the pair list is the
    /// same as on one thread. n: items; parallel: the C# loop's own condition for its chunked Parallel.For.</summary>
    private void PairsC(int mode, int n, float h, float skin, List<int> outI, List<int> outJ, bool parallel)
    {
        if (n == 0) return;
        int chunks = parallel ? Math.Min(64, Workers * 4) : 1;
        if (_ncpI.Length < chunks)
        {
            Array.Resize(ref _ncpI, chunks); Array.Resize(ref _ncpJ, chunks); Array.Resize(ref _ncpCount, chunks);
            for (int k = 0; k < chunks; k++) if (_ncpI[k] == null) { _ncpI[k] = new int[256]; _ncpJ[k] = new int[256]; }
        }
        var dyn = CollectionsMarshal.AsSpan(_dyn);
        var vi = CollectionsMarshal.AsSpan(_vlI);
        var vj = CollectionsMarshal.AsSpan(_vlJ);
        fixed (float* x = P.X, y = P.Y, vx = P.Vx, vy = P.Vy, s = P.S) fixed (PFlags* fl = P.Flags) fixed (int* slots = P.BondSlots)
        fixed (bool* alive = B.Alive) fixed (int* ba = B.A, bb = B.B) fixed (int* head = _hashHead, next = _hashNext)
        fixed (long* pcx = _pcx, pcy = _pcy) fixed (sbyte* pcl = _pClass) fixed (float* ch = _classH, cv = _classV) fixed (int* cc = _classCount)
        fixed (int* dynp = dyn, vip = vi, vjp = vj)
        {
            var c = new CNative.PCtx
            {
                X = x, Y = y, Vx = vx, Vy = vy, S = s, Flags = (byte*)fl, BondSlots = slots, BAlive = (byte*)alive, BA = ba, BB = bb,
                HashHead = head, HashNext = next, Pcx = pcx, Pcy = pcy, PClass = pcl, ClassH = ch, ClassV = cv, ClassCount = cc,
                Mask = _hashMask, NClasses = NClasses, Cf = Cfg.ContactFraction, Skin = skin, H = h,
            };
            IntPtr cp = (IntPtr)(&c), dp = (IntPtr)dynp, ip = (IntPtr)vip, jp = (IntPtr)vjp;
            void Run(int k, int a, int b)
            {
                while (true)
                {
                    int cap = _ncpI[k].Length, cnt;
                    fixed (int* oi = _ncpI[k], oj = _ncpJ[k])
                        cnt = mode == PcSearch
                            ? CNative.ss_search_pairs((CNative.PCtx*)cp, (int*)dp + a, b - a, oi, oj, cap)
                            : CNative.ss_filter_verlet((CNative.PCtx*)cp, (int*)ip, (int*)jp, a, b, oi, oj, cap);
                    if (cnt < 0) throw new InvalidOperationException("ss contact search failed");
                    if (cnt <= cap) { _ncpCount[k] = cnt; return; }
                    int nc = Math.Max(cnt, 2 * cap);
                    _ncpI[k] = new int[nc]; _ncpJ[k] = new int[nc]; // the search is pure: run it again with room
                }
            }
            if (chunks == 1) Run(0, 0, n);
            else System.Threading.Tasks.Parallel.For(0, chunks, _par, k => Run(k, (int)((long)n * k / chunks), (int)((long)n * (k + 1) / chunks)));
        }
        for (int k = 0; k < chunks; k++)
        {
            int cnt = _ncpCount[k], o = outI.Count;
            CollectionsMarshal.SetCount(outI, o + cnt); CollectionsMarshal.SetCount(outJ, o + cnt);
            _ncpI[k].AsSpan(0, cnt).CopyTo(CollectionsMarshal.AsSpan(outI).Slice(o));
            _ncpJ[k].AsSpan(0, cnt).CopyTo(CollectionsMarshal.AsSpan(outJ).Slice(o));
        }
        CContactCalls++;
    }

    [NoDeepCopy] private CNative.GridHandle? _cgrid;
    private int _cgridCand;
    public long CGridCalls;

    /// <summary>FindContactsCore on the C core with the sorted grid (native/src/contacts.c, ss_cgrid): candidates,
    /// size classes and the pair search in C, chunks joined in order (same pairs, same order as the C# hash search).
    /// False when the grid cannot hold the extent (the caller then takes the hash path).</summary>
    private bool FindContactsGridC(float h, float skin, List<int> outI, List<int> outJ)
    {
        int nd = _dyn.Count;
        _cgrid ??= new CNative.GridHandle();
        IntPtr gp = _cgrid.Ptr;
        bool parallel = Workers > 1 && nd >= 256;
        int chunks = parallel ? Math.Min(64, Workers * 4) : 1;
        if (_ncpI.Length < chunks)
        {
            Array.Resize(ref _ncpI, chunks); Array.Resize(ref _ncpJ, chunks); Array.Resize(ref _ncpCount, chunks);
            for (int k = 0; k < chunks; k++) if (_ncpI[k] == null) { _ncpI[k] = new int[256]; _ncpJ[k] = new int[256]; }
        }
        var dyn = CollectionsMarshal.AsSpan(_dyn);
        fixed (float* x = P.X, y = P.Y, vx = P.Vx, vy = P.Vy, s = P.S) fixed (PFlags* fl = P.Flags) fixed (int* slots = P.BondSlots)
        fixed (byte* nb = P.NBond, nb0 = P.NBond0)
        fixed (bool* alive = B.Alive) fixed (int* ba = B.A, bb = B.B) fixed (int* dynp = dyn)
        {
            var inp = new CNative.CGridIn
            {
                X = x, Y = y, Vx = vx, Vy = vy, S = s, Flags = (byte*)fl, NBond = nb, NBond0 = nb0, BondSlots = slots,
                BAlive = (byte*)alive, BA = ba, BB = bb, Count = P.Count, Cell = W.Cell, Cf = Cfg.ContactFraction, Skin = skin, H = h,
            };
            long t0 = SimProf.Now();
            int nc = CNative.ss_cgrid_build(gp, &inp, dynp, nd);
            SimProf.Add(24, t0);
            if (nc == -2) return false;
            if (nc < 0) throw new InvalidOperationException("ss_cgrid_build failed");
            _cgridCand = nc;
            if (nc == 0) return true;
            IntPtr dp = (IntPtr)dynp;
            void Run(int k, int a, int b)
            {
                while (true)
                {
                    int cap = _ncpI[k].Length, cnt;
                    long tc = SimProf.Now();
                    fixed (int* oi = _ncpI[k], oj = _ncpJ[k])
                        cnt = CNative.ss_cgrid_search(gp, (int*)dp + a, b - a, oi, oj, cap);
                    SimProf.Add(27, tc);
                    if (cnt < 0) throw new InvalidOperationException("ss_cgrid_search failed");
                    if (cnt <= cap) { _ncpCount[k] = cnt; return; }
                    int ncap = Math.Max(cnt, 2 * cap);
                    _ncpI[k] = new int[ncap]; _ncpJ[k] = new int[ncap]; // the search is pure: run it again with room
                }
            }
            t0 = SimProf.Now();
            if (chunks == 1) Run(0, 0, nd);
            else System.Threading.Tasks.Parallel.For(0, chunks, _par, k => Run(k, (int)((long)nd * k / chunks), (int)((long)nd * (k + 1) / chunks)));
            SimProf.Add(25, t0);
            GC.KeepAlive(_cgrid);
        }
        long tj = SimProf.Now();
        for (int k = 0; k < chunks; k++)
        {
            int cnt = _ncpCount[k], o = outI.Count;
            CollectionsMarshal.SetCount(outI, o + cnt); CollectionsMarshal.SetCount(outJ, o + cnt);
            _ncpI[k].AsSpan(0, cnt).CopyTo(CollectionsMarshal.AsSpan(outI).Slice(o));
            _ncpJ[k].AsSpan(0, cnt).CopyTo(CollectionsMarshal.AsSpan(outJ).Slice(o));
        }
        SimProf.Add(26, tj);
        CGridCalls++; CContactCalls++;
        return true;
    }
}

using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace SandSim.Core.Native;

/// <summary>
/// P/Invoke surface of the C core (native/include/sandsim_c.h, libsandsim_c.so). Structs mirror the C ones field for
/// field (sequential, natural alignment). The library is looked up next to this assembly first (the plugin and the
/// test output copy it there), then SANDSIM_C_LIB (a full path), then the normal search path.
/// </summary>
public static unsafe class CNative
{
    public const int AbiVersion = 14;
    private const string Lib = "sandsim_c";

    static CNative()
    {
        try { NativeLibrary.SetDllImportResolver(typeof(CNative).Assembly, Resolve); }
        catch (InvalidOperationException) { /* a resolver is already set for this assembly */ }
    }

    private static IntPtr Resolve(string name, Assembly asm, DllImportSearchPath? path)
    {
        if (name != Lib) return IntPtr.Zero;
        PassiveOpenMp();
        var env = Environment.GetEnvironmentVariable("SANDSIM_C_LIB");
        if (!string.IsNullOrEmpty(env) && NativeLibrary.TryLoad(env, out var h0)) return h0;
        string dir = Path.GetDirectoryName(asm.Location) ?? ".";
        foreach (var f in new[] { "libsandsim_c.so", "sandsim_c.dll", "libsandsim_c.dylib" })
        {
            string p = Path.Combine(dir, f);
            if (File.Exists(p) && NativeLibrary.TryLoad(p, out var h)) return h;
        }
        return NativeLibrary.TryLoad(name, asm, path, out var h2) ? h2 : IntPtr.Zero;
    }

    [DllImport("libc", EntryPoint = "setenv")] private static extern int libc_setenv(string name, string value, int overwrite);

    /// <summary>OpenMP threads of the C kernels sleep when idle instead of spinning (OMP_WAIT_POLICY=passive, unless the
    /// variable is set already): the C# phases between C calls (event solver, gas worker pool) need those cores.
    /// libgomp reads the variable when it loads, so this runs before the library is loaded. .NET's
    /// Environment.SetEnvironmentVariable does not reach the C environment on Linux, hence libc setenv.</summary>
    private static void PassiveOpenMp()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("OMP_WAIT_POLICY") != null) return;
        try { libc_setenv("OMP_WAIT_POLICY", "passive", 0); } catch (Exception) { /* no libc: keep the default */ }
    }

    private static int _available = -1;
    private static string _why = "";

    /// <summary>True when the C core loaded and has the ABI this code was written against.</summary>
    public static bool Available
    {
        get
        {
            if (_available < 0)
            {
                try
                {
                    int v = ss_abi_version();
                    _available = v == AbiVersion ? 1 : 0;
                    if (_available == 0) _why = $"libsandsim_c ABI {v}, expected {AbiVersion}";
                }
                catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    _available = 0; _why = e.Message;
                }
                if (_available == 0) Console.Error.WriteLine("sandsim_c: C core not available, using the C# kernels (" + _why + ")");
            }
            return _available == 1;
        }
    }

    public static string Why => _why;
    public static string BuildInfo => Available ? Marshal.PtrToStringAnsi(ss_build_info()) ?? "" : "unavailable: " + _why;

    [StructLayout(LayoutKind.Sequential)]
    public struct World
    {
        public int W, H, N, TileSize, TilesX, TilesY;
        public float Cell, Depth, CellVolume;
        public short* Mat;
        public byte* Kind;
        public float* Mass, Energy, PeakT;
        public int* BodyAt, TileOwner, TileIdx;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Mats
    {
        public int Count;
        public float* CpSolid, CpLiquid, CvGas, MeltK, BoilK, LatentFusion;
        public float* EMeltStart, EMeltEnd, EBoilStart, EBoilEnd;
        public float* Conductivity, LiquidConductivity, GranularPacking, Emissivity;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Gas
    {
        public int Ns;
        public float** Rho;
        public float* Total, Mx, My, En;
        public float* SpCv, SpR, SpH0;
    }

    /// <summary>ss_dust_args (ABI 14): one dust settling sub-step (Simulation.Dust.cs).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DustArgs
    {
        public int Slot, N;
        public int* Cell, Tx, Ty;
        public byte* Mode;
        public float* Fx, Fy, Phx, Phy, Gux, Guy, W;
        public float* Dm, Dpx, Dpy, De;
        public float* DepM, DepE, DepPx, DepPy;
        public byte* Wake;
        public float WakeRel;
    }
    [DllImport(Lib)] public static extern int ss_dust_settle(Gas* g, DustArgs* a);

    [StructLayout(LayoutKind.Sequential)]
    public struct GasTiles
    {
        public byte* Active;
        public int* Quiet;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThermalParams
    {
        public float Dt, GasSolidHtcArea, LiquidWallHtc, AmbientRadiationK, WakeFloor;
        public int Threads;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThermalOut
    {
        public double LostEnergy;
        public int Condensed, AnyGas, Sub, NCandidates;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThermalScratch
    {
        public float* T, DE, K, C, QE, QS;
        public byte* Flag;
        public int* Candidates;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Gravity { public int Kind; public float Gx, Gy, GcX, GcY, Gmag; }

    [StructLayout(LayoutKind.Sequential)]
    public struct WorldExt
    {
        public short* MatW, Comp;
        public float* Damage, BondScale, Vx, Vy;
        public byte* Flags, Bonds;
        public float OX, OY;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LooseScratch { public float* Travel; public int* MovedStamp; public float* Keys; public int* Arr; public int* Prev, Sorted; public int PrevCnt; public Gravity PrevGrav; }

    [StructLayout(LayoutKind.Sequential)]
    public struct LooseIo
    {
        public double AnchorPx, AnchorPy, InjL;
        public int MovedGen, Moves, Listed, SortCached;
    }

    [DllImport(Lib)] public static extern int ss_loose_step(World* w, WorldExt* x, Gas* g, GasTiles* t, Gravity* gr, float dt, int threads,
        LooseScratch* s, LooseIo* io);
    [DllImport(Lib)] public static extern void ss_dotnet_sort(float* keys, int* items, int n);

    [StructLayout(LayoutKind.Sequential)]
    public struct GasFaceCtx
    {
        public int W, H, TileSize, TilesX, TilesY;
        public float Cell, Depth, CellVolume, OX, OY;
        public byte* Open, Sink;
        public int* ThinStamp;
        public int ThinGen;
        public byte* Active;
        public int* TileLevel, TileIdx, BodyAt;
        public int LtsCycle;
        public void* Gp;
        public Gas* Gas;
        public float* DMx, DMy, DEn;
        public float** DRho;
        public int* DStamp;
        public int DGen;
        public byte* Inflow;
        public void* Amb;
        public float* AmbY;
        public int AmbNs, AmbOn;
        public Gravity Grav;
        public int HasGravity;
        public float GasMinDensity;
        public int LowMach, Hllc;
    }

    public struct GasCellsCtx
    {
        public int W, H, TileSize, TilesX, TilesY;
        public float Cell, Depth, CellVolume, OX, OY;
        public byte* Open, Sink;
        public int* ThinStamp;
        public int ThinGen;
        public byte* Active, TileCore;
        public int* TileLevel;
        public int LtsCycle, LtsK;
        public void* Gp;
        public int PrimGen;
        public Gas* Gas;
        public byte* Inflow;
        public float* U0Mx, U0My, U0En, U0Tot;
        public float* DMx, DMy, DEn;
        public float** DRho;
        public int* DStamp, DDone;
        public int DGen;
        public int* AnyStamp;
        public int AnyGen;
        public int* GNode;
        public void* Amb;
        public Gravity Grav;
        public int HasGravity;
        public float GasMinDensity, SleepRelTol, SleepAmbientTol, SleepSpeedTol;
    }
    public struct GasClip { public int TilePos, Cell, Species; public float Deficit; }
    public struct GasClipBuf { public GasClip* P; public int N, Cap; }

    [DllImport(Lib)] public static extern int ss_gas_open_cache(World* w, int* pOcc, int pOccLen, int pOccGen, byte* open, int threads);
    [DllImport(Lib)] public static extern int ss_gas_prep(GasCellsCtx* c, int* tiles, int ntiles, int all, int save, float* tileSmax, int threads);
    [DllImport(Lib)] public static extern void ss_gas_clip_buf_free(GasClipBuf* b);
    [DllImport(Lib)] public static extern int ss_gas_apply(GasCellsCtx* c, int* tiles, int ntiles, GasClipBuf* clips, int threads);
    [DllImport(Lib)] public static extern int ss_gas_finish(GasCellsCtx* c, int* tiles, int ntiles, float h, double* acc, int* updates, byte* changed, int threads);

    [DllImport(Lib)] public static extern int ss_gas_faces(GasFaceCtx* c, int* tiles, int ntiles, float h, double* acc, byte* skipped, int threads);

    public struct PCtx
    {
        public float* X, Y, Vx, Vy, S;
        public byte* Flags;
        public int* BondSlots;
        public byte* BAlive;
        public int* BA, BB;
        public int* HashHead, HashNext;
        public long* Pcx, Pcy;
        public sbyte* PClass;
        public float* ClassH, ClassV;
        public int* ClassCount;
        public int Mask, NClasses;
        public float Cf, Skin, H;
    }

    [DllImport(Lib)] public static extern int ss_search_pairs(PCtx* c, int* dyn, int n, int* oi, int* oj, int cap);
    [DllImport(Lib)] public static extern int ss_filter_verlet(PCtx* c, int* vi, int* vj, int a, int b, int* oi, int* oj, int cap);

    public struct CGridIn
    {
        public float* X, Y, Vx, Vy, S;
        public byte* Flags, NBond, NBond0;
        public int* BondSlots;
        public byte* BAlive;
        public int* BA, BB;
        public int Count;
        public float Cell, Cf, Skin, H;
    }

    [DllImport(Lib)] public static extern void ss_cgrid_stats(long* o);
    [DllImport(Lib)] public static extern void ss_solve_stats(long* o);
    [DllImport(Lib)] public static extern IntPtr ss_cgrid_new();
    [DllImport(Lib)] public static extern void ss_cgrid_free(IntPtr g);
    [DllImport(Lib)] public static extern int ss_cgrid_build(IntPtr g, CGridIn* inp, int* dyn, int nd);
    [DllImport(Lib)] public static extern int ss_cgrid_search(IntPtr g, int* dyn, int n, int* oi, int* oj, int cap);

    /// <summary>Owns a C-side buffer set (ss_cgrid); freed with the handle (or by the finalizer).</summary>
    public sealed class GridHandle : SafeHandle
    {
        public GridHandle() : base(IntPtr.Zero, true) => SetHandle(ss_cgrid_new());
        public override bool IsInvalid => handle == IntPtr.Zero;
        protected override bool ReleaseHandle() { ss_cgrid_free(handle); return true; }
        public IntPtr Ptr => handle;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ESolve
    {
        public float* X, Y, Vx, Vy, M, E, AbsX, AbsY;
        public float* S, BondScale;
        public byte* Flags;
        public short* Mat;
        public int* LastContact;
        public int* Origin, BondSlots;
        public int Count;
        public int* BA, BB;
        public byte* BAlive;
        public float* BLOrig, BArea, BWeib;
        public float* BCapT, BCapC, BAcc;
        public byte* BYielded;
        public int* PairI, PairJ;
        public int* HeldTouch;
        public int HeldLen, PStep;
        public Mats* Mats;
        public float* YieldPa, TensilePa, CompressivePa, FailureStrain, Restitution, Friction, SoftenK;
        public float* PairYieldV;
        public int NMat;
        public int W, Hgt, TileSize, TilesX;
        public float OX, OY, Cell, Depth, DiagFrac, AxialFrac;
        public byte* RegionBonds;
        public int* TileOwner;
        public byte* PinSnap;
        public float Cf, SettleSpeed, H;
        public float WakeSpeed, LiquidWakeSpeed;
        public IntPtr Release;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ELedger
    {
        public double Px, Py, L;
        public float Fpx, Fpy, Fl;
        public int Strip;
    }

    [DllImport(Lib)] public static extern int ss_solve_pass(ESolve* c, int* bonds, int nb, int* pairs, int np, int firstIter, ELedger* led);
    [DllImport(Lib)] public static extern int ss_prepare_bonds(ESolve* c, int* bonds, int nb, int threads);
    [DllImport(Lib)] public static extern int ss_partition(ESolve* c, int* dyn, int nd, int* bonds, int nb, int np, int minParticles,
        float* edges, int* alongX, byte* pinSnap, int* bondOut, int* bondOff, int* pairOut, int* pairOff);
    [DllImport(Lib)] public static extern int ss_collect_dyn(ESolve* c, int* dyn, int* nd, int* bonds, int* nb, int* stamp, int gen);
    [DllImport(Lib)] public static extern int ss_post_scan(ESolve* c, float* peakT, int* ev, byte* kind, int* bodyAt, int* dyn, int start, int nd,
        float x0, float y0, float x1, float y1, float liquidGrowSpeed);
    [DllImport(Lib)] public static extern int ss_bond_failures(ESolve* c, int* bonds, int nb, int* outp);

    [StructLayout(LayoutKind.Sequential)]
    public struct HAgg
    {
        public float* Mass, HalfBonds, Contents, MaxT, SumMT, SolidM, HeatM, DmgM, CellsF;
        public int* Cells, BaseCells, Exposed;
    }

    [DllImport(Lib)] public static extern int ss_max_i16(short* v, int n);
    [DllImport(Lib)] public static extern int ss_health_grid(World* w, Mats* m, short* comp, byte* bonds, float* damage, float* gasTotal,
        short* homeComp, float* softenK, int nc, int i0, int i1, HAgg* a);

    [DllImport(Lib)] public static extern int ss_abi_version();
    [DllImport(Lib)] public static extern IntPtr ss_build_info();
    [DllImport(Lib)] public static extern int ss_max_threads();
    [DllImport(Lib)] public static extern int ss_thermal_prepare(World* w, Mats* m, Gas* g, ThermalParams* p, ThermalScratch* s, ThermalOut* o);
    [DllImport(Lib)] public static extern int ss_thermal_run(World* w, Mats* m, Gas* g, GasTiles* t, byte* seesSpace, byte* ambKind,
        float* latentVapour, float* molarMass, int* speciesIndex, ThermalParams* p, ThermalScratch* s, ThermalOut* o);
}

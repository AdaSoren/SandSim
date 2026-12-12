using System;
using System.Collections.Generic;
using SandSim.Core.Harness;
using SandSim.Core.Materials;

namespace SandSim.Core.Sim;

/// <summary>
/// The whole simulation state of one scene: base grid, gas, rigid bodies, event particles and events.
/// One instance shares nothing mutable with another (no statics), so instances can run on different threads.
/// Split over several files by subsystem.
/// </summary>
public sealed partial class Simulation
{
    public readonly SimData Data;
    public readonly MaterialTable Mats;
    public readonly SimConfig Cfg;
    public World W = null!;
    public GasField Gas = null!;
    public readonly List<Body> Bodies = new();
    public ParticleSet P = new();
    public BondSet B = new();
    public readonly List<SimEvent> Events = new();
    public double Time;
    public string SceneId = "";
    public readonly List<ComponentInfo> Components = new();
    public SceneSpec? Spec;
    public float AmbientK = 293;

    // Gravity
    public GravityKind GravKind;
    public float Gx, Gy, GcX, GcY, Gmag;

    // Audit ledgers
    // Float trial: the ledgers stay double, like the clocks (each adds many small amounts onto a large running total).
    public double InjMass, InjEnergy, LostEnergy;
    public double InjPx, InjPy, InjL;        // injected momentum / angular momentum (about the world origin)
    public double AnchorPx, AnchorPy, AnchorL; // momentum taken up by the anchored structure (ship frame)
    public long BondsBroken;
    public float ChemReleased;
    public int NextBodyId = 1;
    public int NextEventId = 1;
    public long Version; // bumps on any state change (overlay cache key)

    // Per-component bookkeeping for health.
    internal float[] CompInitMass = Array.Empty<float>();
    internal float[] CompInitBonds = Array.Empty<float>();
    internal float[] CompInitContents = Array.Empty<float>();
    internal float[] CompBrokenBondWeight = Array.Empty<float>();
    internal float[] CompPeakT = Array.Empty<float>();
    internal float[] CompHealth = Array.Empty<float>();
    internal bool[] CompHasContents = Array.Empty<bool>();

    // Per-material cached numbers for hot loops.
    internal float[] MatDensity = Array.Empty<float>();

    public Simulation(SimData data)
    {
        Data = data;
        Mats = data.Materials;
        Cfg = data.Config;
        ApplyEnvConfig(Cfg);
        MatDensity = new float[Mats.Count];
        for (int i = 0; i < Mats.Count; i++) MatDensity[i] = Mats[i].Density;
        InitReactions();
    }

    /// <summary>Developer aid: SANDSIM_CFG="Name=value;..." overrides SimConfig properties (comparison runs only).</summary>
    private static void ApplyEnvConfig(SimConfig cfg)
    {
        var env = Environment.GetEnvironmentVariable("SANDSIM_CFG");
        if (string.IsNullOrEmpty(env)) return;
        foreach (var kv in env.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = kv.Split('=');
            if (parts[0] == "HighFidelity") { if (parts.Length < 2 || parts[1] != "0") cfg.HighFidelity(); continue; }
            var pi = typeof(SimConfig).GetProperty(parts[0]) ?? throw new ArgumentException("SANDSIM_CFG: no config " + parts[0]);
            pi.SetValue(cfg, Convert.ChangeType(parts[1], pi.PropertyType, System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    public float Depth => Cfg.SlabDepthM;

    // ------------------------------------------------------------------ loading

    /// <summary>Build the world from an official scene spec at its base cell size.</summary>
    public void Load(SceneSpec spec)
    {
        var problems = spec.Validate();
        if (problems.Count > 0) throw new ArgumentException("invalid scene: " + string.Join("; ", problems));
        Spec = spec;
        ReadWorkerCap();
        var r = SceneRaster.Rasterize(spec);
        var sub = CoverageRaster.Apply(spec, r);
        var palette = new int[r.Palette.Count];
        for (int k = 0; k < palette.Length; k++)
        {
            palette[k] = Mats.IdOf(r.Palette[k]);
            if (palette[k] < 0) throw new ArgumentException($"no material '{r.Palette[k]}' in the material table");
        }
        Reset(r.Grid);
        SceneId = spec.Id;
        AmbientK = (float)spec.DefaultTemperatureK;
        GravKind = spec.Gravity.Kind;
        Gx = (float)spec.Gravity.Ax; Gy = (float)spec.Gravity.Ay; GcX = (float)spec.Gravity.XM; GcY = (float)spec.Gravity.YM; Gmag = (float)spec.Gravity.G;

        var bondKind = new BondKind[W.N];
        for (int i = 0; i < W.N; i++)
        {
            int pal = r.Material[i];
            int gasPal = r.GasSpecies[i];
            if (pal != 0)
            {
                int m = palette[pal];
                PlaceCondensed(i, m, r.TemperatureK[i], (short)r.Component[i], r.Bond[i], out bondKind[i]);
                if (W.Kind[i] != CellKind.Empty)
                {
                    // A feature thinner than the cell: only the covered fraction of the cell is matter.
                    Array.Copy(sub, 4 * i, W.Sub, 4 * i, 4);
                    float f = (W.Sub[4 * i + 1] - W.Sub[4 * i]) * (W.Sub[4 * i + 3] - W.Sub[4 * i + 2]);
                    if (f < 1 - 1e-6f) { W.Mass[i] *= f; W.Energy[i] *= f; W.BondScale[i] *= (float)f; }
                }
            }
            else if (gasPal >= 0 && r.GasPressurePa[i] > 0)
            {
                AddGasAt(i, palette[gasPal], r.GasPressurePa[i], r.GasTemperatureK[i]);
                Gas.HomeComp[i] = (short)r.GasComponent[i];
            }
        }
        if (Cfg.SaturateLiquidSurfacesAtLoad) SaturateLiquidSurfaces();
        // Bonds by the shared rule (Paint uses the same rule, brief B7).
        for (int y = 0; y < W.H; y++)
            for (int x = 0; x < W.W; x++)
            {
                int i = W.Idx(x, y);
                if (W.Kind[i] != CellKind.Solid) continue;
                for (int d = 0; d < 4; d++) // E, SE, S, SW: each pair once
                {
                    int nx = x + World.DX[d], ny = y + World.DY[d];
                    if (!W.InGrid(nx, ny)) continue;
                    int j = W.Idx(nx, ny);
                    if (W.Kind[j] != CellKind.Solid) continue;
                    if (BondRule(bondKind[i], W.Comp[i], bondKind[j], W.Comp[j])) W.SetBond(i, d, true);
                }
            }
        // Free-bonded groups become loose rigid bodies.
        ExtractFreeBodies(bondKind);
        InitComponents(spec, r);
        GasClock = 0; ThermalClock = 0; _topologyVersion++;
        InitStructure();
        BuildAmbient(spec.AmbientBoundary);
        BuildGasSink();
        WakeAllGas();
        Version++;
    }

    /// <summary>Which pairs of neighbouring solids are bonded. Used by scene load and by Paint alike.</summary>
    public static bool BondRule(BondKind a, int compA, BondKind b, int compB)
    {
        if (a == BondKind.None || b == BondKind.None) return false;
        bool sa = a is BondKind.Structure or BondKind.Strap, sb = b is BondKind.Structure or BondKind.Strap;
        if (sa && sb) return true;
        if (a == BondKind.Free && b == BondKind.Free) return compA == compB;
        return false;
    }

    private void Reset(GridInfo grid)
    {
        W = new World(grid, Depth, Math.Max(1, Cfg.TileCells));
        Gas = new GasField(W.N, Mats.Count);
        Bodies.Clear(); P = new ParticleSet(); B = new BondSet(); Events.Clear(); _strapHolds.Clear(); _strapVersion = -1;
        Time = 0; OutflowRightMass = 0; InjMass = InjEnergy = LostEnergy = 0; InjPx = InjPy = InjL = 0; AnchorPx = AnchorPy = AnchorL = 0;
        BondsBroken = 0; ChemReleased = 0; NextBodyId = 1; NextEventId = 1; PClock = 0; PStep = 0;
        Components.Clear();
        ClearAmbient();
        GasReset();
        ChemReset();
        DustReset();
        _sparks.Clear();
        Version++;
    }

    /// <summary>Put condensed matter of material m at temperature T into an empty cell.</summary>
    internal void PlaceCondensed(int i, int m, float tK, short comp, BondKind bond, out BondKind effectiveBond)
    {
        if (Mats[m].Particulate) m = Mats[m].DustSource; // dust painted as a cell is its source material
        var md = Mats[m];
        effectiveBond = bond;
        if (md.GasMixture != null || tK >= md.BoilK)
        {
            // A "solid" op of a gas: fill the cell with that gas at 1 atm.
            AddGasAt(i, m, 101325, tK);
            effectiveBond = BondKind.None;
            return;
        }
        bool liquid = tK >= md.MeltK;
        float mass;
        CellKind kind;
        if (liquid) { kind = CellKind.Liquid; mass = md.LiquidDensity * W.CellVolume; effectiveBond = BondKind.None; }
        else if (bond == BondKind.None) { kind = CellKind.Granular; mass = md.Density * md.GranularPacking * W.CellVolume; }
        else { kind = CellKind.Solid; mass = md.Density * W.CellVolume; }
        W.SetFull(i);
        W.Mat[i] = (short)m; W.Kind[i] = kind; W.Comp[i] = comp; W.Mass[i] = mass;
        W.Energy[i] = mass * md.CondensedEFromT(tK);
        W.PeakT[i] = (float)tK; W.Damage[i] = 0; W.BondScale[i] = bond == BondKind.Strap ? StrapScale : 1f;
        W.Flags[i] = kind == CellKind.Solid && bond is BondKind.Structure or BondKind.Strap ? CellFlags.Anchored : CellFlags.None;
        if (bond == BondKind.Strap) W.Flags[i] |= CellFlags.Strap;
        Gas.ClearCell(i);
    }

    /// <summary>Strength multiplier of strap bonds relative to the strap material.</summary>
    public const float StrapScale = 0.25f;

    private void ExtractFreeBodies(BondKind[] bondKind)
    {
        var seen = new bool[W.N];
        var stack = new Stack<int>();
        var cells = new List<int>();
        for (int i = 0; i < W.N; i++)
        {
            if (seen[i] || bondKind[i] != BondKind.Free || W.Kind[i] != CellKind.Solid) continue;
            cells.Clear();
            stack.Push(i); seen[i] = true;
            while (stack.Count > 0)
            {
                int c = stack.Pop();
                cells.Add(c);
                int x = c % W.W, y = c / W.W;
                for (int d = 0; d < 8; d++)
                {
                    if ((W.Bonds[c] & (1 << d)) == 0) continue;
                    int j = W.Idx(x + World.DX[d], y + World.DY[d]);
                    if (!seen[j]) { seen[j] = true; stack.Push(j); }
                }
            }
            // Strapped cargo: a free cluster with strap cells within reach stays in place (held by the strap) as
            // static unanchored cells until its strap is cut.
            var near = StrapCellsNear(cells, 4);
            if (near.Count > 0)
            {
                var comp = StrapComponent(near);
                _strapHolds.Add(new StrapHold(cells[0], cells.Count, comp.Count, near));
                continue;
            }
            var b = BodyFromCells(cells, BodyKind.Loose);
            foreach (int c in cells) W.ClearCell(c);
            AddBody(b);
        }
    }

    private sealed record StrapHold(int CrateCell, int CrateCells, int StrapCells0, List<int> NearStrap);
    private readonly List<StrapHold> _strapHolds = new();
    private long _strapVersion = -1;

    private List<int> StrapCellsNear(List<int> cells, int reach)
    {
        var set = new HashSet<int>();
        foreach (int c in cells)
        {
            int x = c % W.W, y = c / W.W;
            for (int dy = -reach; dy <= reach; dy++)
                for (int dx = -reach; dx <= reach; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if (!W.InGrid(nx, ny)) continue;
                    int j = W.Idx(nx, ny);
                    if (W.Kind[j] == CellKind.Solid && (W.Flags[j] & CellFlags.Strap) != 0) set.Add(j);
                }
        }
        return new List<int>(set);
    }

    /// <summary>Strap cells connected by bonds to any of the given (still strap) cells.</summary>
    private HashSet<int> StrapComponent(List<int> seeds)
    {
        var seen = new HashSet<int>();
        var stack = new Stack<int>();
        foreach (int s0 in seeds)
            if (W.Kind[s0] == CellKind.Solid && (W.Flags[s0] & CellFlags.Strap) != 0 && seen.Add(s0)) stack.Push(s0);
        while (stack.Count > 0)
        {
            int c = stack.Pop();
            int x = c % W.W, y = c / W.W;
            for (int d = 0; d < 8; d++)
            {
                if ((W.Bonds[c] & (1 << d)) == 0) continue;
                int nx = x + World.DX[d], ny = y + World.DY[d];
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (W.Kind[j] == CellKind.Solid && (W.Flags[j] & CellFlags.Strap) != 0 && seen.Add(j)) stack.Push(j);
            }
        }
        return seen;
    }

    /// <summary>After any topology change: a strapped crate whose strap lost cells or was cut in two (its strap
    /// component no longer has all its cells) is released as a loose body.</summary>
    private void CheckStrapHolds()
    {
        if (_strapHolds.Count == 0 || _strapVersion == _topologyVersion) return;
        _strapVersion = _topologyVersion;
        for (int k = _strapHolds.Count - 1; k >= 0; k--)
        {
            var h = _strapHolds[k];
            int c = h.CrateCell;
            if (W.Kind[c] != CellKind.Solid || (W.Flags[c] & CellFlags.Anchored) != 0 || W.TileOwner[W.TileOfIndex(c)] != 0)
            {
                if (W.Kind[c] != CellKind.Solid) _strapHolds.RemoveAt(k); // crate gone (taken by an event or destroyed)
                continue;
            }
            int intact = StrapComponent(h.NearStrap).Count;
            if (intact >= h.StrapCells0) continue;
            _strapHolds.RemoveAt(k);
            var b = FreeStaticClusterToBody(c);
            if (b != null) b.Kind = BodyKind.Loose;
        }
    }

    /// <summary>Make a rigid body (base rung) from grid cells; does not clear them.</summary>
    internal Body BodyFromCells(List<int> cells, BodyKind kind)
    {
        int minX = int.MaxValue, minY = int.MaxValue;
        foreach (int c in cells) { minX = Math.Min(minX, c % W.W); minY = Math.Min(minY, c / W.W); }
        var b = new Body { Id = NextBodyId++, Kind = kind, CellSize = W.Cell, Clock = Time };
        b.Tag = b.Id;
        b.Allocate(cells.Count);
        var index = new Dictionary<int, int>(cells.Count);
        for (int k = 0; k < cells.Count; k++) index[cells[k]] = k;
        for (int k = 0; k < cells.Count; k++)
        {
            int c = cells[k];
            int x = c % W.W, y = c / W.W;
            b.Ix[k] = x - minX; b.Iy[k] = y - minY;
            b.Mat[k] = W.Mat[c]; b.Comp[k] = W.Comp[c]; b.M[k] = W.Mass[c]; b.E[k] = W.Energy[c];
            b.Damage[k] = W.Damage[c]; b.PeakT[k] = W.PeakT[c]; b.BondScale[k] = W.BondScale[c];
            b.Flags[k] = W.Flags[c] & ~CellFlags.Anchored; b.CKind[k] = W.Kind[c];
            byte bonds = 0;
            for (int d = 0; d < 8; d++)
                if ((W.Bonds[c] & (1 << d)) != 0 && W.InGrid(x + World.DX[d], y + World.DY[d]) && index.ContainsKey(W.Idx(x + World.DX[d], y + World.DY[d])))
                    bonds |= (byte)(1 << d);
            b.Bonds[k] = bonds;
            // granular / liquid velocities carry over as the body's mean motion below
        }
        // World pose of the lattice origin: cell (minX, minY) top-left corner.
        float ox = W.OX + minX * W.Cell, oy = W.OY + (W.H - minY) * W.Cell;
        // COM in lattice frame
        float m = 0, sx = 0, sy = 0, px = 0, py = 0;
        for (int k = 0; k < b.Count; k++)
        {
            float lx = (b.Ix[k] + 0.5f) * b.CellSize, ly = -(b.Iy[k] + 0.5f) * b.CellSize;
            m += b.M[k]; sx += b.M[k] * lx; sy += b.M[k] * ly;
            int c = cells[k];
            px += b.M[k] * W.Vx[c]; py += b.M[k] * W.Vy[c];
        }
        b.Lx = new float[b.Count]; b.Ly = new float[b.Count];
        b.X = ox + (m > 0 ? sx / m : 0); b.Y = oy + (m > 0 ? sy / m : 0);
        // Set Lx so RecomputeMassProperties sees no COM shift.
        for (int k = 0; k < b.Count; k++)
        {
            b.Lx[k] = (b.Ix[k] + 0.5f) * b.CellSize - (m > 0 ? sx / m : 0);
            b.Ly[k] = -(b.Iy[k] + 0.5f) * b.CellSize - (m > 0 ? sy / m : 0);
        }
        b.RecomputeMassProperties();
        if (m > 0) { b.Vx = px / m; b.Vy = py / m; }
        return b;
    }

    internal void AddBody(Body b)
    {
        Bodies.Add(b);
        StampBody(b);
    }

    internal Body? FindBody(int id)
    {
        foreach (var b in Bodies) if (b.Id == id) return b;
        return null;
    }

    private void InitComponents(SceneSpec spec, SceneRaster r)
    {
        int nc = spec.Components.Count;
        CompInitMass = new float[nc + 1]; CompInitBonds = new float[nc + 1]; CompInitContents = new float[nc + 1];
        CompBrokenBondWeight = new float[nc + 1]; CompPeakT = new float[nc + 1]; CompHealth = new float[nc + 1];
        CompHasContents = new bool[nc + 1]; CompBaseHeat = new float[nc + 1];
        Array.Fill(CompHealth, 1.0f);
        Components.Clear();
        for (int c = 1; c <= nc; c++) Components.Add(new ComponentInfo(c, spec.Components[c - 1].Tag, 0, 0, 0));
        var ids = new List<int>();
        for (int c = 1; c <= nc; c++) ids.Add(c);
        Rebaseline(ids);
    }

    // ------------------------------------------------------------------ gravity

    /// <summary>Gravitational acceleration at a world point (m/s^2).</summary>
    public (float Ax, float Ay) GravityAt(float x, float y)
    {
        switch (GravKind)
        {
            case GravityKind.Uniform: return (Gx, Gy);
            case GravityKind.Point:
                float dx = GcX - x, dy = GcY - y, r = MathF.Sqrt(dx * dx + dy * dy);
                if (r < 1e-9f) return (0, 0);
                return (Gmag * dx / r, Gmag * dy / r);
            default: return (0, 0);
        }
    }

    /// <summary>Gravitational potential per kg at a point (J/kg).</summary>
    public float PotentialAt(float x, float y)
    {
        switch (GravKind)
        {
            case GravityKind.Uniform: return -(Gx * x + Gy * y);
            case GravityKind.Point:
                float dx = GcX - x, dy = GcY - y;
                return Gmag * MathF.Sqrt(dx * dx + dy * dy);
            default: return 0;
        }
    }

    public bool HasGravity => GravKind != GravityKind.None && (GravKind == GravityKind.Point ? Gmag != 0 : (Gx != 0 || Gy != 0));

    // ------------------------------------------------------------------ stepping

    public StepResult Step(double dt)
    {
        if (!(dt > 0) || double.IsNaN(dt)) return new StepResult { Status = StepStatus.Failed };
        FlushRebaseline(); // painted components get their baseline before the step can damage them
        double tEnd = Time + dt;
        int subSteps = 0;
        float minDt = (float)dt;
        try
        {
            // 1. Event-driven work (own clocks, lagging by at most one sub-step).
            long pt0 = SimProf.Now();
            var (n1, m1) = AdvanceEvents(tEnd);
            SimProf.Add(0, pt0);
            subSteps += n1; minDt = Math.Min(minDt, m1);
            // 2. Slow layer.
            var (n2, m2) = StepSlowLayer(Time, tEnd);
            subSteps += n2; minDt = Math.Min(minDt, m2);
        }
        catch (SimAbortException ex)
        {
            LastError = ex.Message;
            Time = tEnd;
            Version++;
            return new StepResult { Status = StepStatus.Failed, SubSteps = subSteps, AdvancedS = dt, MinDtS = minDt };
        }
        Time = tEnd;
        long pt1 = SimProf.Now();
        UpdateEventStates();
        SimProf.Add(8, pt1);
        Trace("event states");
        Version++;
        return new StepResult { Status = StepStatus.Ok, SubSteps = Math.Max(1, subSteps), AdvancedS = dt, MinDtS = minDt };
    }

    public string? LastError;

    // ------------------------------------------------------------------ audit trace (debug: SANDSIM_AUDIT_TRACE=1)

    private static readonly bool AuditTraceEnv = Environment.GetEnvironmentVariable("SANDSIM_AUDIT_TRACE") == "1";
    /// <summary>Developer aid (slow): check mass and energy after each internal operation and log where they changed.
    /// On for every instance when SANDSIM_AUDIT_TRACE=1; a test may switch it for one instance and a time window.</summary>
    public bool AuditTrace = AuditTraceEnv;
    private double _traceLast = double.NaN, _traceLastM = double.NaN;
    private readonly HashSet<int> _negLogged = new();
    private readonly double[] _tc = new double[5];
    public readonly List<string> TraceLog = new();
    private readonly HashSet<int> _badLogged = new();

    /// <summary>When tracing, check energy after each internal operation and name the one that created or lost energy.</summary>
    /// <summary>Developer aid: with <see cref="TraceLite"/>, <see cref="Trace"/> only reports particles faster than this
    /// (or with negative energy), and the particle-energy change of each operation, without the grid-wide audit.</summary>
    public bool TraceLite;
    /// <summary>A full independent copy of this simulation (developer aid: snapshot, then replay with tracing).</summary>
    public Simulation DeepClone() => DeepCopier.Copy(this);
    public double TraceVmax = 1e5; // developer aid, left double
    private float _traceLastPE = float.NaN;
    private readonly HashSet<int> _badBodies = new();
    private bool _gridNanSeen, _vapNanSeen;

    internal void Trace(string where)
    {
        if (TraceLite)
        {
            float pe = 0, v2max = (float)(TraceVmax * TraceVmax);
            for (int i = 0; i < P.Count; i++)
            {
                if (!P.Alive(i)) continue;
                float v2 = P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i];
                pe += P.E[i] + 0.5f * P.M[i] * v2;
                if ((!(P.E[i] >= 0) || !(v2 <= v2max) || !float.IsFinite(P.M[i])) && _badLogged.Add(i))
                {
                    TraceLog.Add($"t={Time:E4} pc={PClock:E6} step {PStep} {where}: particle {i} ev {P.Ev[i]} {Mats[P.Mat[i]].Name} flags={P.Flags[i]} at ({P.X[i]:F4},{P.Y[i]:F4}) " +
                        $"v=({P.Vx[i]:E3},{P.Vy[i]:E3}) E={P.E[i]:E3} m={P.M[i]:E3} s={P.S[i]:E3} nb={P.NBond[i]} h={_lastH:E3}");
                    if (_badLogged.Count < 6) TraceLog.Add("  neighbours: " + NeighbourDump(i));
                }
            }
            foreach (var b in Bodies)
            {
                float v2 = b.Vx * b.Vx + b.Vy * b.Vy + b.Omega * b.Omega * b.Radius * b.Radius;
                if (!(v2 <= v2max) && _badBodies.Add(b.Id))
                    TraceLog.Add($"t={Time:E4} pc={PClock:E6} {where}: body {b.Id} {b.Kind} ev {b.EventId} cells {b.Count} {(b.Count > 0 ? Mats[b.Mat[0]].Name : "")} m={b.Mass:E3} v=({b.Vx:E3},{b.Vy:E3}) w={b.Omega:E3} r={b.Radius:E3} I={b.Inertia:E3} sleeping {b.Sleeping}");
            }
            if (!_gridNanSeen && where is "structure" or "gas" or "chemistry" or "loose" or "thermal" or "event states" or "handoff" or "activate" or "body->particles" or "cluster->body")
                for (int i = 0; i < W.N; i++)
                {
                    bool bad = !float.IsFinite(W.Mass[i]) || !float.IsFinite(W.Energy[i]) || !float.IsFinite(Gas.Total[i]) || !float.IsFinite(Gas.En[i]) || !float.IsFinite(Gas.Mx[i]) || !float.IsFinite(Gas.My[i]);
                    if (!bad) continue;
                    _gridNanSeen = true;
                    TraceLog.Add($"t={Time:E4} {where}: NON-FINITE cell ({i % W.W},{i / W.W}) kind {W.Kind[i]} mat {Mats[W.Mat[i]].Name} m {W.Mass[i]:E3} e {W.Energy[i]:E3} gas {Gas.Total[i]:E3} en {Gas.En[i]:E3} mx {Gas.Mx[i]:E3} my {Gas.My[i]:E3} body {W.BodyAt[i]}");
                    break;
                }
            if (!_vapNanSeen && !(float.IsFinite(VaporisedMass) && float.IsFinite(BoiledMass) && float.IsFinite(EvaporatedMass)))
            {
                _vapNanSeen = true;
                TraceLog.Add($"t={Time:E4} pc={PClock:E6} {where}: NON-FINITE counters vaporised {VaporisedMass:E3} boiled {BoiledMass:E3} evaporated {EvaporatedMass:E3}");
            }
            if (!float.IsNaN(_traceLastPE) && Math.Abs(pe - _traceLastPE) > 1e-3f * Math.Abs(_traceLastPE) + 1)
                TraceLog.Add($"t={Time:E4} pc={PClock:E6} step {PStep} {where}: particle energy {pe - _traceLastPE:+0.000E+0;-0.000E+0} J (now {pe:E3})");
            _traceLastPE = pe;
            return;
        }
        if (!AuditTrace) return;
        for (int i = 0; i < P.Count; i++)
            if (P.Alive(i) && (P.E[i] < 0 || P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i] > 1e10f) && !_badLogged.Contains(i))
            {
                _badLogged.Add(i);
                TraceLog.Add($"t={Time:E4} pc={PClock:E4} {where}: particle {i} E={P.E[i]:E3} v=({P.Vx[i]:E3},{P.Vy[i]:E3}) m={P.M[i]:E3} flags={P.Flags[i]} mat={P.Mat[i]} nb={P.NBond[i]}");
            }
        var (mm, e) = Totals();
        double mv = mm - InjMass;
        if (!double.IsNaN(_traceLastM) && Math.Abs(mv - _traceLastM) > 1e-9f * Math.Abs(mm) + 1e-12f)
        {
            float cm = 0, gm = 0, bm = 0, pm = 0;
            for (int i = 0; i < W.N; i++) { if (W.Mass[i] > 0) cm += W.Mass[i]; if (Gas.Total[i] > 0) gm += Gas.Total[i]; }
            foreach (var b in Bodies) bm += b.Mass;
            for (int i = 0; i < P.Count; i++) if (P.Alive(i)) pm += P.M[i];
            TraceLog.Add($"t={Time:E4} pc={PClock:E4} {where}: MASS {mv - _traceLastM:E3} kg; now cells {cm - _tc[0]:E3} gas {gm - _tc[1]:E3} bodies {bm - _tc[2]:E3} particles {pm - _tc[3]:E3} inj {InjMass - _tc[4]:E3}");
        }
        {
            float cm = 0, gm = 0, bm = 0, pm = 0;
            for (int i = 0; i < W.N; i++) { if (W.Mass[i] > 0) cm += W.Mass[i]; if (Gas.Total[i] > 0) gm += Gas.Total[i]; }
            foreach (var b in Bodies) bm += b.Mass;
            for (int i = 0; i < P.Count; i++) if (P.Alive(i)) pm += P.M[i];
            _tc[0] = cm; _tc[1] = gm; _tc[2] = bm; _tc[3] = pm; _tc[4] = InjMass;
        }
        _traceLastM = mv;
        for (int i = 0; i < W.N; i++)
        {
            float ss = 0; for (int q = 0; q < Gas.Species.Count; q++) ss += Gas.Rho[q][i];
            if (Math.Abs(ss - Gas.Total[i]) > 1e-12f + 1e-9f * Gas.Total[i] && _negLogged.Add(-1 - i))
                TraceLog.Add($"t={Time:E4} pc={PClock:E4} {where}: MASS species sum {ss:E3} != total {Gas.Total[i]:E3} at ({i % W.W},{i / W.W}) kind {W.Kind[i]} body {W.BodyAt[i]}");
        }
        for (int i = 0; i < W.N; i++)
            if (Gas.Total[i] < -1e-12f && _negLogged.Add(i))
                TraceLog.Add($"t={Time:E4} pc={PClock:E4} {where}: MASS negative gas {Gas.Total[i]:E3} at ({i % W.W},{i / W.W}) kind {W.Kind[i]} body {W.BodyAt[i]} owner {W.TileOwner[W.TileOfIndex(i)]}");
        double v = e - InjEnergy + LostEnergy;
        if (!double.IsNaN(_traceLast))
        {
            double d = v - _traceLast;
            double tol = 1e-9f * Math.Abs(e) + 1e-9f;
            if (d > tol || d < -1e-3f) TraceLog.Add($"t={Time:E4} pc={PClock:E4} {where}: {(d > 0 ? "GAIN" : "loss")} {d:E3} J");
        }
        _traceLast = v;
    }

    private string NeighbourDump(int i)
    {
        var sb = new System.Text.StringBuilder();
        float r = 3 * P.S[i];
        for (int j = 0; j < P.Count; j++)
        {
            if (j == i || !P.Alive(j)) continue;
            float dx = P.X[j] - P.X[i], dy = P.Y[j] - P.Y[i];
            if (dx * dx + dy * dy > r * r) continue;
            sb.Append($"[{j} {Mats[P.Mat[j]].Name} {P.Flags[j]} d=({dx:E2},{dy:E2}) v=({P.Vx[j]:E2},{P.Vy[j]:E2}) E={P.E[j]:E2} m={P.M[j]:E2} s={P.S[j]:E2}] ");
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ audit

    public AuditTotals ReadAudit()
    {
        var (mass, energy) = Totals();
        return new AuditTotals
        {
            SimTimeS = Time, MassKg = mass, EnergyJ = energy,
            InjectedMassKg = InjMass, InjectedEnergyJ = InjEnergy, EnergyLostJ = LostEnergy,
        };
    }

    /// <summary>Total mass and energy (internal + kinetic + gravitational potential), everything in the scene.</summary>
    public (double Mass, double Energy) Totals()
    {
        // Float trial: the state is float; the sums over ~1e5 cells are double (a float sum loses ~1e-5 of the total).
        double mass = 0, energy = 0;
        bool grav = HasGravity;
        for (int i = 0; i < W.N; i++)
        {
            float m = W.Mass[i];
            if (m > 0)
            {
                mass += m;
                energy += W.Energy[i];
                if (W.Kind[i] is CellKind.Granular or CellKind.Liquid)
                    energy += 0.5f * m * ((float)W.Vx[i] * W.Vx[i] + (float)W.Vy[i] * W.Vy[i]);
                if (grav) { var (cx, cy) = W.Centre(i % W.W, i / W.W); energy += m * PotentialAt(cx, cy); }
            }
            float g = Gas.Total[i];
            if (g > 0)
            {
                mass += g;
                energy += Gas.En[i];
                if (grav) { var (cx, cy) = W.Centre(i % W.W, i / W.W); energy += g * PotentialAt(cx, cy); }
            }
        }
        var (bedM, bedE) = BedTotals(); // settled dust not yet rubble (Simulation.Dust.cs)
        mass += bedM; energy += bedE;
        foreach (var b in Bodies)
        {
            mass += b.Mass;
            energy += b.InternalEnergy + b.KineticEnergy;
            if (grav) energy += b.Mass * PotentialAt(b.X, b.Y);
        }
        for (int i = 0; i < P.Count; i++)
        {
            if (!P.Alive(i)) continue;
            float m = P.M[i];
            mass += m;
            energy += P.E[i] + 0.5f * m * (P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
            if (grav) energy += m * PotentialAt(P.X[i], P.Y[i]);
        }
        return (mass, energy);
    }

    /// <summary>Linear and angular momentum (about the world origin) of everything, plus the anchor ledger.</summary>
    public (double Px, double Py, double L) Momentum(bool includeAnchor = true)
    {
        double px = 0, py = 0, l = 0;
        for (int i = 0; i < W.N; i++)
        {
            float m = W.Mass[i];
            if (m > 0 && W.Kind[i] is CellKind.Granular or CellKind.Liquid && (W.Vx[i] != 0 || W.Vy[i] != 0))
            {
                var (cx, cy) = W.Centre(i % W.W, i / W.W);
                px += m * W.Vx[i]; py += m * W.Vy[i]; l += m * (cx * W.Vy[i] - cy * W.Vx[i]);
            }
            if (Gas.Total[i] > 0 && (Gas.Mx[i] != 0 || Gas.My[i] != 0))
            {
                var (cx, cy) = W.Centre(i % W.W, i / W.W);
                px += Gas.Mx[i]; py += Gas.My[i]; l += cx * Gas.My[i] - cy * Gas.Mx[i];
            }
        }
        foreach (var b in Bodies)
        {
            px += b.Mass * b.Vx; py += b.Mass * b.Vy;
            l += b.Mass * (b.X * b.Vy - b.Y * b.Vx) + b.Inertia * b.Omega;
        }
        for (int i = 0; i < P.Count; i++)
        {
            if (!P.Alive(i)) continue;
            float m = P.M[i];
            px += m * P.Vx[i]; py += m * P.Vy[i]; l += m * (P.X[i] * P.Vy[i] - P.Y[i] * P.Vx[i]);
        }
        if (includeAnchor) { px += AnchorPx; py += AnchorPy; l += AnchorL; }
        return (px, py, l);
    }

    /// <summary>Condensed mass that has left the grid through its right edge (for tests and reports).</summary>
    public double OutflowRightMass;

    internal void BookOutflow(float m, float e, float vx, float vy, float x, float y)
    {
        if (x >= W.OX + W.WM) OutflowRightMass += m;
        InjMass -= m;
        InjEnergy -= e;
        InjPx -= m * vx; InjPy -= m * vy; InjL -= m * (x * vy - y * vx);
    }
}

/// <summary>Thrown when an event runs away (too many cells or sub-steps): the step fails fast with a reason.</summary>
public sealed class SimAbortException : Exception
{
    public SimAbortException(string message) : base(message) { }
}

using System;
using System.Collections.Generic;
using SandSim.Core.Harness;

namespace SandSim.Core.Sim;

/// <summary>
/// Slow-layer heat and phase: conduction between touching condensed cells, grey-body radiation from faces that see
/// open space, heat exchange between gas and surfaces, melting / freezing, and surface evaporation / condensation
/// with a Clausius–Clapeyron saturation pressure (so cryogens boil when heated or depressurised).
/// Runs on its own clock in steps of up to <see cref="ThermalIntervalS"/>, sub-cycled for stability.
/// </summary>
public sealed partial class Simulation
{
    public double ThermalClock;
    public double ThermalIntervalS = 0.005; // float trial: a time step added to the thermal clock, stays double
    private const float MaxGasDTPerExchange = 2.0f;
    private const float Sigma = 5.670374419e-8f;
    [NoDeepCopy] private float[] _tmpT = Array.Empty<float>();
    [NoDeepCopy] private float[] _dE = Array.Empty<float>();
    private readonly List<int> _condensed = new();
    private long _spaceVersion = -1;
    private byte[] _seesSpace = Array.Empty<byte>(); // bit d (0..3 for E,S,W,N) = face d sees open space

    private int StepThermal(double tEnd)
    {
        int n = 0;
        while (tEnd - ThermalClock >= ThermalIntervalS - 1e-12)
        {
            ThermalSubstep((float)ThermalIntervalS);
            ThermalClock += ThermalIntervalS;
            n++;
        }
        return n;
    }

    /// <summary>Saturation pressure of material md at T (Clausius–Clapeyron through the normal boiling point).</summary>
    internal static float Psat(Materials.MaterialDef md, float t)
    {
        if (t <= 0 || md.LatentVapour <= 0) return 0;
        float a = md.LatentVapour * md.MolarMass / 8.314462618f;
        float x = -a * (1 / t - 1 / md.BoilK);
        if (x > 50) x = 50;
        return 101325 * MathF.Exp(x);
    }

    /// <summary>Saturation temperature at pressure p.</summary>
    internal static float Tsat(Materials.MaterialDef md, float p)
    {
        if (p <= 0) return 0;
        float a = md.LatentVapour * md.MolarMass / 8.314462618f;
        return 1 / (1 / md.BoilK - MathF.Log(p / 101325) / a);
    }

    public float CellT(int i) => W.Mass[i] > 0 ? Mats[W.Mat[i]].TemperatureFromE(W.Energy[i] / W.Mass[i]) : 0;

    private float Conductivity(int i)
    {
        var md = Mats[W.Mat[i]];
        return W.Kind[i] switch
        {
            CellKind.Liquid => md.LiquidConductivity,
            CellKind.Granular => md.Conductivity * md.GranularPacking * 0.5f,
            _ => md.Conductivity,
        };
    }

    private bool Free(int i) => W.TileOwner[W.TileOfIndex(i)] == 0;

    private void ThermalSubstep(float dt)
    {
        if (UseCThermal) { ThermalSubstepC(dt); return; } // C core (Simulation.Native.cs), same results
        int n = W.N;
        if (_tmpT.Length != n) { _tmpT = new float[n]; _dE = new float[n]; }
        _condensed.Clear();
        for (int i = 0; i < n; i++)
            if (W.Mass[i] > 0 && Free(i)) { _condensed.Add(i); _tmpT[i] = CellT(i); }
        if (_condensed.Count == 0 && !HasAnyGas()) return;
        UpdateSeesSpace();
        // Stability of explicit conduction: dt_k <= C / sum(G) over the stiffest cell.
        float dtStable = float.PositiveInfinity;
        foreach (int i in _condensed)
        {
            float cap = W.Mass[i] * HeatCapacity(i);
            float k = Conductivity(i) * Depth * 4;
            if (k > 0) dtStable = Math.Min(dtStable, 0.4f * cap / k);
        }
        int sub = Math.Max(1, (int)MathF.Ceiling(dt / dtStable));
        if (sub > 64) sub = 64; // very fine cells: implicit enough via the pairwise limiter below
        float h = dt / sub;
        float area = W.Cell * Depth;
        float hGas = Cfg.GasSolidHeatTransferWm2K * area;
        float thermalWakeFloor = _ambOn && HasGravity ? Cfg.GasSleepAmbientTol : 0;
        for (int it = 0; it < sub; it++)
        {
            foreach (int i in _condensed) _dE[i] = 0;
            foreach (int i in _condensed)
            {
                int x = i % W.W, y = i / W.W;
                // Conduction: east and south neighbours (each pair once), limited so a pair never overshoots equilibrium.
                for (int d = 0; d < 3; d += 2)
                {
                    int nx = x + World.DX[d], ny = y + World.DY[d];
                    if (!W.InGrid(nx, ny)) continue;
                    int j = W.Idx(nx, ny);
                    if (W.Mass[j] <= 0 || !Free(j)) continue;
                    float ki = Conductivity(i), kj = Conductivity(j);
                    if (ki <= 0 || kj <= 0) continue;
                    float g = 2 * ki * kj / (ki + kj) * Depth;
                    // A liquid against a solid wall exchanges heat by convection and boiling at its surface, not
                    // by conduction through a still liquid: film coefficient in series with the wall's half cell.
                    bool li = W.Kind[i] == CellKind.Liquid, lj = W.Kind[j] == CellKind.Liquid;
                    if (li != lj && (li ? W.Kind[j] : W.Kind[i]) == CellKind.Solid)
                    {
                        float kw = li ? kj : ki;
                        float gFilm = Cfg.LiquidWallHtcWm2K * area, gWall = 2 * kw * Depth;
                        g = Math.Max(g, 1 / (1 / gFilm + 1 / gWall));
                    }
                    float q = g * (_tmpT[i] - _tmpT[j]) * h;
                    float ci = W.Mass[i] * HeatCapacity(i), cj = W.Mass[j] * HeatCapacity(j);
                    float qMax = Math.Abs(_tmpT[i] - _tmpT[j]) * ci * cj / (ci + cj);
                    if (Math.Abs(q) > qMax) q = Math.Sign(q) * qMax;
                    _dE[i] -= q; _dE[j] += q;
                }
                // Faces to non-condensed neighbours: radiation to open space, exchange with gas.
                for (int f = 0; f < 4; f++)
                {
                    int d = f * 2;
                    int nx = x + World.DX[d], ny = y + World.DY[d];
                    int j = W.InGrid(nx, ny) ? W.Idx(nx, ny) : -1;
                    if (j >= 0 && (W.Mass[j] > 0 || W.BodyAt[j] != 0)) continue;
                    if (j >= 0 && Gas.Total[j] > 0 && Free(j))
                    {
                        float tg = GasTemperature(j);
                        float cg = GasHeatCapacity(j), ci = W.Mass[i] * HeatCapacity(i);
                        // Convective coefficient falls with gas pressure (h ~ sqrt(p / 1 atm) below 1 atm), and one
                        // exchange may move the gas cell by at most MaxGasDTPerExchange: the gas next to a wall is
                        // replaced continually when it flows, so a whole interval's heat must not land on the few
                        // parcels present at that instant (it would heat a thin jet by hundreds of K).
                        float pf = MathF.Sqrt(Math.Min(1.0f, GasPressure(j) / 101325.0f));
                        float q = hGas * pf * (tg - _tmpT[i]) * h;
                        float qMax = Math.Min(Math.Abs(tg - _tmpT[i]) * ci * cg / (ci + cg), MaxGasDTPerExchange * cg);
                        if (Math.Abs(q) > qMax) q = Math.Sign(q) * qMax;
                        _dE[i] += q; Gas.En[j] -= q;
                        // Ambient scenes under gravity: an exchange below the gas sleep floor (rounding-level temperature
                        // differences between air and ground) does not wake the tile (SimConfig.GasSleepAmbientTol).
                        if (Math.Abs(q) > thermalWakeFloor * Math.Abs(Gas.En[j])) GasWakeCell(j);
                    }
                    // Ambient scenes: a face out of the grid into ambient air or continuing ground does not see space.
                    else if ((_seesSpace[i] & (1 << f)) != 0 && !(j < 0 && AmbKindAt(x, y, World.DX[d], World.DY[d]) != AmbVacuum))
                    {
                        float t = _tmpT[i], ta = Cfg.AmbientRadiationK;
                        float eps = Mats[W.Mat[i]].Emissivity;
                        float q = eps * Sigma * (t * t * t * t - ta * ta * ta * ta) * area * h;
                        float ci = W.Mass[i] * HeatCapacity(i);
                        float qMax = Math.Max(0, (t - ta) * ci * 0.5f);
                        if (q > qMax) q = qMax;
                        _dE[i] -= q; LostEnergy += q;
                    }
                }
            }
            foreach (int i in _condensed)
            {
                if (_dE[i] == 0) continue;
                W.Energy[i] += _dE[i];
                _tmpT[i] = CellT(i);
                if (_tmpT[i] > W.PeakT[i]) W.PeakT[i] = (float)_tmpT[i];
            }
        }
        PhaseChanges(dt);
    }

    private bool HasAnyGas()
    {
        for (int i = 0; i < W.N; i++) if (Gas.Total[i] > 0) return true;
        return false;
    }

    /// <summary>Effective heat capacity (J/kg K) at the cell's state (latent plateaus count as very large).</summary>
    private float HeatCapacity(int i)
    {
        var md = Mats[W.Mat[i]];
        float e = W.Energy[i] / W.Mass[i];
        if (e < md.EMeltStart) return md.CpSolid;
        if (e < md.EMeltEnd) return Math.Max(md.CpSolid, md.LatentFusion / 10);
        return md.CpLiquid;
    }

    private float GasHeatCapacity(int j)
    {
        float c = 0;
        for (int s = 0; s < Gas.Species.Count; s++) { float m = Gas.Rho[s][j]; if (m > 0) c += m * Mats[Gas.Species[s]].CvGas; }
        return Math.Max(c, 1e-30f);
    }

    /// <summary>For each condensed cell, which of its 4 faces see open space (a straight line of empty cells to the
    /// grid edge). Faces looking into an enclosure exchange radiation with its other walls, which we treat as net zero.</summary>
    private void UpdateSeesSpace()
    {
        if (_spaceVersion == _topologyVersion && _seesSpace.Length == W.N) return;
        _spaceVersion = _topologyVersion;
        if (_seesSpace.Length != W.N) _seesSpace = new byte[W.N];
        Array.Clear(_seesSpace);
        // Sweep from each edge: a face sees space if every cell between it and the edge is free of condensed matter.
        for (int y = 0; y < W.H; y++)
        {
            for (int x = W.W - 1; x >= 0; x--) { int i = W.Idx(x, y); if (W.Mass[i] > 0) { _seesSpace[i] |= 1; break; } }
            for (int x = 0; x < W.W; x++) { int i = W.Idx(x, y); if (W.Mass[i] > 0) { _seesSpace[i] |= 4; break; } }
        }
        for (int x = 0; x < W.W; x++)
        {
            for (int y = W.H - 1; y >= 0; y--) { int i = W.Idx(x, y); if (W.Mass[i] > 0) { _seesSpace[i] |= 2; break; } }
            for (int y = 0; y < W.H; y++) { int i = W.Idx(x, y); if (W.Mass[i] > 0) { _seesSpace[i] |= 8; break; } }
        }
    }

    /// <summary>Bumps when condensed matter appears or disappears (radiation view factors are recomputed).</summary>
    internal long _topologyVersion;

    // ------------------------------------------------------------------ phase changes

    private void PhaseChanges(float dt)
    {
        bool anyLiquid = false;
        foreach (int i in _condensed)
        {
            if (W.Mass[i] <= 0) continue;
            var md = Mats[W.Mat[i]];
            if (md.CharFraction > 0) { Pyrolyse(i); continue; } // wood: chars instead of melting (Simulation.Fuels.cs)
            float e = W.Energy[i] / W.Mass[i];
            float lf = md.LiquidFraction(e);
            if (W.Kind[i] == CellKind.Solid && lf >= 0.5f) Melt(i);
            else if (W.Kind[i] == CellKind.Liquid && lf < 0.5f) Freeze(i);
            if (W.Mass[i] > 0 && W.Kind[i] == CellKind.Liquid && md.LatentVapour > 0) anyLiquid = true;
            SurfaceExchange(i);
        }
        if (anyLiquid) BulkBoil();
    }

    /// <summary>A liquid cell that has dropped below half molten freezes into a solid cell, welded (bonded) to the
    /// solid cells of the same material around it; it is anchored if it is welded to anchored structure.</summary>
    private void Freeze(int i)
    {
        var md = Mats[W.Mat[i]];
        if (md.GasMixture != null) { W.Kind[i] = CellKind.Granular; return; }
        W.Kind[i] = CellKind.Solid;
        W.Vx[i] = 0; W.Vy[i] = 0;
        int x = i % W.W, y = i / W.W;
        bool anchored = false;
        for (int d = 0; d < 8; d++)
        {
            int nx = x + World.DX[d], ny = y + World.DY[d];
            if (!W.InGrid(nx, ny)) continue;
            int j = W.Idx(nx, ny);
            if (W.Kind[j] != CellKind.Solid || W.Mat[j] != W.Mat[i] || !Free(j)) continue;
            W.SetBond(i, d, true);
            if ((W.Flags[j] & CellFlags.Anchored) != 0) anchored = true;
        }
        if (anchored) W.Flags[i] |= CellFlags.Anchored;
        if (W.Sub.Length > 0) W.SetFull(i);
        Version++;
    }

    private int[] _boilSrc = Array.Empty<int>();
    private readonly Queue<int> _boilQ = new();

    /// <summary>
    /// Boiling inside a liquid: a liquid cell hotter than the saturation temperature at the pressure of the gas its
    /// liquid body touches turns its excess heat into vapour (latent heat from the cell). The vapour is released into
    /// that gas cell at once (bubbles reach the free surface within the step: a shortcut). The gas cell is the nearest
    /// one through the liquid (breadth-first from every gas cell next to liquid).
    /// </summary>
    private void BulkBoil()
    {
        int n = W.N;
        if (_boilSrc.Length != n) _boilSrc = new int[n];
        Array.Fill(_boilSrc, -1);
        _boilQ.Clear();
        foreach (int i in _condensed)
        {
            if (W.Kind[i] != CellKind.Liquid || W.Mass[i] <= 0) continue;
            int x = i % W.W, y = i / W.W;
            for (int d = 0; d < 8; d += 2)
            {
                int nx = x + World.DX[d], ny = y + World.DY[d];
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (!GasOpen(j) || !Free(j)) continue;
                _boilSrc[i] = j; _boilQ.Enqueue(i); break;
            }
        }
        while (_boilQ.Count > 0)
        {
            int i = _boilQ.Dequeue();
            int x = i % W.W, y = i / W.W;
            for (int d = 0; d < 8; d += 2)
            {
                int nx = x + World.DX[d], ny = y + World.DY[d];
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (_boilSrc[j] >= 0 || W.Kind[j] != CellKind.Liquid || W.Mass[j] <= 0 || !Free(j)) continue;
                _boilSrc[j] = _boilSrc[i]; _boilQ.Enqueue(j);
            }
        }
        foreach (int i in _condensed)
        {
            int g = _boilSrc[i];
            if (g < 0 || W.Kind[i] != CellKind.Liquid) continue;
            var md = Mats[W.Mat[i]];
            if (md.LatentVapour <= 0 || md.MolarMass <= 0) continue;
            float m = W.Mass[i];
            float t = md.TemperatureFromE(W.Energy[i] / m);
            float p = Gas.Total[g] > 0 ? GasPressure(g) : 0;
            float ts = Math.Max(Tsat(md, p), md.MeltK * 0.999f);
            if (t <= ts + 1e-9f) continue;
            float el = md.CondensedEFromT(ts), eg = md.GasEFromT(ts);
            float dm = (W.Energy[i] - m * el) / Math.Max(eg - el, 1);
            // Self-limiting: no more vapour than raises the gas cell to the liquid's saturation pressure; the rest
            // boils as the vapour flows away.
            int slot = Gas.Slot(W.Mat[i]);
            float room = Psat(md, t) * W.CellVolume / (md.GasR * Math.Max(ts, 1)) - Gas.Rho[slot][g];
            dm = Math.Min(dm, Math.Max(0, room));
            if (dm <= 1e-15f * m) continue;
            if (dm > m) dm = m;
            float de = dm >= m ? W.Energy[i] : dm * eg;
            Gas.Rho[slot][g] += dm; Gas.Total[g] += dm; Gas.En[g] += de;
            W.Mass[i] -= dm; W.Energy[i] -= de;
            VaporisedMass += dm; BoiledMass += dm;
            GasWakeCell(g);
            if (W.Mass[i] <= 1e-6f * md.Density * W.CellVolume) // float trial: was 1e-12 (float leaves ~1e-7 relative residues)
            {
                Gas.Rho[slot][g] += W.Mass[i]; Gas.Total[g] += W.Mass[i]; Gas.En[g] += W.Energy[i];
                W.Mass[i] = 0; W.Energy[i] = 0;
                W.ClearCell(i);
                _topologyVersion++; Version++;
            }
        }
    }

    /// <summary>External heat into a cell (tests, tools): booked as injected energy.</summary>
    /// <summary>Float trial: double entry point for callers outside the solver (tests, tools).</summary>
    public void AddHeat(int cell, double joules) => AddHeat(cell, (float)joules);

    public void AddHeat(int cell, float joules)
    {
        if (W.Mass[cell] <= 0) return;
        W.Energy[cell] += joules;
        InjEnergy += joules;
        Version++;
    }

    /// <summary>Mass turned to vapour inside liquids (bulk boiling), for tests and reports.</summary>
    public float BoiledMass;
    /// <summary>Mass evaporated from liquid surfaces below boiling (toward the vapour pressure); part of VaporisedMass.</summary>
    public float EvaporatedMass;

    private void Melt(int i)
    {
        int x = i % W.W, y = i / W.W;
        for (int d = 0; d < 8; d++)
        {
            if ((W.Bonds[i] & (1 << d)) == 0) continue;
            int j = W.Idx(x + World.DX[d], y + World.DY[d]);
            AddBrokenWeight(W.Comp[i], 1);
            AddBrokenWeight(W.Comp[j], 1);
            BondsBroken++;
        }
        W.ClearBondsOf(i);
        W.Kind[i] = CellKind.Liquid;
        W.Flags[i] &= ~CellFlags.Anchored;
        Version++;
    }

    internal void AddBrokenWeight(int comp, float w)
    {
        if (comp > 0 && comp < CompBrokenBondWeight.Length) CompBrokenBondWeight[comp] += w;
    }

    /// <summary>Scene load: each gas cell touching a liquid surface gets the liquid's vapour at its saturation pressure
    /// (at the gas temperature), with the other species scaled down so the total pressure and the temperature stay as
    /// loaded. The cell is then in balance with the liquid (SurfaceExchange does nothing) as long as both are at the same
    /// temperature. Skipped where the vapour pressure is over half the gas pressure (near boiling).</summary>
    private void SaturateLiquidSurfaces()
    {
        float v = W.CellVolume;
        for (int i = 0; i < W.N; i++)
        {
            if (W.Kind[i] != CellKind.Liquid || W.Mass[i] <= 0) continue;
            var md = Mats[W.Mat[i]];
            if (md.LatentVapour <= 0 || md.MolarMass <= 0 || md.GasR <= 0) continue;
            int x = i % W.W, y = i / W.W;
            for (int d = 0; d < 8; d += 2)
            {
                int nx = x + World.DX[d], ny = y + World.DY[d];
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (W.Kind[j] != CellKind.Empty || Gas.Total[j] <= 0) continue;
                float tg = GasTemperature(j), p = GasPressure(j);
                if (!(tg > 0) || !(p > 0)) continue;
                float ps = Psat(md, tg);
                int slot = Gas.Slot(W.Mat[i]);
                if (_dRho.Count < Gas.Species.Count) _dRho.Add(new float[W.N]);
                float pv = Gas.Rho[slot][j] * md.GasR * tg / v;
                if (pv >= ps || ps > 0.5f * p) continue;
                float f = (p - ps) / (p - pv); // scale of the other species' partial pressures
                float tot0 = Gas.Total[j], tot = 0, en = 0;
                for (int s = 0; s < Gas.Species.Count; s++)
                {
                    if (s == slot) Gas.Rho[s][j] = ps * v / (md.GasR * tg);
                    else Gas.Rho[s][j] *= f;
                    float ms = Gas.Rho[s][j];
                    if (ms <= 0) continue;
                    tot += ms; en += ms * Mats[Gas.Species[s]].GasEFromT(tg);
                }
                float k = tot / tot0;
                Gas.Mx[j] *= k; Gas.My[j] *= k;
                Gas.Total[j] = tot;
                Gas.En[j] = en + 0.5f * (Gas.Mx[j] * Gas.Mx[j] + Gas.My[j] * Gas.My[j]) / tot;
            }
        }
    }

    /// <summary>Evaporation into, or condensation from, the neighbouring gas cells until the vapour partial pressure
    /// reaches the saturation pressure of the cell's temperature. Latent heat comes from the cell.</summary>
    private void SurfaceExchange(int i)
    {
        var md = Mats[W.Mat[i]];
        if (md.LatentVapour <= 0 || md.MolarMass <= 0) return;
        int x = i % W.W, y = i / W.W;
        float v = W.CellVolume;
        for (int d = 0; d < 8 && W.Mass[i] > 0; d += 2)
        {
            int nx = x + World.DX[d], ny = y + World.DY[d];
            if (!W.InGrid(nx, ny)) continue;
            int j = W.Idx(nx, ny);
            if (!GasOpen(j) || !Free(j)) continue;
            float m = W.Mass[i];
            float t = md.TemperatureFromE(W.Energy[i] / m);
            float ps = Psat(md, t);
            int slot = Gas.SpeciesIndex[W.Mat[i]];
            float mv = slot >= 0 ? Gas.Rho[slot][j] : 0;
            float tg = Gas.Total[j] > 0 ? GasTemperature(j) : t;
            float pv = mv * md.GasR * tg / v;
            if (ps > pv * 1.0001f)
            {
                // Evaporate: target partial pressure ps at temperature t.
                float dm = (ps - pv) * v / (md.GasR * Math.Max(t, 1));
                // Energy floor: the cell may cool no lower than its triple point (or the saturation temperature).
                float tFloor = Math.Max(md.MeltK * 0.999f, 1);
                float eVap = md.GasEFromT(t);
                float eFloor = md.CondensedEFromT(tFloor);
                float dmE = (W.Energy[i] - m * eFloor) / Math.Max(eVap - eFloor, 1);
                dm = Math.Min(dm, Math.Max(0, dmE));
                if (dm <= 1e-15f * m) continue;
                if (dm >= m) dm = m;
                float de = dm * eVap;
                if (dm >= m) de = W.Energy[i];
                slot = Gas.Slot(W.Mat[i]);
                if (_dRho.Count < Gas.Species.Count) _dRho.Add(new float[W.N]);
                Gas.Rho[slot][j] += dm; Gas.Total[j] += dm; Gas.En[j] += de;
                W.Mass[i] -= dm; W.Energy[i] -= de;
                VaporisedMass += dm; EvaporatedMass += dm;
                GasWakeCell(j);
                if (W.Mass[i] <= 1e-6f * md.Density * v) // float trial: was 1e-12 (float leaves ~1e-7 relative residues)
                {
                    // Nothing left: whatever remains goes with the vapour.
                    Gas.Rho[slot][j] += W.Mass[i]; Gas.Total[j] += W.Mass[i]; Gas.En[j] += W.Energy[i];
                    W.Mass[i] = 0; W.Energy[i] = 0;
                    W.ClearCell(i);
                    _topologyVersion++; Version++;
                }
            }
            else if (pv > ps * 1.0001f && mv > 0 && W.Kind[i] != CellKind.Solid)
            {
                // Condense onto this liquid / granular cell (up to its liquid density).
                float cap = md.LiquidDensity * v - m;
                if (cap <= 0) continue;
                float dm = Math.Min(Math.Min((pv - ps) * v / (md.GasR * Math.Max(tg, 1)), mv), cap);
                if (dm <= 0) continue;
                float tot = Gas.Total[j];
                float frac = dm / tot;
                float ke = 0.5f * (Gas.Mx[j] * Gas.Mx[j] + Gas.My[j] * Gas.My[j]) / tot;
                float de = dm * md.GasEFromT(tg) + frac * ke;
                AnchorPx += Gas.Mx[j] * frac; AnchorPy += Gas.My[j] * frac;
                Gas.Mx[j] -= Gas.Mx[j] * frac; Gas.My[j] -= Gas.My[j] * frac;
                Gas.Rho[slot][j] -= dm; Gas.Total[j] -= dm; Gas.En[j] -= de;
                W.Mass[i] += dm; W.Energy[i] += de;
                GasWakeCell(j);
            }
        }
    }

    // ------------------------------------------------------------------ granular and liquid motion

    private float[] _travel = Array.Empty<float>();
    private int[] _movedStamp = Array.Empty<int>();
    private int _movedGen;
    private readonly List<int> _loose = new();

    /// <summary>
    /// Loose matter under the local gravity vector: a cell falls along the grid direction nearest to g, or slides
    /// diagonally (granular: 45 degree repose) or sideways (liquids). Speed comes from the potential energy it gives
    /// up, exactly; when it is stopped its kinetic energy becomes heat.
    /// </summary>
    private int StepLoose(float dt)
    {
        if (!HasGravity) return 0;
        int n = W.N;
        if (_travel.Length != n) { _travel = new float[n]; _movedStamp = new int[n]; }
        if (UseCLoose) return StepLooseC(dt); // C core (Simulation.Native.cs), same order and results
        _loose.Clear();
        for (int i = 0; i < n; i++)
            if ((W.Kind[i] == CellKind.Granular || W.Kind[i] == CellKind.Liquid) && Free(i)) _loose.Add(i);
        if (_loose.Count == 0) return 0;
        // Lowest potential first, so a column falls together.
        var keys = new float[_loose.Count];
        for (int k = 0; k < _loose.Count; k++) { var (cx, cy) = W.Centre(_loose[k] % W.W, _loose[k] / W.W); keys[k] = PotentialAt(cx, cy); }
        var arr = _loose.ToArray();
        Array.Sort(keys, arr);
        if (++_movedGen == int.MaxValue) { Array.Clear(_movedStamp); _movedGen = 1; }
        int moves = 0;
        foreach (int start in arr)
        {
            int i = start;
            if (_movedStamp[i] == _movedGen || W.Mass[i] <= 0) continue;
            var (cx, cy) = W.Centre(i % W.W, i / W.W);
            var (gx, gy) = GravityAt(cx, cy);
            float g = MathF.Sqrt(gx * gx + gy * gy);
            if (g <= 0) continue;
            // grid direction nearest to g (grid y is down)
            float ang = MathF.Atan2(-gy, gx);
            int dir = ((int)MathF.Round(ang / (MathF.PI / 4)) % 8 + 8) % 8;
            float speed = MathF.Sqrt((float)W.Vx[i] * W.Vx[i] + (float)W.Vy[i] * W.Vy[i]);
            // The stored velocity only changes when the cell moves (from the potential it gave up). Inside its cell it
            // has already fallen _travel: the speed it really has is sqrt(v^2 + 2 g travel), so s = g t^2 / 2 holds from
            // the first step. Without this a fresh cell at rest needed about 50 s to make its first move.
            // Same in native/src/loose.c.
            if (_travel[i] > 0) speed = MathF.Sqrt(speed * speed + 2 * g * _travel[i]);
            _travel[i] +=(float)(speed * dt + 0.5f * g * dt * dt);
            int guard = 0;
            while (_travel[i] >= W.Cell && guard++ < 8)
            {
                int target = -1, used = dir;
                bool liquid = W.Kind[i] == CellKind.Liquid;
                int[] tries = liquid ? new[] { 0, 1, -1, 2, -2 } : new[] { 0, 1, -1 };
                uint hsh = Hash((uint)i, (uint)_movedGen, 7u);
                foreach (int o0 in tries)
                {
                    int o = (hsh & 1) == 0 ? o0 : -o0;
                    int d = (dir + o + 8) % 8;
                    int nx = i % W.W + World.DX[d], ny = i / W.W + World.DY[d];
                    if (!W.InGrid(nx, ny)) continue;
                    int j = W.Idx(nx, ny);
                    if (W.Kind[j] != CellKind.Empty || W.BodyAt[j] != 0 || !Free(j)) continue;
                    if (World.IsDiagonal(d) && o != 0)
                    {
                        // a diagonal slide needs the side step free too (no squeezing between two cells)
                        int sx = i % W.W + World.DX[d], sy = i / W.W;
                        int sj = W.InGrid(sx, sy) ? W.Idx(sx, sy) : -1;
                        if (sj >= 0 && W.Kind[sj] != CellKind.Empty) { int s2x = i % W.W, s2y = i / W.W + World.DY[d]; int s2 = W.InGrid(s2x, s2y) ? W.Idx(s2x, s2y) : -1; if (s2 >= 0 && W.Kind[s2] != CellKind.Empty) continue; }
                    }
                    target = j; used = d; break;
                }
                if (target < 0)
                {
                    // Blocked by a loose cell that is itself moving: wait behind it, keeping speed (a stream).
                    int bx = i % W.W + World.DX[dir], by = i / W.W + World.DY[dir];
                    if (W.InGrid(bx, by))
                    {
                        int bj = W.Idx(bx, by);
                        if ((W.Kind[bj] == CellKind.Granular || W.Kind[bj] == CellKind.Liquid) && (W.Vx[bj] != 0 || W.Vy[bj] != 0))
                        { _travel[i] = (float)W.Cell; break; }
                    }
                    // Stopped: kinetic energy to heat, momentum to the structure.
                    float m0 = W.Mass[i];
                    W.Energy[i] += 0.5f * m0 * ((float)W.Vx[i] * W.Vx[i] + (float)W.Vy[i] * W.Vy[i]);
                    AnchorPx += m0 * W.Vx[i]; AnchorPy += m0 * W.Vy[i];
                    // At rest: it starts from zero again and, once a neighbour clears, falls at g from rest (the speed
                    // above). It used to stay primed at one cell, which let a whole column (or a bubble's water) jump at
                    // once; now a bubble rises about one cell per free-fall time of a cell.
                    W.Vx[i] = 0; W.Vy[i] = 0; _travel[i] = 0;
                    break;
                }
                MoveLoose(i, target, used);
                _travel[target] = _travel[i] - (float)(World.IsDiagonal(used) ? W.Cell * 1.41421356f : W.Cell);
                _travel[i] = 0;
                _movedStamp[target] = _movedGen;
                i = target;
                moves++;
            }
        }
        if (moves > 0) { Version++; _topologyVersion++; }
        return moves;
    }

    /// <summary>Move loose cell i into empty cell j (gas there moves into i). Kinetic energy from the potential drop.</summary>
    private void MoveLoose(int i, int j, int d)
    {
        float m = W.Mass[i];
        var (xi, yi) = W.Centre(i % W.W, i / W.W);
        var (xj, yj) = W.Centre(j % W.W, j / W.W);
        float dPhi = PotentialAt(xj, yj) - PotentialAt(xi, yi);
        float v2 = (float)W.Vx[i] * W.Vx[i] + (float)W.Vy[i] * W.Vy[i];
        float nv2 = v2 - 2 * dPhi;
        float e = W.Energy[i];
        if (nv2 < 0) { e += 0.5f * m * nv2; nv2 = 0; } // a small uphill step is paid from heat
        float sp = MathF.Sqrt(nv2);
        float ux = World.DX[d], uy = -World.DY[d];
        float ul = MathF.Sqrt(ux * ux + uy * uy);
        // momentum change is the gravity impulse (external)
        // copy the cell
        W.Mat[j] = W.Mat[i]; W.Kind[j] = W.Kind[i]; W.Comp[j] = W.Comp[i]; W.Mass[j] = m; W.Energy[j] = e;
        W.Damage[j] = W.Damage[i]; W.PeakT[j] = W.PeakT[i]; W.BondScale[j] = W.BondScale[i]; W.Flags[j] = W.Flags[i] & ~CellFlags.Anchored;
        W.Vx[j] = (float)(sp * ux / ul); W.Vy[j] = (float)(sp * uy / ul);
        // float rounding of the velocity: settle the difference through heat so energy stays exact
        float ke = 0.5f * m * ((float)W.Vx[j] * W.Vx[j] + (float)W.Vy[j] * W.Vy[j]);
        W.Energy[j] += 0.5f * m * nv2 - ke;
        // swap gas
        for (int s = 0; s < Gas.Species.Count; s++) { Gas.Rho[s][i] = Gas.Rho[s][j]; Gas.Rho[s][j] = 0; }
        Gas.Total[i] = Gas.Total[j]; Gas.En[i] = Gas.En[j]; Gas.Mx[i] = Gas.Mx[j]; Gas.My[i] = Gas.My[j];
        Gas.Total[j] = 0; Gas.En[j] = 0; Gas.Mx[j] = 0; Gas.My[j] = 0;
        if (Gas.Total[i] > 0)
        {
            // the gas moved one cell: its potential energy changes; settle through its energy
            Gas.En[i] += Gas.Total[i] * (PotentialAt(xj, yj) - PotentialAt(xi, yi));
            InjL += (xi - xj) * Gas.My[i] - (yi - yj) * Gas.Mx[i];
            GasWakeCell(i);
        }
        W.Bonds[i] = 0; W.Mat[i] = 0; W.Kind[i] = CellKind.Empty; W.Comp[i] = 0; W.Mass[i] = 0; W.Energy[i] = 0;
        W.Damage[i] = 0; W.Flags[i] = 0; W.Vx[i] = 0; W.Vy[i] = 0; W.BondScale[i] = 0;
    }
}

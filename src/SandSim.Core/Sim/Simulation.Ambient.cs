using System;

namespace SandSim.Core.Sim;

/// <summary>
/// Ambient-air boundary (scene field "boundary": "ambient"). Without it the grid edges are open to vacuum: gas reaching
/// an edge leaves (booked as outflow) and an open atmosphere drains out in about a second. With it, every grid-edge
/// face has a ghost cell beyond it, fixed at load from the edge cell inside:
///
/// - Gas: the edge cell held gas at load. The ghost is that gas at rest (same species, temperature, density and
///   pressure), stored as the face state the solver reconstructs from the edge cell (with gravity, carried
///   hydrostatically to the face height, exactly as the Riemann solver does for the cell itself). A hydrostatic
///   atmosphere is therefore in balance with its ghosts to the last bit at load: no flow, and the edge tiles sleep
///   like the rest of the sky. A disturbance is a Riemann problem against still ambient air: outgoing waves and gas
///   leave (an HLLC/HLLE flux into a large still reservoir, so no solid-wall reflection), lowered or raised pressure
///   at the edge is refilled from or vented to the ambient, and the face flux is booked as boundary exchange
///   (InjMass / InjEnergy / InjPx / InjPy / InjL, in either direction, the same ledgers as the vacuum edge), so the
///   audit balances.
/// - Wall: the edge cell held matter at load (ground or a structure cut by the edge). The ground continues beyond the
///   edge, so the face is a fixed reflecting wall for gas (pressure only, impulse to the anchor, as at any wall).
/// - Vacuum: the edge cell was open with no gas at load. The face stays open to vacuum, as without the option.
///
/// Matter (particles, bodies, projectiles, debris) is not affected: what leaves the grid leaves the scene, booked as
/// outflow, with or without the option. The exterior-sink and free-molecular sweeps (zero G, space as a sink) are off
/// in an ambient scene. Scenes without the field never touch any of this (bit-identical results).
/// </summary>
public sealed partial class Simulation
{
    private const byte AmbVacuum = 0, AmbGas = 1, AmbWall = 2;

    /// <summary>Ghost state of one edge face (face-reconstructed values as Riemann would compute for the edge cell at load;
    /// RhoC, PC, T, S: the cell-centred values, for FrontClamp and the blast wall check).</summary>
    private struct AmbGhost { public byte Kind; public float Rho, P, E, C, H, RhoC, PC, T, S; }

    private AmbGhost[] _amb = Array.Empty<AmbGhost>();
    /// <summary>Species mass fractions of the gas ghosts, [ghost * _ambNs + species] (species known at load).</summary>
    private float[] _ambY = Array.Empty<float>();
    private int _ambNs;
    private bool _ambOn;

    /// <summary>True if the loaded scene has the ambient-air boundary.</summary>
    public bool AmbientBoundary => _ambOn;
    /// <summary>Ghost faces by kind (gas, wall, vacuum), for reports.</summary>
    public int AmbientGasFaces, AmbientWallFaces, AmbientVacuumFaces;

    /// <summary>Ghost index of the face of edge cell (x, y) in grid direction (dx, dy) (pointing out of the grid):
    /// left edge 0..H-1, right H..2H-1, top 2H..2H+W-1, bottom 2H+W..2H+2W-1.</summary>
    private int AmbIndex(int x, int y, int dx, int dy)
        => dx < 0 ? y : dx > 0 ? W.H + y : dy < 0 ? 2 * W.H + x : 2 * W.H + W.W + x;

    /// <summary>Kind of the ghost beyond edge cell (x, y) in direction (dx, dy); vacuum without the option.</summary>
    private byte AmbKindAt(int x, int y, int dx, int dy) => _ambOn ? _amb[AmbIndex(x, y, dx, dy)].Kind : AmbVacuum;

    private float AmbY(int s, int g) => s < _ambNs ? _ambY[g * _ambNs + s] : 0;

    private void ClearAmbient()
    {
        _ambOn = false; _amb = Array.Empty<AmbGhost>(); _ambY = Array.Empty<float>(); _ambNs = 0;
        AmbientGasFaces = AmbientWallFaces = AmbientVacuumFaces = 0;
    }

    /// <summary>Rows of open air re-levelled at load, the largest pressure change that made (Pa), and the vertical
    /// faces between open-air rows left out of exact balance (for reports).</summary>
    public int AmbientRowsLevelled, AmbientFacesUnbalanced;
    public float AmbientLevelMaxDp;

    /// <summary>Scene load: fix the ghost of every edge face from the edge cells' state.</summary>
    internal void BuildAmbient(bool on)
    {
        ClearAmbient();
        if (!on) return;
        EnsureGasArrays();
        CacheSpeciesConstants();
        if (HasGravity && GravKind == Harness.GravityKind.Uniform && Gx == 0 && Gy < 0) LevelOpenAir();
        int n = 2 * (W.W + W.H), ns = Gas.Species.Count;
        _amb = new AmbGhost[n];
        _ambNs = ns;
        _ambY = new float[n * Math.Max(1, ns)];
        _gPrimGen++;
        float V = W.CellVolume;
        for (int g = 0; g < n; g++)
        {
            int x, y, dx = 0, dy = 0;
            if (g < W.H) { x = 0; y = g; dx = -1; }
            else if (g < 2 * W.H) { x = W.W - 1; y = g - W.H; dx = 1; }
            else if (g < 2 * W.H + W.W) { x = g - 2 * W.H; y = 0; dy = -1; }
            else { x = g - 2 * W.H - W.W; y = W.H - 1; dy = 1; }
            int c = W.Idx(x, y);
            ref var a = ref _amb[g];
            if (W.Kind[c] != CellKind.Empty || W.BodyAt[c] != 0) { a.Kind = AmbWall; AmbientWallFaces++; continue; }
            if (Gas.Total[c] <= 0) { a.Kind = AmbVacuum; AmbientVacuumFaces++; continue; }
            GasPrim(c);
            ref var p = ref _gp[c];
            if (!(p.Rho > 0)) { a.Kind = AmbVacuum; AmbientVacuumFaces++; continue; }
            a.Kind = AmbGas; AmbientGasFaces++;
            // The edge cell's state carried to the face, by the same expressions as Riemann() uses for its left state.
            float nx = dx, ny = -dy;
            float rho = p.Rho, pr = p.P, scl = 1;
            if (HasGravity)
            {
                var (cx, cy) = W.Centre(x, y);
                float fx = cx + 0.5f * W.Cell * nx, fy = cy + 0.5f * W.Cell * ny;
                float phiF = PotentialAt(fx, fy);
                if (pr > 0) { float ps = Math.Max(pr + rho * (p.Phi - phiF), 0.01f * pr); scl = ps / pr; pr = ps; rho *= scl; }
            }
            a.Rho = rho; a.P = pr; a.E = Gas.En[c] / V * scl; a.C = p.C; a.H = p.H;
            a.RhoC = p.Rho; a.PC = p.P; a.T = p.T; a.S = p.S;
            float tot = Gas.Total[c];
            for (int s = 0; s < ns; s++) _ambY[g * ns + s] = Gas.Rho[s][c] / tot;
        }
        _gPrimGen++;
        _ambOn = true;
    }

    /// <summary>
    /// Ambient scenes under uniform vertical gravity: settle the open air (gas cells connected to a grid edge through
    /// gas) into the solver's own discrete hydrostatic balance, so it is at rest to the last bit and its tiles sleep.
    /// A scene's hydrostatic profile (one gas strip per cell row, p = p0 exp(-h / H)) matches the solver's balance
    /// only to float rounding (an ulp of 101 kPa is 0.008 Pa, against about 1 Pa per 0.1 m row), and the gas sleep
    /// tolerance (1e-7 relative per sub-step) sees that, so such air never slept, sealed or open. Here, row by row
    /// from the bottom, a row whose open-air cells all hold the same state (one strip) is rescaled in mass and
    /// energy (temperature and composition kept) and then nudged by ulps of energy until its face pressure toward
    /// the open-air row below equals that row's face pressure exactly, as the Riemann solver reconstructs both.
    /// The changes are a fraction of a pascal (reported in AmbientLevelMaxDp). Rows with mixed states, and the
    /// lowest row of each run, are left as they are.
    /// </summary>
    private void LevelOpenAir()
    {
        int w = W.W, h = W.H, n = W.N, ns = Gas.Species.Count;
        // open air: gas cells connected to an edge cell with gas, through gas (4-connected)
        var open = new bool[n];
        var q = new System.Collections.Generic.Queue<int>();
        void Seed(int i) { if (open[i] || Gas.Total[i] <= 0 || !GasOpenRaw(i)) return; open[i] = true; q.Enqueue(i); }
        for (int x = 0; x < w; x++) { Seed(W.Idx(x, 0)); Seed(W.Idx(x, h - 1)); }
        for (int y = 0; y < h; y++) { Seed(W.Idx(0, y)); Seed(W.Idx(w - 1, y)); }
        while (q.Count > 0)
        {
            int i = q.Dequeue(), x = i % w, y = i / w;
            if (x > 0) Seed(i - 1);
            if (x < w - 1) Seed(i + 1);
            if (y > 0) Seed(i - w);
            if (y < h - 1) Seed(i + w);
        }
        // per row: the first open-air cell, and whether all open-air cells of the row hold the same state
        var rep = new int[h];
        for (int y = 0; y < h; y++)
        {
            rep[y] = -1;
            bool same = true;
            for (int x = 0; x < w && same; x++)
            {
                int i = y * w + x;
                if (!open[i]) continue;
                if (rep[y] < 0) { rep[y] = i; continue; }
                int r = rep[y];
                if (Gas.En[i] != Gas.En[r] || Gas.Total[i] != Gas.Total[r] || Gas.Mx[i] != 0 || Gas.My[i] != 0 || Gas.Mx[r] != 0 || Gas.My[r] != 0) same = false;
                for (int s = 0; s < ns && same; s++) if (Gas.Rho[s][i] != Gas.Rho[s][r]) same = false;
            }
            if (!same) rep[y] = -2;
        }
        float half = 0.5f * W.Cell;
        // grid rows go downward: y + 1 is the row below
        for (int y = h - 2; y >= 0; y--)
        {
            int u = rep[y], d = rep[y + 1];
            if (u < 0 || d < 0) continue;
            // the face between the rows as Face() computes it from the upper cell (south face: n = (0, -1) world)
            var (cxU, cyU) = W.Centre(u % w, y);
            float fy = cyU + half * -1f;
            float phiF = PotentialAt(cxU, fy);
            float target = FacePressure(d, phiF);
            float p0 = CellPressure(u);
            float now = FacePressure(u, phiF);
            if (now == target) continue;
            // rescale mass and energy (temperature and composition unchanged), twice, then walk the energy by ulps
            for (int it = 0; it < 2 && now != target && now > 0; it++)
            {
                float f = target / now;
                float tot = 0;
                for (int s = 0; s < ns; s++) { Gas.Rho[s][u] *= f; tot += Gas.Rho[s][u]; }
                Gas.Total[u] = tot; Gas.En[u] *= f;
                now = FacePressure(u, phiF);
            }
            for (int k = 0; k < 400 && now != target; k++)
            {
                float e = Gas.En[u];
                Gas.En[u] = now < target ? MathF.BitIncrement(e) : MathF.BitDecrement(e);
                float next = FacePressure(u, phiF);
                if ((now < target && next > target) || (now > target && next < target))
                {
                    if (Math.Abs(next - target) > Math.Abs(now - target)) Gas.En[u] = e; // overshot: keep the closer
                    now = FacePressure(u, phiF);
                    break;
                }
                now = next;
            }
            if (now != target) AmbientFacesUnbalanced++;
            AmbientLevelMaxDp = Math.Max(AmbientLevelMaxDp, Math.Abs(CellPressure(u) - p0));
            AmbientRowsLevelled++;
            // the whole row takes the representative's state
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                if (!open[i] || i == u) continue;
                for (int s = 0; s < ns; s++) Gas.Rho[s][i] = Gas.Rho[s][u];
                Gas.Total[i] = Gas.Total[u]; Gas.En[i] = Gas.En[u];
            }
        }
        _gPrimGen++;
    }

    /// <summary>Cell pressure as GasPrim computes it now.</summary>
    private float CellPressure(int c) { _gPrimGen++; GasPrim(c); return _gp[c].P; }

    /// <summary>Pressure of cell c carried hydrostatically to a face at potential phiF, as Riemann() does.</summary>
    private float FacePressure(int c, float phiF)
    {
        _gPrimGen++;
        GasPrim(c);
        float p = _gp[c].P, rho = _gp[c].Rho;
        return p > 0 ? Math.Max(p + rho * (_gp[c].Phi - phiF), 0.01f * p) : 0;
    }

    /// <summary>Pressure beyond the grid next to edge cell (x, y) in direction (dx, dy), for the blast wall check:
    /// ambient gas, vacuum (0), or <paramref name="backed"/> where the ground continues (no load).</summary>
    private float ExteriorPressureAt(int x, int y, int dx, int dy, float backed)
    {
        if (!_ambOn) return ExteriorPressure;
        ref var a = ref _amb[AmbIndex(x, y, dx, dy)];
        return a.Kind == AmbGas ? a.PC : a.Kind == AmbWall ? backed : 0;
    }

    /// <summary>The face of edge cell c (at x, y) toward (dx, dy) when it has an ambient ghost (gas or wall).
    /// False: no ghost there (vacuum or the option off); the caller takes the open-edge path.</summary>
    private bool AmbientFace(int c, int x, int y, int dx, int dy, bool cOpen, float h, float area, GasAcc acc, int key)
    {
        int g = AmbIndex(x, y, dx, dy);
        byte k = _amb[g].Kind;
        if (k == AmbVacuum) return false;
        if (!cOpen) return true;
        float nwx = dx, nwy = -dy;
        GasPrim(c);
        if (k == AmbGas) Riemann(c, -2 - g, nwx, nwy, h, area, x, y, dx, dy, acc, key);
        else if (Gas.Total[c] > 0) WallFlux(c, -1, nwx, nwy, h, area, acc, SideOf(dx, dy), key);
        return true;
    }
}

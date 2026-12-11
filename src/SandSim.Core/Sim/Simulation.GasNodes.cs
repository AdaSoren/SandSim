using System;
using System.Collections.Generic;

namespace SandSim.Core.Sim;

/// <summary>
/// Lumped gas nodes (zero G). A calm volume of gas (a sealed room, a tank's ullage, a hull cavity, or the quiet bulk of a
/// room that is venting) does not need its acoustics resolved cell by cell at the global acoustic time step. At the start
/// of each slow-layer gas step the field is split in two:
///  - resolved: tiles that are disturbed (an event owns them; a moving body is in them; gas is moving faster than a
///    small fraction of its sound speed; its pressure or composition differs from the rest of the volume or from a
///    neighbour, or it is hotter than them (a hot spot can ignite something; cold boil-off may mix); a gas front at
///    vacuum or at the grid edge), widened by a band of tiles; and
///  - nodes: each connected calm volume left. A node is one well-mixed state (uniform species densities and energy
///    density, at rest) written to all of its cells. Its tiles are not stepped. Resolved cells next to a node see its
///    uniform state across their faces and whatever flows through those faces goes straight into the node's totals, so a
///    breach next to a node vents from the whole volume at the orifice rate the resolved band sets.
/// Mass and energy are exact (mixing moves them between cells; kinetic energy left in a node becomes heat). Gas
/// momentum taken out of a node (it is at rest) is booked on the anchor, like the momentum gas puts into walls.
/// Nodes are rebuilt every outer step (they split and merge as disturbances come and go) and exist only during the gas
/// step, so a snapshot or replay never holds one.
/// </summary>
public sealed partial class Simulation
{
    internal sealed class GasNode
    {
        public readonly List<int> Cells = new();
        // Float trial: the node totals stay double (each sub-step adds a small flux onto the whole node's mass).
        public double[] M = Array.Empty<double>(); // species mass totals
        public double E;                           // energy total
        public float[] U = Array.Empty<float>(); // uniform species mass per cell
        public float UE;                          // uniform energy per cell
        public bool Dirty, Stale;
        public float TRef, Rho0; // hottest temperature in and next to the node at build, and its density then
        public double Mass0;     // gas mass at build (for the drain-speed check)
    }

    [NoDeepCopy] private int[] _gNode = Array.Empty<int>();
    [NoDeepCopy] private bool[] _tileCore = Array.Empty<bool>(), _tileDisturbed = Array.Empty<bool>(), _tileBand = Array.Empty<bool>();
    [NoDeepCopy] private int[] _ffStack = Array.Empty<int>();
    private readonly List<GasNode> _gasNodes = new();
    /// <summary>Diagnostics of the last gas step: nodes, cells held in nodes, resolved gas tiles.</summary>
    public int GasNodeCount, GasNodeCells, GasResolvedTiles;
    public long GasNodeBuilds;
    public double GasNodeClipped;
    /// <summary>Disturbed tiles at the last build, by reason: event, edge, vacuum/trace, speed, front, pressure, temperature,
    /// composition, body, node-wide check.</summary>
    public readonly int[] GasDisturbReasons = new int[14];
    /// <summary>
    /// Tiles held resolved until this time because the node they were in drained too fast to be still (its interior
    /// flow, mass flow out / (density x width x depth), was faster than gasLumpMach of its sound speed). Kept in
    /// snapshots: a replay must lump the same way.
    /// </summary>
    private double[] _tileResolveUntil = Array.Empty<double>(); // float trial: absolute times stay double
    public int GasNodesDissolved;
    [NoDeepCopy] private int[] _tileFront = Array.Empty<int>(), _tileStamp = Array.Empty<int>();
    private int _tileStampGen;

    [NoDeepCopy] private byte[] _tileWhyArr = Array.Empty<byte>(), _tileMapClass = Array.Empty<byte>();
    private void TileWhy(int t, int why) { if (_tileWhyArr.Length > t) _tileWhyArr[t] = (byte)(why + 1); }

    /// <summary>Developer aid: one character per tile of the last gas node build. Space: no gas; ':' exterior sink;
    /// 'o' node; '+' stepped, not disturbed (band, moving gas); a letter: disturbed and why (a event, b edge, c trace,
    /// d speed, e front, f pressure, g hot, h mix, i body, j-m node-wide, n drained too fast, o.. see GasDisturbReasons;
    /// 'z' opening); '-' resolved but asleep.</summary>
    public string GasTileMap()
    {
        int nt = W.TilesX * W.TilesY;
        if (_tileMapClass.Length != nt) return "(no map)";
        var sb = new System.Text.StringBuilder();
        for (int ty = 0; ty < W.TilesY; ty++)
        {
            for (int tx = 0; tx < W.TilesX; tx++)
            {
                int t = ty * W.TilesX + tx;
                byte k = _tileMapClass[t];
                char ch = k switch { 1 => 'o', 0 => ' ', _ => '-' };
                if (k == 0 && _gasSink.Length == W.N) { var (x0, y0, _, _) = TileRect(t); if (_gasSink[y0 * W.W + x0]) ch = ':'; }
                if (k >= 2)
                {
                    int w = _tileWhyArr.Length > t ? _tileWhyArr[t] : 0;
                    bool act = _gasActive[t];
                    ch = w > 0 ? (w == 15 ? 'z' : (char)('a' + w - 1)) : act ? '+' : '-';
                    if (!act && w > 0) ch = char.ToUpperInvariant(ch);
                }
                sb.Append(ch);
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private bool OpeningTooWide(GasNode nd)
    {
        _tileStampGen++;
        int faces = 0, r = 2;
        foreach (int c in nd.Cells)
        {
            int t0 = W.TileOfIndex(c);
            if (_tileStamp[t0] == -_tileStampGen) continue; // this node tile's neighbourhood is done
            _tileStamp[t0] = -_tileStampGen;
            int tx = t0 % W.TilesX, ty = t0 / W.TilesX;
            for (int dy = -r; dy <= r; dy++)
                for (int dx = -r; dx <= r; dx++)
                {
                    int x = tx + dx, y = ty + dy;
                    if (x < 0 || y < 0 || x >= W.TilesX || y >= W.TilesY) continue;
                    int t = y * W.TilesX + x;
                    if (_tileStamp[t] == _tileStampGen || _tileStamp[t] == -_tileStampGen) continue;
                    _tileStamp[t] = _tileStampGen;
                    faces += _tileFront[t];
                }
        }
        float width = MathF.Sqrt(nd.Cells.Count);
        bool wide = faces > Cfg.GasOpenSideMach / 0.58f * width;
        if (wide && LogCaps && CapLog.Count < 300) CapLog.Add($"t={GasClock:E4} opening too wide: node of {nd.Cells.Count} cells (width {width:F0}), {faces} open faces within 2 tiles, limit {Cfg.GasOpenSideMach / 0.58 * width:F1}");
        return wide;
    }

    private bool GasLumpingOn => Cfg.GasLumping && !HasGravity;
    [NoDeepCopy] private bool[] _tileNearOpen = Array.Empty<bool>();
    [NoDeepCopy] private float[] _bP = Array.Empty<float>(), _bT = Array.Empty<float>();
    [NoDeepCopy] private int[] _outVac = Array.Empty<int>();
    private int _outVacGen;
    /// <summary>Gas clock at which a tile was first disturbed by flow, pressure, temperature or mixing alone (-1: calm).
    /// Kept in snapshots: a replay must fold the same way.</summary>
    private double[] _tileSoftSince = Array.Empty<double>(), _tileSoftLast = Array.Empty<double>(), _tileOpenSince = Array.Empty<double>(), _tileOpenLast = Array.Empty<double>();
    public int GasTilesFolded;

    /// <summary>A soft disturbance (flow, pressure, temperature, mixing) keeps a tile resolved for GasResolveHoldS from
    /// when it first appeared, near an opening always; then the tile is folded into its node.</summary>
    /// <summary>The same for a volume opened over much of its width (open-side and drain checks), with the longer
    /// GasOpenSideHoldS: it is resolved while it vents, then folded into a node that drains through its openings.</summary>
    private bool OpenDisturbed(int t)
    {
        int nt = W.TilesX * W.TilesY;
        if (_tileOpenSince.Length != nt) { _tileOpenSince = new double[nt]; _tileOpenLast = new double[nt]; Array.Fill(_tileOpenSince, -1); }
        if (_tileOpenSince[t] < 0 || GasClock - _tileOpenLast[t] > 2 * Cfg.GasOpenSideHoldS) _tileOpenSince[t] = GasClock;
        _tileOpenLast[t] = GasClock;
        if (GasClock - _tileOpenSince[t] <= Cfg.GasOpenSideHoldS) return true;
        GasTilesFolded++;
        return false;
    }

    private bool SoftDisturbed(int t)
    {
        // a new episode once the tile has been calm for ten holds (a folded tile that is disturbed again at once, e.g.
        // by boil-off next to it, stays folded)
        if (_tileSoftSince[t] < 0 || GasClock - _tileSoftLast[t] > 10 * Cfg.GasResolveHoldS) _tileSoftSince[t] = GasClock;
        _tileSoftLast[t] = GasClock;
        if (_tileNearOpen[t] || GasClock - _tileSoftSince[t] <= Cfg.GasResolveHoldS) return true;
        GasTilesFolded++;
        return false;
    }

    /// <summary>Split the gas into resolved tiles and calm nodes (start of a gas step).</summary>
    private void BuildGasNodes()
    {
        _gasNodes.Clear();
        GasNodeCount = GasNodeCells = 0;
        if (!GasLumpingOn) return;
        int n = W.N, nt = W.TilesX * W.TilesY, ns = Gas.Species.Count;
        if (_gNode.Length != n) { _gNode = new int[n]; _ffStack = new int[n]; }
        if (_tileCore.Length != nt) { _tileCore = new bool[nt]; _tileDisturbed = new bool[nt]; _tileBand = new bool[nt]; }
        Array.Fill(_gNode, -1);
        Array.Clear(_tileCore); Array.Clear(_tileDisturbed);
        GasNodeBuilds++;
        Array.Clear(GasDisturbReasons);
        // pressure and temperature of every gas cell, once per build (the checks below read each cell several times)
        if (_bP.Length != n) { _bP = new float[n]; _bT = new float[n]; }
        System.Threading.Tasks.Parallel.For(0, W.H, _par, y =>
        {
            for (int c = y * W.W, e = c + W.W; c < e; c++)
            {
                if (Gas.Total[c] <= 0) { _bP[c] = 0; _bT[c] = float.NaN; continue; }
                float t = GasTemperature(c);
                float mr = 0;
                for (int s = 0; s < ns; s++) { float ms = Gas.Rho[s][c]; if (ms > 0) mr += ms * Mats[Gas.Species[s]].GasR; }
                _bT[c] = t; _bP[c] = mr * t / W.CellVolume;
            }
        });
        int why = -1;
        float vol = W.CellVolume;
        float rhoVac = Cfg.GasMinDensity * vol;
        // Vacuum connected to space: the sink and the empty open cells joined to it (a removed roof, a hole's mouth).
        if (_gasSink.Length == n)
        {
            if (_outVac.Length != n) { _outVac = new int[n]; _outVacGen = 0; }
            _outVacGen++;
            int sp = 0;
            for (int c = 0; c < n; c++)
            {
                if (!_gasSink[c]) continue;
                _outVac[c] = _outVacGen;
                int x = c % W.W, y = c / W.W;
                for (int d = 0; d < 8; d += 2)
                {
                    int ax = x + World.DX[d], ay = y + World.DY[d];
                    if (!W.InGrid(ax, ay)) continue;
                    int j = W.Idx(ax, ay);
                    if (_gasSink[j] || _outVac[j] == _outVacGen || Gas.Total[j] >= rhoVac || !GasOpen(j)) continue;
                    _outVac[j] = _outVacGen; _ffStack[sp++] = j;
                }
            }
            while (sp > 0)
            {
                int c = _ffStack[--sp];
                int x = c % W.W, y = c / W.W;
                for (int d = 0; d < 8; d += 2)
                {
                    int ax = x + World.DX[d], ay = y + World.DY[d];
                    if (!W.InGrid(ax, ay)) continue;
                    int j = W.Idx(ax, ay);
                    if (_outVac[j] == _outVacGen || Gas.Total[j] >= rhoVac || !GasOpen(j)) continue;
                    _outVac[j] = _outVacGen; _ffStack[sp++] = j;
                }
            }
        }
        // Open faces of each tile where gas meets vacuum or leaves the grid (for the opening check below).
        if (_tileFront.Length != nt) { _tileFront = new int[nt]; _tileStamp = new int[nt]; }
        Array.Clear(_tileFront);
        for (int c = 0; c < n; c++)
        {
            if (!GasOpen(c) || Gas.Total[c] < rhoVac) continue;
            int cx = c % W.W, cy = c / W.W, f = 0;
            for (int d = 0; d < 8; d += 2)
            {
                int nx = cx + World.DX[d], ny = cy + World.DY[d];
                if (!W.InGrid(nx, ny)) { f++; continue; }
                int j = W.Idx(nx, ny);
                // openings to space only (vacuum connected to the exterior sink); a front at a sealed internal vacuum
                // pocket is resolved locally (front reason) but is not an opening of the volume. Without a sink
                // (gravity, sink off) any vacuum counts.
                if (GasOpen(j) && Gas.Total[j] < rhoVac && (_gasSink.Length != W.N || _outVac[j] == _outVacGen)) f++;
            }
            if (f > 0) _tileFront[W.TileOfIndex(c)] += f;
        }
        // Tiles near an opening (within GasOpeningTiles of a tile with such a face): the breach patch, always resolved.
        if (_tileNearOpen.Length != nt) _tileNearOpen = new bool[nt];
        if (_tileSoftSince.Length != nt) { _tileSoftSince = new double[nt]; _tileSoftLast = new double[nt]; Array.Fill(_tileSoftSince, -1); }
        Array.Clear(_tileNearOpen);
        {
            int r = Cfg.GasOpeningTiles;
            for (int t = 0; t < nt; t++)
            {
                if (_tileFront[t] == 0) continue;
                int tx = t % W.TilesX, ty = t / W.TilesX;
                for (int dy = -r; dy <= r; dy++)
                    for (int dx = -r; dx <= r; dx++)
                    {
                        int ax = tx + dx, ay = ty + dy;
                        if (ax >= 0 && ay >= 0 && ax < W.TilesX && ay < W.TilesY) _tileNearOpen[ay * W.TilesX + ax] = true;
                    }
            }
        }
        // (1) Local disturbances.
        for (int t = 0; t < nt; t++)
        {
            if (_tileWhyArr.Length != nt) _tileWhyArr = new byte[nt];
            _tileWhyArr[t] = 0;
            if (W.TileOwner[t] != 0) { _tileDisturbed[t] = true; GasDisturbReasons[0]++; TileWhy(t, 0); continue; }
            if (_tileResolveUntil.Length == nt && _tileResolveUntil[t] > GasClock) { _tileDisturbed[t] = true; GasDisturbReasons[13]++; TileWhy(t, 13); continue; }
            var (x0, y0, x1, y1) = TileRect(t);
            bool any = false, dist = false, hasVac = false, nearIgn = false;
            for (int y = y0; y < y1 && !dist; y++)
                for (int x = x0; x < x1; x++)
                {
                    int c = y * W.W + x;
                    if (!GasOpen(c)) continue;
                    float m = Gas.Total[c];
                    // vacuum or trace gas (thinner than the vacuum density): a front or a near-vacuum, never a node
                    if (m < rhoVac) { if (m > 0 || HasGasNeighbour(x, y)) { dist = true; why = 2; break; } hasVac = true; continue; }
                    any = true;
                    if (x == 0 || y == 0 || x == W.W - 1 || y == W.H - 1) { dist = true; why = 1; break; } // outflow edge
                    float tc = _bT[c], pc = _bP[c];
                    float u2 = (Gas.Mx[c] * Gas.Mx[c] + Gas.My[c] * Gas.My[c]) / (m * m);
                    float c2 = 1.4f * pc * vol / m; // sound speed squared (gamma ~ 1.4 is enough for a threshold)
                    if (u2 > Cfg.GasLumpMach * Cfg.GasLumpMach * c2) { dist = true; why = 3; break; }
                    if (NearIgnition(c, tc)) { dist = true; why = 6; nearIgn = true; break; }
                    for (int d = 0; d < 8 && !dist; d += 2)
                    {
                        int j = W.Idx(x + World.DX[d], y + World.DY[d]);
                        if (!GasOpen(j)) continue;
                        float mj = Gas.Total[j];
                        if (mj <= 0) { if (m > rhoVac) { dist = true; why = 4; } continue; } // a front at vacuum
                        if (Math.Abs(_bP[j] - pc) > Cfg.GasLumpPressureTol * pc) { dist = true; why = 5; }
                        else if (tc - _bT[j] > Cfg.GasLumpTempTol * tc) { dist = true; why = 6; } // a hot spot (a cold one may mix)
                        else
                            for (int s = 0; s < ns; s++)
                                if (Math.Abs(Gas.Rho[s][j] / mj - Gas.Rho[s][c] / m) > Cfg.GasLumpMixTol) { dist = true; why = 7; break; }
                    }
                }
            // Flow, pressure, temperature or mixing alone (a wake, sound, a cooling plume) is resolved only briefly:
            // after GasResolveHoldS it is folded into its node, unless it is next to an opening (the breach patch,
            // which sets the vent rate) or near ignition.
            if (dist && (why == 3 || why == 5 || why == 7 || (why == 6 && !nearIgn))) dist = SoftDisturbed(t);
            _tileDisturbed[t] = dist;
            if (dist) { GasDisturbReasons[why]++; TileWhy(t, why); }
            // A node tile holds node cells only: an open cell with (almost) no gas in it would sit in a tile that is
            // never stepped, so it is resolved (asleep until gas reaches it).
            if (!any || hasVac) _tileCore[t] = false;
            else if (!dist) _tileCore[t] = true; // candidate
        }
        // Moving slow-layer bodies (drag, wakes).
        foreach (var b in Bodies)
        {
            if (b.EventId != 0 || b.Sleeping || b.MaxPointSpeed < Cfg.GasLumpBodySpeedMs) continue;
            W.CellAt(b.X - b.Radius, b.Y + b.Radius, out int ax, out int ay);
            W.CellAt(b.X + b.Radius, b.Y - b.Radius, out int bx, out int by);
            ax = Math.Max(0, ax); ay = Math.Max(0, ay); bx = Math.Min(W.W - 1, bx); by = Math.Min(W.H - 1, by);
            for (int ty = ay / W.TileSize; ty <= by / W.TileSize; ty++)
                for (int tx = ax / W.TileSize; tx <= bx / W.TileSize; tx++)
                {
                    int t = ty * W.TilesX + tx;
                    if (!_tileDisturbed[t]) { _tileDisturbed[t] = true; GasDisturbReasons[8]++; TileWhy(t, 8); }
                }
        }
        // (2) Nodes, then the node-wide check: a cell far from its node's mixed state is disturbed too; repeat.
        for (int pass = 0; pass < 3; pass++)
        {
            MarkBand();
            FormNodes();
            bool again = false;
            for (int k = 0; k < _gasNodes.Count; k++)
            {
                var nd = _gasNodes[k];
                // Orifice or open side? Choked outflow through an opening of length L drains a volume of width W with
                // an interior flow of about 0.58 c L / W. A still node needs that below gasLumpMach c: openings (gas
                // next to vacuum, or the grid edge) within two tiles of the node longer than gasLumpMach / 0.58 of its
                // width mean the volume is emptying as a whole, not leaking through a hole: it is resolved.
                if (OpeningTooWide(nd))
                {
                    foreach (int c in nd.Cells) { int t = W.TileOfIndex(c); if (!_tileDisturbed[t] && OpenDisturbed(t)) { _tileDisturbed[t] = true; again = true; GasDisturbReasons[13]++; TileWhy(t, 14); } }
                    continue;
                }
                float mTot = 0; foreach (float v in nd.U) mTot += v;
                if (mTot <= 0) continue;
                // the node's mixed state, evaluated on its first cell's arithmetic (uniform cell values)
                var (pMix, tMix) = MixedState(nd);
                foreach (int c in nd.Cells)
                {
                    float m = Gas.Total[c];
                    bool off = m <= 0; int sub = 9;
                    if (!off)
                    {
                        if (Math.Abs(_bP[c] - pMix) > Cfg.GasLumpNodePressureTol * pMix) { off = true; sub = 10; }
                        else if (_bT[c] - tMix > Cfg.GasLumpTempTol * tMix) { off = true; sub = 11; }
                        else
                            for (int s = 0; s < ns; s++)
                                if (Math.Abs(Gas.Rho[s][c] / m - nd.U[s] / mTot) > Cfg.GasLumpMixTol) { off = true; sub = 12; break; }
                    }
                    if (off) { int t = W.TileOfIndex(c); if (!_tileDisturbed[t] && SoftDisturbed(t)) { _tileDisturbed[t] = true; again = true; GasDisturbReasons[9]++; GasDisturbReasons[sub]++; TileWhy(t, sub); } }
                }
            }
            if (!again) break;
            if (pass == 2) { MarkBand(); FormNodes(); }
        }
        // (3) Commit: write the mixed state, book removed momentum, put node tiles to sleep and wake disturbed ones.
        foreach (var nd in _gasNodes)
        {
            var (_, tMix0) = MixedState(nd);
            float tRef = tMix0, mTot0 = 0;
            foreach (float v in nd.U) mTot0 += v;
            foreach (int c in nd.Cells)
            {
                if (Gas.Total[c] > 0) tRef = Math.Max(tRef, _bT[c]);
                int cx = c % W.W, cy = c / W.W;
                for (int d = 0; d < 8; d += 2)
                {
                    int nx = cx + World.DX[d], ny = cy + World.DY[d];
                    if (!W.InGrid(nx, ny)) continue;
                    int j = W.Idx(nx, ny);
                    if (_gNode[j] < 0 && Gas.Total[j] > 0 && GasOpen(j)) tRef = Math.Max(tRef, _bT[j]);
                }
            }
            nd.TRef = tRef; nd.Rho0 = mTot0 / W.CellVolume;
            foreach (int c in nd.Cells)
            {
                if (Gas.Mx[c] != 0 || Gas.My[c] != 0)
                {
                    var (wx, wy) = W.Centre(c % W.W, c / W.W);
                    AnchorPx += Gas.Mx[c]; AnchorPy += Gas.My[c]; AnchorL += wx * Gas.My[c] - wy * Gas.Mx[c];
                }
                WriteNodeState(nd, c);
            }
            GasNodeCells += nd.Cells.Count;
        }
        GasNodeCount = _gasNodes.Count;
        if (_tileMapClass.Length != nt) _tileMapClass = new byte[nt];
        for (int t = 0; t < nt; t++) _tileMapClass[t] = (byte)(_tileCore[t] ? 1 : TileHasGas(t) ? 2 : 0);
        GasResolvedTiles = 0;
        for (int t = 0; t < nt; t++)
        {
            if (_tileCore[t]) { _gasActive[t] = false; _gasQuiet[t] = 0; continue; }
            // Disturbed tiles, and any tile outside the nodes whose gas moves (the balance a sleeping cell gets at a face
            // with an active one is exact only for gas at rest), are stepped.
            if (!_gasActive[t] && (_tileDisturbed[t] ? TileHasGas(t) : TileHasMovingGas(t))) { _gasActive[t] = true; _gasQuiet[t] = 0; }
            if (_gasActive[t]) GasResolvedTiles++;
        }
    }

    /// <summary>Both reactants of a reaction are in the cell and it is near (0.8 of) the ignition temperature.</summary>
    private bool NearIgnition(int c, float t)
    {
        foreach (var r in _reactions)
        {
            if (t < 0.8f * r.IgnitionK) continue;
            int sf = Gas.SpeciesIndex[r.Fuel], so = Gas.SpeciesIndex[r.Oxidiser];
            if (sf >= 0 && so >= 0 && Gas.Rho[sf][c] > 0 && Gas.Rho[so][c] > 0) return true;
        }
        return false;
    }

    private bool HasGasNeighbour(int x, int y)
    {
        for (int d = 0; d < 8; d += 2)
        {
            int nx = x + World.DX[d], ny = y + World.DY[d];
            if (W.InGrid(nx, ny) && Gas.Total[W.Idx(nx, ny)] > 0) return true;
        }
        return false;
    }

    private bool TileHasMovingGas(int t)
    {
        var (x0, y0, x1, y1) = TileRect(t);
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++) { int c = y * W.W + x; if (Gas.Total[c] > 0 && (Gas.Mx[c] != 0 || Gas.My[c] != 0)) return true; }
        return false;
    }

    private bool TileHasGas(int t)
    {
        var (x0, y0, x1, y1) = TileRect(t);
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++) if (Gas.Total[y * W.W + x] > 0) return true;
        return false;
    }

    /// <summary>Band: disturbed tiles widened by GasLumpBandTiles; candidates in the band are not node tiles.</summary>
    private void MarkBand()
    {
        int nt = W.TilesX * W.TilesY, r = Cfg.GasLumpBandTiles;
        Array.Clear(_tileBand);
        for (int t = 0; t < nt; t++)
        {
            if (!_tileDisturbed[t]) continue;
            int tx = t % W.TilesX, ty = t / W.TilesX;
            for (int dy = -r; dy <= r; dy++)
                for (int dx = -r; dx <= r; dx++)
                {
                    int ax = tx + dx, ay = ty + dy;
                    if (ax >= 0 && ay >= 0 && ax < W.TilesX && ay < W.TilesY) _tileBand[ay * W.TilesX + ax] = true;
                }
        }
        for (int t = 0; t < nt; t++) if (_tileBand[t]) _tileCore[t] = false;
    }

    /// <summary>Connected open cells of node tiles, one node each, with their totals and uniform state.</summary>
    private void FormNodes()
    {
        int ns = Gas.Species.Count;
        foreach (var nd in _gasNodes) foreach (int c in nd.Cells) _gNode[c] = -1;
        _gasNodes.Clear();
        int nt = W.TilesX * W.TilesY;
        float rhoVac = Cfg.GasMinDensity * W.CellVolume; // nodes hold gas only (vacuum cells beside a wall stay out)
        for (int t = 0; t < nt; t++)
        {
            if (!_tileCore[t]) continue;
            var (x0, y0, x1, y1) = TileRect(t);
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int s0 = y * W.W + x;
                    if (_gNode[s0] >= 0 || Gas.Total[s0] < rhoVac || !GasOpen(s0)) continue;
                    var nd = new GasNode { M = new double[ns], U = new float[ns] };
                    int id = _gasNodes.Count;
                    _gasNodes.Add(nd);
                    int sp = 0;
                    _ffStack[sp++] = s0; _gNode[s0] = id;
                    while (sp > 0)
                    {
                        int c = _ffStack[--sp];
                        nd.Cells.Add(c);
                        int cx = c % W.W, cy = c / W.W;
                        for (int d = 0; d < 8; d += 2)
                        {
                            int nx = cx + World.DX[d], ny = cy + World.DY[d];
                            if (!W.InGrid(nx, ny)) continue;
                            int j = W.Idx(nx, ny);
                            if (_gNode[j] >= 0 || !_tileCore[W.TileOfIndex(j)] || Gas.Total[j] < rhoVac || !GasOpen(j)) continue;
                            _gNode[j] = id; _ffStack[sp++] = j;
                        }
                    }
                    foreach (int c in nd.Cells)
                    {
                        for (int s = 0; s < ns; s++) nd.M[s] += Gas.Rho[s][c];
                        nd.E += Gas.En[c];
                    }
                    foreach (double ms in nd.M) nd.Mass0 += ms;
                    UpdateNodeUniform(nd);
                }
        }
    }

    private void UpdateNodeUniform(GasNode nd)
    {
        double inv = 1.0 / nd.Cells.Count;
        for (int s = 0; s < nd.M.Length; s++) nd.U[s] = (float)(nd.M[s] * inv);
        nd.UE = (float)(nd.E * inv);
    }

    private void WriteNodeState(GasNode nd, int c)
    {
        float tot = 0;
        for (int s = 0; s < nd.U.Length; s++) { Gas.Rho[s][c] = nd.U[s]; tot += nd.U[s]; }
        Gas.Total[c] = tot; Gas.En[c] = nd.UE; Gas.Mx[c] = 0; Gas.My[c] = 0;
    }

    /// <summary>Pressure and temperature of a node's mixed state (at rest).</summary>
    private (float p, float t) MixedState(GasNode nd)
    {
        float h0 = 0, cv = 0, mr = 0;
        for (int s = 0; s < nd.U.Length; s++)
        {
            float ms = nd.U[s];
            if (ms <= 0) continue;
            var md = Mats[Gas.Species[s]];
            h0 += ms * md.GasH0; cv += ms * md.CvGas; mr += ms * md.GasR;
        }
        if (cv <= 0) return (0, 0);
        float t = Math.Max((nd.UE - h0) / cv, 1.0f);
        return (mr * t / W.CellVolume, t);
    }

    /// <summary>After a gas sub-step: what flowed into or out of node cells (across faces with resolved cells) goes to the
    /// node's totals (the cells get the node's new state at the start of the next sub-step or at the end).</summary>
    private void AbsorbNodeFluxes()
    {
        int ns = Gas.Species.Count;
        foreach (int t in _primTiles)
        {
            if (!_tileCore[t]) continue;
            var (x0, y0, x1, y1) = TileRect(t);
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int c = y * W.W + x;
                    int k = _gNode[c];
                    if (k < 0 || _anyStamp[c] != _anyGen) continue;
                    var nd = _gasNodes[k];
                    // the change this sub-step (the cell held its node's state at the start)
                    for (int s = 0; s < ns; s++) nd.M[s] += Gas.Rho[s][c] - nd.U[s];
                    nd.E += Gas.En[c] - nd.UE;
                    if (Gas.Mx[c] != 0 || Gas.My[c] != 0)
                    {
                        var (wx, wy) = W.Centre(x, y);
                        AnchorPx += Gas.Mx[c]; AnchorPy += Gas.My[c]; AnchorL += wx * Gas.My[c] - wy * Gas.Mx[c];
                    }
                    nd.Dirty = true;
                }
        }
        foreach (var nd in _gasNodes)
            if (nd.Dirty)
            {
                for (int s = 0; s < ns; s++) if (nd.M[s] < 0) { GasNodeClipped -= nd.M[s]; nd.M[s] = 0; } // rounding only
                UpdateNodeUniform(nd); nd.Dirty = false; nd.Stale = true;
                ClampNode(nd);
            }
    }

    /// <summary>The bound FrontClamp puts on resolved cells, for a node: as it empties (expands) it may not get hotter than
    /// the hottest gas in and next to it at build; compressed, no hotter than that raised isentropically. The excess
    /// (first-order numerical heating at the faces it drains through) is booked as lost energy.</summary>
    private void ClampNode(GasNode nd)
    {
        float h0 = 0, cv = 0, mr = 0, m = 0;
        for (int s = 0; s < nd.U.Length; s++)
        {
            float ms = nd.U[s];
            if (ms <= 0) continue;
            var md = Mats[Gas.Species[s]];
            h0 += ms * md.GasH0; cv += ms * md.CvGas; mr += ms * md.GasR; m += ms;
        }
        if (cv <= 0 || nd.TRef <= 0 || nd.Rho0 <= 0) return;
        float t = (nd.UE - h0) / cv;
        float f = m / W.CellVolume / nd.Rho0;
        float cap = f > 1 ? nd.TRef * MathF.Pow(f, mr / cv) : nd.TRef; // gamma - 1 = R / cv
        if (t <= cap) return;
        float excess = (t - cap) * cv * nd.Cells.Count;
        nd.E -= excess; nd.UE = (float)(nd.E / nd.Cells.Count);
        LostEnergy += excess;
    }

    /// <summary>Start of a gas sub-step: node cells that resolved faces can read get their node's current state.</summary>
    private void RefreshNodeCells()
    {
        if (_gasNodes.Count == 0) return;
        foreach (int t in _primTiles)
        {
            if (!_tileCore[t]) continue;
            var (x0, y0, x1, y1) = TileRect(t);
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int c = y * W.W + x;
                    int k = _gNode[c];
                    if (k >= 0 && _gasNodes[k].Stale) WriteNodeState(_gasNodes[k], c);
                }
        }
    }

    /// <summary>End of the gas step: every node cell gets its node's final state; the nodes are dissolved.</summary>
    private void FinishGasNodes(double t0, double t1)
    {
        int nt = W.TilesX * W.TilesY;
        foreach (var nd in _gasNodes)
        {
            if (nd.Stale) foreach (int c in nd.Cells) WriteNodeState(nd, c);
            foreach (int c in nd.Cells) _gNode[c] = -1;
            // A node is a still, well-mixed volume. If it drained (or filled) so fast that the gas inside must have been
            // flowing faster than gasLumpMach of its sound speed (a bay open over its whole roof, not a room with a
            // small leak), it was not still: its tiles are resolved for the next gasLumpHoldS.
            double md = 0;
            foreach (double ms in nd.M) md += ms;
            float m = (float)md;
            if (t1 <= t0 || nd.Cells.Count == 0 || m <= 0) continue;
            float rho = m / (nd.Cells.Count * W.CellVolume);
            float width = MathF.Sqrt(nd.Cells.Count) * W.Cell;
            float v = (float)(Math.Abs(nd.Mass0 - md) / (t1 - t0)) / (rho * width * Depth);
            float p = GasPressure(nd.Cells[0]);
            float c2 = 1.4f * p / rho;
            if (v * v <= Cfg.GasOpenSideMach * Cfg.GasOpenSideMach * c2) continue;
            if (LogCaps && CapLog.Count < 300) CapLog.Add($"t={GasClock:E4} node drained too fast: {nd.Cells.Count} cells, mass {nd.Mass0:E3} -> {m:E3} kg in {t1 - t0:E2} s, interior speed {v:F1} m/s vs c {Math.Sqrt(c2):F0}");
            if (_tileResolveUntil.Length != nt) _tileResolveUntil = new double[nt];
            foreach (int c in nd.Cells) { int t = W.TileOfIndex(c); if (OpenDisturbed(t)) _tileResolveUntil[t] = Math.Max(_tileResolveUntil[t], t1 + Cfg.GasLumpHoldS); }
            GasNodesDissolved++;
        }
        _gasNodes.Clear();
        if (_tileCore.Length > 0) Array.Clear(_tileCore);
    }
}

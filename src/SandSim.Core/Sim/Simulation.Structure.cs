using System;
using System.Collections.Generic;
using SandSim.Core.Harness;

namespace SandSim.Core.Sim;

/// <summary>
/// Delayed failure (brief E3): static structure that an event weakened (damaged cells, or cells next to matter that has
/// gone since load) is checked under gravity. Removing the weak cells splits off "hanging" parts; each hangs on the
/// bonds across its neck. Load = weight of the part plus any bodies resting on it; capacity = the neck bonds at the
/// material's tensile strength (reduced by damage and temperature), as a bending couple about the neck centroid and
/// as shear. Above capacity the part breaks off as a body and a new event is raised; between 70% and 100% the neck
/// creeps (its damage grows at a rate proportional to the overload), so a weakened, loaded part fails later.
/// </summary>
public sealed partial class Simulation
{
    private bool[] _loadSolid = Array.Empty<bool>();
    private double _structClock;
    private long _structVersion = -1;
    private bool _structCreeping;
    /// <summary>Interval of the structural check (sim seconds).</summary>
    public float StructureCheckIntervalS = 0.02f;
    public const float CreepStartRatio = 0.7f, CreepRatePerS = 1.0f, WeakDamage = 0.01f;

    /// <summary>Remember which cells held condensed matter at load (removed matter marks its neighbours as weak).</summary>
    private void InitStructure()
    {
        _loadSolid = new bool[W.N];
        for (int i = 0; i < W.N; i++) _loadSolid[i] = W.Kind[i] == CellKind.Solid;
        _structClock = 0; _structVersion = -1; _structCreeping = false;
    }

    private bool IsWeak(int i)
    {
        if (W.Damage[i] > WeakDamage) return true;
        int x = i % W.W, y = i / W.W;
        for (int d = 0; d < 8; d++)
        {
            int nx = x + World.DX[d], ny = y + World.DY[d];
            if (!W.InGrid(nx, ny)) continue;
            int j = W.Idx(nx, ny);
            if (_loadSolid.Length == W.N && _loadSolid[j] && W.Kind[j] == CellKind.Empty) return true;
        }
        return false;
    }

    private bool StaticStructure(int i) =>
        W.Kind[i] == CellKind.Solid && (W.Flags[i] & CellFlags.Anchored) != 0 && W.BodyAt[i] == 0 && W.TileOwner[W.TileOfIndex(i)] == 0;

    private void CheckStructure(double tEnd)
    {
        if (!HasGravity || _loadSolid.Length != W.N) return;
        float dt = (float)(tEnd - _structClock);
        bool due = _structVersion != _topologyVersion || (_structCreeping && dt >= StructureCheckIntervalS) || dt >= 10 * StructureCheckIntervalS;
        if (!due) return;
        _structVersion = _topologyVersion;
        dt = Math.Min(dt, 1.0f);
        _structClock = tEnd;
        _structCreeping = false;

        var weak = new bool[W.N];
        bool any = false;
        for (int i = 0; i < W.N; i++) if (StaticStructure(i) && IsWeak(i)) { weak[i] = true; any = true; }
        if (!any) return;

        // Components of the non-weak static structure (through bonds).
        var comp = new int[W.N];
        Array.Fill(comp, -1);
        var mass = new List<float>();
        var stack = new Stack<int>();
        for (int i = 0; i < W.N; i++)
        {
            if (comp[i] >= 0 || weak[i] || !StaticStructure(i)) continue;
            int id = mass.Count; float m = 0;
            comp[i] = id; stack.Push(i);
            while (stack.Count > 0)
            {
                int c = stack.Pop(); m += W.Mass[c];
                int x = c % W.W, y = c / W.W;
                for (int d = 0; d < 8; d++)
                {
                    if ((W.Bonds[c] & (1 << d)) == 0) continue;
                    int nx = x + World.DX[d], ny = y + World.DY[d];
                    if (!W.InGrid(nx, ny)) continue;
                    int j = W.Idx(nx, ny);
                    if (comp[j] >= 0 || weak[j] || !StaticStructure(j)) continue;
                    comp[j] = id; stack.Push(j);
                }
            }
            mass.Add(m);
        }
        if (mass.Count < 2) return;
        // Group components that are joined through weak cells (one structure); the heaviest of a group is its base.
        var parent = new int[mass.Count];
        for (int k = 0; k < parent.Length; k++) parent[k] = k;
        int F(int a) { while (parent[a] != a) a = parent[a] = parent[parent[a]]; return a; }
        // Each bond-connected region of weak cells joins every component it touches into one structure.
        var weakAdj = new Dictionary<int, HashSet<int>>();
        var region = new bool[W.N];
        for (int i = 0; i < W.N; i++)
        {
            if (!weak[i] || region[i]) continue;
            var touched = new HashSet<int>();
            region[i] = true; stack.Push(i);
            while (stack.Count > 0)
            {
                int c = stack.Pop();
                int x = c % W.W, y = c / W.W;
                for (int d = 0; d < 8; d++)
                {
                    if ((W.Bonds[c] & (1 << d)) == 0) continue;
                    int nx = x + World.DX[d], ny = y + World.DY[d];
                    if (!W.InGrid(nx, ny)) continue;
                    int j2 = W.Idx(nx, ny);
                    if (comp[j2] >= 0) touched.Add(comp[j2]);
                    else if (weak[j2] && !region[j2]) { region[j2] = true; stack.Push(j2); }
                }
            }
            int first = -1;
            foreach (int k in touched) { if (first < 0) first = k; else { int a = F(first), b = F(k); if (a != b) parent[a] = b; } }
        }
        var baseOf = new Dictionary<int, int>();
        for (int k = 0; k < mass.Count; k++)
        {
            int r = F(k);
            if (!baseOf.TryGetValue(r, out int b) || mass[k] > mass[b]) baseOf[r] = k;
        }
        for (int k = 0; k < mass.Count; k++)
        {
            int r = F(k);
            if (baseOf[r] == k) continue;
            EvaluateHangingPart(k, comp, weak, weakAdj, dt);
        }
    }

    /// <summary>Part k hangs on the bonds from its cells to weak neck cells. Check them; break or creep.</summary>
    private void EvaluateHangingPart(int k, int[] comp, bool[] weak, Dictionary<int, HashSet<int>> weakAdj, float dt)
    {
        var cells = new List<int>();
        float m = 0, mx = 0, my = 0;
        for (int i = 0; i < W.N; i++)
        {
            if (comp[i] != k) continue;
            cells.Add(i);
            var (cx, cy) = W.Centre(i % W.W, i / W.W);
            m += W.Mass[i]; mx += W.Mass[i] * cx; my += W.Mass[i] * cy;
        }
        if (m <= 0) return;
        // Bodies resting on the part add their weight.
        var resting = new HashSet<int>();
        foreach (int c in cells)
        {
            int x = c % W.W, y = c / W.W;
            for (int d = 0; d < 8; d++)
            {
                int nx = x + World.DX[d], ny = y + World.DY[d];
                if (!W.InGrid(nx, ny)) continue;
                int bid = W.BodyAt[W.Idx(nx, ny)];
                if (bid != 0) resting.Add(bid);
            }
        }
        foreach (int bid in resting)
        {
            var b = FindBody(bid);
            if (b == null || b.EventId != 0 || !(b.Sleeping || b.InContact)) continue;
            m += b.Mass; mx += b.Mass * b.X; my += b.Mass * b.Y;
        }
        float comX = mx / m, comY = my / m;
        var (gx, gy) = GravityAt(comX, comY);
        float g = MathF.Sqrt(gx * gx + gy * gy);
        if (g <= 0) return;
        float ux = gx / g, uy = gy / g;           // gravity direction
        // Neck: the minimum cut, by bond strength, through the weak cells between this part and the rest of its
        // structure (max-flow / min-cut on the bond graph of the weak cells).
        var neck = MinCutNeck(k, comp, weak);
        if (neck.Count == 0) return;
        float sumT = 0, nxc = 0, nyc = 0;
        foreach (var n in neck) { sumT += n.T; nxc += n.X; nyc += n.Y; }
        nxc /= neck.Count; nyc /= neck.Count;
        // Load: weight W and its moment about the neck centroid (lever perpendicular to gravity).
        float weight = m * g;
        float lever = Math.Abs((comX - nxc) * -uy + (comY - nyc) * ux);
        float moment = weight * lever;
        // Capacity: bonds as a plastic hinge (each at its tensile force, lever along gravity from the centroid, at
        // least half a cell: a cell has thickness) and in shear.
        float mCap = 0;
        foreach (var n in neck) mCap += n.T * Math.Max(Math.Abs((n.X - nxc) * ux + (n.Y - nyc) * uy), 0.5f * W.Cell);
        float vCap = 0.6f * sumT;
        float ratio = Math.Max(moment / Math.Max(mCap, 1e-30f), weight / Math.Max(vCap, 1e-30f));
        LastStructureRatio = Math.Max(LastStructureRatio, ratio);
        if (ratio > 1)
        {
            cells.AddRange(_cutSide);
            FailHangingPart(cells, neck);
            return;
        }
        if (ratio > CreepStartRatio)
        {
            // Creep: the neck's damage grows while it is overloaded beyond 70% (time to failure ~ seconds).
            _structCreeping = true;
            float rate = CreepRatePerS * (ratio - CreepStartRatio) / (1 - CreepStartRatio);
            var seen = new HashSet<int>();
            foreach (var n in neck) if (seen.Add(n.B)) W.Damage[n.B] = (float)Math.Min(0.99f, W.Damage[n.B] + rate * dt * (1 - W.Damage[n.B]) + 1e-4f);
        }
    }

    private float BondStrength(int a, int b, int d)
    {
        var md = Mats[W.Mat[b]];
        float tK = md.TemperatureFromE(W.Energy[b] / Math.Max(W.Mass[b], 1e-30f));
        float area = W.Cell * Depth * (d % 2 == 1 ? 0.5f : 1.0f); // diagonal bonds carry half
        float t = md.TensilePa * area * md.StrengthScale(tK) * Math.Min(W.BondScale[a], W.BondScale[b]) * (1 - W.Damage[a]) * (1 - W.Damage[b]);
        return Math.Max(0, t);
    }

    private readonly List<int> _cutSide = new(); // weak cells on the part's side of the last cut

    private List<(int A, int B, float X, float Y, float T)> MinCutNeck(int k, int[] comp, bool[] weak)
    {
        // Nodes: 0 = the part (source), 1 = the rest (sink), 2.. = weak cells reachable from the part.
        var node = new Dictionary<int, int>();
        var cellOf = new List<int> { -1, -1 };
        var queue = new Queue<int>();
        int Node(int c) { if (!node.TryGetValue(c, out int n)) { n = cellOf.Count; node[c] = n; cellOf.Add(c); queue.Enqueue(c); } return n; }
        var eu = new List<int>(); var ev = new List<int>(); var cap = new List<float>(); var info = new List<(int A, int B, float X, float Y, float T)>();
        void Edge(int u, int v, float c, (int, int, float, float, float) inf) { eu.Add(u); ev.Add(v); cap.Add(c); info.Add(inf); }
        for (int c = 0; c < W.N; c++)
        {
            if (comp[c] != k) continue;
            int x = c % W.W, y = c / W.W;
            for (int d = 0; d < 8; d++)
            {
                if ((W.Bonds[c] & (1 << d)) == 0) continue;
                int nx = x + World.DX[d], ny = y + World.DY[d];
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (!weak[j]) continue;
                var (ax, ay) = W.Centre(x, y); var (bx, by) = W.Centre(nx, ny);
                float t = BondStrength(c, j, d);
                Edge(0, Node(j), t, (c, j, 0.5f * (ax + bx), 0.5f * (ay + by), t));
            }
        }
        var done = new HashSet<int>();
        while (queue.Count > 0 && node.Count < 4000)
        {
            int c = queue.Dequeue();
            if (!done.Add(c)) continue;
            int x = c % W.W, y = c / W.W;
            for (int d = 0; d < 8; d++)
            {
                if ((W.Bonds[c] & (1 << d)) == 0) continue;
                int nx = x + World.DX[d], ny = y + World.DY[d];
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                var (ax, ay) = W.Centre(x, y); var (bx, by) = W.Centre(nx, ny);
                float t = BondStrength(c, j, d);
                var inf = (c, j, 0.5f * (ax + bx), 0.5f * (ay + by), t);
                if (weak[j] && StaticStructure(j)) { if (!done.Contains(j)) Edge(node[c], Node(j), t, inf); }
                else if (comp[j] >= 0 && comp[j] != k) Edge(node[c], 1, t, inf);
            }
        }
        int n = cellOf.Count, m = eu.Count;
        // Undirected edges: residual capacity both ways.
        var adj = new List<int>[n];
        for (int a = 0; a < n; a++) adj[a] = new List<int>();
        var flow = new float[m];
        for (int e = 0; e < m; e++) { adj[eu[e]].Add(e); adj[ev[e]].Add(e); }
        float Residual(int e, int from) => from == eu[e] ? cap[e] - flow[e] : cap[e] + flow[e];
        // Float trial: a saturated edge keeps a rounding residue ~1e-7 of its capacity (was an absolute 1e-9).
        bool Saturated(int e, int from) => Residual(e, from) <= 1e-5f * cap[e] + 1e-9f;
        var prev = new int[n];
        for (int iter = 0; iter < 10000; iter++)
        {
            Array.Fill(prev, -1); prev[0] = -2;
            var q = new Queue<int>(); q.Enqueue(0);
            while (q.Count > 0 && prev[1] == -1)
            {
                int u = q.Dequeue();
                foreach (int e in adj[u])
                {
                    int v = eu[e] == u ? ev[e] : eu[e];
                    if (prev[v] != -1 || Saturated(e, u)) continue;
                    prev[v] = e; q.Enqueue(v);
                }
            }
            if (prev[1] == -1) break;
            float aug = float.PositiveInfinity;
            for (int v = 1; v != 0;) { int e = prev[v]; int u = eu[e] == v ? ev[e] : eu[e]; aug = Math.Min(aug, Residual(e, u)); v = u; }
            for (int v = 1; v != 0;) { int e = prev[v]; int u = eu[e] == v ? ev[e] : eu[e]; flow[e] += u == eu[e] ? aug : -aug; v = u; }
        }
        // Cut: edges from the residual-reachable side to the rest.
        var reach = new bool[n];
        {
            var q = new Queue<int>(); q.Enqueue(0); reach[0] = true;
            while (q.Count > 0)
            {
                int u = q.Dequeue();
                foreach (int e in adj[u])
                {
                    int v = eu[e] == u ? ev[e] : eu[e];
                    if (reach[v] || Saturated(e, u)) continue;
                    reach[v] = true; q.Enqueue(v);
                }
            }
        }
        var cut = new List<(int A, int B, float X, float Y, float T)>();
        if (reach[1]) return cut; // not separable (should not happen)
        for (int e = 0; e < m; e++) if (reach[eu[e]] != reach[ev[e]]) cut.Add(info[e]);
        _cutSide.Clear();
        for (int a = 2; a < n; a++) if (reach[a]) _cutSide.Add(cellOf[a]);
        return cut;
    }

    /// <summary>Largest load / capacity ratio seen by the structural check (for tests and reports).</summary>
    public float LastStructureRatio;
    public int StructuralFailures;

    private void FailHangingPart(List<int> cells, List<(int A, int B, float X, float Y, float T)> neck)
    {
        foreach (var n in neck)
        {
            int x = n.A % W.W, y = n.A / W.W, bx = n.B % W.W, by = n.B / W.W;
            for (int d = 0; d < 8; d++)
                if (x + World.DX[d] == bx && y + World.DY[d] == by) { W.SetBond(n.A, d, false); BondsBroken++; break; }
        }
        foreach (int c in cells) W.Flags[c] &= ~CellFlags.Anchored;
        var body = FreeStaticClusterToBody(cells[0]);
        _topologyVersion++; Version++;
        if (body == null) return;
        StructuralFailures++;
        var spec = new ProjectileSpec { Name = $"structural failure (body {body.Id})", Material = Mats[body.DominantMaterial()].Name, SpeedMs = 0 };
        var ev = NewEvent(spec);
        ev.Internal = true;
        ev.Rung = 0; ev.FinestRung = 0; ev.ProjWidth = MathF.Sqrt(body.Count) * body.CellSize;
        ev.Background = CaptureBackground();
        MarkContact(ev);
        ev.State = EventState.Running;
        body.EventId = ev.Id; body.Clock = Time; body.Sleeping = false;
        ev.Owned.Add(body);
        RecordFrame(ev, Time);
        TrimBackgrounds();
    }
}

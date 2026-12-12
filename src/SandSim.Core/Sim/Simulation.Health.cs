using System;
using System.Collections.Generic;
using SandSim.Core.Harness;
using SandSim.Core.Native;

namespace SandSim.Core.Sim;

/// <summary>
/// Per-component damage report (brief 2.8). health = massFrac^a * bondFrac^b * contentsFrac^c * (1 - wH heat) * (1 - wD damage),
/// clamped to [0, 1] and kept as a running minimum. Weights in Data/health.json. See NOTES.md.
/// </summary>
public sealed partial class Simulation
{
    internal sealed class CompAgg
    {
        public float[] Mass, HalfBonds, Contents, MaxT, SumMT, SolidM, HeatM, DmgM;
        public int[] Cells, BaseCells, Exposed;
        public float[] CellsF;
        public CompAgg(int n)
        {
            Mass = new float[n]; HalfBonds = new float[n]; Contents = new float[n]; MaxT = new float[n]; SumMT = new float[n];
            SolidM = new float[n]; HeatM = new float[n]; DmgM = new float[n];
            Cells = new int[n]; BaseCells = new int[n]; Exposed = new int[n]; CellsF = new float[n];
        }

        public void Add(CompAgg o)
        {
            for (int c = 0; c < Mass.Length; c++)
            {
                Mass[c] += o.Mass[c]; HalfBonds[c] += o.HalfBonds[c]; Contents[c] += o.Contents[c]; MaxT[c] = Math.Max(MaxT[c], o.MaxT[c]);
                SumMT[c] += o.SumMT[c]; SolidM[c] += o.SolidM[c]; HeatM[c] += o.HeatM[c]; DmgM[c] += o.DmgM[c];
                Cells[c] += o.Cells[c]; BaseCells[c] += o.BaseCells[c]; Exposed[c] += o.Exposed[c]; CellsF[c] += o.CellsF[c];
            }
        }
    }

    private const int HealthChunks = 16;

    internal float[] CompBaseHeat = Array.Empty<float>();

    /// <summary>Heat damage of one solid piece: 0 below the material's softening start, 1 at melting.</summary>
    private float HeatFraction(int mat, float peakT)
    {
        var md = Mats[mat];
        float t0 = md.SoftenStartK, t1 = md.MeltK;
        if (!(t1 > t0)) return peakT >= t1 ? 1 : 0;
        return Math.Clamp((peakT - t0) / (t1 - t0), 0, 1);
    }

    internal CompAgg AggregateComponents()
    {
        int nc = Math.Max(CompInitMass.Length, (Spec?.Components.Count ?? 0) + 1);
        nc = Math.Max(nc, MaxCompId() + 1);
        var a = new CompAgg(nc);
        float h0 = W.Cell;
        // M6c: the grid pass in 16 fixed chunks (in parallel), added in chunk order: the same result on any thread count.
        var parts = new CompAgg[HealthChunks];
        int nCells = W.N;
        bool useC = Cfg.CHealth && CNative.Available;
        if (useC) EnsureSolveMats();
        void Chunk(int q)
        {
            var pa = new CompAgg(nc);
            int i0 = (int)((long)nCells * q / HealthChunks), i1 = (int)((long)nCells * (q + 1) / HealthChunks);
            if (useC) GridAggC(pa, nc, i0, i1); // C core (Simulation.NativeSolve.cs)
            else GridAgg(pa, nc, i0, i1);
            parts[q] = pa;
        }
        if (Workers > 1) System.Threading.Tasks.Parallel.For(0, HealthChunks, _par, Chunk);
        else for (int q = 0; q < HealthChunks; q++) Chunk(q);
        foreach (var pa in parts) a.Add(pa);
        AggBodiesAndParticles(a, nc, h0);
        return a;
    }

    private void GridAgg(CompAgg a, int nc, int i0, int i1)
    {
        for (int i = i0; i < i1; i++)
        {
            int c = W.Comp[i];
            if (Gas.Total[i] > 0 && Gas.HomeComp[i] > 0 && Gas.HomeComp[i] < nc) a.Contents[Gas.HomeComp[i]] += Gas.Total[i];
            if (c <= 0 || c >= nc) continue;
            float m = W.Mass[i];
            if (m <= 0) continue;
            var md = Mats[W.Mat[i]];
            float t = md.TemperatureFromE(W.Energy[i] / m);
            a.Mass[c] += m; a.SumMT[c] += m * t; a.MaxT[c] = Math.Max(a.MaxT[c], t);
            a.Cells[c]++; a.BaseCells[c]++; a.CellsF[c] += 1;
            a.HalfBonds[c] += System.Numerics.BitOperations.PopCount(W.Bonds[i]);
            a.DmgM[c] += m * W.Damage[i];
            if (W.Kind[i] == CellKind.Liquid) a.Contents[c] += m;
            else if (W.Kind[i] == CellKind.Solid) { a.SolidM[c] += m; a.HeatM[c] += m * HeatFraction(W.Mat[i], Math.Max(W.PeakT[i], t)); }
            // Exposure: a face on vacuum (no matter, no gas, no body).
            int x = i % W.W, y = i / W.W;
            for (int d = 0; d < 8; d += 2)
            {
                int nx = x + World.DX[d], ny = y + World.DY[d];
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (W.Kind[j] == CellKind.Empty && Gas.Total[j] <= 0 && W.BodyAt[j] == 0 && W.TileOwner[W.TileOf(nx, ny)] == 0) { a.Exposed[c]++; break; }
            }
        }
    }

    private void AggBodiesAndParticles(CompAgg a, int nc, float h0)
    {
        foreach (var b in Bodies)
        {
            float f = (b.CellSize / h0) * (b.CellSize / h0);
            for (int k = 0; k < b.Count; k++)
            {
                int c = b.Comp[k];
                if (c <= 0 || c >= nc) continue;
                float m = b.M[k];
                if (m <= 0) continue;
                float t = Mats[b.Mat[k]].TemperatureFromE(b.E[k] / m);
                a.Mass[c] += m; a.SumMT[c] += m * t; a.MaxT[c] = Math.Max(a.MaxT[c], t);
                a.CellsF[c] += f;
                a.HalfBonds[c] += System.Numerics.BitOperations.PopCount(b.Bonds[k]) * f;
                a.DmgM[c] += m * b.Damage[k];
                if (b.CKind[k] == CellKind.Liquid) a.Contents[c] += m;
                else if (b.CKind[k] == CellKind.Solid) { a.SolidM[c] += m; a.HeatM[c] += m * HeatFraction(b.Mat[k], Math.Max(b.PeakT[k], t)); }
            }
        }
        for (int i = 0; i < P.Count; i++)
        {
            if ((P.Flags[i] & PFlags.Dead) != 0) continue;
            int c = P.Comp[i];
            if (c <= 0 || c >= nc) continue;
            float m = P.M[i];
            if (m <= 0) continue;
            float f = (P.S[i] / h0) * (P.S[i] / h0);
            float t = Mats[P.Mat[i]].TemperatureFromE(P.E[i] / m);
            a.Mass[c] += m; a.SumMT[c] += m * t; a.MaxT[c] = Math.Max(a.MaxT[c], t);
            a.CellsF[c] += f;
            a.HalfBonds[c] += P.NBond[i] * f;
            a.DmgM[c] += m * P.Dmg[i];
            if ((P.Flags[i] & PFlags.Liquid) != 0) a.Contents[c] += m;
            else { a.SolidM[c] += m; a.HeatM[c] += m * HeatFraction(P.Mat[i], Math.Max(P.PeakT[i], t)); }
        }
        for (int c = 0; c < nc; c++) a.Cells[c] = Math.Max(a.Cells[c], (int)MathF.Round(a.CellsF[c]));
    }

    private int MaxCompId()
    {
        int m = 0;
        if (Cfg.CHealth && CNative.Available) { unsafe { fixed (short* cp = W.Comp) m = CNative.ss_max_i16(cp, W.N); } }
        else for (int i = 0; i < W.N; i++) if (W.Comp[i] > m) m = W.Comp[i];
        foreach (var b in Bodies) for (int k = 0; k < b.Count; k++) if (b.Comp[k] > m) m = b.Comp[k];
        return m;
    }

    /// <summary>Grow the per-component arrays to hold id c (components created by Paint).</summary>
    internal void EnsureComponent(int c)
    {
        if (c < CompInitMass.Length) return;
        int n = c + 1;
        Array.Resize(ref CompInitMass, n); Array.Resize(ref CompInitBonds, n); Array.Resize(ref CompInitContents, n);
        Array.Resize(ref CompBrokenBondWeight, n); Array.Resize(ref CompPeakT, n); Array.Resize(ref CompHasContents, n);
        Array.Resize(ref CompBaseHeat, n);
        int old = CompHealth.Length;
        Array.Resize(ref CompHealth, n);
        for (int i = old; i < n; i++) CompHealth[i] = 1;
    }

    /// <summary>Components a Paint authored whose baseline is still to be taken (see <see cref="FlushRebaseline"/>).</summary>
    private readonly List<int> _rebasePending = new();

    /// <summary>
    /// Brush speed: a Paint does not recount every component at once (a full-grid pass per mouse-move stroke). It notes
    /// the components it authored, and their baseline is taken here, before anything that reads or changes it: the next
    /// step, a health read, a launch, the component list, or a later Paint that would change a noted component
    /// without authoring it again. So the baseline is the same as taking it right after each Paint.
    /// </summary>
    public void FlushRebaseline() => FlushRebaseline(null);

    internal void FlushRebaseline(CompAgg? agg)
    {
        if (_rebasePending.Count == 0) return;
        var comps = _rebasePending.ToArray();
        _rebasePending.Clear();
        Rebaseline(comps, agg);
    }

    /// <summary>Note components a Paint authored (baseline taken later by <see cref="FlushRebaseline"/>).</summary>
    private void DeferRebaseline(HashSet<int> comps)
    {
        foreach (int c in comps)
            if (c > 0 && !_rebasePending.Contains(c)) _rebasePending.Add(c);
    }

    /// <summary>(Re)take the baseline of the given components from the current state (load, or a Paint that authors them).</summary>
    internal void Rebaseline(IEnumerable<int> comps, CompAgg? agg = null)
    {
        agg ??= AggregateComponents();
        foreach (int c in comps)
        {
            if (c <= 0) continue;
            EnsureComponent(c);
            CompInitMass[c] = c < agg.Mass.Length ? agg.Mass[c] : 0;
            CompInitBonds[c] = c < agg.Mass.Length ? agg.HalfBonds[c] : 0;
            CompInitContents[c] = c < agg.Mass.Length ? agg.Contents[c] : 0;
            CompHasContents[c] = CompInitContents[c] > 0;
            CompPeakT[c] = c < agg.Mass.Length ? agg.MaxT[c] : 0;
            CompBaseHeat[c] = c < agg.Mass.Length && agg.SolidM[c] > 0 ? agg.HeatM[c] / agg.SolidM[c] : 0;
            CompBrokenBondWeight[c] = 0;
            CompHealth[c] = 1;
            int idx = Components.FindIndex(ci => ci.Id == c);
            string tag = idx >= 0 ? Components[idx].Tag : $"painted-{c}";
            var info = new ComponentInfo(c, tag, c < agg.Cells.Length ? agg.Cells[c] : 0, CompInitMass[c], (int)MathF.Round(CompInitBonds[c] / 2));
            if (idx >= 0) Components[idx] = info; else { Components.Add(info); Components.Sort((p, q) => p.Id.CompareTo(q.Id)); }
        }
    }

    /// <summary>Health of every component right now (updates the running minimum).</summary>
    internal void ReadHealth(List<ComponentHealth> dest)
    {
        if (Components.Count == 0) { FlushRebaseline(); if (Components.Count == 0) return; }
        var agg = AggregateComponents();
        FlushRebaseline(agg); // the same state: one grid pass serves both
        var hc = Data.Health;
        foreach (var info in Components)
        {
            int c = info.Id;
            EnsureComponent(c);
            float m = c < agg.Mass.Length ? agg.Mass[c] : 0;
            float m0 = CompInitMass[c];
            float massFrac = m0 > 0 ? m / m0 : 0;
            if (massFrac > 1 - 1e-5f) massFrac = 1; // splitting a cell into particles and back is exact only to rounding (float trial: was 1e-9, below float rounding)
            float b0 = CompInitBonds[c];
            float bondFrac = b0 > 0 ? Math.Clamp(1 - CompBrokenBondWeight[c] / b0, 0, 1) : 1;
            float contents = c < agg.Contents.Length ? agg.Contents[c] : 0;
            float contFrac = CompHasContents[c] && CompInitContents[c] > 0 ? Math.Clamp(contents / CompInitContents[c], 0, 1) : 1;
            if (contFrac > 1 - 1e-5f) contFrac = 1;
            float heat = agg.SolidM[c] > 0 ? agg.HeatM[c] / agg.SolidM[c] : 0;
            float hb = CompBaseHeat.Length > c ? CompBaseHeat[c] : 0;
            float heatFrac = hb < 1 ? Math.Clamp((heat - hb) / (1 - hb), 0, 1) : 0;
            if (heatFrac < 1e-12f) heatFrac = 0;
            float dmg = m > 0 ? Math.Clamp(agg.DmgM[c] / m, 0, 1) : 0;
            if (dmg < 1e-12f) dmg = 0;
            float health = m <= 0 ? 0 :
                MathF.Pow(massFrac, hc.MassExponent) * MathF.Pow(bondFrac, hc.BondExponent) * MathF.Pow(contFrac, hc.ContentsExponent)
                * (1 - hc.HeatWeight * heatFrac) * (1 - hc.DamageWeight * dmg);
            health = Math.Clamp(health, 0, 1);
            if (float.IsNaN(health)) health = 0;
            health = Math.Min(health, CompHealth[c]);
            CompHealth[c] = health;
            float maxT = c < agg.MaxT.Length ? agg.MaxT[c] : 0;
            CompPeakT[c] = Math.Max(CompPeakT[c], maxT);
            int baseCells = c < agg.BaseCells.Length ? agg.BaseCells[c] : 0;
            dest.Add(new ComponentHealth
            {
                ComponentId = c,
                Health = health,
                CellsRemaining = c < agg.Cells.Length ? agg.Cells[c] : 0,
                MassRemainingKg = m,
                BondsIntact = (int)MathF.Round((c < agg.HalfBonds.Length ? agg.HalfBonds[c] : 0) / 2),
                PeakTemperatureK = CompPeakT[c],
                MeanTemperatureK = m > 0 ? agg.SumMT[c] / m : float.NaN,
                MaxTemperatureK = m > 0 ? maxT : float.NaN,
                VacuumExposedFraction = baseCells > 0 ? (float)agg.Exposed[c] / baseCells : 0,
                ContentsRetainedFraction = CompHasContents[c] ? contFrac : float.NaN,
            });
        }
    }
}

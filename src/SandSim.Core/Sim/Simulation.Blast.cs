using System;
using System.Collections.Generic;
using SandSim.Core.Harness;

namespace SandSim.Core.Sim;

/// <summary>
/// Blasts: a heat and gas deposit (detonation products) that the gas solver turns into a pressure wave, and a
/// panel-failure check that lets the pressure break walls (plastic hinges) and push the pieces.
/// </summary>
public sealed partial class Simulation
{
    private bool LaunchBlast(BlastSpec b, out int eventId, out string? error)
    {
        eventId = -1; error = null;
        if (!(b.EnergyJ > 0)) { error = "blast energy must be positive"; return false; }
        if (!(b.RadiusM > 0)) { error = "blast radius must be positive"; return false; }
        if (b.DurationS < 0) { error = "blast duration must not be negative"; return false; }
        int n2 = Mats.IdOf("nitrogen");
        if (n2 <= 0) { error = "no 'nitrogen' material for the detonation products"; return false; }
        // Cells that take the deposit: free gas cells within the radius, else the nearest free gas cells.
        var cells = new List<int>();
        float bR = (float)b.RadiusM, bX = (float)b.CenterXM, bY = (float)b.CenterYM;
        for (float rr = bR; cells.Count == 0 && rr <= bR + 20 * W.Cell; rr += W.Cell)
        {
            int r = (int)MathF.Ceiling(rr / W.Cell) + 1;
            if (!W.CellAt(bX, bY, out int cx, out int cy))
            {
                cx = (int)MathF.Floor((bX - W.OX) / W.Cell);
                cy = W.H - 1 - (int)MathF.Floor((bY - W.OY) / W.Cell);
            }
            for (int y = cy - r; y <= cy + r; y++)
                for (int x = cx - r; x <= cx + r; x++)
                {
                    if (!W.InGrid(x, y)) continue;
                    var (wx, wy) = W.Centre(x, y);
                    if ((wx - bX) * (wx - bX) + (wy - bY) * (wy - bY) > rr * rr) continue;
                    int c = W.Idx(x, y);
                    if (GasOpen(c) && Free(c)) cells.Add(c);
                }
        }
        if (cells.Count == 0) { error = "no free gas cell near the blast centre to take the detonation products"; return false; }
        var ev = NewEvent(b);
        ev.BlastCells = cells;
        ev.SourceEndTime = Time + b.DurationS + Cfg.BlastWatchS;
        ev.Background = CaptureBackground();
        foreach (int c in cells) GrowBox(ev, W.Centre(c % W.W, c / W.W).X, W.Centre(c % W.W, c / W.W).Y);
        if (_designDp == null) ScanPanels(design: true, null);
        RecordFrame(ev, Time);
        TrimBackgrounds();
        eventId = ev.Id;
        Version++;
        return true;
    }

    private void AdvanceBlast(SimEvent ev, BlastSpec b, double tEnd)
    {
        double tDep = ev.T0 + b.DurationS;
        if (ev.Clock < tDep || (b.DurationS == 0 && ev.DepositedJ == 0))
        {
            float frac = b.DurationS > 0 ? (float)((Math.Min(tEnd, tDep) - ev.Clock) / b.DurationS) : 1;
            frac = Math.Min(frac, 1 - ev.DepositedJ / (float)b.EnergyJ);
            if (frac > 0)
            {
                var n2 = Mats[Mats.IdOf("nitrogen")];
                int slot = Gas.Slot(n2.Id);
                float dE = (float)b.EnergyJ * frac, dm = (float)b.EnergyJ / Cfg.BlastProductsJPerKg * frac;
                float eBase = n2.GasEFromT(AmbientK);
                var cells = ev.BlastCells!;
                foreach (int c in cells)
                {
                    float m = dm / cells.Count, e = dE / cells.Count + m * eBase;
                    Gas.Rho[slot][c] += m; Gas.Total[c] += m; Gas.En[c] += e;
                    InjMass += m; InjEnergy += e;
                    GasWakeCell(c);
                }
                ev.DepositedJ += dE;
                MarkContact(ev);
                Version++;
            }
        }
        ev.Clock = tEnd;
        ev.SubSteps++;
    }

    // ------------------------------------------------------------------ panels under pressure

    /// <summary>Pressure difference each wall cell carried when the first blast was launched (its design load).</summary>
    private float[]? _designDp;

    /// <summary>Panels broken by pressure (for tests and reports).</summary>
    public int PanelFailures;
    public float LastPanelRatio;

    private bool AnyBlastActive()
    {
        foreach (var ev in Events) if (ev.Active && ev.Spec is BlastSpec) return true;
        return false;
    }

    /// <summary>Exterior pressure (outside the grid).</summary>
    private float ExteriorPressure => 0; // scenes are in vacuum; an atmosphere exterior keeps its gas in the grid

    /// <summary>
    /// A wall is a run of anchored solid cells with pressurised gas on one face. Each run (a strip of the wall between
    /// supports: where it meets another wall, or a free edge at an opening) is checked as a beam in bending: plastic
    /// collapse of a strip fixed at both ends at Δp = 4 σ_y t² / L² (cantilever from one support: σ_y t² / 2 L²).
    /// Walls are taken to carry at least 1.5× the pressure difference they held when the first blast was launched
    /// (a hull carries its cabin pressure by membrane action, which a bending strip does not see). Beyond that the
    /// strip breaks at its supports and in the middle, and its halves become bodies the gas then pushes.
    /// </summary>
    private void CheckBlastLoads()
    {
        if (!AnyBlastActive()) return;
        if (_designDp == null) ScanPanels(design: true, null);
        SimEvent? blast = null;
        foreach (var ev in Events) if (ev.Active && ev.Spec is BlastSpec) blast = ev;
        ScanPanels(design: false, blast);
    }

    private static readonly (int Dx, int Dy)[] Axes = { (1, 0), (-1, 0), (0, 1), (0, -1) };

    private void ScanPanels(bool design, SimEvent? blast)
    {
        if (design) _designDp = new float[W.N];
        var visited = new HashSet<(int, int)>();
        var failures = new List<(List<int> Cells, int SMin, int SMax, bool FixA, bool FixB, int Dx, int Dy, int Tx, int Ty, int Start, int Thick)>();
        for (int c = 0; c < W.N; c++)
        {
            if (W.Kind[c] != CellKind.Solid || (W.Flags[c] & CellFlags.Anchored) == 0 || !Free(c)) continue;
            int x = c % W.W, y = c / W.W;
            for (int a = 0; a < 4; a++)
            {
                var (dx, dy) = Axes[a];
                // gas on the high side at c - n
                int hx = x - dx, hy = y - dy;
                if (!W.InGrid(hx, hy)) continue;
                int hc = W.Idx(hx, hy);
                if (!GasOpen(hc) || Gas.Total[hc] <= 0) continue;
                if (visited.Contains((c, a))) continue;
                int tx = -dy, ty = dx; // along the wall
                // Walk the strip both ways.
                int sMin = 0, sMax = 0;
                bool fixA = false, fixB = false;
                for (int dir = -1; dir <= 1; dir += 2)
                {
                    for (int s = dir; ; s += dir)
                    {
                        int px = x + s * tx, py = y + s * ty;
                        if (!W.InGrid(px, py)) break;
                        int pc = W.Idx(px, py);
                        bool solid = W.Kind[pc] == CellKind.Solid && (W.Flags[pc] & CellFlags.Anchored) != 0;
                        int ghx = px - dx, ghy = py - dy;
                        bool gas = W.InGrid(ghx, ghy) && GasOpen(W.Idx(ghx, ghy));
                        if (solid && gas) { if (dir < 0) sMin = s; else sMax = s; continue; }
                        if (solid) { if (dir < 0) fixA = true; else fixB = true; }
                        break;
                    }
                }
                float sumDp = 0, sumT = 0, sumSig = 0, sumDesign = 0;
                int n = 0, thickMax = 1;
                var cells = new List<int>();
                for (int s = sMin; s <= sMax; s++)
                {
                    int px = x + s * tx, py = y + s * ty;
                    int pc = W.Idx(px, py);
                    visited.Add((pc, a));
                    float pHigh = GasPressure(W.Idx(px - dx, py - dy));
                    // Through the thickness to the low side.
                    int k = 0; float tFill = 0, sig = float.MaxValue;
                    int qx = px, qy = py;
                    while (W.InGrid(qx, qy) && k < 6)
                    {
                        int q = W.Idx(qx, qy);
                        if (W.Kind[q] != CellKind.Solid) break;
                        var md = Mats[W.Mat[q]];
                        float fill = W.Mass[q] / Math.Max(1e-30f, md.Density * W.CellVolume);
                        tFill += Math.Min(1, fill) * W.Cell;
                        sig = Math.Min(sig, md.YieldPa * md.StrengthScale(CellT(q)) * Math.Max(0.05f, W.BondScale[q] > 0 ? W.BondScale[q] : 1) * (1 - W.Damage[q]));
                        cells.Add(q);
                        k++; qx += dx; qy += dy;
                    }
                    thickMax = Math.Max(thickMax, k);
                    float pLow;
                    if (!W.InGrid(qx, qy)) pLow = ExteriorPressureAt(qx - dx, qy - dy, dx, dy, pHigh);
                    else
                    {
                        int q = W.Idx(qx, qy);
                        pLow = GasOpen(q) ? (Gas.Total[q] > 0 ? GasPressure(q) : 0) : pHigh; // backed: no load
                    }
                    float dp = pHigh - pLow;
                    if (design) _designDp![pc] = (float)Math.Max(_designDp[pc], dp);
                    sumDp += dp; sumT += tFill; sumSig += sig == float.MaxValue ? 0 : sig; sumDesign += _designDp![pc];
                    n++;
                }
                if (design || n == 0 || (!fixA && !fixB)) continue;
                float L = n * W.Cell, t = sumT / n, sigma = sumSig / n, dpm = sumDp / n;
                float pc0 = fixA && fixB ? 4 * sigma * t * t / (L * L) : sigma * t * t / (2 * L * L);
                float cap = Math.Max(pc0, 1.5f * sumDesign / n);
                if (cap <= 0) continue;
                LastPanelRatio = Math.Max(LastPanelRatio, dpm / cap);
                if (blast != null && dpm > 0)
                {
                    // Frames follow the loaded walls.
                    var (wx, wy) = W.Centre(x + sMin * tx, y + sMin * ty); GrowBox(blast, wx, wy);
                    (wx, wy) = W.Centre(x + sMax * tx, y + sMax * ty); GrowBox(blast, wx, wy);
                }
                if (dpm > cap) failures.Add((cells, sMin, sMax, fixA, fixB, dx, dy, tx, ty, c, thickMax));
            }
        }
        foreach (var f in failures) FailPanel(f.Cells, f.SMin, f.SMax, f.FixA, f.FixB, f.Dx, f.Dy, f.Tx, f.Ty, f.Start, f.Thick, blast);
    }

    private void FailPanel(List<int> cells, int sMin, int sMax, bool fixA, bool fixB, int dx, int dy, int tx, int ty, int start,
                           int thick, SimEvent? blast)
    {
        // Still intact? (an earlier failure this pass may have taken it)
        foreach (int c in cells) if (W.Kind[c] != CellKind.Solid) return;
        int x0 = start % W.W, y0 = start / W.W;
        // Hinge planes: between s and s+1 at the supports and in the middle.
        var hinges = new List<int>();
        if (fixA) hinges.Add(sMin - 1);
        if (fixB) hinges.Add(sMax);
        int mid = fixA && fixB ? (sMin + sMax) / 2 : int.MinValue;
        if (mid != int.MinValue && mid > sMin - 1 && mid < sMax) hinges.Add(mid);
        foreach (int h in hinges)
        {
            // Every bond crossing the plane between columns h and h+1 (all through the thickness, diagonals too).
            for (int k = -1; k <= thick; k++)
            {
                int ax = x0 + h * tx + k * dx, ay = y0 + h * ty + k * dy;
                if (!W.InGrid(ax, ay)) continue;
                int ac = W.Idx(ax, ay);
                for (int d = 0; d < 8; d++)
                {
                    if ((W.Bonds[ac] & (1 << d)) == 0) continue;
                    // step along the wall direction of +1 column?
                    int along = World.DX[d] * tx + World.DY[d] * ty;
                    if (along != 1) continue;
                    int bc = W.Idx(ax + World.DX[d], ay + World.DY[d]);
                    W.SetBond(ac, d, false);
                    AddBrokenWeight(W.Comp[ac], 1); AddBrokenWeight(W.Comp[bc], 1);
                    BondsBroken++;
                }
            }
        }
        foreach (int c in cells) W.Flags[c] &= ~CellFlags.Anchored;
        PanelFailures++;
        _topologyVersion++; Version++;
        // The pieces: every cell of the strip that is still static becomes part of a body.
        foreach (int c in cells)
        {
            if (W.Kind[c] != CellKind.Solid) continue;
            var body = FreeStaticClusterToBody(c);
            if (body == null) continue;
            if (blast != null) blast.Related.Add(body.Id);
        }
    }
}

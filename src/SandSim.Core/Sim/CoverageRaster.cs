using System;
using SandSim.Core.Harness;

namespace SandSim.Core.Sim;

/// <summary>
/// Repaints a <see cref="SceneRaster"/> with one consistent rule for rects and shells: a cell belongs to a shape when
/// at least half of it is covered (ties included, with a small tolerance). The starter rasteriser rounds each edge
/// (banker's rounding) and rounds shell thickness separately, so two ops sharing an edge can disagree by a cell; on
/// the habitat the 3 cm plug then covered one of the two wall cells and removing it opened no hole. Discs and gas
/// follow the starter's rules. The palette, op order and overwrite semantics are unchanged.
/// </summary>
internal static class CoverageRaster
{
    private const double Eps = 1e-6;

    // Cells [i0, i1) covered at least half by the interval [lo, hi] in cell units.
    private static (int, int) Span(double lo, double hi)
    {
        int i0 = (int)Math.Ceiling(lo - 0.5 - Eps);
        int i1 = (int)Math.Floor(hi - 0.5 + Eps) + 1;
        if (i1 <= i0) { int m = (int)Math.Floor(0.5 * (lo + hi)); i0 = m; i1 = m + 1; } // thinner than a cell: one cell
        return (i0, i1);
    }

    /// <summary>Repaint r; returns the covered sub-rectangle of every condensed cell (4 floats per cell, cell units,
    /// y down), (0, 1, 0, 1) for full cells.</summary>
    public static float[] Apply(SceneSpec spec, SceneRaster r)
    {
        double c = r.CellSizeM;
        int n = r.Width * r.Height;
        Array.Clear(r.Material); Array.Clear(r.Component); Array.Clear(r.Bond);
        Array.Fill(r.TemperatureK, (float)spec.DefaultTemperatureK);
        Array.Fill(r.GasSpecies, -1); Array.Clear(r.GasPressurePa); Array.Clear(r.GasTemperatureK); Array.Clear(r.GasComponent);
        var sub = new float[4 * n];
        for (int i = 0; i < n; i++) { sub[4 * i + 1] = 1; sub[4 * i + 3] = 1; }
        foreach (var op in spec.Ops)
        {
            string kind = op.Op.ToLowerInvariant();
            bool gas = kind == "gas";
            string? name = V2Materials.Canonical((gas ? op.Species : op.Material) ?? "");
            if (name == null) continue;
            int pal = r.Palette.IndexOf(name);
            if (pal < 0) continue;
            int comp = spec.ComponentId(op.Component);
            float temp = (float)(op.TemperatureK ?? spec.DefaultTemperatureK);
            bool isVacuum = name == "vacuum";
            Func<int, int, bool> inside;
            int x0, x1, y0, y1;
            double olx = 0, ohx = 0, oly = 0, ohy = 0, ilx = 0, ihx = 0, ily = 0, ihy = 0; // outer / inner rect, cell units
            bool rectOp = false, shellOp = false;
            if (kind == "disc")
            {
                double cx = (op.XM - spec.OriginXM) / c, cy = r.Height - (op.YM - spec.OriginYM) / c;
                double rad = Math.Max(0.5, op.RadiusM / c);
                x0 = (int)Math.Floor(cx - rad); x1 = (int)Math.Ceiling(cx + rad) + 1;
                y0 = (int)Math.Floor(cy - rad); y1 = (int)Math.Ceiling(cy + rad) + 1;
                inside = (x, y) => (x + 0.5 - cx) * (x + 0.5 - cx) + (y + 0.5 - cy) * (y + 0.5 - cy) <= rad * rad;
            }
            else
            {
                double lx = (op.XM - spec.OriginXM) / c, hx = (op.XM + op.WM - spec.OriginXM) / c;
                double ly = r.Height - (op.YM + op.HM - spec.OriginYM) / c, hy = r.Height - (op.YM - spec.OriginYM) / c;
                (x0, x1) = Span(lx, hx); (y0, y1) = Span(ly, hy);
                rectOp = true; olx = lx; ohx = hx; oly = ly; ohy = hy;
                if (kind == "shell")
                {
                    double t = op.ThicknessM / c;
                    var (ix0, _) = Span(lx + t, hx); var (_, ix1) = Span(lx, hx - t);
                    var (iy0, _) = Span(ly + t, hy); var (_, iy1) = Span(ly, hy - t);
                    // wall cells: covered at least half by a wall band
                    int wx0 = Span(lx, lx + t).Item2, wx1 = Span(hx - t, hx).Item1;
                    int wy0 = Span(ly, ly + t).Item2, wy1 = Span(hy - t, hy).Item1;
                    inside = (x, y) => x < wx0 || x >= wx1 || y < wy0 || y >= wy1;
                    shellOp = true; ilx = lx + t; ihx = hx - t; ily = ly + t; ihy = hy - t;
                }
                else inside = (x, y) => true;
            }
            x0 = Math.Clamp(x0, 0, r.Width); x1 = Math.Clamp(x1, 0, r.Width);
            y0 = Math.Clamp(y0, 0, r.Height); y1 = Math.Clamp(y1, 0, r.Height);
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    if (!inside(x, y)) continue;
                    int i = y * r.Width + x;
                    if (gas)
                    {
                        if (r.Material[i] != 0) continue;
                        r.GasSpecies[i] = pal; r.GasPressurePa[i] = (float)(op.PressurePa ?? 0);
                        r.GasTemperatureK[i] = temp; r.GasComponent[i] = comp;
                    }
                    else
                    {
                        r.Material[i] = isVacuum ? 0 : pal; r.Component[i] = isVacuum ? 0 : comp;
                        SubRect(sub, i, x, y, rectOp && !isVacuum, shellOp, olx, ohx, oly, ohy, ilx, ihx, ily, ihy);
                        r.TemperatureK[i] = temp; r.Bond[i] = isVacuum ? BondKind.None : op.BondKind;
                        r.GasSpecies[i] = -1; r.GasPressurePa[i] = 0; r.GasComponent[i] = 0;
                    }
                }
        }
        for (int i = 0; i < n; i++) if (r.Material[i] == 0) { sub[4 * i] = 0; sub[4 * i + 1] = 1; sub[4 * i + 2] = 0; sub[4 * i + 3] = 1; }
        var counts = new int[spec.Components.Count + 1];
        for (int i = 0; i < n; i++) if (r.Material[i] != 0 && r.Component[i] > 0) counts[r.Component[i]]++;
        r.ComponentInfos.Clear();
        for (int k = 0; k < spec.Components.Count; k++)
            r.ComponentInfos.Add(new ComponentInfo(k + 1, spec.Components[k].Tag, counts[k + 1], 0, 0));
        return sub;
    }

    /// <summary>Covered part of cell (x, y) by a rect op (outer rect) or a shell op (outer minus inner rect), as a
    /// rectangle in cell units. Exact for straight edges; a shell's corner cell gets the bounding rectangle.</summary>
    private static void SubRect(float[] sub, int i, int x, int y, bool rect, bool shell,
        double olx, double ohx, double oly, double ohy, double ilx, double ihx, double ily, double ihy)
    {
        double a0 = 0, a1 = 1, b0 = 0, b1 = 1;
        if (rect)
        {
            a0 = Math.Clamp(olx - x, 0, 1); a1 = Math.Clamp(ohx - x, 0, 1);
            b0 = Math.Clamp(oly - y, 0, 1); b1 = Math.Clamp(ohy - y, 0, 1);
            if (shell && ihx > ilx && ihy > ily)
            {
                // Remove the inner rectangle where it spans the whole remaining extent in one direction.
                double c0 = Math.Clamp(ilx - x, 0, 1), c1 = Math.Clamp(ihx - x, 0, 1);
                double d0 = Math.Clamp(ily - y, 0, 1), d1 = Math.Clamp(ihy - y, 0, 1);
                bool spansY = d0 <= b0 + Eps && d1 >= b1 - Eps, spansX = c0 <= a0 + Eps && c1 >= a1 - Eps;
                if (spansY && c1 > c0)
                {
                    if (c0 <= a0 + Eps) a0 = Math.Max(a0, c1); else if (c1 >= a1 - Eps) a1 = Math.Min(a1, c0);
                }
                else if (spansX && d1 > d0)
                {
                    if (d0 <= b0 + Eps) b0 = Math.Max(b0, d1); else if (d1 >= b1 - Eps) b1 = Math.Min(b1, d0);
                }
            }
            if (a1 - a0 < Eps || b1 - b0 < Eps) { a0 = 0; a1 = 1; b0 = 0; b1 = 1; }
            // Snap near-full extents (rounding) to full.
            if (a0 < 1e-4) a0 = 0; if (a1 > 1 - 1e-4) a1 = 1; if (b0 < 1e-4) b0 = 0; if (b1 > 1 - 1e-4) b1 = 1;
        }
        sub[4 * i] = (float)a0; sub[4 * i + 1] = (float)a1; sub[4 * i + 2] = (float)b0; sub[4 * i + 3] = (float)b1;
    }
}

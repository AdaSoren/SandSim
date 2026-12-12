using System;
using System.Collections.Generic;
using SandSim.Core.Materials;

namespace SandSim.Core.Sim;

/// <summary>
/// Condensed fuels (branch feature/sandbox-fixes-and-fuels).
///
/// Charring fuel (wood, MaterialDef.CharFraction &gt; 0). Wood does not melt: when a wood cell reaches its pyrolysis
/// temperature (its BoilK, 550 K) and has taken up the pyrolysis heat, the whole cell turns at once into a char cell
/// (CharMaterialName, carbon) holding CharFraction of the mass, and the rest leaves into the nearest gas cell as the
/// wood's own vapour: the combustible "wood gas", which burns with oxygen like any gas fuel (reactions.json,
/// wood-oxygen). Mass and energy are exact: the char gets the energy of carbon at the pyrolysis temperature, the
/// vapour everything else; the potential-energy difference of the move is settled through the gas energy.
///
/// Surface reactions (reactions.json "surface": true, e.g. char-oxygen): a condensed cell of the fuel material that is
/// at or above the ignition temperature burns at "surfaceRateKgM2s" per m^2 of each face open to gas holding the
/// oxidiser (limited by the oxidiser there). The products go into that gas cell; half of the heat stays in the burning
/// surface (it glows), the rest goes to the gas. Only cells in <see cref="_charCells"/> are visited (made by pyrolysis,
/// or painted), so a scene without char costs nothing.
/// </summary>
public sealed partial class Simulation
{
    /// <summary>Cells of a surface-reaction fuel (char) that may burn. Stale entries are dropped when visited.</summary>
    private readonly HashSet<int> _charCells = new();
    private readonly List<int> _charScratch = new();
    /// <summary>Wood (charring fuel) mass pyrolysed since load, kg, and char made, kg (reports and tests).</summary>
    public float PyrolysedMass, CharMade;

    private int CharMaterialOf(MaterialDef md)
    {
        int id = Mats.IdOf(md.CharMaterialName ?? "carbon");
        return id > 0 ? id : Mats.IdOf("carbon");
    }

    private bool IsSurfaceFuel(int mat)
    {
        foreach (var r in _reactions) if (r.Surface && r.Fuel == mat) return true;
        return false;
    }

    /// <summary>Track a cell that holds a surface-reaction fuel (char), so it can burn.</summary>
    internal void NoteCharCell(int i)
    {
        if (W.Mass[i] > 0 && IsSurfaceFuel(W.Mat[i])) _charCells.Add(i);
    }

    /// <summary>A gas cell next to condensed cell i that can take vapour: a face neighbour open to gas, else the
    /// nearest open cell within 3 (volatiles find their way out through the porous char). -1 if none.</summary>
    private int VapourOutlet(int i)
    {
        int x = i % W.W, y = i / W.W;
        for (int d = 0; d < 8; d += 2)
        {
            int nx = x + World.DX[d], ny = y + World.DY[d];
            if (!W.InGrid(nx, ny)) continue;
            int j = W.Idx(nx, ny);
            if (GasOpen(j) && Free(j)) return j;
        }
        for (int r = 2; r <= 3; r++)
            for (int dy = -r; dy <= r; dy++)
                for (int dx = -r; dx <= r; dx++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r || !W.InGrid(x + dx, y + dy)) continue;
                    int j = W.Idx(x + dx, y + dy);
                    if (GasOpen(j) && Free(j)) return j;
                }
        return -1;
    }

    /// <summary>Specific energy (J/kg, the condensed reference) at which a charring fuel cell turns into char plus
    /// vapour at its pyrolysis temperature.</summary>
    internal float PyrolysisEnergyPerKg(MaterialDef md)
    {
        int charId = CharMaterialOf(md);
        float r = Math.Clamp(md.CharFraction, 0, 0.99f);
        float eChar = charId > 0 ? Mats[charId].CondensedEFromT(md.BoilK) : 0;
        return md.EBoilStart + Math.Max(0, (1 - r) * md.EBoilEnd + r * eChar - md.EBoilStart);
    }

    /// <summary>Pyrolysis of a charring fuel cell (see the class summary). Called from the phase-change pass instead of
    /// melting / evaporation for such materials.</summary>
    private void Pyrolyse(int i)
    {
        float m = W.Mass[i];
        if (m <= 0) return;
        var md = Mats[W.Mat[i]];
        int charId = CharMaterialOf(md);
        if (charId <= 0) return;
        float r = Math.Clamp(md.CharFraction, 0, 0.99f);
        float eChar = Mats[charId].CondensedEFromT(md.BoilK);
        float need = PyrolysisEnergyPerKg(md);
        if (W.Energy[i] < m * need) return;
        int j = VapourOutlet(i);
        if (j < 0) return;
        float mc = r * m, mv = m - mc;
        float ec = mc * eChar;
        float vx = W.Vx[i], vy = W.Vy[i];
        bool moving = W.Kind[i] is CellKind.Granular or CellKind.Liquid && (vx != 0 || vy != 0);
        // The vapour takes everything but the char's energy; a moving loose cell's vapour takes its share of the
        // momentum and kinetic energy too.
        float ev = W.Energy[i] - ec;
        if (moving) ev += 0.5f * mv * (vx * vx + vy * vy);
        if (HasGravity)
        {
            var (xi, yi) = W.Centre(i % W.W, i / W.W);
            var (xj, yj) = W.Centre(j % W.W, j / W.W);
            ev -= mv * (PotentialAt(xj, yj) - PotentialAt(xi, yi));
            if (moving) InjL += (xj - xi) * mv * vy - (yj - yi) * mv * vx;
        }
        int slot = Gas.Slot(W.Mat[i]);
        Gas.Rho[slot][j] += mv; Gas.Total[j] += mv; Gas.En[j] += ev;
        if (moving) { Gas.Mx[j] += mv * vx; Gas.My[j] += mv * vy; }
        W.Mat[i] = (short)charId; W.Mass[i] = mc; W.Energy[i] = ec;
        PyrolysedMass += m; CharMade += mc;
        NoteCharCell(i);
        GasWakeCell(j);
        _topologyVersion++; Version++;
    }

    /// <summary>Surface reactions of condensed fuel cells (char burning), after the gas-phase chemistry.</summary>
    private void StepSurfaceReactions(float h)
    {
        if (_charCells.Count == 0 || h <= 0) return;
        _charScratch.Clear();
        _charScratch.AddRange(_charCells);
        _charScratch.Sort(); // a fixed order (the set's order depends on its history)
        for (int ri = 0; ri < _reactions.Length; ri++)
        {
            var r = _reactions[ri];
            if (!r.Surface) continue;
            int so = Gas.SpeciesIndex[r.Oxidiser];
            if (so < 0) continue;
            var mdF = Mats[r.Fuel]; var mdO = Mats[r.Oxidiser];
            float t0 = ChemRefK;
            float face = W.Cell * Depth;
            foreach (int c in _charScratch)
            {
                if (W.Mat[c] != r.Fuel || W.Mass[c] <= 0) { if (W.Mat[c] != r.Fuel || W.Mass[c] <= 0) _charCells.Remove(c); continue; }
                if (!Free(c) || W.BodyAt[c] != 0) continue;
                if (CellT(c) < r.IgnitionK) continue;
                int x = c % W.W, y = c / W.W;
                for (int d = 0; d < 8 && W.Mass[c] > 0; d += 2)
                {
                    int nx = x + World.DX[d], ny = y + World.DY[d];
                    if (!W.InGrid(nx, ny)) continue;
                    int j = W.Idx(nx, ny);
                    if (!GasOpen(j) || !Free(j)) continue;
                    float mo = Gas.Rho[so][j];
                    if (mo <= 0) continue;
                    float dmf = Math.Min(r.SurfaceRate * face * h, mo / r.OxPerFuel);
                    bool last = W.Mass[c] - dmf <= 1e-6f * mdF.Density * W.CellVolume;
                    if (last)
                    {
                        if (W.Mass[c] * r.OxPerFuel > mo) continue; // not enough oxidiser to finish it here
                        dmf = W.Mass[c];
                    }
                    if (dmf <= 0) continue;
                    float dmo = Math.Min(dmf * r.OxPerFuel, mo);
                    float ec = last ? W.Energy[c] : W.Energy[c] * (dmf / W.Mass[c]);
                    W.Mass[c] -= dmf; W.Energy[c] -= ec;
                    Gas.Rho[so][j] = mo - dmo;
                    float dRef = -dmf * mdF.CondensedEFromT(t0) - dmo * mdO.GasEFromT(t0);
                    float made = 0;
                    for (int k = 0; k < r.Products.Length; k++)
                    {
                        var (pm, kg) = r.Products[k];
                        float dm = kg * dmf;
                        if (k == r.Products.Length - 1) dm = dmf + dmo - made; // exact mass balance
                        made += dm;
                        int slot = Gas.Slot(pm);
                        Gas.Rho[slot][j] += dm;
                        dRef += dm * Mats[pm].GasEFromT(t0);
                    }
                    Gas.Total[j] += dmf;
                    float q = dmf * r.HeatJPerKgFuel;
                    float qs = last ? 0 : 0.5f * q; // the burning surface keeps half of the heat (it glows)
                    W.Energy[c] += qs;
                    float eg = ec + (q - qs) + dRef;
                    float cvx = W.Vx[c], cvy = W.Vy[c];
                    if (W.Kind[c] is CellKind.Granular or CellKind.Liquid && (cvx != 0 || cvy != 0))
                    {
                        // a moving loose cell: the burnt mass takes its momentum and kinetic energy into the gas
                        eg += 0.5f * dmf * (cvx * cvx + cvy * cvy);
                        Gas.Mx[j] += dmf * cvx; Gas.My[j] += dmf * cvy;
                        var (xc0, yc0) = W.Centre(x, y); var (xj0, yj0) = W.Centre(nx, ny);
                        InjL += (xj0 - xc0) * dmf * cvy - (yj0 - yc0) * dmf * cvx;
                    }
                    if (HasGravity)
                    {
                        var (xc, yc) = W.Centre(x, y);
                        var (xj, yj) = W.Centre(nx, ny);
                        eg -= dmf * (PotentialAt(xj, yj) - PotentialAt(xc, yc));
                    }
                    Gas.En[j] += eg;
                    InjEnergy += q + dRef; ChemBooked += q + dRef; ChemReleased += q;
                    ChemHeat[ri] += q; ChemFuelBurned[ri] += dmf;
                    GasWakeCell(j);
                    if (last)
                    {
                        W.Mass[c] = 0; W.Energy[c] = 0;
                        W.ClearCell(c);
                        _charCells.Remove(c);
                        _topologyVersion++; Version++;
                    }
                }
            }
        }
    }
}

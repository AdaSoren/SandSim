using System;
using System.Collections.Generic;
using SandSim.Core.Harness;

namespace SandSim.Core.Sim;

/// <summary>
/// Blasts: a heat and gas deposit (detonation products) that the gas solver turns into a pressure wave, and a
/// panel-failure check that lets the pressure break walls (plastic hinges) and push the pieces.
/// <para>Two couplings beyond the gas: a blast in (or touching) a liquid loads the liquid's walls with a hydraulic
/// pressure pulse (liquids are closed to the gas solver), and a contact charge (<see cref="BlastMode.Contact"/>) sends
/// a stress wave through the plate it touches and spalls the plate's far face.</para>
/// </summary>
public sealed partial class Simulation
{
    /// <summary>The old through-thickness walk stopped at this many cells. A solid that runs out of the grid only after
    /// more than this many cells is ground continuing past the edge (backed: no load), as it always was.</summary>
    private const int LegacyWallCells = 6;

    private bool LaunchBlast(BlastSpec b, out int eventId, out string? error)
    {
        eventId = -1; error = null;
        if (!(b.EnergyJ > 0)) { error = "blast energy must be positive"; return false; }
        if (!(b.RadiusM > 0)) { error = "blast radius must be positive"; return false; }
        if (b.DurationS < 0) { error = "blast duration must not be negative"; return false; }
        int n2 = Mats.IdOf("nitrogen");
        if (n2 <= 0) { error = "no 'nitrogen' material for the detonation products"; return false; }
        float bR = (float)b.RadiusM, bX = (float)b.CenterXM, bY = (float)b.CenterYM;
        if (!W.CellAt(bX, bY, out int ccx, out int ccy))
        {
            ccx = (int)MathF.Floor((bX - W.OX) / W.Cell);
            ccy = W.H - 1 - (int)MathF.Floor((bY - W.OY) / W.Cell);
        }
        bool contact = b.Mode == BlastMode.Contact;
        // A contact charge needs a solid surface to sit on; with none near it is an ordinary gas blast.
        ContactSite? site = contact ? FindContactSite(bX, bY, bR, ccx, ccy) : null;
        if (site == null) contact = false;
        // A gas blast in or touching a liquid couples into it.
        BlastLiquid? liquid = null;
        List<int>? liquidGasCells = null;
        if (!contact) liquid = ProbeLiquid(bX, bY, bR, ccx, ccy, out liquidGasCells);

        List<int> cells;
        if (liquid != null) cells = liquidGasCells!;
        else
        {
            // Cells that take the deposit: free gas cells within the radius, else the nearest free gas cells.
            cells = new List<int>();
            for (float rr = bR; cells.Count == 0 && rr <= bR + 20 * W.Cell; rr += W.Cell)
            {
                int r = (int)MathF.Ceiling(rr / W.Cell) + 1;
                int cx = ccx, cy = ccy;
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
            // (A contact charge in vacuum against a plate may have nowhere to put products: its spall still happens.)
            if (cells.Count == 0 && !contact) { error = "no free gas cell near the blast centre to take the detonation products"; return false; }
        }
        var ev = NewEvent(b);
        ev.BlastCells = cells;
        ev.SourceEndTime = Time + b.DurationS + Cfg.BlastWatchS;
        if (liquid != null)
        {
            ev.Liquid = liquid;
            ev.BlastGasFrac = 1 - liquid.HeatFrac;
            liquid.LastScanT = Time;
            // Keep the event (and its wall checks) running until the pulse has died away.
            ev.SourceEndTime = Time + b.DurationS + Math.Max(Cfg.BlastWatchS, 5 * liquid.Tau);
        }
        if (contact) ev.BlastGasFrac = 1 - Math.Clamp(Cfg.ContactCouplingFraction, 0, 1);
        ev.Background = CaptureBackground();
        foreach (int c in cells) GrowBox(ev, W.Centre(c % W.W, c / W.W).X, W.Centre(c % W.W, c / W.W).Y);
        if (liquid != null)
            foreach (int c in liquid.Cells) { var (wx, wy) = W.Centre(c % W.W, c / W.W); GrowBox(ev, wx, wy); }
        if (_designDp == null) ScanPanels(design: true, null);
        if (contact) ContactSpall(ev, b, site!);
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
                if (ev.BlastGasFrac == 1 && ev.Liquid == null)
                {
                    // A plain gas blast (exactly as it always was).
                    foreach (int c in cells)
                    {
                        float m = dm / cells.Count, e = dE / cells.Count + m * eBase;
                        Gas.Rho[slot][c] += m; Gas.Total[c] += m; Gas.En[c] += e;
                        InjMass += m; InjEnergy += e;
                        GasWakeCell(c);
                    }
                }
                else
                {
                    // Products gas: its share of the energy, with the products mass in proportion.
                    float gE = dE * ev.BlastGasFrac, gm = dm * ev.BlastGasFrac;
                    if (gE > 0 && cells.Count > 0)
                        foreach (int c in cells)
                        {
                            if (!GasOpen(c)) continue;
                            float m = gm / cells.Count, e = gE / cells.Count + m * eBase;
                            Gas.Rho[slot][c] += m; Gas.Total[c] += m; Gas.En[c] += e;
                            InjMass += m; InjEnergy += e;
                            GasWakeCell(c);
                        }
                    // Liquid: the energy it took (the compression that loads its walls) ends as heat in it.
                    if (ev.Liquid is { } L && L.HeatFrac > 0) HeatLiquid(L, dE * L.HeatFrac);
                }
                ev.DepositedJ += dE;
                MarkContact(ev);
                Version++;
            }
        }
        ev.Clock = tEnd;
        ev.SubSteps++;
    }

    // ------------------------------------------------------------------ liquid coupling

    /// <summary>
    /// A blast whose deposit disc holds liquid cells couples into the connected liquid. Liquids are closed to the gas
    /// solver, so the products cannot push them; instead the blast's work on the liquid is a hydraulic pressure pulse
    /// that the wall check reads on every wall face bordering the liquid (as it reads gas pressure elsewhere).
    /// <para>Pulse: the coupled energy E_c is stored as elastic compression of the liquid, E_c = p² V / (2 K) with
    /// K = ρ c² the liquid's bulk modulus, so p = sqrt(2 K E_c / V) (capped at K). This is the hydrodynamic-ram
    /// stiffness that makes a liquid-filled tank far more dangerous than the same tank of gas, where the same energy
    /// gives only p ≈ (γ - 1) E / V. (The thermal Grüneisen pressure Γ E / V with Γ ≈ 0.1-0.3 is smaller still than the
    /// gas value: it is the residual heat pressure after the pulse, not the pulse, so it is not used for the load.)</para>
    /// <para>Share: of the charge energy in the liquid (the liquid fraction w of the deposit disc), the shock share
    /// <see cref="SimConfig.BlastLiquidCoupling"/> (0.3: about half the energy of an underwater explosion is in its
    /// shock, less what is dissipated near the charge) is stored as compression; the bubble share leaves as products
    /// gas into the gas around the charge or the tank's ullage. In a full tank there is no gas space: the bubble
    /// cannot grow, all the energy works on the liquid, and no products are released.</para>
    /// <para>Ullage relieves the pulse (the free surface reflects it as a rarefaction): the pressure is scaled by
    /// V_liquid / (V_liquid + V_ullage); the ullage itself is pressurised by the products through the gas solver.
    /// The pulse decays with a time of <see cref="SimConfig.BlastLiquidDecayPasses"/> acoustic passes over the region.</para>
    /// <para>The energy taken by the liquid ends as heat in it (deposited over the blast duration and booked).</para>
    /// </summary>
    private BlastLiquid? ProbeLiquid(float bX, float bY, float bR, int ccx, int ccy, out List<int>? gasCells)
    {
        gasCells = null;
        var discLiquid = new List<int>();
        var discGas = new List<int>();
        int r = (int)MathF.Ceiling(bR / W.Cell) + 1;
        for (int y = ccy - r; y <= ccy + r; y++)
            for (int x = ccx - r; x <= ccx + r; x++)
            {
                if (!W.InGrid(x, y)) continue;
                var (wx, wy) = W.Centre(x, y);
                bool centre = x == ccx && y == ccy;
                if (!centre && (wx - bX) * (wx - bX) + (wy - bY) * (wy - bY) > bR * bR) continue;
                int c = W.Idx(x, y);
                if (!Free(c)) continue;
                if (W.Kind[c] == CellKind.Liquid && W.Mass[c] > 0) discLiquid.Add(c);
                else if (centre && (wx - bX) * (wx - bX) + (wy - bY) * (wy - bY) > bR * bR) continue; // centre cell counts for liquid only
                else if (GasOpen(c)) discGas.Add(c);
            }
        if (discLiquid.Count == 0) return null;

        // The connected liquid (4-neighbour flood fill, bounded).
        var L = new BlastLiquid();
        var inRegion = new HashSet<int>();
        var stack = new Stack<int>();
        int maxCells = Math.Max(1, Cfg.BlastLiquidMaxCells);
        foreach (int c in discLiquid) if (inRegion.Add(c)) { L.Cells.Add(c); stack.Push(c); }
        while (stack.Count > 0 && L.Cells.Count < maxCells)
        {
            int c = stack.Pop();
            int x = c % W.W, y = c / W.W;
            for (int a = 0; a < 4; a++)
            {
                int nx = x + Axes[a].Dx, ny = y + Axes[a].Dy;
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (W.Kind[j] != CellKind.Liquid || W.Mass[j] <= 0 || !Free(j) || !inRegion.Add(j)) continue;
                L.Cells.Add(j); stack.Push(j);
                if (L.Cells.Count >= maxCells) break;
            }
        }
        L.Cells.Sort(); // deterministic order (heat deposit, wall loads)

        // Gas space connected to the liquid: flood fill over open cells from the liquid's surface. It is the tank's
        // ullage if it closes before reaching the grid edge (and within a bound); otherwise the surface is open.
        stack.Clear();
        var ullage = new HashSet<int>();
        var ullageList = new List<int>();
        int ullageMax = Math.Max(4096, 16 * L.Cells.Count);
        bool open = false;
        foreach (int c in L.Cells)
        {
            int x = c % W.W, y = c / W.W;
            for (int a = 0; a < 4; a++)
            {
                int nx = x + Axes[a].Dx, ny = y + Axes[a].Dy;
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (GasOpen(j) && Free(j) && ullage.Add(j)) { ullageList.Add(j); stack.Push(j); }
            }
        }
        while (stack.Count > 0 && !open)
        {
            int c = stack.Pop();
            int x = c % W.W, y = c / W.W;
            if (x == 0 || y == 0 || x == W.W - 1 || y == W.H - 1) { open = true; break; }
            for (int a = 0; a < 4; a++)
            {
                int nx = x + Axes[a].Dx, ny = y + Axes[a].Dy;
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (!GasOpen(j) || !Free(j) || !ullage.Add(j)) continue;
                ullageList.Add(j); stack.Push(j);
                if (ullageList.Count >= ullageMax) { open = true; break; }
            }
        }
        L.OpenSurface = open;
        L.UllageCells = ullageList.Count;

        // Liquid properties (mass-weighted): bulk modulus K = rho c^2 and sound speed; region size.
        double sm = 0, sk = 0, sc = 0;
        int x0 = int.MaxValue, x1 = int.MinValue, y0 = int.MaxValue, y1 = int.MinValue;
        foreach (int c in L.Cells)
        {
            var md = Mats[W.Mat[c]];
            float m = W.Mass[c], cl = md.LiquidSoundSpeed > 0 ? md.LiquidSoundSpeed : 1000;
            sm += m; sk += m * md.LiquidDensity * cl * cl; sc += m * cl;
            int x = c % W.W, y = c / W.W;
            x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
        }
        L.BulkModulus = (float)(sk / sm);
        float cLiq = (float)(sc / sm);
        float size = (Math.Max(x1 - x0, y1 - y0) + 1) * W.Cell;
        L.Tau = Math.Max(1e-6f, Cfg.BlastLiquidDecayPasses * size / cLiq);
        L.Volume = L.Cells.Count * W.CellVolume;
        float vU = L.UllageCells * W.CellVolume;
        L.Relief = L.Volume / (L.Volume + vU);
        // An open surface (pool, holed tank) relieves at least as well as a tank three-quarters empty.
        if (open) L.Relief = Math.Min(L.Relief, 0.25f);

        // Energy shares. w: part of the charge surrounded by liquid.
        float w = discLiquid.Count / (float)(discLiquid.Count + discGas.Count);
        float eta = Math.Clamp(Cfg.BlastLiquidCoupling, 0, 1);
        bool gasSpace = discGas.Count > 0 || L.UllageCells > 0;
        if (gasSpace) { L.CompressFrac = w * eta; L.HeatFrac = w * eta; }
        else { L.CompressFrac = 1; L.HeatFrac = 1; } // full tank: all the work goes into the liquid, no products escape

        // Where the products go: the gas in the disc, else the ullage cells nearest the charge (the bubble vents to
        // the surface), else nowhere (full tank).
        if (discGas.Count > 0) gasCells = discGas;
        else if (gasSpace)
        {
            int k = Math.Min(ullageList.Count, Math.Max(1, discLiquid.Count));
            var byDist = new List<(float D, int C)>(ullageList.Count);
            foreach (int c in ullageList)
            {
                var (wx, wy) = W.Centre(c % W.W, c / W.W);
                byDist.Add(((wx - bX) * (wx - bX) + (wy - bY) * (wy - bY), c));
            }
            byDist.Sort((p, q) => p.D != q.D ? p.D.CompareTo(q.D) : p.C.CompareTo(q.C));
            gasCells = new List<int>(k);
            for (int i = 0; i < k; i++) gasCells.Add(byDist[i].C);
        }
        else gasCells = new List<int>();
        return L;
    }

    /// <summary>Heat into the region's cells that are still free liquid, by mass (booked as injected energy).</summary>
    private void HeatLiquid(BlastLiquid L, float e)
    {
        double m = 0;
        foreach (int c in L.Cells) if (W.Kind[c] == CellKind.Liquid && Free(c)) m += W.Mass[c];
        if (m <= 0 || e <= 0) return;
        foreach (int c in L.Cells)
        {
            if (W.Kind[c] != CellKind.Liquid || !Free(c)) continue;
            float de = (float)(e * W.Mass[c] / m);
            W.Energy[c] += de;
            InjEnergy += de;
        }
    }

    /// <summary>Pressure of the liquid pulse at full release of the coupled energy (Pa).</summary>
    private static float LiquidPeakPa(BlastLiquid L, double eCompress) =>
        L.Relief * MathF.Min(L.BulkModulus, MathF.Sqrt(2 * L.BulkModulus * (float)Math.Max(0, eCompress) / L.Volume));

    /// <summary>The highest pulse pressure over the interval (tPrev, t]: rising with the release, then decaying from
    /// the end of the release. 0 once it has fallen below 0.1% of its peak.</summary>
    private static float LiquidPulsePa(SimEvent ev, BlastSpec b, BlastLiquid L, double t, double tPrev)
    {
        double tDep = ev.T0 + b.DurationS, eFull = b.EnergyJ * L.CompressFrac;
        if (t <= tDep)
        {
            double s = b.DurationS > 0 ? Math.Clamp((t - ev.T0) / b.DurationS, 0, 1) : 1;
            return LiquidPeakPa(L, eFull * s);
        }
        float pFull = LiquidPeakPa(L, eFull);
        if (tPrev < tDep) return pFull;
        float p = pFull * MathF.Exp(-(float)((tPrev - tDep) / L.Tau));
        return p < 1e-3f * pFull ? 0 : p;
    }

    /// <summary>Liquid pulse pressure per cell during a wall check (0: none). Scratch, rebuilt per check.</summary>
    [NoDeepCopy] private float[] _liqP = Array.Empty<float>();

    /// <summary>Fill _liqP from the active blasts' liquid pulses; returns the cells set (to clear afterwards).</summary>
    private List<int>? BuildLiquidLoads()
    {
        List<int>? touched = null;
        foreach (var ev in Events)
        {
            if (!ev.Active || ev.Spec is not BlastSpec b || ev.Liquid is not { } L) continue;
            float p = LiquidPulsePa(ev, b, L, Time, L.LastScanT);
            L.LastScanT = Time;
            L.PeakPa = Math.Max(L.PeakPa, p);
            if (p <= 0) continue;
            if (_liqP.Length != W.N) _liqP = new float[W.N];
            touched ??= new List<int>();
            foreach (int c in L.Cells)
            {
                if (W.Kind[c] != CellKind.Liquid || !Free(c)) continue;
                if (_liqP[c] == 0) touched.Add(c);
                _liqP[c] = Math.Max(_liqP[c], p);
            }
        }
        return touched;
    }

    private float LiquidLoad(int c) => _liqOn ? _liqP[c] : 0;
    private bool _liqOn;

    /// <summary>Peak hydraulic pulse pressure (Pa) of a liquid-coupled blast event so far (0: none), for tests and reports.</summary>
    public float BlastLiquidPeakPa(int eventId) => FindEvent(eventId)?.Liquid?.PeakPa ?? 0;

    // ------------------------------------------------------------------ contact charge (spall)

    /// <summary>Where a contact charge sits: the surface cell nearest the charge and the direction into the plate
    /// (grid steps, y down).</summary>
    private sealed record ContactSite(int Cell, int Dx, int Dy);

    /// <summary>The solid surface cell nearest the charge centre (within the charge radius plus 10 cells), and the
    /// face of it that looks at the charge. Null: no solid surface near.</summary>
    private ContactSite? FindContactSite(float bX, float bY, float bR, int ccx, int ccy)
    {
        int r = (int)MathF.Ceiling(bR / W.Cell) + 10;
        float best = float.MaxValue; int bc = -1;
        for (int y = ccy - r; y <= ccy + r; y++)
            for (int x = ccx - r; x <= ccx + r; x++)
            {
                if (!W.InGrid(x, y)) continue;
                int c = W.Idx(x, y);
                if (W.Kind[c] != CellKind.Solid || !Free(c) || W.BodyAt[c] != 0) continue;
                bool surface = false;
                for (int a = 0; a < 4 && !surface; a++)
                {
                    int nx = x - Axes[a].Dx, ny = y - Axes[a].Dy;
                    surface = W.InGrid(nx, ny) && W.Kind[W.Idx(nx, ny)] != CellKind.Solid;
                }
                if (!surface) continue;
                var (wx, wy) = MatterCentre(c);
                float d = (wx - bX) * (wx - bX) + (wy - bY) * (wy - bY);
                if (d < best) { best = d; bc = c; } // scan order: ties keep the lowest index (deterministic)
            }
        if (bc < 0) return null;
        int x0 = bc % W.W, y0 = bc / W.W;
        // The open face that looks most toward the charge, seen from the matter (not the cell centre: a sub-cell
        // plate fills only part of its cell, and the charge may sit inside that cell on the empty side).
        var (mx, my) = MatterCentre(bc);
        float ux = bX - mx, uy = bY - my;
        float bestFace = float.NegativeInfinity; int fa = -1;
        for (int a = 0; a < 4; a++)
        {
            int nx = x0 - Axes[a].Dx, ny = y0 - Axes[a].Dy;
            if (!W.InGrid(nx, ny) || W.Kind[W.Idx(nx, ny)] == CellKind.Solid) continue;
            float score = -Axes[a].Dx * ux + Axes[a].Dy * uy; // world direction of the face is (-dx, +dy)
            if (score > bestFace) { bestFace = score; fa = a; }
        }
        return new ContactSite(bc, Axes[fa].Dx, Axes[fa].Dy);
    }

    /// <summary>World centre of the matter in cell c: the centre of its fill rectangle (the cell centre when full).</summary>
    private (float X, float Y) MatterCentre(int c)
    {
        int x = c % W.W, y = c / W.W;
        float sx = 0.5f * (W.Sub[4 * c] + W.Sub[4 * c + 1]), sy = 0.5f * (W.Sub[4 * c + 2] + W.Sub[4 * c + 3]);
        return (W.OX + (x + sx) * W.Cell, W.OY + (W.H - y - sy) * W.Cell);
    }

    /// <summary>
    /// Contact charge (HESH): the charge sits on the plate, so a share of its energy
    /// (<see cref="SimConfig.ContactCouplingFraction"/>) enters the plate as a compressive stress wave directly,
    /// whatever gas is (or is not) outside. The wave crosses the plate, reflects at the free back face as tension and,
    /// where that tension beats the material's dynamic spall strength, tears the back layer (the scab) off and throws
    /// it on, away from the charge. No exterior gas is involved: a charge on a hull in vacuum spalls the inner face.
    /// <para>Model, per column of the contact patch (the surface cells under the charge, within its radius):</para>
    /// <list type="bullet">
    /// <item>Loading pressure: the products at the charge's energy density, p0 = (γ - 1) E / V_charge with γ ≈ 3 for
    /// detonation products and V_charge = π R² × slab depth (capped at 50 GPa).</item>
    /// <item>Attenuation: the pulse is about as long as the charge is wide and decays as it runs, σ(x) = p0 exp(-x / R),
    /// x the plate thickness (real thickness: a partly filled cell counts its fill).</item>
    /// <item>Spall: where σ at the back face exceeds SpallStrengthFactor × tensile strength (softened by temperature,
    /// damage and bond scale) and the back face is free (not backed by more solid or the grid edge).</item>
    /// <item>Scab: about half the pulse length thick (R / 2), at least one cell, and never the whole plate when the plate
    /// is two or more cells thick. A plate one cell thick (including a sub-cell plate, such as Pulsar's ~3 mm armour
    /// on 0.15 m cells, whose thickness is its fill) has no layer to split off: the whole column under the charge is
    /// punched out and thrown, i.e. the charge breaches it.</item>
    /// <item>Speed: the free-surface velocity of the reflected pulse, v = 2 σ / (ρ c), the same direction as the wave.
    /// The scabs' kinetic energy is held to at most half the coupled energy (scaled down if needed), so the thrown
    /// matter never carries more energy than the charge put into the plate. Momentum and energy are booked as injected
    /// (the matching reaction leaves with the products).</item>
    /// <item>The rest of the coupled energy heats the plate along the patch (each cell at most to 80% of its melting
    /// point; any surplus stays with the products and is not added).</item>
    /// </list>
    /// </summary>
    private void ContactSpall(SimEvent ev, BlastSpec b, ContactSite site)
    {
        MarkContact(ev);
        float eta = Math.Clamp(Cfg.ContactCouplingFraction, 0, 1);
        float eC = (float)b.EnergyJ * eta;
        ev.ContactJ = eC;
        if (eC <= 0) return;
        float R = Math.Max((float)b.RadiusM, 0.5f * W.Cell);
        float vCharge = MathF.PI * R * R * W.Depth;
        float p0 = Math.Min(50e9f, 2 * (float)b.EnergyJ / vCharge);
        int dx = site.Dx, dy = site.Dy, tx = -dy, ty = dx;
        int x0 = site.Cell % W.W, y0 = site.Cell / W.W;
        float bX = (float)b.CenterXM, bY = (float)b.CenterYM;
        bool SurfaceCell(int x, int y)
        {
            if (!W.InGrid(x, y) || !W.InGrid(x - dx, y - dy)) return false;
            int c = W.Idx(x, y);
            return W.Kind[c] == CellKind.Solid && Free(c) && W.BodyAt[c] == 0 && W.Kind[W.Idx(x - dx, y - dy)] != CellKind.Solid;
        }
        // The patch: the surface strip under the charge, contiguous from the contact cell, within the charge radius.
        var patch = new List<(int X, int Y)> { (x0, y0) };
        float reach = R + 0.5f * W.Cell;
        for (int dir = -1; dir <= 1; dir += 2)
            for (int s = dir; ; s += dir)
            {
                int px = x0 + s * tx, py = y0 + s * ty;
                if (!SurfaceCell(px, py)) break;
                var (wx, wy) = W.Centre(px, py);
                if ((wx - bX) * (wx - bX) + (wy - bY) * (wy - bY) > reach * reach) break;
                patch.Add((px, py));
            }
        patch.Sort((p, q) => W.Idx(p.X, p.Y).CompareTo(W.Idx(q.X, q.Y)));

        int maxK = Math.Max(LegacyWallCells, Cfg.BlastWallMaxCells);
        var columnCells = new List<int>();
        var spall = new List<int>();
        var spallV = new Dictionary<int, float>();
        foreach (var (px, py) in patch)
        {
            // Through the thickness.
            var col = new List<int>();
            float t = 0, sig = float.MaxValue;
            int qx = px, qy = py;
            while (W.InGrid(qx, qy) && col.Count < maxK)
            {
                int q = W.Idx(qx, qy);
                if (W.Kind[q] != CellKind.Solid || !Free(q) || W.BodyAt[q] != 0) break;
                var md = Mats[W.Mat[q]];
                float fill = W.Mass[q] / Math.Max(1e-30f, md.Density * W.CellVolume);
                t += Math.Min(1, fill) * W.Cell;
                sig = Math.Min(sig, Cfg.SpallStrengthFactor * md.TensilePa * md.StrengthScale(CellT(q)) *
                                    Math.Max(0.05f, W.BondScale[q] > 0 ? W.BondScale[q] : 1) * (1 - W.Damage[q]));
                col.Add(q);
                qx += dx; qy += dy;
            }
            columnCells.AddRange(col);
            bool backFree = W.InGrid(qx, qy) && W.Kind[W.Idx(qx, qy)] != CellKind.Solid;
            if (col.Count == 0 || !backFree) continue;
            float sBack = p0 * MathF.Exp(-t / R);
            if (sBack <= sig) continue;
            int layer = col.Count == 1 ? 1 : Math.Clamp((int)MathF.Round(0.5f * R / W.Cell), 1, col.Count - 1);
            var back = Mats[W.Mat[col[^1]]];
            float v = 2 * sBack / Math.Max(1, back.Density * back.SoundSpeed);
            for (int k = col.Count - layer; k < col.Count; k++) { spall.Add(col[k]); spallV[col[k]] = v; }
        }

        // Kinetic energy of the scabs, held to half the coupled energy.
        double ke = 0;
        foreach (int c in spall) ke += 0.5 * W.Mass[c] * spallV[c] * spallV[c];
        float vScale = ke > 0.5 * eC ? (float)Math.Sqrt(0.5 * eC / ke) : 1;
        if (vScale < 1) { ke *= vScale * vScale; foreach (int c in spall) spallV[c] *= vScale; }

        // Heat along the patch (shock heating), capped below melting.
        float heat = (float)(eC - ke);
        double mCol = 0;
        foreach (int c in columnCells) mCol += W.Mass[c];
        if (heat > 0 && mCol > 0)
            foreach (int c in columnCells)
            {
                var md = Mats[W.Mat[c]];
                float want = (float)(heat * W.Mass[c] / mCol);
                float room = Math.Max(0, W.Mass[c] * md.CondensedEFromT(0.8f * md.MeltK) - W.Energy[c]);
                float de = Math.Min(want, room);
                if (de <= 0) continue;
                W.Energy[c] += de;
                InjEnergy += de;
            }
        if (spall.Count == 0) { Version++; return; }

        // Tear the scabs off: every bond from a scab cell to a cell outside it, then free them as bodies.
        var inSpall = new HashSet<int>(spall);
        foreach (int c in spall)
        {
            int x = c % W.W, y = c / W.W;
            for (int d = 0; d < 8; d++)
            {
                if ((W.Bonds[c] & (1 << d)) == 0) continue;
                int nx = x + World.DX[d], ny = y + World.DY[d];
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (inSpall.Contains(j)) continue;
                W.SetBond(c, d, false);
                AddBrokenWeight(W.Comp[c], 1); AddBrokenWeight(W.Comp[j], 1);
                BondsBroken++;
            }
            W.Flags[c] &= ~CellFlags.Anchored;
        }
        _topologyVersion++;
        spall.Sort();
        float nwx = dx, nwy = -dy; // world direction of the wave (grid y is down)
        foreach (int c in spall)
        {
            if (W.Kind[c] != CellKind.Solid) continue; // already part of a freed scab
            // The scab's momentum: its cells (bonded together, all inside the spall set) at their own speeds.
            double m = 0, p = 0;
            var seen = new HashSet<int> { c };
            var st = new Stack<int>();
            st.Push(c);
            while (st.Count > 0)
            {
                int q = st.Pop();
                m += W.Mass[q]; p += W.Mass[q] * spallV[q];
                int x = q % W.W, y = q / W.W;
                for (int d = 0; d < 8; d++)
                {
                    if ((W.Bonds[q] & (1 << d)) == 0) continue;
                    int nx = x + World.DX[d], ny = y + World.DY[d];
                    if (!W.InGrid(nx, ny)) continue;
                    int j = W.Idx(nx, ny);
                    if (W.Kind[j] == CellKind.Solid && seen.Add(j)) st.Push(j);
                }
            }
            var body = FreeStaticClusterToBody(c);
            if (body == null) continue;
            float v = m > 0 ? (float)(p / m) : 0;
            body.Vx = v * nwx; body.Vy = v * nwy;
            body.Sleeping = false;
            InjEnergy += body.KineticEnergy;
            InjPx += body.Mass * body.Vx; InjPy += body.Mass * body.Vy;
            InjL += body.Mass * (body.X * body.Vy - body.Y * body.Vx);
            ev.SpallKineticJ += body.KineticEnergy;
            ev.SpallBodies++; ev.SpallCells += body.Count;
            ev.Related.Add(body.Id);
            GrowBox(ev, body.X, body.Y);
        }
        Version++;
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
    /// A wall is a run of anchored solid cells with pressurised gas (or a blast-loaded liquid) on one face. Each run (a
    /// strip of the wall between supports: where it meets another wall, or a free edge at an opening) is checked as a
    /// beam in bending: plastic collapse of a strip fixed at both ends at Δp = 4 σ_y t² / L² (cantilever from one
    /// support: σ_y t² / 2 L²). A strip with no in-plane support at either end (a free-standing plate, held to the
    /// frame only through its own anchoring: bolted or riveted at its ends, which carries shear but no moment) is
    /// simply supported: Δp = 2 σ_y t² / L², and fails with one hinge in the middle. Where a strip runs out of the grid
    /// it continues beyond, so the grid edge is a support. The thickness t is the real wall thickness, however thick.
    /// Walls are taken to carry at least 1.5× the pressure difference they held when the first blast was launched
    /// (a hull carries its cabin pressure by membrane action, which a bending strip does not see). Beyond that the
    /// strip breaks at its supports and in the middle, and its pieces become bodies the gas then pushes (the gas
    /// pressure delivers their impulse, so no extra kick is added).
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
        var liqTouched = design ? null : BuildLiquidLoads();
        _liqOn = liqTouched != null;
        try { ScanPanelsCore(design, blast); }
        finally
        {
            if (liqTouched != null) foreach (int c in liqTouched) _liqP[c] = 0;
            _liqOn = false;
        }
    }

    private void ScanPanelsCore(bool design, SimEvent? blast)
    {
        var visited = new HashSet<(int, int)>();
        var failures = new List<(List<int> Cells, int SMin, int SMax, bool FixA, bool FixB, int Dx, int Dy, int Tx, int Ty, int Start, int Thick)>();
        int maxK = Math.Max(LegacyWallCells, Cfg.BlastWallMaxCells);
        for (int c = 0; c < W.N; c++)
        {
            if (W.Kind[c] != CellKind.Solid || (W.Flags[c] & CellFlags.Anchored) == 0 || !Free(c)) continue;
            int x = c % W.W, y = c / W.W;
            for (int a = 0; a < 4; a++)
            {
                var (dx, dy) = Axes[a];
                // gas (or a loaded liquid) on the high side at c - n
                int hx = x - dx, hy = y - dy;
                if (!W.InGrid(hx, hy)) continue;
                int hc = W.Idx(hx, hy);
                if (LiquidLoad(hc) <= 0 && (!GasOpen(hc) || Gas.Total[hc] <= 0)) continue;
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
                        // The wall runs on past the grid edge: supported there.
                        if (!W.InGrid(px, py)) { if (dir < 0) fixA = true; else fixB = true; break; }
                        int pc = W.Idx(px, py);
                        bool solid = W.Kind[pc] == CellKind.Solid && (W.Flags[pc] & CellFlags.Anchored) != 0;
                        int ghx = px - dx, ghy = py - dy;
                        bool gas = W.InGrid(ghx, ghy) && (GasOpen(W.Idx(ghx, ghy)) || LiquidLoad(W.Idx(ghx, ghy)) > 0);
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
                    int hi = W.Idx(px - dx, py - dy);
                    float pLiq = LiquidLoad(hi);
                    float pHigh = pLiq > 0 ? pLiq : GasPressure(hi);
                    // Through the thickness to the low side (the whole wall, however thick).
                    int k = 0; float tFill = 0, sig = float.MaxValue;
                    int qx = px, qy = py;
                    while (W.InGrid(qx, qy) && k < maxK)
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
                    // Out of the grid: the exterior, unless the solid ran deeper than a wall ever was (ground).
                    if (!W.InGrid(qx, qy)) pLow = k > LegacyWallCells ? pHigh : ExteriorPressureAt(qx - dx, qy - dy, dx, dy, pHigh);
                    else
                    {
                        int q = W.Idx(qx, qy);
                        float qLiq = LiquidLoad(q);
                        pLow = GasOpen(q) ? (Gas.Total[q] > 0 ? GasPressure(q) : 0) : qLiq > 0 ? qLiq : pHigh; // backed: no load
                    }
                    float dp = pHigh - pLow;
                    if (design) _designDp![pc] = (float)Math.Max(_designDp[pc], dp);
                    sumDp += dp; sumT += tFill; sumSig += sig == float.MaxValue ? 0 : sig; sumDesign += _designDp![pc];
                    n++;
                }
                if (design || n == 0) continue;
                float L = n * W.Cell, t = sumT / n, sigma = sumSig / n, dpm = sumDp / n;
                float pc0 = fixA && fixB ? 4 * sigma * t * t / (L * L)
                          : fixA || fixB ? sigma * t * t / (2 * L * L)
                          : 2 * sigma * t * t / (L * L); // free-standing: simply supported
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
        // Hinge planes: between s and s+1 at the supports and in the middle (fixed-fixed, or simply supported when the
        // strip has no in-plane support at either end).
        var hinges = new List<int>();
        if (fixA) hinges.Add(sMin - 1);
        if (fixB) hinges.Add(sMax);
        int mid = fixA == fixB ? (sMin + sMax) / 2 : int.MinValue;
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

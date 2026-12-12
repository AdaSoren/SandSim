using System;
using System.Collections.Generic;
using SandSim.Core.Harness;

namespace SandSim.Core.Sim;

/// <summary>The slow layer: everything not owned by an event. Bodies released by events, loose bodies.</summary>
public sealed partial class Simulation
{
    /// <summary>Wall-clock ticks spent in the slow layer: structure, gas, chemistry + blast loads, loose matter, thermal.</summary>
    public readonly long[] SlowTicks = new long[5];

    private (int, float) StepSlowLayer(double t0, double tEnd)
    {
        int n = 0;
        float minDt = float.PositiveInfinity;
        long ps0 = SimProf.Now();
        FoldDebris();
        for (int bi = 0; bi < Bodies.Count; bi++)
        {
            var b = Bodies[bi];
            if (b.EventId != 0 || b.Sleeping) { if (b.EventId == 0) b.Clock = tEnd; continue; }
            if (b.Clock < t0) b.Clock = t0;
            int guard = 0;
            while (b.Clock < tEnd - 1e-15)
            {
                // Float trial: the sub-step that lands on tEnd and the clock advance stay double.
                double remaining = tEnd - b.Clock;
                double h = remaining;
                float vmax = b.MaxPointSpeed;
                if (vmax > 1e-12f) h = Math.Min(h, 0.5f * W.Cell / vmax);
                var (gx, gy) = GravityAt(b.X, b.Y);
                float g = MathF.Sqrt(gx * gx + gy * gy);
                if (g > 0) h = Math.Min(h, MathF.Sqrt(W.Cell / g));
                if (vmax <= 1e-12f && g == 0) { b.Clock = tEnd; break; }
                if (++guard > Cfg.MaxEventSubSteps) throw new SimAbortException($"slow body {b.Id} took more than {Cfg.MaxEventSubSteps} sub-steps " +
                    $"({b.Kind}, {b.Count} cells of {Mats[b.DominantMaterial()].Name}, phase {(b.Count > 0 ? b.CKind[0] : 0)}, m {b.Mass:E3} kg, v ({b.Vx:E2}, {b.Vy:E2}) m/s, omega {b.Omega:E2}, radius {b.Radius:E2}, inertia {b.Inertia:E2}, contact {b.InContact})");
                bool alive = StepBodyOnce(b, (float)h, null);
                Trace($"slow body {b.Id}");
                n++; minDt = Math.Min(minDt, (float)h);
                b.Clock += h;
                if (!alive || !Bodies.Contains(b)) { bi--; break; }
                if (b.EventId != 0) break; // became part of an event (hit something hard)
                // Sleep: slow and resting on something.
                if (b.InContact && b.MaxPointSpeed < Cfg.QuietSpeedMs * 10)
                {
                    if (++b.QuietSteps > 30)
                    {
                        float ke = b.KineticEnergy;
                        b.Vx = b.Vy = b.Omega = 0;
                        if (b.Count > 0) b.E[0] += ke;
                        b.Sleeping = true;
                        b.Clock = tEnd;
                        break;
                    }
                }
                else b.QuietSteps = 0;
            }
        }
        SimProf.Add(2, ps0);
        long k0 = System.Diagnostics.Stopwatch.GetTimestamp();
        CheckStrapHolds();
        CheckStructure(tEnd);
        Trace("structure");
        long k1 = System.Diagnostics.Stopwatch.GetTimestamp();
        // Gas, loose matter and heat.
        var (gn, gd) = StepGas(tEnd);
        Trace("gas");
        long k2 = System.Diagnostics.Stopwatch.GetTimestamp();
        StepChemistry((float)(tEnd - t0));
        Trace("chemistry");
        StepDust((float)(tEnd - t0));
        Trace("dust");
        CheckBlastLoads();
        long k3 = System.Diagnostics.Stopwatch.GetTimestamp();
        n += gn; minDt = Math.Min(minDt, gd);
        StepLoose((float)(tEnd - t0));
        Trace("loose");
        long k4 = System.Diagnostics.Stopwatch.GetTimestamp();
        n += StepThermal(tEnd);
        Trace("thermal");
        long k5 = System.Diagnostics.Stopwatch.GetTimestamp();
        SimProf.AddTicks(3, k1 - k0); SimProf.AddTicks(4, k2 - k1); SimProf.AddTicks(5, k3 - k2); SimProf.AddTicks(6, k4 - k3); SimProf.AddTicks(7, k5 - k4);
        SlowTicks[0] += k1 - k0; SlowTicks[1] += k2 - k1; SlowTicks[2] += k3 - k2; SlowTicks[3] += k4 - k3; SlowTicks[4] += k5 - k4;
        return (n, minDt);
    }

    /// <summary>M6c (speed): small loose debris stops being stepped. A slow-layer body under DebrisFoldMassKg, and the
    /// smallest bodies under DebrisCapMaxMassKg once more than MaxLooseBodies move, come to rest where they are: their
    /// kinetic energy becomes heat in their cells and their momentum (and angular momentum) goes to the anchor, as for
    /// any matter that sleeps. They wake like any sleeping body when something hits them. A realism trade.</summary>
    private void FoldDebris()
    {
        if (Cfg.DebrisFoldMassKg <= 0 && Cfg.MaxLooseBodies <= 0) return;
        List<Body>? capList = null;
        int awake = 0;
        List<Body>? toDust = null;
        foreach (var b in Bodies)
        {
            if (b.EventId != 0 || b.Sleeping || b.Kind == BodyKind.Projectile || b.Count == 0) continue;
            // Dust: a body that would freeze in mid-air becomes suspended dust (Simulation.Dust.cs) when it can.
            if (b.Mass < Cfg.DebrisFoldMassKg) { if (b.Mass < Cfg.DustMaxMassKg && DustableBody(b)) (toDust ??= new()).Add(b); else FoldBody(b); continue; }
            awake++;
            if (b.Mass < Cfg.DebrisCapMaxMassKg) (capList ??= new()).Add(b);
        }
        if (toDust != null) foreach (var b in toDust) BodyToDust(b);
        if (Cfg.MaxLooseBodies <= 0 || awake <= Cfg.MaxLooseBodies || capList == null) return;
        capList.Sort((a, b) => a.Mass != b.Mass ? a.Mass.CompareTo(b.Mass) : a.Id.CompareTo(b.Id));
        for (int k = 0; k < capList.Count && awake > Cfg.MaxLooseBodies; k++, awake--)
            if (!(capList[k].Mass < Cfg.DustMaxMassKg && BodyToDust(capList[k]))) FoldBody(capList[k]);
    }

    private void FoldBody(Body b)
    {
        float ke = b.KineticEnergy;
        float px = b.Mass * b.Vx, py = b.Mass * b.Vy;
        AnchorPx += px; AnchorPy += py; AnchorL += b.Inertia * b.Omega + b.X * py - b.Y * px;
        if (b.Mass > 0) for (int k = 0; k < b.Count; k++) b.E[k] += ke * b.M[k] / b.Mass;
        b.Vx = b.Vy = b.Omega = 0;
        b.Sleeping = true;
        DebrisFolded++;
    }

    public int DebrisFolded;
    public int BodiesUnjammed;

    // ------------------------------------------------------------------ pieces of later milestones

    /// <summary>Move the gas of cell c to the nearest cell that can hold gas (condensed matter is being put in c).</summary>
    private void DisplaceGas(int c)
    {
        int x = c % W.W, y = c / W.W;
        for (int r = 1; r <= 3; r++)
            for (int dy = -r; dy <= r; dy++)
                for (int dx = -r; dx <= r; dx++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                    int nx = x + dx, ny = y + dy;
                    if (!W.InGrid(nx, ny)) continue;
                    int j = W.Idx(nx, ny);
                    if (W.Kind[j] != CellKind.Empty) continue;
                    for (int s = 0; s < Gas.Species.Count; s++) { Gas.Rho[s][j] += Gas.Rho[s][c]; Gas.Rho[s][c] = 0; }
                    Gas.Total[j] += Gas.Total[c]; Gas.En[j] += Gas.En[c]; Gas.Mx[j] += Gas.Mx[c]; Gas.My[j] += Gas.My[c];
                    if (Gas.HomeComp[j] == 0) Gas.HomeComp[j] = Gas.HomeComp[c];
                    // Momentum about the origin moves with the cell centre: book the (tiny) difference.
                    var (cx0, cy0) = W.Centre(x, y); var (cx1, cy1) = W.Centre(nx, ny);
                    InjL += (cx1 - cx0) * Gas.My[c] - (cy1 - cy0) * Gas.Mx[c];
                    Gas.Total[c] = 0; Gas.En[c] = 0; Gas.Mx[c] = 0; Gas.My[c] = 0;
                    WakeGas(j);
                    return;
                }
        // No room nearby: the gas stays and shares the cell (it is still counted).
    }

    // ------------------------------------------------------------------ paint (an external input, booked)

    public int Paint(in PaintOp op)
    {
        int changed = 0;
        int r = Math.Max(0, op.RadiusCells);
        if (_rebasePending.Count > 0 && PaintDisturbsPending(op, r)) FlushRebaseline();
        var comps = new HashSet<int>();
        var painted = new List<int>();
        for (int y = op.CenterY - r; y <= op.CenterY + r; y++)
            for (int x = op.CenterX - r; x <= op.CenterX + r; x++)
            {
                if (!W.InGrid(x, y)) continue;
                int dx = x - op.CenterX, dy = y - op.CenterY;
                if (dx * dx + dy * dy > r * r) continue;
                int i = W.Idx(x, y);
                if (W.TileOwner[W.TileOf(x, y)] != 0 || W.BodyAt[i] != 0) continue; // event regions and bodies are not paintable
                switch (op.Kind)
                {
                    case PaintKind.SetMaterial:
                    {
                        int m = op.MaterialId;
                        if (m < 0 || m >= Mats.Count) continue;
                        var place = ResolvePlacement(m, op.Placement);
                        if (place == PaintPlacement.Dust)
                        {
                            if (PaintDust(i, m, op.DustKgM3)) changed++;
                            continue;
                        }
                        int comp = op.ComponentId > 0 ? op.ComponentId : W.Comp[i] > 0 ? W.Comp[i] : Gas.HomeComp[i];
                        var (m0, e0) = CellContent(i);
                        RemoveCellContent(i);
                        if (m != 0)
                        {
                            var md = Mats[m];
                            PlaceCondensed(i, m, md.DefaultPlacementK(AmbientK), (short)comp,
                                place == PaintPlacement.Loose ? BondKind.None : BondKind.Structure, out _);
                            if (W.Kind[i] == CellKind.Empty) Gas.HomeComp[i] = (short)comp;
                            painted.Add(i);
                        }
                        // A fresh cell is at rest and has not started to fall yet.
                        W.Vx[i] = 0; W.Vy[i] = 0;
                        if (_travel.Length == W.N) _travel[i] = 0;
                        var (m1, e1) = CellContent(i);
                        InjMass += m1 - m0; InjEnergy += e1 - e0;
                        if (comp > 0) comps.Add(comp);
                        changed++;
                        break;
                    }
                    case PaintKind.SetVacuum:
                    {
                        var (m0, e0) = CellContent(i);
                        if (m0 <= 0) continue;
                        RemoveCellContent(i);
                        InjMass -= m0; InjEnergy -= e0;
                        changed++;
                        break;
                    }
                    case PaintKind.AddHeat:
                    {
                        float de = 0;
                        if (W.Mass[i] > 0)
                        {
                            var md = Mats[W.Mat[i]];
                            float t = md.TemperatureFromE(W.Energy[i] / W.Mass[i]);
                            float t1 = Math.Max(1, t + (float)op.DeltaTemperatureK);
                            float e1 = W.Mass[i] * md.CondensedEFromT(t1);
                            de += e1 - W.Energy[i];
                            W.Energy[i] = e1;
                            W.PeakT[i] = (float)Math.Max(W.PeakT[i], t1);
                        }
                        if (Gas.Total[i] > 0)
                        {
                            float t = GasTemperature(i);
                            float t1 = Math.Max(1, t + (float)op.DeltaTemperatureK);
                            float eg = 0;
                            for (int s = 0; s < Gas.Species.Count; s++) eg += Gas.Rho[s][i] * Mats[Gas.Species[s]].CvGas * (t1 - t);
                            Gas.En[i] += eg; de += eg;
                            WakeGas(i);
                        }
                        if (de == 0) continue;
                        InjEnergy += de;
                        changed++;
                        break;
                    }
                    case PaintKind.Spark:
                    {
                        float tS = op.DeltaTemperatureK > 0 ? (float)op.DeltaTemperatureK : Cfg.SparkTemperatureK;
                        var (m0, e0) = CellContent(i);
                        if (m0 <= 0) continue;
                        if (W.Mass[i] > 0)
                        {
                            var md = Mats[W.Mat[i]];
                            // A spark lights fuel; it does not melt a steel wall: other matter stops short of melting.
                            float tc = md.Fuel ? tS : Math.Min(tS, md.MeltK - 1);
                            float e1 = W.Mass[i] * md.CondensedEFromT(tc);
                            // a charring fuel (wood) gets just enough to pyrolyse: its gas lights in the hot spark
                            if (md.CharFraction > 0) e1 = Math.Max(e1, W.Mass[i] * PyrolysisEnergyPerKg(md) * 1.001f);
                            if (e1 > W.Energy[i]) { W.Energy[i] = e1; W.PeakT[i] = Math.Max(W.PeakT[i], md.TemperatureFromE(e1 / W.Mass[i])); }
                        }
                        if (Gas.Total[i] > 0)
                        {
                            float t = GasTemperature(i);
                            if (t < tS)
                            {
                                float eg = 0;
                                for (int s = 0; s < Gas.Species.Count; s++)
                                    if (Gas.Rho[s][i] > 0) eg += Gas.Rho[s][i] * Mats[Gas.Species[s]].CvGas * (tS - t);
                                Gas.En[i] += eg;
                                WakeGas(i);
                            }
                        }
                        var (m1, e1c) = CellContent(i);
                        if (e1c == e0) continue;
                        InjEnergy += e1c - e0;
                        MarkSpark(i);
                        changed++;
                        break;
                    }
                    case PaintKind.SetComponent:
                    {
                        if (W.Kind[i] == CellKind.Empty && Gas.Total[i] <= 0) continue;
                        int old = W.Kind[i] != CellKind.Empty ? W.Comp[i] : Gas.HomeComp[i];
                        if (W.Kind[i] != CellKind.Empty) W.Comp[i] = (short)op.ComponentId; else Gas.HomeComp[i] = (short)op.ComponentId;
                        if (old > 0) comps.Add(old);
                        if (op.ComponentId > 0) comps.Add(op.ComponentId);
                        changed++;
                        break;
                    }
                }
            }
        // New solids bond by the same rule as scene load (brief B7): structure / strap cells bond to their neighbours.
        foreach (int i in painted)
        {
            NoteCharCell(i); // painted char (carbon) can burn
            if (W.Kind[i] != CellKind.Solid) continue;
            int x = i % W.W, y = i / W.W;
            var ka = KindOfCell(i);
            for (int d = 0; d < 8; d++)
            {
                int nx = x + World.DX[d], ny = y + World.DY[d];
                if (!W.InGrid(nx, ny)) continue;
                int j = W.Idx(nx, ny);
                if (W.Kind[j] != CellKind.Solid) continue;
                if (BondRule(ka, W.Comp[i], KindOfCell(j), W.Comp[j])) W.SetBond(i, d, true);
            }
        }
        if (comps.Count > 0) DeferRebaseline(comps); // baseline taken before it is next read (Simulation.Health.cs)
        if (changed > 0)
        {
            _topologyVersion++;
            for (int y = op.CenterY - r - 1; y <= op.CenterY + r + 1; y++)
                for (int x = op.CenterX - r - 1; x <= op.CenterX + r + 1; x++)
                    if (W.InGrid(x, y)) GasWakeCell(W.Idx(x, y));
        }
        if (changed > 0) Version++;
        return changed;
    }

    /// <summary>
    /// Would this paint change a component whose baseline is still pending, without authoring it again (so the
    /// pending baseline must be taken first)? Looks at every cell the paint can touch, including where it can push
    /// gas (3 cells out), and compares with the components the paint itself rebaselines.
    /// </summary>
    private bool PaintDisturbsPending(in PaintOp op, int r)
    {
        if (op.Kind == PaintKind.SetComponent) return true;
        var authored = new HashSet<int>();
        if (op.Kind == PaintKind.SetMaterial && op.MaterialId >= 0 && op.MaterialId < Mats.Count
            && ResolvePlacement(op.MaterialId, op.Placement) != PaintPlacement.Dust)
        {
            for (int y = op.CenterY - r; y <= op.CenterY + r; y++)
                for (int x = op.CenterX - r; x <= op.CenterX + r; x++)
                {
                    if (!W.InGrid(x, y)) continue;
                    int dx = x - op.CenterX, dy = y - op.CenterY;
                    if (dx * dx + dy * dy > r * r) continue;
                    int i = W.Idx(x, y);
                    if (W.TileOwner[W.TileOf(x, y)] != 0 || W.BodyAt[i] != 0) continue;
                    int comp = op.ComponentId > 0 ? op.ComponentId : W.Comp[i] > 0 ? W.Comp[i] : Gas.HomeComp[i];
                    if (comp > 0) authored.Add(comp);
                }
        }
        int pad = r + 3;
        for (int y = op.CenterY - pad; y <= op.CenterY + pad; y++)
            for (int x = op.CenterX - pad; x <= op.CenterX + pad; x++)
            {
                if (!W.InGrid(x, y)) continue;
                int i = W.Idx(x, y);
                int a = W.Comp[i], b = Gas.HomeComp[i];
                if (a > 0 && !authored.Contains(a) && _rebasePending.Contains(a)) return true;
                if (b > 0 && !authored.Contains(b) && _rebasePending.Contains(b)) return true;
            }
        return false;
    }

    /// <summary>The placement a SetMaterial paint uses (Auto resolved). A dust (particulate) material is never an
    /// anchored solid: Solid means Dust for it, Loose means a loose cell of its source material.</summary>
    public PaintPlacement ResolvePlacement(int m, PaintPlacement requested)
    {
        if (m <= 0 || m >= Mats.Count) return PaintPlacement.Solid;
        var md = Mats[m];
        float t = md.DefaultPlacementK(AmbientK);
        bool fluid = md.IsGasAt(t) || t >= md.MeltK;
        bool hasDust = md.Particulate || md.DustId > 0;
        switch (requested)
        {
            case PaintPlacement.Auto:
                if (md.Particulate) return PaintPlacement.Dust;
                return fluid ? PaintPlacement.Loose : PaintPlacement.Solid;
            case PaintPlacement.Solid:
                return md.Particulate ? PaintPlacement.Dust : PaintPlacement.Solid;
            case PaintPlacement.Dust:
                return hasDust ? PaintPlacement.Dust : PaintPlacement.Loose; // no dust twin (water, gases): natural state
            default:
                return PaintPlacement.Loose;
        }
    }

    /// <summary>Default dust added per brush stroke (kg/m^3) when PaintOp.DustKgM3 is 0.</summary>
    public const float PaintDustKgM3 = 0.5f;

    /// <summary>Paint dust: add the dust of material m, suspended in the gas of cell i (only a cell that holds gas or
    /// vacuum, not condensed matter), at rest, at the gas temperature (ambient in vacuum). Booked as injected.</summary>
    private bool PaintDust(int i, int m, double kgM3)
    {
        if (!GasOpenRaw(i)) return false;
        var md = Mats[m];
        int dust = md.Particulate ? m : md.DustId;
        if (dust <= 0) return false;
        float t = Gas.Total[i] > 0 ? GasTemperature(i) : md.DefaultPlacementK(AmbientK);
        if (!float.IsFinite(t) || t <= 0) t = AmbientK;
        float dm = (float)(kgM3 > 0 ? kgM3 : PaintDustKgM3) * W.CellVolume;
        var (m0, e0) = CellContent(i);
        // Keep the gas temperature: the cell's kinetic energy is spread over more mass, so add the internal part only
        // after taking the old kinetic energy out and putting the new one back.
        float tot = Gas.Total[i];
        float ke0 = tot > 0 ? 0.5f * (Gas.Mx[i] * Gas.Mx[i] + Gas.My[i] * Gas.My[i]) / tot : 0;
        int slot = Gas.Slot(dust);
        Gas.Rho[slot][i] += dm; Gas.Total[i] += dm;
        float ke1 = 0.5f * (Gas.Mx[i] * Gas.Mx[i] + Gas.My[i] * Gas.My[i]) / Gas.Total[i];
        Gas.En[i] += dm * Mats[dust].GasEFromT(t) + (ke1 - ke0);
        WakeGas(i);
        var (m1, e1) = CellContent(i);
        InjMass += m1 - m0; InjEnergy += e1 - e0;
        return true;
    }

    // ------------------------------------------------------------------ spark marks (drawn bright for a short time)

    private readonly List<(int Cell, double Until)> _sparks = new();

    /// <summary>How long a spark mark stays bright (sim seconds).</summary>
    public const double SparkGlowS = 0.2;

    private void MarkSpark(int i)
    {
        for (int k = 0; k < _sparks.Count; k++) if (_sparks[k].Cell == i) { _sparks[k] = (i, Time + SparkGlowS); return; }
        _sparks.Add((i, Time + SparkGlowS));
    }

    /// <summary>Cells (base grid index) still glowing from a spark; old marks are dropped.</summary>
    public void ReadSparks(List<int> dest)
    {
        _sparks.RemoveAll(s => s.Until < Time);
        foreach (var s in _sparks) dest.Add(s.Cell);
    }

    /// <summary>The bond kind a grid cell was made with (scene load or paint): anchored straps, anchored structure,
    /// unanchored solids as free, granular / liquid as none.</summary>
    private BondKind KindOfCell(int i)
    {
        if (W.Kind[i] != CellKind.Solid) return BondKind.None;
        if ((W.Flags[i] & CellFlags.Strap) != 0) return BondKind.Strap;
        if ((W.Flags[i] & CellFlags.Anchored) != 0) return BondKind.Structure;
        return BondKind.Free;
    }

    /// <summary>Mass and total energy (internal + kinetic + potential) of everything in base cell i.</summary>
    private (float M, float E) CellContent(int i)
    {
        float m = W.Mass[i] + Gas.Total[i];
        float e = W.Energy[i] + Gas.En[i];
        if (W.Kind[i] is CellKind.Granular or CellKind.Liquid) e += 0.5f * W.Mass[i] * ((float)W.Vx[i] * W.Vx[i] + (float)W.Vy[i] * W.Vy[i]);
        if (HasGravity && m > 0) { var (cx, cy) = W.Centre(i % W.W, i / W.W); e += m * PotentialAt(cx, cy); }
        return (m, e);
    }

    private void RemoveCellContent(int i)
    {
        if (W.Kind[i] != CellKind.Empty) W.ClearCell(i);
        if (Gas.Total[i] > 0)
        {
            var (cx, cy) = W.Centre(i % W.W, i / W.W);
            // Momentum removed with the gas is an external change.
            InjPx -= Gas.Mx[i]; InjPy -= Gas.My[i]; InjL -= cx * Gas.My[i] - cy * Gas.Mx[i];
            Gas.ClearCell(i);
        }
    }
}

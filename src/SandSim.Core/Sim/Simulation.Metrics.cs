using System;
using System.Collections.Generic;
using SandSim.Core.Harness;

namespace SandSim.Core.Sim;

public sealed partial class Simulation
{
    /// <summary>Mass-weighted velocity of everything in a view cell (bodies, particles, moving cells, gas).</summary>
    public (float Vx, float Vy) CellVelocity(int x, int y)
    {
        int c = W.Idx(x, y);
        float m = 0, px = 0, py = 0;
        if (W.Mass[c] > 0) { m += W.Mass[c]; px += W.Mass[c] * W.Vx[c]; py += W.Mass[c] * W.Vy[c]; }
        if (Gas.Total[c] > 0) { m += Gas.Total[c]; px += Gas.Mx[c]; py += Gas.My[c]; }
        int bid = W.BodyAt[c];
        if (bid != 0 && FindBody(bid) is { } b)
        {
            var (wx, wy) = W.Centre(x, y);
            float vx = b.Vx - b.Omega * (wy - b.Y), vy = b.Vy + b.Omega * (wx - b.X);
            m += b.Mass; px += b.Mass * vx; py += b.Mass * vy;
        }
        for (int i = 0; i < P.Count; i++)
        {
            if ((P.Flags[i] & PFlags.Dead) != 0) continue;
            if (!W.CellAt(P.X[i], P.Y[i], out int cx, out int cy) || cx != x || cy != y) continue;
            m += P.M[i]; px += P.M[i] * P.Vx[i]; py += P.M[i] * P.Vy[i];
        }
        return m > 0 ? (px / m, py / m) : (0, 0);
    }

    /// <summary>Refinement factor (particles per view-cell edge) at a view cell: 1 outside event regions.</summary>
    public int RefineFactorAt(int x, int y)
    {
        if (W.TileOwner[W.TileOf(x, y)] == 0) return 1;
        float s = float.MaxValue;
        for (int i = 0; i < P.Count; i++)
        {
            if ((P.Flags[i] & PFlags.Dead) != 0) continue;
            if (!W.CellAt(P.X[i], P.Y[i], out int cx, out int cy) || cx != x || cy != y) continue;
            s = Math.Min(s, P.S[i]);
        }
        return s == float.MaxValue ? 1 : Math.Max(1, (int)MathF.Round(W.Cell / s));
    }

    public long BondsTotal()
    {
        long n = W.CountBonds();
        for (int k = 0; k < B.Count; k++) if (B.Alive[k]) n++;
        foreach (var b in Bodies)
        {
            long s = 0;
            for (int k = 0; k < b.Count; k++) s += System.Numerics.BitOperations.PopCount(b.Bonds[k]);
            n += s / 2;
        }
        return n;
    }

    public void ReadMetrics(IDictionary<string, double> dest)
    {
        var (px, py, l) = Momentum();
        dest[MetricKeys.MomentumX] = px;
        dest[MetricKeys.MomentumY] = py;
        dest[MetricKeys.AngularMomentum] = l;
        dest[MetricKeys.InjectedMomentumX] = InjPx;
        dest[MetricKeys.InjectedMomentumY] = InjPy;
        dest["injected_angular_momentum_kgm2s"] = InjL;
        dest["anchor_momentum_x_kgms"] = AnchorPx;
        dest["anchor_momentum_y_kgms"] = AnchorPy;
        dest["gas_active_tiles"] = ActiveGasTileCount;
        if (_ambOn)
        {
            dest["ambient_gas_faces"] = AmbientGasFaces; dest["ambient_wall_faces"] = AmbientWallFaces; dest["ambient_vacuum_faces"] = AmbientVacuumFaces;
            dest["ambient_rows_levelled"] = AmbientRowsLevelled; dest["ambient_faces_unbalanced"] = AmbientFacesUnbalanced;
            dest["ambient_level_max_dp_pa"] = AmbientLevelMaxDp;
        }
        dest[MetricKeys.BondsTotal] = BondsTotal();
        dest[MetricKeys.BondsBroken] = BondsBroken;
        dest[MetricKeys.BodiesTotal] = Bodies.Count;
        dest[MetricKeys.LiveCells] = LiveParticleCount();
        int peak = 0, rung = 0;
        foreach (var ev in Events) { peak = Math.Max(peak, ev.PeakParticles); rung = Math.Max(rung, ev.FinestRung); }
        dest[MetricKeys.PeakLiveCells] = peak;
        dest["finest_cell_m"] = W.Cell / (1 << rung);
        dest[MetricKeys.ChemEnergyReleasedJ] = ChemReleased;
        dest["chem_energy_booked_j"] = ChemBooked;
        float burned = 0; foreach (float b in ChemFuelBurned) burned += b;
        dest["chem_fuel_burned_kg"] = burned;
        dest[MetricKeys.VaporMassKg] = 0; // vapour goes into the gas field, which the audit counts; no separate store
        dest["vaporised_mass_kg"] = VaporisedMass;
        float tmax = 0;
        for (int i = 0; i < W.N; i++) if (W.Mass[i] > 0) tmax = Math.Max(tmax, Mats[W.Mat[i]].TemperatureFromE(W.Energy[i] / W.Mass[i]));
        dest["max_temperature_k"] = tmax;
        dest["energy_lost_j"] = LostEnergy;
    }
}

public static class SimulationExtensions
{
    public static Dictionary<string, double> Metrics(this Simulation s) { var d = new Dictionary<string, double>(); s.ReadMetrics(d); return d; }
}

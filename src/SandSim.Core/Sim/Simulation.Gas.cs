using System;

namespace SandSim.Core.Sim;

public sealed partial class Simulation
{
    private void GasReset() { }

    /// <summary>Fill cell i with gas of material m (a pure gas or a mixture such as air) at p, T. Booked as part of the
    /// initial state when called during load; callers that add gas later book it as injected.</summary>
    internal (float Mass, float Energy) AddGasAt(int i, int m, float pPa, float tK)
    {
        var md = Mats[m];
        float v = W.CellVolume;
        float mass = 0, energy = 0;
        if (md.GasMixture != null)
        {
            // p = rho * R_mix * T with R_mix = sum f_s R_s
            float rmix = 0;
            foreach (var (s, f) in md.GasMixture) rmix += f * Mats[s].GasR;
            float rho = pPa / (rmix * tK);
            foreach (var (s, f) in md.GasMixture)
            {
                float ms = f * rho * v;
                int slot = Gas.Slot(s);
                Gas.Rho[slot][i] += ms;
                float es = ms * Mats[s].GasEFromT(tK);
                Gas.En[i] += es;
                Gas.Total[i] += ms;
                mass += ms; energy += es;
            }
        }
        else
        {
            float rho = pPa / (md.GasR * tK);
            float ms = rho * v;
            int slot = Gas.Slot(m);
            Gas.Rho[slot][i] += ms;
            float es = ms * md.GasEFromT(tK);
            Gas.En[i] += es;
            Gas.Total[i] += ms;
            mass = ms; energy = es;
        }
        WakeGas(i);
        return (mass, energy);
    }

    /// <summary>Add gas of material m at partial pressure p and temperature T to every empty cell whose centre is in the
    /// rectangle (metres), on top of what is there (scenes hold one gas per cell; this makes mixtures such as fuel in
    /// air). Booked as injected mass and energy. Returns the mass added.</summary>
    /// <summary>Float trial: double entry point for callers outside the solver (tests, tools).</summary>
    public float AddGasRect(double xM, double yM, double wM, double hM, int m, double pPa, double tK) =>
        AddGasRect((float)xM, (float)yM, (float)wM, (float)hM, m, (float)pPa, (float)tK);

    public float AddGasRect(float xM, float yM, float wM, float hM, int m, float pPa, float tK)
    {
        float added = 0;
        for (int i = 0; i < W.N; i++)
        {
            if (W.Kind[i] != CellKind.Empty || W.BodyAt[i] != 0) continue;
            var (cx, cy) = W.Centre(i % W.W, i / W.W);
            if (cx < xM || cx > xM + wM || cy < yM || cy > yM + hM) continue;
            var (dm, de) = AddGasAt(i, m, pPa, tK);
            InjMass += dm; InjEnergy += de; added += dm;
        }
        Version++;
        return added;
    }

    /// <summary>Add vapour (mass m of material mat, total energy e incl. kinetic, momentum) to the gas cell under (x, y).
    /// Returns false if the point is outside the grid.</summary>
    internal bool AddVapour(float x, float y, int mat, float m, float eTotal, float px, float py)
    {
        if (!W.CellAt(x, y, out int cx, out int cy)) return false;
        int i = W.Idx(cx, cy);
        int slot = Gas.Slot(mat);
        Gas.Rho[slot][i] += m;
        Gas.Total[i] += m;
        Gas.En[i] += eTotal;
        Gas.Mx[i] += px; Gas.My[i] += py;
        WakeGas(i);
        return true;
    }

    /// <summary>Gas temperature of cell i (K), NaN if no gas.</summary>
    public float GasTemperature(int i)
    {
        float tot = Gas.Total[i];
        if (tot <= 0) return float.NaN;
        float ke = 0.5f * (Gas.Mx[i] * Gas.Mx[i] + Gas.My[i] * Gas.My[i]) / tot;
        float ein = Gas.En[i] - ke;
        float h0 = 0, cv = 0;
        for (int s = 0; s < Gas.Species.Count; s++)
        {
            float ms = Gas.Rho[s][i];
            if (ms <= 0) continue;
            var md = Mats[Gas.Species[s]];
            h0 += ms * md.GasH0; cv += ms * md.CvGas;
        }
        return cv > 0 ? Math.Max(0, (ein - h0) / cv) : float.NaN;
    }

    /// <summary>Gas pressure of cell i (Pa), 0 if no gas.</summary>
    public float GasPressure(int i)
    {
        float tot = Gas.Total[i];
        if (tot <= 0) return 0;
        float t = GasTemperature(i);
        float mr = 0;
        for (int s = 0; s < Gas.Species.Count; s++)
        {
            float ms = Gas.Rho[s][i];
            if (ms > 0) mr += ms * Mats[Gas.Species[s]].GasR;
        }
        return mr * t / W.CellVolume;
    }

    internal void WakeGas(int i) { GasWakeCell(i); }
}

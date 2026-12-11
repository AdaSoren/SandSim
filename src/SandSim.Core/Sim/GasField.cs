using System;
using System.Collections.Generic;

namespace SandSim.Core.Sim;

/// <summary>
/// Gas on the base grid: per cell, mass of each species present (kg), momentum (kg m/s) and total energy
/// (J, internal + kinetic). Species are materials in their gas phase (air is stored as nitrogen + oxygen).
/// Gas lives only in cells with no condensed matter. Arrays for a species are created when it first appears.
/// </summary>
public sealed class GasField
{
    public readonly int N;
    public readonly List<int> Species = new();          // material ids
    public readonly List<float[]> Rho = new();         // per species: kg per cell
    public readonly float[] Mx, My, En;               // kg m/s, J per cell
    public readonly float[] Total;                    // kg per cell, sum over species (kept in sync)
    public readonly int[] SpeciesIndex;                // material id -> species slot, -1 if none
    /// <summary>Component tag a gas cell belonged to at load (for contents retained), 0 = none.</summary>
    public readonly short[] HomeComp;

    public GasField(int n, int materialCount)
    {
        N = n;
        Mx = new float[n]; My = new float[n]; En = new float[n]; Total = new float[n];
        HomeComp = new short[n];
        SpeciesIndex = new int[materialCount];
        Array.Fill(SpeciesIndex, -1);
    }

    public int Slot(int materialId)
    {
        int s = SpeciesIndex[materialId];
        if (s >= 0) return s;
        s = Species.Count;
        Species.Add(materialId);
        Rho.Add(new float[N]);
        SpeciesIndex[materialId] = s;
        return s;
    }

    public void ClearCell(int i)
    {
        for (int s = 0; s < Rho.Count; s++) Rho[s][i] = 0;
        Mx[i] = My[i] = En[i] = Total[i] = 0;
    }

    public GasField Clone()
    {
        var g = new GasField(N, SpeciesIndex.Length);
        for (int s = 0; s < Species.Count; s++) { g.Species.Add(Species[s]); g.Rho.Add((float[])Rho[s].Clone()); }
        Array.Copy(SpeciesIndex, g.SpeciesIndex, SpeciesIndex.Length);
        Array.Copy(Mx, g.Mx, N); Array.Copy(My, g.My, N); Array.Copy(En, g.En, N); Array.Copy(Total, g.Total, N);
        Array.Copy(HomeComp, g.HomeComp, N);
        return g;
    }
}

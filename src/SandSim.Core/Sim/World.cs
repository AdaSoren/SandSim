using System;
using SandSim.Core.Harness;

namespace SandSim.Core.Sim;

/// <summary>What a base cell holds.</summary>
public enum CellKind : byte
{
    Empty = 0,
    /// <summary>Bonded or resting solid (structure, a deposited fragment at rest).</summary>
    Solid = 1,
    /// <summary>Unbonded granular solid (rubble, sand): flows as a powder in the slow layer.</summary>
    Granular = 2,
    /// <summary>Liquid (molten metal, water, cryogens).</summary>
    Liquid = 3,
}

[Flags]
public enum CellFlags : byte
{
    None = 0,
    /// <summary>Part of the ship / fixture frame: pinned during events until its bonds give way.</summary>
    Anchored = 1,
    /// <summary>Strap bond (a thin link meant to break).</summary>
    Strap = 2,
}

/// <summary>
/// The base (coarse) grid: one entry per base cell, row-major, top-left origin, matching the harness view grid.
/// Hot state is flat arrays of blittable values. Masses and energies are per cell (kg, J) for a slab of depth
/// <see cref="Depth"/>. Cells in an active event region are empty here; their matter lives in the particle system.
/// </summary>
public sealed class World
{
    // Directions in grid coordinates (y down): E, SE, S, SW, W, NW, N, NE. Opposite = (d + 4) & 7.
    public static readonly int[] DX = { 1, 1, 0, -1, -1, -1, 0, 1 };
    public static readonly int[] DY = { 0, 1, 1, 1, 0, -1, -1, -1 };
    public static int Opp(int d) => (d + 4) & 7;
    public static bool IsDiagonal(int d) => (d & 1) == 1;

    public readonly int W, H, N;
    public readonly float Cell, Depth, CellVolume;
    public readonly GridInfo Grid;
    public readonly int TileSize, TilesX, TilesY;

    public readonly short[] Mat;
    public readonly CellKind[] Kind;
    public readonly byte[] Bonds;     // bit d = bonded to neighbour in direction d (stored at both ends)
    public readonly CellFlags[] Flags;
    public readonly short[] Comp;
    public readonly float[] Mass;    // kg
    public readonly float[] Energy;  // J, internal (sensible + latent)
    public readonly float[] Damage;   // 0..1 accumulated structural damage (plastic strain, broken internal bonds)
    public readonly float[] PeakT;    // K
    public readonly float[] BondScale;// strength multiplier of this cell's bonds (straps are weak)
    public readonly float[] Vx, Vy;   // granular / liquid cell velocity, m/s
    public readonly int[] BodyAt;     // rigid body occupying this cell (stamped), 0 = none
    public readonly int[] TileOwner;  // per tile: event id whose particles own it, 0 = slow layer
    /// <summary>Part of the cell its matter fills, as a rectangle in cell units (x0, x1, y0, y1; y down from the cell's
    /// top), 4 floats per cell. Full cells are (0, 1, 0, 1). Set by the scene raster for features thinner than a cell
    /// (a 2 cm bumper on a 4 cm grid); the cell's mass is the covered fraction, and refinement places the fine
    /// particles inside this rectangle only.</summary>
    public readonly float[] Sub;
    public bool IsPartial(int i) => Sub[4 * i] > 0 || Sub[4 * i + 1] < 1 || Sub[4 * i + 2] > 0 || Sub[4 * i + 3] < 1;
    public void SetFull(int i) { Sub[4 * i] = 0; Sub[4 * i + 1] = 1; Sub[4 * i + 2] = 0; Sub[4 * i + 3] = 1; }

    public World(GridInfo grid, float depth, int tileSize)
    {
        Grid = grid;
        W = grid.Width; H = grid.Height; N = W * H;
        Cell = (float)grid.CellSizeM; Depth = depth; CellVolume = Cell * Cell * depth;
        OX = (float)grid.OriginXM; OY = (float)grid.OriginYM; WM = (float)grid.WidthM; HM = (float)grid.HeightM;
        TileSize = tileSize;
        TilesX = (W + tileSize - 1) / tileSize;
        TilesY = (H + tileSize - 1) / tileSize;
        Mat = new short[N]; Kind = new CellKind[N]; Bonds = new byte[N]; Flags = new CellFlags[N]; Comp = new short[N];
        Mass = new float[N]; Energy = new float[N]; Damage = new float[N]; PeakT = new float[N]; BondScale = new float[N];
        Vx = new float[N]; Vy = new float[N]; BodyAt = new int[N];
        TileOwner = new int[TilesX * TilesY];
        Sub = new float[4 * N];
        for (int i = 0; i < N; i++) SetFull(i);
        TileIdx = new int[N];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++) TileIdx[y * W + x] = (y / tileSize) * TilesX + x / tileSize;
    }

    public int Idx(int x, int y) => y * W + x;
    public bool InGrid(int x, int y) => (uint)x < (uint)W && (uint)y < (uint)H;
    public int TileOf(int x, int y) => (y / TileSize) * TilesX + x / TileSize;
    public int TileOfIndex(int i) => TileIdx[i];
    /// <summary>M6d: tile of each cell, precomputed (the gas faces looked it up several times per face, each a pair of
    /// integer divisions and a modulo).</summary>
    public readonly int[] TileIdx;

    /// <summary>World position (m, +y up) of the centre of cell (x, y).</summary>
    public (float X, float Y) Centre(int x, int y) => (OX + (x + 0.5f) * Cell, OY + (H - y - 0.5f) * Cell);

    /// <summary>Float trial: grid origin (m) as float, so solver code does not mix in the harness's doubles.</summary>
    public readonly float OX, OY, WM, HM;

    /// <summary>Float trial: double entry point for callers outside the solver (tests, tools).</summary>
    public bool CellAt(double wx, double wy, out int x, out int y) => CellAt((float)wx, (float)wy, out x, out y);

    /// <summary>Cell containing a world point; false if outside.</summary>
    public bool CellAt(float wx, float wy, out int x, out int y)
    {
        x = (int)MathF.Floor((wx - OX) / Cell);
        y = (int)MathF.Floor(H - (wy - OY) / Cell);
        return (uint)x < (uint)W && (uint)y < (uint)H;
    }

    public bool Occupied(int i) => Kind[i] != CellKind.Empty;

    public void ClearCell(int i)
    {
        // Remove bonds from neighbours first so the bond bits stay symmetric.
        byte b = Bonds[i];
        if (b != 0)
        {
            int x = i % W, y = i / W;
            for (int d = 0; d < 8; d++)
            {
                if ((b & (1 << d)) == 0) continue;
                int nx = x + DX[d], ny = y + DY[d];
                if (InGrid(nx, ny)) Bonds[Idx(nx, ny)] &= (byte)~(1 << Opp(d));
            }
        }
        Mat[i] = 0; Kind[i] = CellKind.Empty; Bonds[i] = 0; Flags[i] = 0; Comp[i] = 0;
        Mass[i] = 0; Energy[i] = 0; Damage[i] = 0; BondScale[i] = 0; Vx[i] = 0; Vy[i] = 0;
        SetFull(i);
    }

    /// <summary>Remove all bonds of cell i (both ends), keeping its matter.</summary>
    public void ClearBondsOf(int i)
    {
        byte b = Bonds[i];
        int x = i % W, y = i / W;
        for (int d = 0; d < 8; d++)
        {
            if ((b & (1 << d)) == 0) continue;
            int nx = x + DX[d], ny = y + DY[d];
            if (InGrid(nx, ny)) Bonds[Idx(nx, ny)] &= (byte)~(1 << Opp(d));
        }
        Bonds[i] = 0;
    }

    public void SetBond(int i, int d, bool on)
    {
        int x = i % W, y = i / W;
        int nx = x + DX[d], ny = y + DY[d];
        if (!InGrid(nx, ny)) return;
        int j = Idx(nx, ny);
        if (on) { Bonds[i] |= (byte)(1 << d); Bonds[j] |= (byte)(1 << Opp(d)); }
        else { Bonds[i] &= (byte)~(1 << d); Bonds[j] &= (byte)~(1 << Opp(d)); }
    }

    /// <summary>Intact bonds, each counted once.</summary>
    public long CountBonds()
    {
        long n = 0;
        for (int i = 0; i < N; i++) n += System.Numerics.BitOperations.PopCount(Bonds[i]);
        return n / 2;
    }
}

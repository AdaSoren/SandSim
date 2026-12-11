using System;
using System.Collections.Generic;
using SandSim.Core.Harness;

namespace SandSim.Core.Sim;

/// <summary>
/// A rigid body: the projectile in flight, a loose crate, a fragment, a debris piece. It owns its cells on a
/// body-local lattice (cell size <see cref="CellSize"/>, which may be finer than the base grid) and is rasterised onto
/// the base grid every step (<see cref="World.BodyAt"/>). Pose and velocity are of the centre of mass, world axes, +y up.
/// </summary>
public sealed class Body
{
    public int Id;
    public BodyKind Kind;
    /// <summary>Event that owns it while it is fast (0 = slow layer).</summary>
    public int EventId;
    public float X, Y, Angle, Vx, Vy, Omega;
    public float Mass, Inertia;
    public float CellSize;
    public float Radius; // max distance of a cell centre from the COM plus half a cell

    public int Count;
    public int[] Ix = Array.Empty<int>(), Iy = Array.Empty<int>(); // lattice indices (iy grows downward, grid-like)
    public float[] Lx = Array.Empty<float>(), Ly = Array.Empty<float>(); // body frame offsets from COM, +y up
    public short[] Mat = Array.Empty<short>(), Comp = Array.Empty<short>();
    public float[] M = Array.Empty<float>(), E = Array.Empty<float>();
    public byte[] Bonds = Array.Empty<byte>();
    public float[] Damage = Array.Empty<float>(), PeakT = Array.Empty<float>(), BondScale = Array.Empty<float>();
    public CellFlags[] Flags = Array.Empty<CellFlags>();
    public CellKind[] CKind = Array.Empty<CellKind>();

    /// <summary>Grid cells it is stamped on (for unstamping).</summary>
    public List<int> Stamped = new();
    public bool Sleeping;
    public int QuietSteps;
    /// <summary>Consecutive sub-steps jammed (overlapping with no room to move); see StepBodyOnce.</summary>
    public int JamSteps;
    /// <summary>M6f: consecutive sub-steps in which the body overlapped and was lifted free by position only (the
    /// jam separation keeps the velocity); see StepBodyOnce and SimConfig.JamLiftLimit.</summary>
    public int LiftSteps;
    /// <summary>M6f: sub-steps without overlap since the last lift (LiftSteps is cleared after two: a lift loop alternates
    /// lift, free, lift, free).</summary>
    public int FreeSinceLift;
    /// <summary>M6h: consecutive sub-steps in which a contact with static matter held the body at its start pose (it did
    /// not move); see StepBodyOnce and Simulation.HeldStopSteps.</summary>
    public int HeldSteps;
    /// <summary>Contacted something this step (used by settling).</summary>
    public bool InContact;
    /// <summary>Clock of an event-owned body (seconds); equals the sim time for slow-layer bodies.</summary>
    public double Clock;
    /// <summary>Projectile id tag for the BodyId overlay of particles made from this body.</summary>
    public int Tag;

    public void Allocate(int n)
    {
        Count = n;
        Ix = new int[n]; Iy = new int[n]; Lx = new float[n]; Ly = new float[n];
        Mat = new short[n]; Comp = new short[n]; M = new float[n]; E = new float[n]; Bonds = new byte[n];
        Damage = new float[n]; PeakT = new float[n]; BondScale = new float[n]; Flags = new CellFlags[n]; CKind = new CellKind[n];
    }

    /// <summary>Recompute mass, centre of mass, inertia and local offsets from the lattice and per-cell masses.
    /// Keeps the world position of the lattice (shifts X, Y to the new COM).</summary>
    public void RecomputeMassProperties()
    {
        float m = 0, sx = 0, sy = 0;
        for (int k = 0; k < Count; k++)
        {
            float px = (Ix[k] + 0.5f) * CellSize, py = -(Iy[k] + 0.5f) * CellSize;
            m += M[k]; sx += M[k] * px; sy += M[k] * py;
        }
        Mass = m;
        if (m <= 0) { Inertia = 0; return; }
        float cx = sx / m, cy = sy / m;
        // Old COM in the lattice frame is where Lx/Ly were measured from; shift the world position accordingly.
        if (Lx.Length >= Count && Count > 0)
        {
            float oldPx = (Ix[0] + 0.5f) * CellSize - Lx[0], oldPy = -(Iy[0] + 0.5f) * CellSize - Ly[0];
            float dx = cx - oldPx, dy = cy - oldPy;
            float c = MathF.Cos(Angle), s = MathF.Sin(Angle);
            X += c * dx - s * dy; Y += s * dx + c * dy;
        }
        float inertia = 0, rmax = 0, self = CellSize * CellSize / 6.0f;
        for (int k = 0; k < Count; k++)
        {
            Lx[k] = (Ix[k] + 0.5f) * CellSize - cx;
            Ly[k] = -(Iy[k] + 0.5f) * CellSize - cy;
            float r2 = Lx[k] * Lx[k] + Ly[k] * Ly[k];
            inertia += M[k] * (r2 + self);
            rmax = Math.Max(rmax, r2);
        }
        Inertia = inertia;
        Radius = MathF.Sqrt(rmax) + 0.75f * CellSize;
    }

    public (float X, float Y) CellWorld(int k)
    {
        float c = MathF.Cos(Angle), s = MathF.Sin(Angle);
        return (X + c * Lx[k] - s * Ly[k], Y + s * Lx[k] + c * Ly[k]);
    }

    public float Speed => MathF.Sqrt(Vx * Vx + Vy * Vy);
    public float KineticEnergy => 0.5f * Mass * (Vx * Vx + Vy * Vy) + 0.5f * Inertia * Omega * Omega;
    public float MaxPointSpeed => Speed + Math.Abs(Omega) * Radius;

    public float InternalEnergy { get { float e = 0; for (int k = 0; k < Count; k++) e += E[k]; return e; } }

    public int DominantMaterial()
    {
        if (Count == 0) return 0;
        int bm = Mat[0]; float bw = -1;
        // Small bodies: a linear scan with a tiny dictionary is enough.
        var w = new Dictionary<int, float>();
        for (int k = 0; k < Count; k++) { w.TryGetValue(Mat[k], out float v); w[Mat[k]] = v + M[k]; }
        foreach (var kv in w) if (kv.Value > bw) { bw = kv.Value; bm = kv.Key; }
        return bm;
    }

    public int DominantComponent()
    {
        var w = new Dictionary<int, float>();
        for (int k = 0; k < Count; k++) { w.TryGetValue(Comp[k], out float v); w[Comp[k]] = v + M[k]; }
        int bc = 0; float bw = -1;
        foreach (var kv in w) if (kv.Value > bw) { bw = kv.Value; bc = kv.Key; }
        return bc;
    }

    /// <summary>Keep only the listed cells (in order). Mass properties must be recomputed after.</summary>
    public void Compact(List<int> keep)
    {
        int n = keep.Count;
        T[] Pick<T>(T[] a) { var r = new T[n]; for (int i = 0; i < n; i++) r[i] = a[keep[i]]; return r; }
        Ix = Pick(Ix); Iy = Pick(Iy); Lx = Pick(Lx); Ly = Pick(Ly); Mat = Pick(Mat); Comp = Pick(Comp); M = Pick(M); E = Pick(E);
        Bonds = Pick(Bonds); Damage = Pick(Damage); PeakT = Pick(PeakT); BondScale = Pick(BondScale); Flags = Pick(Flags); CKind = Pick(CKind);
        Count = n;
        // Bonds to removed cells are dropped.
        var set = new HashSet<(int, int)>();
        for (int k = 0; k < n; k++) set.Add((Ix[k], Iy[k]));
        for (int k = 0; k < n; k++)
            for (int d = 0; d < 8; d++)
                if ((Bonds[k] & (1 << d)) != 0 && !set.Contains((Ix[k] + World.DX[d], Iy[k] + World.DY[d]))) Bonds[k] &= (byte)~(1 << d);
    }

    public Body CloneDeep()
    {
        var b = (Body)MemberwiseClone();
        b.Ix = (int[])Ix.Clone(); b.Iy = (int[])Iy.Clone(); b.Lx = (float[])Lx.Clone(); b.Ly = (float[])Ly.Clone();
        b.Mat = (short[])Mat.Clone(); b.Comp = (short[])Comp.Clone(); b.M = (float[])M.Clone(); b.E = (float[])E.Clone();
        b.Bonds = (byte[])Bonds.Clone(); b.Damage = (float[])Damage.Clone(); b.PeakT = (float[])PeakT.Clone();
        b.BondScale = (float[])BondScale.Clone(); b.Flags = (CellFlags[])Flags.Clone(); b.CKind = (CellKind[])CKind.Clone();
        b.Stamped = new List<int>(Stamped);
        return b;
    }
}

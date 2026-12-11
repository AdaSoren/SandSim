using System;

namespace SandSim.Core.Sim;

[Flags]
public enum PFlags : byte
{
    None = 0,
    /// <summary>Held by the anchored structure: infinite mass until its holding capacity is exceeded.</summary>
    Pinned = 1,
    Liquid = 2,
    Granular = 4,
    /// <summary>Came from an anchored cell (used when depositing back).</summary>
    FromAnchored = 8,
    /// <summary>Came from a strap cell.</summary>
    Strap = 16,
    /// <summary>Past the boiling plateau but held as a particle while it still has matter in front of it (it keeps
    /// colliding: a hypervelocity debris cloud); it enters the gas field when it is free.</summary>
    Vapour = 32,
    /// <summary>Resting matter the event has not reached (or fragments that have come to rest): held like pinned
    /// structure (not stepped, no say in the sub-step) until something hits it. Always set together with Pinned.</summary>
    Asleep = 64,
    Dead = 128,
}

/// <summary>
/// Event-solver matter: refined cells that move individually, joined by bonds. Structure-of-arrays, blittable,
/// so the hot loops stay a flat walk over arrays (and could move to native code unchanged).
/// </summary>
public sealed class ParticleSet
{
    public const int MaxBondsPerParticle = 16;

    public int Count;
    public int Capacity;
    public float[] X = Array.Empty<float>(), Y = Array.Empty<float>(), Vx = Array.Empty<float>(), Vy = Array.Empty<float>();
    public float[] M = Array.Empty<float>(), E = Array.Empty<float>();
    public float[] S = Array.Empty<float>();          // edge length, m
    public float[] Dmg = Array.Empty<float>();        // 0..1 structural damage carried from / to the base cell
    public float[] PeakT = Array.Empty<float>();
    public float[] BondScale = Array.Empty<float>();
    public float[] HoldCap = Array.Empty<float>();    // N: holding force of a pinned particle (its bonds to fixed matter)
    public float[] AbsX = Array.Empty<float>(), AbsY = Array.Empty<float>(); // impulse absorbed this sub-step while pinned
    public short[] Mat = Array.Empty<short>(), Comp = Array.Empty<short>();
    public int[] Tag = Array.Empty<int>();            // body id tag (projectile / converted body), 0 = none
    public int[] Ev = Array.Empty<int>();             // owning event
    public int[] Origin = Array.Empty<int>();         // base cell it was refined from, -1 = from a body
    public PFlags[] Flags = Array.Empty<PFlags>();
    public byte[] NBond = Array.Empty<byte>();        // alive bonds
    public byte[] NBond0 = Array.Empty<byte>();       // bonds at creation (surface particles have fewer than 8)
    public int[] BondSlots = Array.Empty<int>();      // MaxBondsPerParticle per particle, -1 = empty
    public int[] LastContactStep = Array.Empty<int>();

    public void EnsureCapacity(int n)
    {
        if (n <= Capacity) return;
        int c = Math.Max(n, Math.Max(1024, Capacity * 2));
        Array.Resize(ref X, c); Array.Resize(ref Y, c); Array.Resize(ref Vx, c); Array.Resize(ref Vy, c);
        Array.Resize(ref M, c); Array.Resize(ref E, c); Array.Resize(ref S, c); Array.Resize(ref Dmg, c);
        Array.Resize(ref PeakT, c); Array.Resize(ref BondScale, c); Array.Resize(ref HoldCap, c);
        Array.Resize(ref AbsX, c); Array.Resize(ref AbsY, c);
        Array.Resize(ref Mat, c); Array.Resize(ref Comp, c); Array.Resize(ref Tag, c); Array.Resize(ref Ev, c);
        Array.Resize(ref Origin, c); Array.Resize(ref Flags, c); Array.Resize(ref NBond, c); Array.Resize(ref NBond0, c);
        Array.Resize(ref LastContactStep, c);
        int oldSlots = BondSlots.Length;
        Array.Resize(ref BondSlots, c * MaxBondsPerParticle);
        for (int i = oldSlots; i < BondSlots.Length; i++) BondSlots[i] = -1;
        Capacity = c;
    }

    public int Add()
    {
        EnsureCapacity(Count + 1);
        int i = Count++;
        X[i] = Y[i] = Vx[i] = Vy[i] = M[i] = E[i] = 0;
        S[i] = 0; Dmg[i] = 0; PeakT[i] = 0; BondScale[i] = 1; HoldCap[i] = 0; AbsX[i] = AbsY[i] = 0;
        Mat[i] = 0; Comp[i] = 0; Tag[i] = 0; Ev[i] = 0; Origin[i] = -1; Flags[i] = 0; NBond[i] = 0; NBond0[i] = 0;
        LastContactStep[i] = int.MinValue / 2;
        int o = i * MaxBondsPerParticle;
        for (int k = 0; k < MaxBondsPerParticle; k++) BondSlots[o + k] = -1;
        return i;
    }

    /// <summary>Copy particle i into slot j (j &lt; i; used by compaction).</summary>
    public void MoveTo(int i, int j)
    {
        X[j] = X[i]; Y[j] = Y[i]; Vx[j] = Vx[i]; Vy[j] = Vy[i]; M[j] = M[i]; E[j] = E[i]; S[j] = S[i]; Dmg[j] = Dmg[i];
        PeakT[j] = PeakT[i]; BondScale[j] = BondScale[i]; HoldCap[j] = HoldCap[i]; AbsX[j] = AbsX[i]; AbsY[j] = AbsY[i];
        Mat[j] = Mat[i]; Comp[j] = Comp[i]; Tag[j] = Tag[i]; Ev[j] = Ev[i]; Origin[j] = Origin[i]; Flags[j] = Flags[i];
        NBond[j] = NBond[i]; NBond0[j] = NBond0[i]; LastContactStep[j] = LastContactStep[i];
        Array.Copy(BondSlots, i * MaxBondsPerParticle, BondSlots, j * MaxBondsPerParticle, MaxBondsPerParticle);
    }

    /// <summary>Shrink the arrays to c (≥ Count).</summary>
    public void ShrinkTo(int c)
    {
        c = Math.Max(c, Count);
        if (c >= Capacity) return;
        Array.Resize(ref X, c); Array.Resize(ref Y, c); Array.Resize(ref Vx, c); Array.Resize(ref Vy, c);
        Array.Resize(ref M, c); Array.Resize(ref E, c); Array.Resize(ref S, c); Array.Resize(ref Dmg, c);
        Array.Resize(ref PeakT, c); Array.Resize(ref BondScale, c); Array.Resize(ref HoldCap, c);
        Array.Resize(ref AbsX, c); Array.Resize(ref AbsY, c);
        Array.Resize(ref Mat, c); Array.Resize(ref Comp, c); Array.Resize(ref Tag, c); Array.Resize(ref Ev, c);
        Array.Resize(ref Origin, c); Array.Resize(ref Flags, c); Array.Resize(ref NBond, c); Array.Resize(ref NBond0, c);
        Array.Resize(ref LastContactStep, c);
        Array.Resize(ref BondSlots, c * MaxBondsPerParticle);
        Capacity = c;
    }

    public bool Alive(int i) => (Flags[i] & PFlags.Dead) == 0;
    public bool Pinned(int i) => (Flags[i] & PFlags.Pinned) != 0;
    public float InvMass(int i) => (Flags[i] & PFlags.Pinned) != 0 ? 0 : 1.0f / M[i];

    public void Clear() => Count = 0;
}

/// <summary>Bonds between particles. Rigid-plastic links: they cancel relative normal velocity up to a capacity.</summary>
public sealed class BondSet
{
    public int Count, Capacity;
    public int[] A = Array.Empty<int>(), B = Array.Empty<int>();
    public float[] LOrig = Array.Empty<float>();   // length at creation, m
    public float[] Area = Array.Empty<float>();    // load-bearing cross-section, m^2
    public float[] Weib = Array.Empty<float>();    // strength scatter factor (Weibull), ~1
    public float[] Acc = Array.Empty<float>();   // accumulated normal impulse this sub-step (+ = tension)
    public bool[] Alive = Array.Empty<bool>();
    public bool[] Yielded = Array.Empty<bool>();
    public float[] CapT = Array.Empty<float>(), CapC = Array.Empty<float>(); // impulse capacity this sub-step (N s)

    public void EnsureCapacity(int n)
    {
        if (n <= Capacity) return;
        int c = Math.Max(n, Math.Max(4096, Capacity * 2));
        Array.Resize(ref A, c); Array.Resize(ref B, c); Array.Resize(ref LOrig, c); Array.Resize(ref Area, c);
        Array.Resize(ref Weib, c); Array.Resize(ref Acc, c); Array.Resize(ref Alive, c); Array.Resize(ref Yielded, c);
        Array.Resize(ref CapT, c); Array.Resize(ref CapC, c);
        Capacity = c;
    }

    public void MoveTo(int k, int j)
    {
        A[j] = A[k]; B[j] = B[k]; LOrig[j] = LOrig[k]; Area[j] = Area[k]; Weib[j] = Weib[k]; Acc[j] = Acc[k];
        Alive[j] = Alive[k]; Yielded[j] = Yielded[k]; CapT[j] = CapT[k]; CapC[j] = CapC[k];
    }

    public void ShrinkTo(int c)
    {
        c = Math.Max(c, Count);
        if (c >= Capacity) return;
        Array.Resize(ref A, c); Array.Resize(ref B, c); Array.Resize(ref LOrig, c); Array.Resize(ref Area, c);
        Array.Resize(ref Weib, c); Array.Resize(ref Acc, c); Array.Resize(ref Alive, c); Array.Resize(ref Yielded, c);
        Array.Resize(ref CapT, c); Array.Resize(ref CapC, c);
        Capacity = c;
    }

    public int Add(int a, int b, float lorig, float area, float weib)
    {
        EnsureCapacity(Count + 1);
        int k = Count++;
        A[k] = a; B[k] = b; LOrig[k] = lorig; Area[k] = area; Weib[k] = weib; Acc[k] = 0; Alive[k] = true; Yielded[k] = false;
        return k;
    }

    public void Clear() => Count = 0;
}

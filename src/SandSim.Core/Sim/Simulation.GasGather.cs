using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace SandSim.Core.Sim;

/// <summary>
/// M6e: a face pass that does not scatter. Every face computed in a sub-step writes what it gives to each of its two
/// cells into that cell's side slot (E, S, W, N), and its species fluxes once per face. No two faces write the same
/// slot, so all due tiles run in one parallel loop (no colours). The apply pass then gathers each cell's four slots
/// into its accumulators before applying them.
///
/// Same results to the last bit as the coloured scatter: each cell adds its slots in the order the scatter wrote them,
/// i.e. by (colour of the computing tile, the computing cell's place in its tile, face E/S/W/N), kept as a key in the
/// slot. Within one colour only one tile writes a given cell (TileSize ≥ 2), so the key orders them fully. An
/// accumulator starts at +0 and only adds, so it is never −0 and adding a ±0 term is exact: terms a face did not write
/// are stored as 0. Local time stepping is unchanged: a coarse cell keeps adding its gathered terms to its
/// accumulators across the fine sub-steps and applies them at the end of its interval.
///
/// Status: kept, but OFF by default (SimConfig.GasGather = false). It measured slower than the scatter on Jon's laptop
/// (NOTES §5, M6e step 2; medians gather off → on): +5% to +9% at 6 threads, +8% to +16% at 1 thread. Why: writing a
/// slot costs what scattering into the cell did, but the gather is an extra write and read of the per-face data
/// (apply pass 4.2 → 12.0 s in a 1-thread fighter profile), while the three colour barriers per stage it saves are
/// cheap with the persistent workers (GasWorkerPool). It might pay on a machine with many more cores.
/// Turn it on with SANDSIM_CFG="GasGather=True" (or SimConfig.GasGather in code); GatherFits() falls back to the
/// scatter on grids it cannot pack. Kept in step with the scatter by M6eTests (bit-for-bit equality); a change to
/// FaceTile's scatter path needs the same change here, or those tests fail.
///
/// Where it hooks in (each place tests _gatherOn, set once per sub-step in GasSubstep): the face code in
/// Simulation.GasFlow.cs (Riemann faces → RiemannToSlots, a sleeping neighbour's balance → SlotPost, walls → WallToSlot) and Simulation.GasSimd.cs (batched
/// faces → ApplyFaceToSlots) writes slots instead of adding to the two cells; GasSubstep runs all due tiles in one
/// face loop instead of four colours, and its apply loop calls GatherCell for each cell before applying.
/// </summary>
public sealed partial class Simulation
{
    private const int SlUsed = 1, SlSpec = 2, SlPlus = 4, SlInflow = 8, SlPre = 16, SlPost = 32;

    /// <summary>One cell side for one sub-step stage: the face's main terms for this cell (16 bytes, so a cell's four
    /// slots are one cache line). Flags = 0: not written this stage (the gather clears what it reads).</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct GasSlot { public float Mx, My, En; public ushort Key; public byte Flags, Pad; }
    /// <summary>Rare terms of a slot: the hydrostatic correction added before the main terms (gravity), and the
    /// sleeping-face balance added after them (MxB, MyB, EnB, and the mass flux Fm that carries the cell's species).</summary>
    private struct GasSlotX { public float MxC, MyC, MxB, MyB, EnB, Fm; }

    [NoDeepCopy] private GasSlot[] _slot = Array.Empty<GasSlot>();
    [NoDeepCopy] private GasSlotX[] _slotX = Array.Empty<GasSlotX>();
    /// <summary>Species mass through each face from its left to its right cell (face-major, stride _spStride), and which
    /// species the face carried (the scatter skips species absent from both cells).</summary>
    [NoDeepCopy] private float[] _faceSp = Array.Empty<float>();
    [NoDeepCopy] private ulong[] _faceMask = Array.Empty<ulong>();
    private int _spStride;
    private bool _gatherOn, _slotsDirty;

    /// <summary>Can this grid use the gather? (species mask 64 bits, keys 16 bits, one tile per colour per cell)</summary>
    private bool GatherFits() => W.TileSize >= 2 && 16 * W.TileSize * W.TileSize <= ushort.MaxValue && Gas.Species.Count <= 64;

    private void EnsureGatherArrays()
    {
        int n = W.N, ns = Gas.Species.Count;
        if (_slot.Length != 4 * n) { _slot = new GasSlot[4 * n]; _slotX = new GasSlotX[4 * n]; _slotsDirty = false; }
        int nf = 2 * n + W.W + W.H;
        if (_faceMask.Length != nf) _faceMask = new ulong[nf];
        if (_spStride < ns || _faceSp.Length != nf * _spStride)
        {
            _spStride = Math.Max(_spStride, ns + 4);
            _faceSp = new float[nf * _spStride];
        }
        // A gas step that stopped between its face and apply passes (an exception) leaves slots written: clear them.
        if (_slotsDirty) { Array.Clear(_slot); _slotsDirty = false; }
    }

    /// <summary>Face index of side d (E 0, S 1, W 2, N 3) of cell c: the east face of c is c, the south face N + c; a
    /// west / north face is its neighbour's east / south face, or a grid-edge face after those.</summary>
    private int FaceId(int c, int d)
    {
        int n = W.N, w = W.W;
        switch (d)
        {
            case 0: return c;
            case 1: return n + c;
            case 2: { int x = c % w; return x > 0 ? c - 1 : 2 * n + c / w; }
            default: return c >= w ? n + c - w : 2 * n + W.H + c;
        }
    }

    private static int SideOf(int dx, int dy) => dx == 1 ? 0 : dy == 1 ? 1 : dx == -1 ? 2 : 3;

    private void SlotMain(int si, int key, int flags, float mx, float my, float en)
    {
        ref var s = ref _slot[si];
        s.Mx = mx; s.My = my; s.En = en; s.Key = (ushort)key; s.Flags = (byte)(flags | SlUsed);
    }

    /// <summary>Add cell c's slots written this stage to its accumulators, in the scatter's order, and clear them.</summary>
    private void GatherCell(int c, int x)
    {
        if (_dStamp[c] != _dGen) return; // no face wrote to this cell (faces still mark the cells they write)
        int b = c * 4;
        var sl = _slot;
        int n = 0, o0 = 0, o1 = 0, o2 = 0, o3 = 0;
        for (int d = 0; d < 4; d++)
        {
            if (sl[b + d].Flags == 0) continue;
            // insertion by key (at most 4)
            int k = sl[b + d].Key, i = n++;
            while (i > 0)
            {
                int prev = i == 1 ? o0 : i == 2 ? o1 : o2;
                if (sl[b + prev].Key <= k) break;
                if (i == 1) o1 = prev; else if (i == 2) o2 = prev; else o3 = prev;
                i--;
            }
            if (i == 0) o0 = d; else if (i == 1) o1 = d; else if (i == 2) o2 = d; else o3 = d;
        }
        if (n == 0) return;
        float mx = _dMx[c], my = _dMy[c], en = _dEn[c];
        int infl = 0;
        var dRho = CollectionsMarshal.AsSpan(_dRho);
        for (int q = 0; q < n; q++)
        {
            int d = q == 0 ? o0 : q == 1 ? o1 : q == 2 ? o2 : o3;
            ref var s = ref sl[b + d];
            int f = s.Flags;
            // per array, the face's terms in the scatter's order: hydrostatic correction, main terms, balance
            if ((f & SlPre) != 0) { ref var sx = ref _slotX[b + d]; mx += sx.MxC; my += sx.MyC; }
            mx += s.Mx; my += s.My; en += s.En;
            if ((f & SlInflow) != 0) infl |= 1 << d;
            if ((f & SlSpec) != 0)
            {
                // only the species the face carried (the scatter skipped species absent from both cells)
                int fid = GatherFaceId(c, x, d), o = fid * _spStride;
                ulong m = _faceMask[fid];
                if ((f & SlPlus) != 0)
                    while (m != 0) { int sp = BitOperations.TrailingZeroCount(m); m &= m - 1; dRho[sp][c] += _faceSp[o + sp]; }
                else
                    while (m != 0) { int sp = BitOperations.TrailingZeroCount(m); m &= m - 1; dRho[sp][c] -= _faceSp[o + sp]; }
            }
            if ((f & SlPost) != 0)
            {
                ref var sx = ref _slotX[b + d];
                mx += sx.MxB; my += sx.MyB; en += sx.EnB;
                float tot = Gas.Total[c], fm = sx.Fm;
                for (int sp = 0, ns = Gas.Species.Count; sp < ns; sp++) dRho[sp][c] += fm * Gas.Rho[sp][c] / tot;
            }
        }
        _dMx[c] = mx; _dMy[c] = my; _dEn[c] = en;
        if (infl != 0) _inflow[c] |= (byte)infl;
        sl[b].Flags = 0; sl[b + 1].Flags = 0; sl[b + 2].Flags = 0; sl[b + 3].Flags = 0;
    }

    private int GatherFaceId(int c, int x, int d) => d == 0 ? c : d == 1 ? W.N + c : d == 2 && x > 0 ? c - 1 : FaceId(c, d);

    /// <summary>The tail of <see cref="Riemann"/> with slots: the same terms as the scatter, each computed by the same
    /// expression (a subtraction there is the addition of the negated term here, which is exact).</summary>
    private void RiemannToSlots(int l, int r, float nx, float ny, int dx, int dy, float k, float dm, float dpn, float dpt, float de,
        float pL, float pLc, float pR, float pRc, float phiL, float phiR, float phiF, float fx, float fy,
        float fm, int hllcSide, float wL, float wR, float wD, float mL, float mR, float rhoL, float rhoR, GasAcc acc, int key)
    {
        int fl = SideOf(dx, dy);
        float dpx = dpn * nx - dpt * ny, dpy = dpn * ny + dpt * nx;
        float corrL = (pL - pLc) * k, corrR = r >= 0 ? (pR - pRc) * k : 0;
        // Zero G: the hydrostatic corrections are exactly 0 (pL == pLc), a no-op on an accumulator, so not stored.
        bool pre = HasGravity;
        int sl = l * 4 + fl;
        Touch(l);
        SlotMain(sl, key, SlSpec | (r != -1 && dm < 0 ? SlInflow : 0) | (pre ? SlPre : 0), -dpx, -dpy, -(de + dm * (phiF - phiL)));
        if (pre) { _slotX[sl].MxC = corrL * nx; _slotX[sl].MyC = corrL * ny; }
        int ns = Gas.Species.Count;
        float totL = Gas.Total[l], totR = r >= 0 ? Gas.Total[r] : r <= -2 ? 1 : 0; // a ambient ghost: mass fractions
        float invL = totL > 1e-30f ? 1 / totL : 0, invR = totR > 1e-30f ? 1 / totR : 0;
        int fid = FaceId(l, fl), o = fid * _spStride;
        var fsp = _faceSp;
        ulong mask = 0;
        for (int s = 0; s < ns; s++)
        {
            var arr = Gas.Rho[s];
            float al = arr[l], ar = r >= 0 ? arr[r] : r <= -2 ? AmbY(s, -2 - r) : 0;
            if (al == 0 && ar == 0) continue; // species in neither cell: the scatter skips it too
            mask |= 1UL << s;
            float yl = al != 0 ? al * invL : 0, yr = ar != 0 ? ar * invR : 0; // as Riemann (0, not 0 * inf)
            fsp[o + s] = hllcSide > 0 ? fm * yl * k : hllcSide < 0 ? fm * yr * k
                : (wL * mL * yl + wR * mR * yr + wD * (rhoR * yr - rhoL * yl)) * k;
        }
        _faceMask[fid] = mask;
        if (r >= 0)
        {
            int sr = r * 4 + ((fl + 2) & 3);
            Touch(r);
            SlotMain(sr, key, SlSpec | SlPlus | (dm > 0 ? SlInflow : 0) | (pre ? SlPre : 0), dpx, dpy, de - dm * (phiR - phiF));
            if (pre) { _slotX[sr].MxC = -(corrR * nx); _slotX[sr].MyC = -(corrR * ny); }
        }
        else
        {
            // Out of the grid into the exterior vacuum.
            acc.InjMass -= dm; acc.InjEnergy -= de + dm * phiF;
            acc.InjPx -= dpx; acc.InjPy -= dpy; acc.InjL -= fx * dpy - fy * dpx;
        }
    }

    /// <summary>The tail of <see cref="ApplyFace"/> (a batched SIMD face) with slots.</summary>
    private void ApplyFaceToSlots(FaceBatch b, int i, float k, float dm, float dpx, float dpy, float de, int key)
    {
        int l = b.L[i], r = b.R[i], fl = b.Dir[i];
        Touch(l);
        SlotMain(l * 4 + fl, key, SlSpec | (dm < 0 ? SlInflow : 0), -dpx, -dpy, -de);
        float totL = Gas.Total[l], totR = Gas.Total[r];
        float invL = totL > 1e-30f ? 1 / totL : 0, invR = totR > 1e-30f ? 1 / totR : 0;
        float side = b.Side[i], wL = b.WL[i], wR = b.WR[i], wD = b.WD[i], mL = b.ML[i], mR = b.MR[i];
        float rhoL = b.RhoL[i], rhoR = b.RhoR[i], fm = b.Fm[i];
        int ns = Gas.Species.Count;
        int fid = FaceId(l, fl), o = fid * _spStride;
        var fsp = _faceSp;
        ulong mask = 0;
        for (int s = 0; s < ns; s++)
        {
            var arr = Gas.Rho[s];
            float al = arr[l], ar = arr[r];
            if (al == 0 && ar == 0) continue;
            mask |= 1UL << s;
            float yl = al != 0 ? al * invL : 0, yr = ar != 0 ? ar * invR : 0; // as Riemann (0, not 0 * inf)
            fsp[o + s] = side > 0 ? fm * yl * k : side < 0 ? fm * yr * k
                : (wL * mL * yl + wR * mR * yr + wD * (rhoR * yr - rhoL * yl)) * k;
        }
        _faceMask[fid] = mask;
        Touch(r);
        SlotMain(r * 4 + ((fl + 2) & 3), key, SlSpec | SlPlus | (dm > 0 ? SlInflow : 0), dpx, dpy, de);
    }

    /// <summary>A wall face's impulse on gas cell g (no species, no energy), into g's slot.</summary>
    private void WallToSlot(int g, int side, int key, float mx, float my)
    {
        Touch(g);
        SlotMain(g * 4 + side, key, 0, mx, my, 0);
    }

    /// <summary>The sleeping-face balance of cell j (see <see cref="SleepingFaceBalance"/>), kept in j's slot (after the
    /// main terms of the same face, if any).</summary>
    private void SlotPost(int si, int key, float mx, float my, float en, float fm)
    {
        Touch(si >> 2);
        ref var s = ref _slot[si];
        if (s.Flags == 0) { s.Mx = 0; s.My = 0; s.En = 0; s.Key = (ushort)key; s.Flags = SlUsed; }
        s.Flags |= SlPost;
        ref var x = ref _slotX[si];
        x.MxB = mx; x.MyB = my; x.EnB = en; x.Fm = fm;
    }
}

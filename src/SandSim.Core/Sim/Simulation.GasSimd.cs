using System;
using System.Numerics;

namespace SandSim.Core.Sim;

/// <summary>
/// M6d: SIMD face fluxes. A tile's faces are first listed in the order the scalar loop visits them. The common case, a
/// face between two open gas cells that are both above the vacuum density (zero G, both tiles stepping), is gathered
/// into structure-of-arrays lanes and its HLLC / HLLE flux (with the low-Mach reconstruction) is computed
/// <see cref="Vector{T}.Count"/> faces at a time (4 doubles with AVX2). The fluxes are then applied in the original face
/// order, with the other faces (walls, vacuum, trace gas, sinks, sleeping neighbours, gravity) going through the scalar
/// <see cref="Face"/>; every expression keeps the scalar operation order, so the result is the same to the last bit.
/// </summary>
public sealed partial class Simulation
{
    private sealed class FaceBatch
    {
        public int NFaces, NB;
        // all faces of the tile in visiting order: cell, x, y, dx, dy, batch lane (-1: scalar)
        public int[] FC = new int[64], FX = new int[64], FY = new int[64], FDx = new int[64], FDy = new int[64], FLane = new int[64], FKey = new int[64];
        // batched lanes: left / right cell, face index from left (E 0, S 1, W 2, N 3)
        public int[] L = new int[64], R = new int[64], Dir = new int[64];
        public float[] RhoL = new float[64], UL = new float[64], TL = new float[64], PL = new float[64], CL = new float[64], EL = new float[64], GuL = new float[64], GvL = new float[64];
        public float[] RhoR = new float[64], UR = new float[64], TR = new float[64], PR = new float[64], CR = new float[64], ER = new float[64], GuR = new float[64], GvR = new float[64];
        public float[] Fm = new float[64], Fn = new float[64], Ft = new float[64], Fe = new float[64];
        public float[] WL = new float[64], WR = new float[64], WD = new float[64], ML = new float[64], MR = new float[64], Side = new float[64];

        public void Reset() { NFaces = 0; NB = 0; }

        public void Grow()
        {
            int n = FC.Length * 2;
            foreach (var f in typeof(FaceBatch).GetFields())
            {
                if (f.GetValue(this) is int[] ia) { Array.Resize(ref ia, n); f.SetValue(this, ia); }
                else if (f.GetValue(this) is float[] da) { Array.Resize(ref da, n); f.SetValue(this, da); }
            }
        }
    }

    [ThreadStatic] private static FaceBatch? _faceBatchTls;
    private static FaceBatch FaceBatchForThread() => _faceBatchTls ??= new FaceBatch();

    /// <summary>Can the face (c -> neighbour in direction dx, dy) take the SIMD path? Mirrors the branches of
    /// <see cref="Face"/> and <see cref="Riemann"/>: both cells open gas (not sinks), both above the vacuum density, the
    /// neighbour's tile stepping, no gravity.</summary>
    private bool FaceSimdOk(int c, int x, int y, int dx, int dy, out int j)
    {
        j = -1;
        if (HasGravity) return false;
        int nx = x + dx, ny = y + dy;
        if (!W.InGrid(nx, ny)) return false;
        j = ny * W.W + nx;
        if (!GasOpen(c) || !GasOpen(j) || IsSink(c) || IsSink(j)) return false;
        if (Gas.Total[c] <= 0 && Gas.Total[j] <= 0) return false;
        if (!_gasActive[W.TileOfIndex(j)]) return false;
        GasPrim(c); GasPrim(j);
        float rv = Cfg.GasMinDensity;
        return _gp[c].Rho >= rv && _gp[j].Rho >= rv;
    }

    private void QueueFace(FaceBatch b, int c, int x, int y, int dx, int dy, int key)
    {
        if (b.NFaces + 4 >= b.FC.Length) b.Grow();
        int k = b.NFaces++;
        b.FC[k] = c; b.FX[k] = x; b.FY[k] = y; b.FDx[k] = dx; b.FDy[k] = dy; b.FLane[k] = -1; b.FKey[k] = key;
        if (!FaceSimdOk(c, x, y, dx, dy, out int j)) return;
        int i = b.NB++;
        b.FLane[k] = i;
        float nxw = dx, nyw = -dy;
        b.L[i] = c; b.R[i] = j; b.Dir[i] = dx == 1 ? 0 : dy == 1 ? 1 : dx == -1 ? 2 : 3;
        float V = W.CellVolume;
        b.RhoL[i] = _gp[c].Rho; b.UL[i] = _gp[c].U * nxw + _gp[c].V * nyw; b.TL[i] = -_gp[c].U * nyw + _gp[c].V * nxw; b.PL[i] = _gp[c].P; b.CL[i] = _gp[c].C;
        b.EL[i] = Gas.En[c] / V * 1.0f; b.GuL[i] = _gp[c].U; b.GvL[i] = _gp[c].V;
        b.RhoR[i] = _gp[j].Rho; b.UR[i] = _gp[j].U * nxw + _gp[j].V * nyw; b.TR[i] = -_gp[j].U * nyw + _gp[j].V * nxw; b.PR[i] = _gp[j].P; b.CR[i] = _gp[j].C;
        b.ER[i] = Gas.En[j] / V * 1.0f; b.GuR[i] = _gp[j].U; b.GvR[i] = _gp[j].V;
    }

    /// <summary>Compute the batched fluxes, then apply every face of the tile in visiting order.</summary>
    private void FlushFaces(FaceBatch b, float h, float area, GasAcc acc)
    {
        if (SimProf.On) { System.Threading.Interlocked.Add(ref SimProf.N[62], b.NB); System.Threading.Interlocked.Add(ref SimProf.N[63], b.NFaces - b.NB); }
        long q0 = SimProf.Now();
        if (b.NB > 0) FluxKernel(b, Cfg.GasLowMach, Cfg.GasHllc);
        if (SimProf.On) { SimProf.AddTicks(65, SimProf.Now() - q0); q0 = SimProf.Now(); }
        for (int k = 0; k < b.NFaces; k++)
        {
            int i = b.FLane[k];
            if (i < 0) Face(b.FC[k], b.FX[k], b.FY[k], b.FDx[k], b.FDy[k], h, area, acc, b.FKey[k]);
            else ApplyFace(b, i, h, area, b.FKey[k]);
        }
        if (SimProf.On) SimProf.AddTicks(66, SimProf.Now() - q0);
        b.Reset();
    }

    private static void FluxKernel(FaceBatch b, bool lowMach, bool hllc)
    {
        int n = b.NB, w = Vector<float>.Count;
        int nv = (n + w - 1) / w * w;
        if (nv > b.RhoL.Length) b.Grow();
        for (int i = n; i < nv; i++)
        {
            // padding lanes: a copy of lane 0 (results unused)
            b.RhoL[i] = b.RhoL[0]; b.UL[i] = b.UL[0]; b.TL[i] = b.TL[0]; b.PL[i] = b.PL[0]; b.CL[i] = b.CL[0]; b.EL[i] = b.EL[0]; b.GuL[i] = b.GuL[0]; b.GvL[i] = b.GvL[0];
            b.RhoR[i] = b.RhoR[0]; b.UR[i] = b.UR[0]; b.TR[i] = b.TR[0]; b.PR[i] = b.PR[0]; b.CR[i] = b.CR[0]; b.ER[i] = b.ER[0]; b.GuR[i] = b.GuR[0]; b.GvR[i] = b.GvR[0];
        }
        var zero = Vector<float>.Zero;
        var one = Vector<float>.One;
        var half = new Vector<float>(0.5f);
        var eps9 = new Vector<float>(1e-9f);
        var c03 = new Vector<float>(0.3f);
        var c005 = new Vector<float>(0.05f);
        var c01 = new Vector<float>(0.1f);
        var minus1 = new Vector<float>(-1.0f);
        for (int i = 0; i < nv; i += w)
        {
            var rhoL = new Vector<float>(b.RhoL, i); var uL = new Vector<float>(b.UL, i); var tL = new Vector<float>(b.TL, i);
            var pL = new Vector<float>(b.PL, i); var cL = new Vector<float>(b.CL, i); var EL = new Vector<float>(b.EL, i);
            var rhoR = new Vector<float>(b.RhoR, i); var uR = new Vector<float>(b.UR, i); var tR = new Vector<float>(b.TR, i);
            var pR = new Vector<float>(b.PR, i); var cR = new Vector<float>(b.CR, i); var ER = new Vector<float>(b.ER, i);
            if (lowMach)
            {
                var guL = new Vector<float>(b.GuL, i); var gvL = new Vector<float>(b.GvL, i);
                var guR = new Vector<float>(b.GuR, i); var gvR = new Vector<float>(b.GvR, i);
                var ma = Vector.Max(Vector.SquareRoot(guL * guL + gvL * gvL) / Vector.Max(cL, eps9),
                                    Vector.SquareRoot(guR * guR + gvR * gvR) / Vector.Max(cR, eps9));
                var z = Vector.Min(one, ma);
                var smooth = Vector.LessThan(ma, c03)
                           & Vector.LessThan(Vector.Abs(pL - pR), c005 * Vector.Max(pL, pR))
                           & Vector.LessThan(Vector.Abs(uL - uR), c01 * Vector.Min(cL, cR))
                           & Vector.LessThan(z, one);
                if (smooth != Vector<int>.Zero)
                {
                    var um = half * (uL + uR);
                    var du = half * z * (uL - uR);
                    var uLn = um + du; var uRn = um - du;
                    EL = Vector.ConditionalSelect(smooth, EL + half * rhoL * (uLn * uLn - uL * uL), EL);
                    ER = Vector.ConditionalSelect(smooth, ER + half * rhoR * (uRn * uRn - uR * uR), ER);
                    uL = Vector.ConditionalSelect(smooth, uLn, uL);
                    uR = Vector.ConditionalSelect(smooth, uRn, uR);
                }
            }
            // Davis / Einfeldt wave speeds
            var sq = Vector.SquareRoot(rhoL); var sqr = Vector.SquareRoot(rhoR);
            var ssum = sq + sqr;
            var ur = (sq * uL + sqr * uR) / ssum;
            var dU = uR - uL;
            var cr = Vector.SquareRoot((sq * cL * cL + sqr * cR * cR) / ssum + half * sq * sqr / (ssum * ssum) * dU * dU);
            var sL = Vector.Min(uL - cL, ur - cr);
            var sR = Vector.Max(uR + cR, ur + cr);
            var mL = rhoL * uL; var mR = rhoR * uR;
            // HLLC (contact-resolving) where the star speed lies between the waves
            var dl = rhoL * (sL - uL); var dr = rhoR * (sR - uR); var den = dl - dr;
            var ssc = (pR - pL + uL * dl - uR * dr) / den;
            Vector<int> hv = Vector<int>.Zero;
            if (hllc)
                hv = ~Vector.Equals(den, zero) & Vector.LessThan(sL, sR) & Vector.GreaterThan(ssc, sL) & Vector.LessThan(ssc, sR);
            var left = hv & Vector.GreaterThanOrEqual(ssc, zero);
            var right = hv & ~left;
            var rk = Vector.ConditionalSelect(left, rhoL, rhoR); var uk = Vector.ConditionalSelect(left, uL, uR);
            var pk = Vector.ConditionalSelect(left, pL, pR); var ek = Vector.ConditionalSelect(left, EL, ER);
            var tk = Vector.ConditionalSelect(left, tL, tR); var sk = Vector.ConditionalSelect(left, sL, sR);
            var mk = rk * uk;
            var fmC = mk; var fnC = mk * uk + pk; var feC = uk * (ek + pk);
            var star = (left & Vector.LessThan(sL, zero)) | (right & Vector.GreaterThan(sR, zero));
            if (star != Vector<int>.Zero)
            {
                var rs = rk * (sk - uk) / (sk - ssc);
                var pt = Vector.ConditionalSelect(Vector.Equals(sk, uk), zero, pk / (rk * (sk - uk))); // dust: 0, not 0 * inf
                var es = rs * (ek / rk + (ssc - uk) * (ssc + pt));
                fmC = Vector.ConditionalSelect(star, fmC + sk * (rs - rk), fmC);
                fnC = Vector.ConditionalSelect(star, fnC + sk * (rs * ssc - mk), fnC);
                feC = Vector.ConditionalSelect(star, feC + sk * (es - ek), feC);
            }
            var ftC = fmC * tk;
            // HLLE
            var geL = Vector.GreaterThanOrEqual(sL, zero);
            var leR = Vector.LessThanOrEqual(sR, zero) & ~geL;
            var mid = ~(geL | leR);
            var inv = one / (sR - sL);
            var wL = Vector.ConditionalSelect(geL, one, Vector.ConditionalSelect(mid, sR * inv, zero));
            var wR = Vector.ConditionalSelect(leR, one, Vector.ConditionalSelect(mid, -sL * inv, zero));
            var wD = Vector.ConditionalSelect(mid, sL * sR * inv, zero);
            var fmE = wL * mL + wR * mR + wD * (rhoR - rhoL);
            var fnE = wL * (mL * uL + pL) + wR * (mR * uR + pR) + wD * (rhoR * uR - rhoL * uL);
            var ftE = wL * mL * tL + wR * mR * tR + wD * (rhoR * tR - rhoL * tL);
            var feE = wL * uL * (EL + pL) + wR * uR * (ER + pR) + wD * (ER - EL);
            Vector.ConditionalSelect(hv, fmC, fmE).CopyTo(b.Fm, i);
            Vector.ConditionalSelect(hv, fnC, fnE).CopyTo(b.Fn, i);
            Vector.ConditionalSelect(hv, ftC, ftE).CopyTo(b.Ft, i);
            Vector.ConditionalSelect(hv, feC, feE).CopyTo(b.Fe, i);
            Vector.ConditionalSelect(hv, zero, wL).CopyTo(b.WL, i);
            Vector.ConditionalSelect(hv, zero, wR).CopyTo(b.WR, i);
            Vector.ConditionalSelect(hv, zero, wD).CopyTo(b.WD, i);
            mL.CopyTo(b.ML, i); mR.CopyTo(b.MR, i);
            Vector.ConditionalSelect(left, one, Vector.ConditionalSelect(right, minus1, zero)).CopyTo(b.Side, i);
        }
    }

    /// <summary>The tail of <see cref="Riemann"/> for a batched face (two gas cells, no gravity).</summary>
    private void ApplyFace(FaceBatch b, int i, float h, float area, int key)
    {
        int l = b.L[i], r = b.R[i], fl = b.Dir[i];
        float nx = fl == 0 ? 1 : fl == 2 ? -1 : 0, ny = fl == 1 ? -1 : fl == 3 ? 1 : 0;
        float fm = b.Fm[i], k = h * area;
        float dm = fm * k, dpn = b.Fn[i] * k, dpt = b.Ft[i] * k, de = b.Fe[i] * k;
        if (_gatherOn) { ApplyFaceToSlots(b, i, k, dm, dpn * nx - dpt * ny, dpn * ny + dpt * nx, de, key); return; }
        if (dm > 0) _inflow[r] |= (byte)(1 << ((fl + 2) & 3)); else if (dm < 0) _inflow[l] |= (byte)(1 << fl);
        float dpx = dpn * nx - dpt * ny, dpy = dpn * ny + dpt * nx;
        Touch(l);
        float totL = Gas.Total[l], totR = Gas.Total[r];
        float invL = totL > 1e-30f ? 1 / totL : 0, invR = totR > 1e-30f ? 1 / totR : 0;
        float side = b.Side[i], wL = b.WL[i], wR = b.WR[i], wD = b.WD[i], mL = b.ML[i], mR = b.MR[i];
        float rhoL = b.RhoL[i], rhoR = b.RhoR[i];
        int ns = Gas.Species.Count;
        for (int s = 0; s < ns; s++)
        {
            var arr = Gas.Rho[s];
            float al = arr[l], ar = arr[r];
            if (al == 0 && ar == 0) continue;
            float yl = al != 0 ? al * invL : 0, yr = ar != 0 ? ar * invR : 0; // as Riemann (0, not 0 * inf)
            float fs = side > 0 ? fm * yl * k : side < 0 ? fm * yr * k
                : (wL * mL * yl + wR * mR * yr + wD * (rhoR * yr - rhoL * yl)) * k;
            _dRho[s][l] -= fs;
            _dRho[s][r] += fs;
        }
        _dMx[l] -= dpx; _dMy[l] -= dpy; _dEn[l] -= de;
        Touch(r);
        _dMx[r] += dpx; _dMy[r] += dpy; _dEn[r] += de;
    }
}

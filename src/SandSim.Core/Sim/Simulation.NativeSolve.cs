using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SandSim.Core.Native;

namespace SandSim.Core.Sim;

/// <summary>
/// The event solver's sub-step on the C core (native/src/solve.c): PrepareBond, the bond and contact passes (strips in
/// parallel, then the edges, as in ParticleSubstep) and PostSubstep's bond-failure test. Same operations in the same
/// order as the C# code. A pinned end whose hold is exceeded, or an asleep one, goes back to the C# TryRelease through
/// a callback on the same thread (_tctx and the newly-free lists as in the C# path).
/// </summary>
public sealed unsafe partial class Simulation
{
    private bool UseCSolve => Cfg.CSolve && CNative.Available && !AuditTrace && !TraceLite;
    public long CSolveSubsteps;

    [NoDeepCopy] private float[] _nmYield = Array.Empty<float>(), _nmTens = Array.Empty<float>(), _nmComp = Array.Empty<float>(),
        _nmFail = Array.Empty<float>(), _nmRest = Array.Empty<float>(), _nmFric = Array.Empty<float>(), _nmSoft = Array.Empty<float>();
    [NoDeepCopy] private IntPtr _esCtx;
    [NoDeepCopy] private int[] _esFail = Array.Empty<int>();
    private float _relH;
    [ThreadStatic] private static Simulation? _relSim;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int ReleaseCb(int i, float jx, float jy)
    {
        var s = _relSim!;
        return s.TryRelease(i, jx, jy, s._relH) ? 1 : 0;
    }

    private void EnsureSolveMats()
    {
        EnsureNativeMats();
        int n = Mats.Count;
        if (_nmYield.Length == n) return;
        _nmYield = new float[n]; _nmTens = new float[n]; _nmComp = new float[n]; _nmFail = new float[n];
        _nmRest = new float[n]; _nmFric = new float[n]; _nmSoft = new float[n];
        for (int i = 0; i < n; i++)
        {
            var md = Mats[i];
            _nmYield[i] = md.YieldPa; _nmTens[i] = md.TensilePa; _nmComp[i] = md.CompressivePa; _nmFail[i] = md.FailureStrain;
            _nmRest[i] = md.Restitution; _nmFric[i] = md.Friction; _nmSoft[i] = md.SoftenStartK;
        }
    }

    /// <summary>ParticleSubstep from PrepareBond to the end of the iterations (the C# block it replaces is kept in
    /// ParticleSubstep for CSolve=False).</summary>
    private void SolveSubstepC(float h, ref long q0)
    {
        EnsureSolveMats();
        PairYieldVelocity(0, 0);
        var rb = RegionBonds;
        int iters = Math.Max(1, Cfg.BondIterations);
        fixed (float* x = P.X, y = P.Y, vx = P.Vx, vy = P.Vy, m = P.M, e = P.E, absx = P.AbsX, absy = P.AbsY, s = P.S, bs = P.BondScale)
        fixed (PFlags* fl = P.Flags) fixed (short* mat = P.Mat) fixed (int* lc = P.LastContactStep, org = P.Origin, slots = P.BondSlots)
        fixed (int* ba = B.A, bb = B.B) fixed (bool* alive = B.Alive, yl = B.Yielded)
        fixed (float* lo = B.LOrig, area = B.Area, weib = B.Weib, capT = B.CapT, capC = B.CapC, acc = B.Acc)
        fixed (int* held = _heldTouch, towner = W.TileOwner) fixed (byte* rbp = rb)
        fixed (float* cps = _nmCpS, cpl = _nmCpL, cv = _nmCv, melt = _nmMelt, boil = _nmBoil, lf = _nmLf, ems = _nmEms, eme = _nmEme,
            ebs = _nmEbs, ebe = _nmEbe)
        fixed (float* yp = _nmYield, tp = _nmTens, cp = _nmComp, fs = _nmFail, rs = _nmRest, fr = _nmFric, sk = _nmSoft, pyv = _yieldV)
        {
            var mats = new CNative.Mats
            {
                Count = Mats.Count, CpSolid = cps, CpLiquid = cpl, CvGas = cv, MeltK = melt, BoilK = boil, LatentFusion = lf,
                EMeltStart = ems, EMeltEnd = eme, EBoilStart = ebs, EBoilEnd = ebe,
            };
            var c = new CNative.ESolve
            {
                X = x, Y = y, Vx = vx, Vy = vy, M = m, E = e, AbsX = absx, AbsY = absy, S = s, BondScale = bs, Flags = (byte*)fl, Mat = mat,
                LastContact = lc, Origin = org, BondSlots = slots, Count = P.Count,
                BA = ba, BB = bb, BAlive = (byte*)alive, BLOrig = lo, BArea = area, BWeib = weib, BCapT = capT, BCapC = capC, BAcc = acc,
                BYielded = (byte*)yl, HeldTouch = held, HeldLen = _heldTouch.Length, PStep = PStep, Mats = &mats,
                YieldPa = yp, TensilePa = tp, CompressivePa = cp, FailureStrain = fs, Restitution = rs, Friction = fr, SoftenK = sk,
                PairYieldV = pyv, NMat = Mats.Count,
                W = W.W, Hgt = W.H, TileSize = W.TileSize, TilesX = W.TilesX, OX = W.OX, OY = W.OY, Cell = W.Cell, Depth = Depth,
                DiagFrac = Cfg.DiagonalBondAreaFraction, AxialFrac = Cfg.AxialBondAreaFraction, RegionBonds = rbp, TileOwner = towner,
                Cf = Cfg.ContactFraction, SettleSpeed = Cfg.SettleSpeedMs, H = h,
                Release = (IntPtr)(delegate* unmanaged[Cdecl]<int, float, float, int>)&ReleaseCb,
            };
            var prevSim = _relSim;
            _esCtx = (IntPtr)(&c); _relH = h; _relSim = this;
            try
            {
                var ab = CollectionsMarshal.AsSpan(_actBonds);
                fixed (int* abp = ab)
                    if (CNative.ss_prepare_bonds(&c, abp, ab.Length, Math.Max(1, Workers)) != 0) throw new InvalidOperationException("ss_prepare_bonds failed");
                Prof(7, ref q0);
                Array.Clear(P.AbsX, 0, P.Count); Array.Clear(P.AbsY, 0, P.Count);
                PartitionConstraints();
                var pis = CollectionsMarshal.AsSpan(_pairI);
                var pjs = CollectionsMarshal.AsSpan(_pairJ);
                fixed (int* pi = pis, pj = pjs) fixed (bool* ps = _pinSnap)
                {
                    c.PairI = pi; c.PairJ = pj; c.PinSnap = (byte*)ps;
                    for (int it = 0; it < iters; it++)
                    {
                        long qb = PStatEnv || SimProf.On ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                        if (_stripsOn)
                        {
                            SolveStripsC(it == 0);
                            Prof(12, ref qb);
                            SolvePassC(&c, CollectionsMarshal.AsSpan(_bBonds), CollectionsMarshal.AsSpan(_bPairs), true, _bPairs.Count, it == 0);
                            Prof(13, ref qb);
                        }
                        else
                        {
                            SolvePassC(&c, CollectionsMarshal.AsSpan(_actBonds), default, false, _pairI.Count, it == 0);
                            Prof(12, ref qb);
                        }
                        // Newly released particles join the dynamic set for the rest of the sub-step.
                        if (_newlyFree.Count > 0)
                        {
                            foreach (int i in _newlyFree)
                            {
                                _dyn.Add(i);
                                int before = _actBonds.Count;
                                AddBondsOf(i);
                                for (int k = before; k < _actBonds.Count; k++)
                                {
                                    PrepareBond(_actBonds[k], h);
                                    if (_stripsOn) _bBonds.Add(_actBonds[k]);
                                }
                            }
                            _newlyFree.Clear();
                        }
                    }
                }
            }
            finally { _esCtx = IntPtr.Zero; _relSim = prevSim; }
        }
        CSolveSubsteps++;
    }

    /// <summary>One serial pass (bonds, then contacts; pairs listed by index, or all pairs) on the anchor ledger.</summary>
    private void SolvePassC(CNative.ESolve* c, Span<int> bonds, Span<int> pairs, bool listed, int np, bool first)
    {
        var led = new CNative.ELedger { Px = AnchorPx, Py = AnchorPy, L = AnchorL, Strip = 0 };
        int r;
        long tc = SimProf.Now();
        fixed (int* bp = bonds, pp = pairs) r = CNative.ss_solve_pass(c, bp, bonds.Length, listed ? pp : null, np, first ? 1 : 0, &led);
        SimProf.Add(29, tc);
        if (r != 0) throw new InvalidOperationException("ss_solve_pass failed");
        AnchorPx = led.Px; AnchorPy = led.Py; AnchorL = led.L;
    }

    private Action<int>? _stripRunC;
    private bool _stripFirst;

    /// <summary>SolveStrips with each strip's passes in C (strip ledger, pin snapshot); merge as in SolveStrips.</summary>
    private void SolveStripsC(bool firstIter)
    {
        _stripFirst = firstIter;
        _stripRunC ??= StripRunC;
        if (Workers > 1) System.Threading.Tasks.Parallel.For(0, NStrips, _par, _stripRunC);
        else for (int s = 0; s < NStrips; s++) _stripRunC(s);
        foreach (var c in _strips)
        {
            AnchorPx += c.Px; AnchorPy += c.Py; AnchorL += c.L;
            c.Px = 0; c.Py = 0; c.L = 0;
            _newlyFree.AddRange(c.NewlyFree);
            c.NewlyFree.Clear();
        }
        foreach (var c in _strips)
        {
            foreach (int i in c.WakeReq)
                if ((P.Flags[i] & PFlags.Asleep) != 0) WakeAsleepPiece(i);
            c.WakeReq.Clear();
        }
    }

    private void StripRunC(int s)
    {
        var c = _strips[s];
        var prev = _relSim;
        _tctx = c; _relSim = this;
        try
        {
            var led = new CNative.ELedger { Fpx = c.Px, Fpy = c.Py, Fl = c.L, Strip = 1 };
            var b = CollectionsMarshal.AsSpan(c.Bonds);
            var p = CollectionsMarshal.AsSpan(c.Pairs);
            int r;
            long tc = SimProf.Now();
            fixed (int* bp = b, pp = p) r = CNative.ss_solve_pass((CNative.ESolve*)_esCtx, bp, b.Length, pp, p.Length, _stripFirst ? 1 : 0, &led);
            SimProf.Add(28, tc);
            if (r != 0) throw new InvalidOperationException("ss_solve_pass failed");
            c.Px = led.Fpx; c.Py = led.Fpy; c.L = led.Fl;
        }
        finally { _tctx = null; _relSim = prev; }
    }

    /// <summary>PostSubstep's bond test in C: the failing bonds in _actBonds order, then BreakBond on each.</summary>
    private void BondFailuresC()
    {
        EnsureSolveMats();
        int nb = _actBonds.Count;
        if (nb == 0) return;
        if (_esFail.Length < nb) _esFail = new int[Math.Max(nb, 2 * _esFail.Length)];
        int nf;
        var ab = CollectionsMarshal.AsSpan(_actBonds);
        fixed (float* x = P.X, y = P.Y) fixed (PFlags* fl = P.Flags) fixed (short* mat = P.Mat)
        fixed (int* ba = B.A, bb = B.B) fixed (bool* alive = B.Alive) fixed (float* lo = B.LOrig, weib = B.Weib, fs = _nmFail)
        fixed (int* abp = ab, outp = _esFail)
        {
            var c = new CNative.ESolve
            {
                X = x, Y = y, Flags = (byte*)fl, Mat = mat, BA = ba, BB = bb, BAlive = (byte*)alive, BLOrig = lo, BWeib = weib,
                FailureStrain = fs, Count = P.Count, NMat = Mats.Count,
            };
            nf = CNative.ss_bond_failures(&c, abp, nb, outp);
        }
        if (nf < 0) throw new InvalidOperationException("ss_bond_failures failed");
        for (int q = 0; q < nf; q++) BreakBond(_esFail[q]);
    }
}

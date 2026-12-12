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
        if (_pinSnap.Length < P.Count) _pinSnap = new bool[Math.Max(P.Count, 2 * _pinSnap.Length)];
        var pis = CollectionsMarshal.AsSpan(_pairI);
        var pjs = CollectionsMarshal.AsSpan(_pairJ);
        fixed (float* x = P.X, y = P.Y, vx = P.Vx, vy = P.Vy, m = P.M, e = P.E, absx = P.AbsX, absy = P.AbsY, s = P.S, bs = P.BondScale)
        fixed (PFlags* fl = P.Flags) fixed (short* mat = P.Mat) fixed (int* lc = P.LastContactStep, org = P.Origin, slots = P.BondSlots)
        fixed (int* ba = B.A, bb = B.B) fixed (bool* alive = B.Alive, yl = B.Yielded)
        fixed (float* lo = B.LOrig, area = B.Area, weib = B.Weib, capT = B.CapT, capC = B.CapC, acc = B.Acc)
        fixed (int* held = _heldTouch, towner = W.TileOwner) fixed (byte* rbp = rb)
        fixed (int* pi = pis, pj = pjs) fixed (bool* ps = _pinSnap)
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
                WakeSpeed = Cfg.WakeSpeedMs, LiquidWakeSpeed = Cfg.LiquidWakeSpeedMs,
                Release = (IntPtr)(delegate* unmanaged[Cdecl]<int, float, float, int>)&ReleaseCb,
                PairI = pi, PairJ = pj, PinSnap = (byte*)ps,
            };
            var prevSim = _relSim;
            _esCtx = (IntPtr)(&c); _relH = h; _relSim = this;
            try
            {
                PrepareBondsC(&c);
                Prof(7, ref q0);
                Array.Clear(P.AbsX, 0, P.Count); Array.Clear(P.AbsY, 0, P.Count);
                PartitionC(&c);
                {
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

    /// <summary>PrepareBond over _actBonds in C; in chunks on the workers from 4096 bonds (each bond writes only its
    /// own capacities, so the split does not change anything).</summary>
    private void PrepareBondsC(CNative.ESolve* c)
    {
        int nb = _actBonds.Count;
        var ab = CollectionsMarshal.AsSpan(_actBonds);
        fixed (int* abp = ab)
        {
            if (Workers <= 1 || nb < 4096)
            {
                if (CNative.ss_prepare_bonds(c, abp, nb, 1) != 0) throw new InvalidOperationException("ss_prepare_bonds failed");
                return;
            }
            IntPtr cp = (IntPtr)c, bp = (IntPtr)abp;
            int chunks = Workers;
            System.Threading.Tasks.Parallel.For(0, chunks, _par, k =>
            {
                int a = (int)((long)nb * k / chunks), b = (int)((long)nb * (k + 1) / chunks);
                if (CNative.ss_prepare_bonds((CNative.ESolve*)cp, (int*)bp + a, b - a, 1) != 0) throw new InvalidOperationException("ss_prepare_bonds failed");
            });
        }
    }

    [NoDeepCopy] private int[] _ptBonds = Array.Empty<int>(), _ptPairs = Array.Empty<int>();

    /// <summary>PartitionConstraints in C (same strips, edges, pin snapshot and lists, in order).</summary>
    private void PartitionC(CNative.ESolve* c)
    {
        _stripsOn = false;
        foreach (var st in _strips) { st.Bonds.Clear(); st.Pairs.Clear(); }
        _bBonds.Clear(); _bPairs.Clear();
        int nb = _actBonds.Count, np = _pairI.Count;
        if (_ptBonds.Length < nb) _ptBonds = new int[Math.Max(nb, 2 * _ptBonds.Length)];
        if (_ptPairs.Length < np) _ptPairs = new int[Math.Max(np, 2 * _ptPairs.Length)];
        int* boff = stackalloc int[NStrips + 2];
        int* poff = stackalloc int[NStrips + 2];
        float* edges = stackalloc float[NStrips + 1];
        int ax = 0, r;
        var dyn = CollectionsMarshal.AsSpan(_dyn);
        var ab = CollectionsMarshal.AsSpan(_actBonds);
        fixed (int* dp = dyn, abp = ab, bo = _ptBonds, po = _ptPairs)
            r = CNative.ss_partition(c, dp, dyn.Length, abp, nb, np, Cfg.StripSolveMinParticles, edges, &ax, c->PinSnap, bo, boff, po, poff);
        if (r < 0) throw new InvalidOperationException("ss_partition failed");
        if (r == 0) return;
        _stripsOn = true;
        _stripAlongX = ax != 0;
        for (int s = 0; s <= NStrips; s++) _stripEdge[s] = edges[s];
        for (int s = 0; s < NStrips; s++)
        {
            _strips[s].Bonds.AddRange(new ReadOnlySpan<int>(_ptBonds, boff[s], boff[s + 1] - boff[s]));
            _strips[s].Pairs.AddRange(new ReadOnlySpan<int>(_ptPairs, poff[s], poff[s + 1] - poff[s]));
        }
        _bBonds.AddRange(new ReadOnlySpan<int>(_ptBonds, boff[NStrips], boff[NStrips + 1] - boff[NStrips]));
        _bPairs.AddRange(new ReadOnlySpan<int>(_ptPairs, poff[NStrips], poff[NStrips + 1] - poff[NStrips]));
    }

    [NoDeepCopy] private int[] _cdDyn = Array.Empty<int>(), _cdBonds = Array.Empty<int>();

    /// <summary>The dynamic list and CollectActiveBonds in C (same lists, same stamps, Acc = 0).</summary>
    private void CollectDynC()
    {
        if (_bondStamp.Length < B.Count) Array.Resize(ref _bondStamp, Math.Max(B.Count, _bondStamp.Length * 2));
        _bondStampGen++;
        if (_bondStampGen == int.MaxValue) { Array.Clear(_bondStamp); _bondStampGen = 1; }
        if (_cdDyn.Length < P.Count) _cdDyn = new int[Math.Max(P.Count, 2 * _cdDyn.Length)];
        if (_cdBonds.Length < B.Count) _cdBonds = new int[Math.Max(B.Count, 2 * _cdBonds.Length)];
        int nd = 0, nb = 0, r;
        fixed (PFlags* fl = P.Flags) fixed (int* slots = P.BondSlots, ba = B.A, bb = B.B) fixed (bool* alive = B.Alive) fixed (float* acc = B.Acc)
        fixed (int* dp = _cdDyn, bp = _cdBonds, st = _bondStamp)
        {
            var c = new CNative.ESolve { Flags = (byte*)fl, BondSlots = slots, BA = ba, BB = bb, BAlive = (byte*)alive, BAcc = acc, Count = P.Count };
            r = CNative.ss_collect_dyn(&c, dp, &nd, bp, &nb, st, _bondStampGen);
        }
        if (r != 0) throw new InvalidOperationException("ss_collect_dyn failed");
        _dyn.Clear(); _dyn.AddRange(new ReadOnlySpan<int>(_cdDyn, 0, nd));
        _actBonds.Clear(); _actBonds.AddRange(new ReadOnlySpan<int>(_cdBonds, 0, nb));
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

    /// <summary>PostSubstep's particle loop: C scans in order and does the particles without outside effects; each
    /// particle it stops at runs the C# body (same code as PostSubstep), then the scan resumes after it.</summary>
    private void PostParticlesC(float x0, float y0, float x1, float y1)
    {
        EnsureNativeMats();
        int nd = _dyn.Count, q = 0;
        while (q < nd)
        {
            int next;
            var dyn = CollectionsMarshal.AsSpan(_dyn);
            fixed (float* x = P.X, y = P.Y, vx = P.Vx, vy = P.Vy, m = P.M, e = P.E, pk = P.PeakT) fixed (PFlags* fl = P.Flags)
            fixed (short* mat = P.Mat) fixed (int* evp = P.Ev, dp = dyn, towner = W.TileOwner, body = W.BodyAt) fixed (CellKind* kind = W.Kind)
            fixed (float* cps = _nmCpS, cpl = _nmCpL, cv = _nmCv, melt = _nmMelt, boil = _nmBoil, lf = _nmLf, ems = _nmEms, eme = _nmEme,
                ebs = _nmEbs, ebe = _nmEbe)
            {
                var mats = new CNative.Mats
                {
                    Count = Mats.Count, CpSolid = cps, CpLiquid = cpl, CvGas = cv, MeltK = melt, BoilK = boil, LatentFusion = lf,
                    EMeltStart = ems, EMeltEnd = eme, EBoilStart = ebs, EBoilEnd = ebe,
                };
                var c = new CNative.ESolve
                {
                    X = x, Y = y, Vx = vx, Vy = vy, M = m, E = e, Flags = (byte*)fl, Mat = mat, Count = P.Count, Mats = &mats, NMat = Mats.Count,
                    W = W.W, Hgt = W.H, TileSize = W.TileSize, TilesX = W.TilesX, OX = W.OX, OY = W.OY, Cell = W.Cell, TileOwner = towner,
                };
                next = CNative.ss_post_scan(&c, pk, evp, (byte*)kind, body, dp, q, nd, x0, y0, x1, y1, Cfg.LiquidGrowSpeedMs);
            }
            if (next < 0) throw new InvalidOperationException("ss_post_scan failed");
            if (next >= nd) break;
            int i = _dyn[next];
            q = next + 1;
            if ((P.Flags[i] & PFlags.Dead) != 0) continue;
            float px = P.X[i], py = P.Y[i];
            if (px < x0 || px >= x1 || py < y0 || py >= y1)
            {
                float ke = 0.5f * P.M[i] * (P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]);
                BookOutflow(P.M[i], P.E[i] + ke + (HasGravity ? P.M[i] * PotentialAt(px, py) : 0), P.Vx[i], P.Vy[i], px, py);
                KillParticle(i);
                continue;
            }
            PhaseChange(i);
            if ((P.Flags[i] & PFlags.Dead) != 0) continue;
            GrowRegionNear(i);
        }
    }

    /// <summary>GridAgg over cells [i0, i1) in C (native/src/health.c), into pa.</summary>
    private void GridAggC(CompAgg pa, int nc, int i0, int i1)
    {
        int r;
        fixed (short* mat = W.Mat, comp = W.Comp, home = Gas.HomeComp) fixed (CellKind* kind = W.Kind) fixed (byte* bonds = W.Bonds)
        fixed (float* mass = W.Mass, energy = W.Energy, peak = W.PeakT, dmg = W.Damage, gtot = Gas.Total)
        fixed (int* body = W.BodyAt, owner = W.TileOwner, tidx = W.TileIdx)
        fixed (float* cps = _nmCpS, cpl = _nmCpL, cv = _nmCv, melt = _nmMelt, boil = _nmBoil, lf = _nmLf, ems = _nmEms, eme = _nmEme,
            ebs = _nmEbs, ebe = _nmEbe, soft = _nmSoft)
        fixed (float* am = pa.Mass, ahb = pa.HalfBonds, acon = pa.Contents, amax = pa.MaxT, asmt = pa.SumMT, asol = pa.SolidM, aheat = pa.HeatM,
            admg = pa.DmgM, acf = pa.CellsF)
        fixed (int* acel = pa.Cells, abase = pa.BaseCells, aexp = pa.Exposed)
        {
            var w = NativeWorld(mat, (byte*)kind, mass, energy, peak, body, owner, tidx);
            var m = new CNative.Mats
            {
                Count = Mats.Count, CpSolid = cps, CpLiquid = cpl, CvGas = cv, MeltK = melt, BoilK = boil, LatentFusion = lf,
                EMeltStart = ems, EMeltEnd = eme, EBoilStart = ebs, EBoilEnd = ebe,
            };
            var a = new CNative.HAgg
            {
                Mass = am, HalfBonds = ahb, Contents = acon, MaxT = amax, SumMT = asmt, SolidM = asol, HeatM = aheat, DmgM = admg, CellsF = acf,
                Cells = acel, BaseCells = abase, Exposed = aexp,
            };
            r = CNative.ss_health_grid(&w, &m, comp, bonds, dmg, gtot, home, soft, nc, i0, i1, &a);
        }
        if (r != 0) throw new InvalidOperationException("ss_health_grid failed");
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

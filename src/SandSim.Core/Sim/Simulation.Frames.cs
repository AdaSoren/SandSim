using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;

namespace SandSim.Core.Sim;

/// <summary>Overlays (what the tools see on the view grid) and event frames.</summary>
public sealed partial class Simulation
{
    /// <summary>Overlay arrays per render: slots 0..8 are (int)OverlayKind, slot 9 is the Dust overlay (enum value 11;
    /// 9 and 10 are workbench-only kinds this model does not produce). Use <see cref="OverlaySlot"/>.</summary>
    public const int OverlayCount = 10;
    public const int DustSlot = 9;

    /// <summary>Array slot for an overlay kind, or -1 if this model does not produce it.</summary>
    public static int OverlaySlot(OverlayKind kind) =>
        kind == OverlayKind.Dust ? DustSlot : (int)kind is >= 0 and <= 8 ? (int)kind : -1;

    // Per-rect scratch, reused.
    [NoDeepCopy] private float[] _oM = Array.Empty<float>(), _oMT = Array.Empty<float>(), _oBest = Array.Empty<float>(), _oDm = Array.Empty<float>(), _oSp = Array.Empty<float>();
    private int[] _oMat = Array.Empty<int>(), _oComp = Array.Empty<int>(), _oBody = Array.Empty<int>();

    /// <summary>Total mass (condensed + bodies + particles + gas) per view cell of a rect.</summary>
    public float[] MassInRect(int x0, int y0, int w, int h)
    {
        var dest = new float[OverlayCount][];
        for (int k = 0; k < OverlayCount; k++) dest[k] = new float[w * h];
        Render(x0, y0, w, h, dest);
        var m = new float[w * h];
        for (int i = 0; i < m.Length; i++) m[i] = _oM[i];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                m[y * w + x] += Gas.Total[W.Idx(x0 + x, y0 + y)];
        return m;
    }

    /// <summary>Render every overlay for the rect [x0, x0+w) x [y0, y0+h) into dest[kind][w*h].</summary>
    public void Render(int x0, int y0, int w, int h, float[][] dest)
    {
        int n = w * h;
        if (_oM.Length < n)
        {
            _oM = new float[n]; _oMT = new float[n]; _oBest = new float[n]; _oDm = new float[n]; _oSp = new float[n];
            _oMat = new int[n]; _oComp = new int[n]; _oBody = new int[n];
        }
        Array.Clear(_oM, 0, n); Array.Clear(_oMT, 0, n); Array.Clear(_oBest, 0, n); Array.Clear(_oDm, 0, n); Array.Clear(_oSp, 0, n);
        Array.Clear(_oMat, 0, n); Array.Clear(_oComp, 0, n); Array.Clear(_oBody, 0, n);
        // Base cells (each writes only its own view cell, so rows may run in parallel; the result is the same).
        void BaseRows(int ya, int yb)
        {
            for (int y = ya; y < yb; y++)
                for (int x = 0; x < w; x++)
                {
                    int c = W.Idx(x0 + x, y0 + y);
                    float m = W.Mass[c];
                    if (m <= 0) continue;
                    int o = y * w + x;
                    var md = Mats[W.Mat[c]];
                    float sp = W.Kind[c] == CellKind.Solid ? 0 : MathF.Sqrt((float)W.Vx[c] * W.Vx[c] + (float)W.Vy[c] * W.Vy[c]);
                    Accumulate(o, m, md.TemperatureFromE(W.Energy[c] / m), W.Mat[c], W.Comp[c], W.Damage[c], sp, 0);
                }
        }
        RenderRows(h, n, BaseRows);
        _bodySize.Clear();
        foreach (var b in Bodies) _bodySize[b.Id] = b.Count;
        for (int i = 0; i < P.Count; i++)
            if ((P.Flags[i] & PFlags.Dead) == 0 && P.Tag[i] != 0) _bodySize[P.Tag[i]] = _bodySize.TryGetValue(P.Tag[i], out int q) ? q + 1 : 1;
        // Bodies.
        _bodyCrop.Clear();
        foreach (var b in Bodies)
        {
            float r = b.Radius;
            W.CellAt(b.X - r, b.Y + r, out int bx0, out int by0);
            W.CellAt(b.X + r, b.Y - r, out int bx1, out int by1);
            if (bx1 < x0 || by1 < y0 || bx0 >= x0 + w || by0 >= y0 + h) continue;
            float cs = MathF.Cos(b.Angle), sn = MathF.Sin(b.Angle);
            for (int k = 0; k < b.Count; k++)
            {
                float wx = b.X + cs * b.Lx[k] - sn * b.Ly[k], wy = b.Y + sn * b.Lx[k] + cs * b.Ly[k];
                if (!W.CellAt(wx, wy, out int cx, out int cy)) continue;
                int lx = cx - x0, ly = cy - y0;
                if ((uint)lx >= (uint)w || (uint)ly >= (uint)h) continue;
                float m = b.M[k];
                if (m <= 0) continue;
                float vx = b.Vx - b.Omega * (wy - b.Y), vy = b.Vy + b.Omega * (wx - b.X);
                Accumulate(ly * w + lx, m, Mats[b.Mat[k]].TemperatureFromE(b.E[k] / m), b.Mat[k], b.Comp[k], b.Damage[k], MathF.Sqrt(vx * vx + vy * vy), b.Id);
                if (!_bodyCrop.TryGetValue(b.Id, out var lst)) _bodyCrop[b.Id] = lst = new List<int>();
                lst.Add(ly * w + lx);
            }
        }
        // Event particles.
        for (int i = 0; i < P.Count; i++)
        {
            if ((P.Flags[i] & PFlags.Dead) != 0) continue;
            if (!W.CellAt(P.X[i], P.Y[i], out int cx, out int cy)) continue;
            int lx = cx - x0, ly = cy - y0;
            if ((uint)lx >= (uint)w || (uint)ly >= (uint)h) continue;
            float m = P.M[i];
            if (m <= 0) continue;
            Accumulate(ly * w + lx, m, Mats[P.Mat[i]].TemperatureFromE(P.E[i] / m), P.Mat[i], P.Comp[i], P.Dmg[i],
                MathF.Sqrt(P.Vx[i] * P.Vx[i] + P.Vy[i] * P.Vy[i]), P.Tag[i]);
            if (P.Tag[i] != 0)
            {
                if (!_bodyCrop.TryGetValue(P.Tag[i], out var lst)) _bodyCrop[P.Tag[i]] = lst = new List<int>();
                lst.Add(ly * w + lx);
            }
        }
        // Every body (or tagged particle group) in the crop keeps at least one cell: one left with none (all its cells
        // shared with smaller bodies) takes one of its cells from a body that shows more than one.
        if (_bodyCrop.Count > 0)
        {
            _shown.Clear();
            for (int o = 0; o < n; o++) if (_oBody[o] != 0) _shown[_oBody[o]] = _shown.GetValueOrDefault(_oBody[o]) + 1;
            _cropMass.Clear();
            foreach (var b in Bodies) _cropMass[b.Id] = b.Mass;
            for (int i = 0; i < P.Count; i++) if ((P.Flags[i] & PFlags.Dead) == 0 && P.Tag[i] != 0) _cropMass[P.Tag[i]] = _cropMass.GetValueOrDefault(P.Tag[i]) + P.M[i];
            // projectiles (and what is left of them) rank first
            foreach (var id in _cropMass.Keys.ToList()) if (_projectileMass.ContainsKey(id)) _cropMass[id] += 1e9f;
            // in rank order; with more objects than cells, a lower-ranked object gives its last cell to a higher one
            foreach (var (id, cellsOf) in _bodyCrop.OrderByDescending(kv => _cropMass.GetValueOrDefault(kv.Key)))
            {
                if (_shown.ContainsKey(id)) continue;
                float mine = _cropMass.GetValueOrDefault(id);
                foreach (int o in cellsOf)
                {
                    int cur = _oBody[o];
                    if (cur != 0 && _shown.GetValueOrDefault(cur) <= 1 && _cropMass.GetValueOrDefault(cur) >= mine) continue;
                    if (cur != 0) _shown[cur]--;
                    _oBody[o] = id; _shown[id] = 1;
                    break;
                }
            }
        }
        float vol = W.CellVolume;
        bool anyDust = AnyDustSpecies();
        var dustDest = dest.Length > DustSlot ? dest[DustSlot] : null; // event frames leave it null while there is no dust
        void OutRows(int ya, int yb)
        {
        for (int y = ya; y < yb; y++)
            for (int x = 0; x < w; x++)
            {
                int o = y * w + x;
                int c = W.Idx(x0 + x, y0 + y);
                float m = _oM[o];
                float g = Gas.Total[c];
                float pres = g > 0 ? (float)GasPressure(c) : 0f;
                if (m > 0)
                {
                    dest[0][o] = _oMat[o];
                    dest[1][o] = (float)(_oMT[o] / m);
                    dest[3][o] = (float)((m + g) / vol); // everything in the cell, vapour sharing it included
                    dest[4][o] = _oComp[o];
                    dest[5][o] = (float)Math.Clamp(_oDm[o] / m, 0, 1);
                    dest[6][o] = (float)(_oSp[o] / m);
                    dest[8][o] = _oBody[o];
                }
                else if (g > 0)
                {
                    dest[0][o] = DominantGas(c);
                    dest[1][o] = (float)GasTemperature(c);
                    dest[3][o] = (float)(g / vol);
                    dest[4][o] = Gas.HomeComp[c];
                    dest[5][o] = 0;
                    dest[6][o] = (float)(MathF.Sqrt(Gas.Mx[c] * Gas.Mx[c] + Gas.My[c] * Gas.My[c]) / g);
                    dest[8][o] = 0;
                }
                else
                {
                    dest[0][o] = 0; dest[1][o] = float.NaN; dest[3][o] = 0; dest[4][o] = 0; dest[5][o] = 0; dest[6][o] = 0; dest[8][o] = 0;
                }
                dest[2][o] = pres;
                dest[7][o] = dest[0][o];
                if (dustDest != null) dustDest[o] = g > 0 && anyDust ? DustValue(c, vol) : 0f;
            }
        }
        RenderRows(h, n, OutRows); // per view cell, independent: parallel rows give the same overlays
    }

    /// <summary>Rects of at least this many view cells render in parallel (tests lower it to cover small scenes).</summary>
    public int RenderParallelMinCells = 1 << 16;

    /// <summary>Run rows [0, h) of a render pass, in parallel bands on the model's workers for a large rect (a full
    /// view-grid read) and serially otherwise. The passes write only their own cells, so the output is identical.</summary>
    private void RenderRows(int h, int n, Action<int, int> rows)
    {
        if (Workers <= 1 || n < RenderParallelMinCells || h < 2) { rows(0, h); return; }
        int bands = Math.Min(h, Workers * 4);
        System.Threading.Tasks.Parallel.For(0, bands, _par, b => rows((int)((long)h * b / bands), (int)((long)h * (b + 1) / bands)));
    }

    /// <summary>True once the gas field holds a dust species (event frames and backgrounds only store the Dust overlay then).</summary>
    public bool AnyDustSpecies()
    {
        foreach (int sp in Gas.Species) if (Mats[sp].Particulate) return true;
        return false;
    }

    /// <summary>Overlay arrays for a w x h rect; the Dust slot only when there is dust (saves a tenth of frame memory).</summary>
    private float[][] NewOverlayArrays(int n)
    {
        var a = new float[OverlayCount][];
        bool dust = AnyDustSpecies();
        for (int k = 0; k < OverlayCount; k++) a[k] = k == DustSlot && !dust ? null! : new float[n];
        return a;
    }

    /// <summary>Dust overlay value for gas cell c: the dominant suspended dust material plus its concentration, packed
    /// by OverlayColorizer.EncodeDust (0 = no dust).</summary>
    private float DustValue(int c, float vol)
    {
        int best = 0; float bm = 0, sum = 0;
        for (int s = 0; s < Gas.Species.Count; s++)
        {
            if (!Mats[Gas.Species[s]].Particulate) continue;
            float v = Gas.Rho[s][c];
            sum += v;
            if (v > bm) { bm = v; best = Gas.Species[s]; }
        }
        return best == 0 ? 0f : OverlayColorizer.EncodeDust(best, sum / vol);
    }

    private void Accumulate(int o, float m, float t, int mat, int comp, float dmg, float speed, int body)
    {
        _oM[o] += m; _oMT[o] += m * t; _oDm[o] += m * dmg; _oSp[o] += m * speed;
        if (m > _oBest[o]) { _oBest[o] = m; _oMat[o] = mat; _oComp[o] = comp; }
        // Several bodies in one view cell: the smallest one is shown, so every body keeps at least one cell.
        if (body != 0 && (_oBody[o] == 0 || BodyCellCount(body) < BodyCellCount(_oBody[o]))) _oBody[o] = body;
    }

    private readonly Dictionary<int, int> _bodySize = new();
    private readonly Dictionary<int, List<int>> _bodyCrop = new();
    private readonly Dictionary<int, int> _shown = new();
    private readonly Dictionary<int, float> _cropMass = new();
    private int BodyCellCount(int id) => _bodySize.TryGetValue(id, out int n) ? n : int.MaxValue;

    /// <summary>Heaviest gas species in cell c; suspended dust only counts when the cell holds no real gas (dust
    /// has its own translucent overlay, so clouds do not paint over the air in the material view).</summary>
    private int DominantGas(int c)
    {
        int best = 0, bestDust = 0; float bm = 0, bd = 0;
        for (int s = 0; s < Gas.Species.Count; s++)
        {
            float v = Gas.Rho[s][c];
            if (Mats[Gas.Species[s]].Particulate) { if (v > bd) { bd = v; bestDust = Gas.Species[s]; } }
            else if (v > bm) { bm = v; best = Gas.Species[s]; }
        }
        return best != 0 ? best : bestDust;
    }

    // ------------------------------------------------------------------ frames

    internal FrameBackground? CaptureBackground()
    {
        if (!RecordFrames) return null; // nothing to paste frames over
        var bg = new FrameBackground { Overlays = NewOverlayArrays(W.N) };
        Render(0, 0, W.W, W.H, bg.Overlays);
        return bg;
    }

    /// <summary>Keep full-grid backgrounds only for the most recent events (memory bound).</summary>
    internal void TrimBackgrounds()
    {
        int kept = 0;
        for (int e = Events.Count - 1; e >= 0; e--)
        {
            if (Events[e].Background == null) continue;
            if (++kept > 16) Events[e].Background = null;
        }
        // Frames: the 16 most recent events keep theirs; older, finished events keep only their first and last frame
        // (a long battle or a debris-heavy hit would otherwise hold every frame of every event).
        int recent = 0;
        for (int e = Events.Count - 1; e >= 0; e--)
        {
            var ev = Events[e];
            if (++recent <= 8 || ev.Active || ev.Frames.Count <= 2) continue;
            var first = ev.Frames[0]; var last = ev.Frames[^1];
            ev.Frames.Clear(); ev.Frames.Add(first); ev.Frames.Add(last);
            ev.FramesTrimmed = true;
        }
    }

    /// <summary>Which part (0 tiles, 1 bodies, 2 particles, 3 source box) set the left, top, right, bottom edge of the last crop.</summary>
    internal int[] CropBy = new int[4];

    /// <summary>The view-grid rect an event covers now: its region tiles, its bodies and particles, padded by 2 cells.</summary>
    /// <summary>Whether an event's frames show (crop to, and list) a body: its own bodies always; a related body of another
    /// event or of the slow layer only while it is awake and is the shot itself or in this event's region, so scattered debris handed off long
    /// ago does not stretch the frame (K3).</summary>
    internal bool FrameShowsBody(SimEvent ev, Body b)
    {
        if (b.EventId == ev.Id) return true;
        if (!ev.Related.Contains(b.Id)) return false;
        if (b.Kind == BodyKind.Projectile) return true; // the shot itself, handed to the slow layer at contact
        if (b.Sleeping) return false;
        return W.CellAt(b.X, b.Y, out int cx, out int cy) && ev.Tiles.Contains(W.TileOf(cx, cy));
    }

    internal bool EventCrop(SimEvent ev, out int x0, out int y0, out int w, out int h)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        int part = 0; // 0 tiles, 1 bodies, 2 particles, 3 source box (diagnostics: which part set each edge)
        void Add(int x, int y)
        {
            if (x < minX) { minX = x; CropBy[0] = part; } if (y < minY) { minY = y; CropBy[1] = part; }
            if (x > maxX) { maxX = x; CropBy[2] = part; } if (y > maxY) { maxY = y; CropBy[3] = part; }
        }
        // Where the event is active now: its bodies, its live particles (whole tiles) and a source's box. Tiles it owns
        // but no longer has matter in (where debris has passed) are not shown, so a frame stays local (K3).
        void AddTile(int t)
        {
            int tx = t % W.TilesX, ty = t / W.TilesX;
            Add(tx * W.TileSize, ty * W.TileSize);
            Add(Math.Min(W.W - 1, tx * W.TileSize + W.TileSize - 1), Math.Min(W.H - 1, ty * W.TileSize + W.TileSize - 1));
        }
        part = 1;
        foreach (var b in Bodies)
        {
            if (!FrameShowsBody(ev, b)) continue;
            // Tight box of the body's rotated cells (the bounding circle of a long hull strip covers far too much).
            float c = MathF.Cos(b.Angle), s = MathF.Sin(b.Angle), hc = 0.5f * b.CellSize * (Math.Abs(c) + Math.Abs(s));
            float lx = float.MaxValue, ly = float.MaxValue, hx = float.MinValue, hy = float.MinValue;
            for (int k = 0; k < b.Count; k++)
            {
                float wx = b.X + b.Lx[k] * c - b.Ly[k] * s, wy = b.Y + b.Lx[k] * s + b.Ly[k] * c;
                if (wx < lx) lx = wx; if (wx > hx) hx = wx; if (wy < ly) ly = wy; if (wy > hy) hy = wy;
            }
            if (b.Count == 0) { lx = hx = b.X; ly = hy = b.Y; }
            W.CellAt(lx - hc, hy + hc, out int ax, out int ay);
            W.CellAt(hx + hc, ly - hc, out int bx, out int by);
            if (bx < 0 || by < 0 || ax >= W.W || ay >= W.H) continue;
            Add(Math.Max(0, ax), Math.Max(0, ay)); Add(Math.Min(W.W - 1, bx), Math.Min(W.H - 1, by));
        }
        part = 2;
        for (int i = 0; i < P.Count; i++)
        {
            if (P.Ev[i] != ev.Id || (P.Flags[i] & PFlags.Dead) != 0) continue;
            if (W.CellAt(P.X[i], P.Y[i], out int x, out int y)) AddTile(W.TileOf(x, y));
        }
        part = 3;
        if (ev.BoxX1 >= 0) { Add(ev.BoxX0, ev.BoxY0); Add(ev.BoxX1, ev.BoxY1); }
        part = 0;
        if (minX == int.MaxValue) foreach (int t in ev.Tiles) AddTile(t); // nothing moving: show the region it owns
        if (minX == int.MaxValue) { x0 = y0 = w = h = 0; return false; }
        x0 = Math.Max(0, minX - 2); y0 = Math.Max(0, minY - 2);
        w = Math.Min(W.W - 1, maxX + 2) - x0 + 1; h = Math.Min(W.H - 1, maxY + 2) - y0 + 1;
        return true;
    }

    private readonly HashSet<int> _frameHidden = new();

    /// <summary>
    /// Record event frames (default on). Off: no crop overlays are rendered, no body states are read, no frames are kept
    /// (<see cref="SimEvent.Frames"/> stays empty), no full-grid backgrounds are taken at launch and no replay snapshots
    /// are saved. The frame cadence is still kept (<see cref="SimEvent.UnrecordedFrames"/>), and component health is still
    /// read at every frame time: a frame's health read updates the running minimum that component health reports, so
    /// the simulation and its damage results are the same as with recording on. For callers that want only the
    /// outcome (no replays, no frame tools).
    /// </summary>
    public bool RecordFrames { get; set; } = true;

    /// <summary>The frames that drive the cadence: the recorded ones, or the bare times and sizes when not recording.</summary>
    internal List<EventFrame> CadenceFrames(SimEvent ev) => RecordFrames ? ev.Frames : ev.UnrecordedFrames;

    [NoDeepCopy] private readonly List<ComponentHealth> _unrecordedHealth = new();

    internal void RecordFrame(SimEvent ev, double t)
    {
        long pf0 = SimProf.Now();
        try { if (RecordFrames) RecordFrameCore(ev, t); else UnrecordedFrame(ev, t); } finally { SimProf.Add(1, pf0); }
    }

    private void RecordFrameCore(SimEvent ev, double t)
    {
        var f = new EventFrame { Time = t };
        long r0 = SimProf.Now();
        bool cropped = EventCrop(ev, out int x0, out int y0, out int w, out int h);
        SimProf.Add(30, r0); r0 = SimProf.Now();
        if (cropped)
        {
            f.X0 = x0; f.Y0 = y0; f.W = w; f.H = h; f.CropBy = (int[])CropBy.Clone();
            f.Overlays = NewOverlayArrays(w * h);
            Render(x0, y0, w, h, f.Overlays);
            ev.LargestFrameCells = Math.Max(ev.LargestFrameCells, w * h);
            f.Rects.Add(new DebugRect(x0, y0, w, h, DebugRectKind.EventFrame, ev.Id));
        }
        SimProf.Add(31, r0); r0 = SimProf.Now();
        ReadBodyStates(f.Bodies);
        // Entries are bodies and particle groups (listed under their body tag). Hide related bodies the crop leaves out.
        _frameHidden.Clear();
        foreach (var b in Bodies) if (b.EventId != ev.Id && !FrameShowsBody(ev, b)) _frameHidden.Add(b.Id);
        f.Bodies.RemoveAll(b => b.EventId != ev.Id && (!ev.Related.Contains(b.Id) || _frameHidden.Contains(b.Id)));
        SimProf.Add(32, r0); r0 = SimProf.Now();
        ReadHealth(f.Health);
        ev.Frames.Add(f);
        ev.NextFrameTime = t;
        SimProf.Add(33, r0); r0 = SimProf.Now();
        if (ev.Frames.Count == 1 && !(ev.Internal && !Cfg.ReplayInternalEvents)) SaveReplaySnapshot(ev);
        SimProf.Add(34, r0);
        long frameBytes = Math.Max(1L, (long)f.W * f.H * (f.Overlays?.Count(a => a != null) ?? 0) * sizeof(float));
        ThinFrames(ev, ev.Frames, frameBytes);
    }

    /// <summary>A frame with recording off: the crop size (for the frame budget) and the health read (the running
    /// minimum), in the same order as a recorded frame, and nothing else.</summary>
    private void UnrecordedFrame(SimEvent ev, double t)
    {
        var f = new EventFrame { Time = t };
        long r0 = SimProf.Now();
        bool cropped = EventCrop(ev, out _, out _, out int w, out int h);
        SimProf.Add(30, r0); r0 = SimProf.Now();
        int overlays = 0;
        if (cropped)
        {
            f.W = w; f.H = h;
            ev.LargestFrameCells = Math.Max(ev.LargestFrameCells, w * h);
            overlays = OverlayCount - (AnyDustSpecies() ? 0 : 1); // the arrays NewOverlayArrays would make
        }
        _unrecordedHealth.Clear();
        ReadHealth(_unrecordedHealth);
        ev.UnrecordedFrames.Add(f);
        ev.NextFrameTime = t;
        SimProf.Add(33, r0);
        ThinFrames(ev, ev.UnrecordedFrames, Math.Max(1L, (long)w * h * overlays * sizeof(float)));
    }

    /// <summary>At most MaxFramesPerEvent frames, and at most FrameBudgetBytes of overlays per event (a blast frame
    /// covering a ship bay is over 1 MB): decimate the frames after contact and slow the recording rate.</summary>
    private void ThinFrames(SimEvent ev, List<EventFrame> frames, long frameBytes)
    {
        int cap = (int)Math.Max(8, Math.Min(Cfg.MaxFramesPerEvent, Cfg.FrameBudgetBytes / frameBytes));
        // Projectiles keep their approach whole (until contact); sources (lasers, blasts) never contact, so their frames
        // are thinned from the second one on (otherwise a long source event keeps every frame).
        int first = ev.Contacted ? Math.Max(1, ev.ContactFrame) : ev.Spec is ProjectileSpec ? int.MaxValue : 1;
        if (frames.Count - Math.Min(first, frames.Count) > cap)
        {
            // Decimate after contact: the approach (one view cell per frame) is kept whole; impact frames get sparser.
            var keep = new List<EventFrame>(frames.GetRange(0, first));
            for (int i = first; i < frames.Count - 1; i += 2) keep.Add(frames[i]);
            keep.Add(frames[^1]);
            frames.Clear(); frames.AddRange(keep);
            // M6c: record from now on at the spacing of the frames kept (the final decimated rate), not just twice the
            // old floor: a hit recorded a frame every ~2 µs (one view cell of the fastest spray) and threw most away.
            int kept = frames.Count - first;
            float span = kept > 1 ? (float)(frames[^1].Time - frames[first].Time) : 0;
            ev.FrameMinInterval = Math.Max(Math.Max(ev.FrameMinInterval * 2, 1e-9f), kept > 1 ? span / (kept - 1) : 0);
            ev.Decimations++;
        }
    }

    /// <summary>Record a frame when the fastest matter of the event has moved about one view cell since the last one
    /// (or the longest interval has passed). Bodies entirely off the grid are not recorded (nothing to see).</summary>
    internal void MaybeRecordFrame(SimEvent ev, double t)
    {
        float since = (float)(t - ev.NextFrameTime);
        if (since < ev.FrameMinInterval) return;
        float vmax = 0;
        bool visible = false;
        foreach (var b in ev.Owned)
        {
            vmax = Math.Max(vmax, b.MaxPointSpeed);
            if (b.Stamped.Count > 0) visible = true;
        }
        if (ev.Contacted && AnyParticles()) { vmax = Math.Max(vmax, _pVmax); visible = true; }
        if (!visible) return;
        if (since * vmax >= 0.9f * W.Cell || since >= Cfg.FrameMaxIntervalS) RecordFrame(ev, t);
    }

    internal float _pVmax;

    /// <summary>A stored frame as a full view-grid snapshot: the background with the frame's crop pasted on top.</summary>
    internal FrameSnapshot BuildSnapshot(SimEvent ev, EventFrame f)
    {
        var snap = new FrameSnapshot(f.Time, W.Grid);
        float[][] bg;
        if (ev.Background != null) bg = ev.Background.Overlays;
        else
        {
            bg = NewOverlayArrays(W.N);
            Render(0, 0, W.W, W.H, bg);
        }
        foreach (var kind in SupportedOverlays)
        {
            int k = OverlaySlot(kind);
            bool inFrame = f.W > 0 && f.Overlays[k] != null;
            if (bg[k] == null && !inFrame) continue; // no dust anywhere: the snapshot has no Dust overlay (readers treat it as none)
            var a = bg[k] != null ? (float[])bg[k].Clone() : new float[W.N];
            if (f.W > 0)
                for (int y = 0; y < f.H; y++)
                {
                    if (inFrame) Array.Copy(f.Overlays[k], y * f.W, a, (f.Y0 + y) * W.W + f.X0, f.W);
                    else Array.Clear(a, (f.Y0 + y) * W.W + f.X0, f.W);
                }
            snap.Overlays[kind] = a;
        }
        snap.Rects.AddRange(f.Rects);
        snap.Bodies.AddRange(f.Bodies);
        snap.Health.AddRange(f.Health);
        return snap;
    }

    public static readonly OverlayKind[] SupportedOverlays =
    {
        OverlayKind.Material, OverlayKind.Temperature, OverlayKind.Pressure, OverlayKind.Density, OverlayKind.ComponentId,
        OverlayKind.Damage, OverlayKind.Speed, OverlayKind.ChunkDebug, OverlayKind.BodyId, OverlayKind.Dust,
    };

    // ------------------------------------------------------------------ bodies as the tools see them

    private readonly Dictionary<int, float> _projectileMass = new();

    /// <summary>Every moving unit: rigid bodies on the grid, and event particles grouped by the body they came from.
    /// A projectile that has lost more than 5% of its launch mass is reported as a Fragment (it is no longer the
    /// intact incoming object).</summary>
    internal void ReadBodyStates(List<BodyState> dest)
    {
        foreach (var b in Bodies)
        {
            if (b.Stamped.Count == 0) continue; // off the grid: not drawn, not listed
            var kind = b.Kind;
            if (kind == BodyKind.Projectile && _projectileMass.TryGetValue(b.Id, out float m0) && b.Mass < 0.95f * m0) kind = BodyKind.Fragment;
            dest.Add(new BodyState
            {
                Id = b.Id, Kind = kind, EventId = b.EventId, ComponentId = b.DominantComponent(), MaterialId = b.DominantMaterial(),
                XM = b.X, YM = b.Y, AngleRad = b.Angle, VxMs = b.Vx, VyMs = b.Vy, OmegaRadS = b.Omega, MassKg = b.Mass,
                MomentOfInertiaKgM2 = b.Inertia, CellCount = b.Stamped.Count,
            });
        }
        if (P.Count == 0) return;
        // One pass (M6c: was one pass over every particle per group): inertia and spin about the centre of mass from
        // sums about the origin (parallel-axis theorem).
        _groupAcc.Clear();
        var order = new List<int>();
        for (int i = 0; i < P.Count; i++)
        {
            if ((P.Flags[i] & PFlags.Dead) != 0 || P.Tag[i] == 0) continue;
            if (!W.CellAt(P.X[i], P.Y[i], out int cx, out int cy)) continue;
            if (!_groupAcc.TryGetValue(P.Tag[i], out var g)) { g = new GroupAcc(); _groupAcc[P.Tag[i]] = g; order.Add(P.Tag[i]); }
            float m = P.M[i], x = P.X[i], y = P.Y[i], vx = P.Vx[i], vy = P.Vy[i];
            g.M += m; g.Mx += m * x; g.My += m * y; g.Px += m * vx; g.Py += m * vy;
            g.R2 += m * (x * x + y * y + P.S[i] * P.S[i] / 6); g.L += m * (x * vy - y * vx);
            g.Mat = P.Mat[i]; g.Comp = P.Comp[i]; g.Ev = P.Ev[i];
            g.Cells.Add(W.Idx(cx, cy));
        }
        foreach (int tag in order)
        {
            var g = _groupAcc[tag];
            if (g.M <= 0) continue;
            float cx = g.Mx / g.M, cy = g.My / g.M, vx = g.Px / g.M, vy = g.Py / g.M;
            float inertia = Math.Max(0, g.R2 - g.M * (cx * cx + cy * cy));
            float l = g.L - g.M * (cx * vy - cy * vx);
            var kind = _projectileMass.TryGetValue(tag, out float m0) ? (g.M >= 0.95f * m0 ? BodyKind.Projectile : BodyKind.Fragment) : BodyKind.Fragment;
            dest.Add(new BodyState
            {
                Id = tag, Kind = kind, EventId = g.Ev, ComponentId = g.Comp, MaterialId = g.Mat, XM = cx, YM = cy,
                VxMs = vx, VyMs = vy, OmegaRadS = inertia > 0 ? l / inertia : 0, MassKg = g.M, MomentOfInertiaKgM2 = inertia,
                CellCount = g.Cells.Count,
            });
        }
    }

    private sealed class GroupAcc
    {
        public float M, Mx, My, Px, Py, R2, L;
        public int Mat, Comp, Ev;
        public readonly HashSet<int> Cells = new();
    }
    private readonly Dictionary<int, GroupAcc> _groupAcc = new();

    internal void ReadRects(List<DebugRect> dest)
    {
        foreach (var ev in Events)
        {
            if (!ev.Active) continue;
            if (EventCrop(ev, out int x0, out int y0, out int w, out int h)) dest.Add(new DebugRect(x0, y0, w, h, DebugRectKind.EventFrame, ev.Id));
        }
        // Refined tiles: the finest rung of their particles.
        if (P.Count == 0) return;
        var tileRung = new Dictionary<int, float>();
        for (int i = 0; i < P.Count; i++)
        {
            if ((P.Flags[i] & PFlags.Dead) != 0) continue;
            if (!W.CellAt(P.X[i], P.Y[i], out int cx, out int cy)) continue;
            int t = W.TileOf(cx, cy);
            tileRung[t] = tileRung.TryGetValue(t, out float s) ? Math.Min(s, P.S[i]) : P.S[i];
        }
        foreach (var (t, s) in tileRung)
        {
            int k = (int)MathF.Round(W.Cell / s);
            if (k <= 1) continue;
            int tx = t % W.TilesX, ty = t / W.TilesX;
            int x0 = tx * W.TileSize, y0 = ty * W.TileSize;
            dest.Add(new DebugRect(x0, y0, Math.Min(W.TileSize, W.W - x0), Math.Min(W.TileSize, W.H - y0), DebugRectKind.RefinedWindow, k));
        }
    }

    // ------------------------------------------------------------------ replay snapshots

    /// <summary>World state at the first frame of recent events (oldest dropped beyond ReplaySnapshotsKept).</summary>
    [NoDeepCopy] private Dictionary<int, Simulation>? _replay;
    [NoDeepCopy] private List<int>? _replayOrder;

    private void SaveReplaySnapshot(SimEvent ev)
    {
        if (Cfg.ReplaySnapshotsKept <= 0) return;
        _replay ??= new Dictionary<int, Simulation>();
        _replayOrder ??= new List<int>();
        // Other events' recorded frames and full-grid backgrounds are not needed to replay this one, and copying
        // them into every snapshot costs hundreds of MB on a ship: leave them out of the copy.
        var saved = new List<(SimEvent E, EventFrame[] Frames, FrameBackground? Bg)>();
        foreach (var e in Events)
        {
            if (e == ev) continue;
            saved.Add((e, e.Frames.ToArray(), e.Background));
            e.Frames.Clear(); e.Background = null;
        }
        try { _replay[ev.Id] = DeepCopier.Copy(this); }
        finally { foreach (var (e, fr, bg) in saved) { e.Frames.AddRange(fr); e.Background = bg; } }
        _replayOrder.Add(ev.Id);
        while (_replayOrder.Count > Cfg.ReplaySnapshotsKept) { _replay.Remove(_replayOrder[0]); _replayOrder.RemoveAt(0); }
    }

    /// <summary>A new, independent simulation at the first frame of the event, or null if no snapshot is kept for it.</summary>
    public Simulation? ReplayFrom(int eventId)
    {
        if (_replay == null || !_replay.TryGetValue(eventId, out var snap)) return null;
        return DeepCopier.Copy(snap);
    }
}

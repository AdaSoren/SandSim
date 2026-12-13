using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Sim;

namespace SandSim.Core;

/// <summary>ISimHarness adapter over <see cref="Simulation"/>. Official metre-based scenes load natively.</summary>
public sealed class SandSimHarness : ISimHarness
{
    private readonly SimData _data;
    private Simulation _sim;
    private readonly List<SceneSpec> _scenes = new();
    private readonly List<SceneInfo> _sceneInfos = new();
    private readonly List<MaterialInfo> _materials = new();

    public SandSimHarness() : this(SimData.LoadDefault()) { }

    public SandSimHarness(SimData data)
    {
        _data = data;
        _sim = new Simulation(data);
        for (int i = 0; i < data.Materials.Count; i++) _materials.Add(new MaterialInfo(i, data.Materials[i].Name, data.Materials[i].ColorRgba));
        foreach (string dir in SceneFiles.DefaultDirs())
        {
            foreach (var s in SceneFiles.LoadFolder(dir))
                if (!_scenes.Any(x => x.Id == s.Id)) _scenes.Add(s);
            if (_scenes.Count > 0) break;
        }
        if (_scenes.Count == 0) _scenes.Add(FallbackScene());
        foreach (var s in _scenes) _sceneInfos.Add(new SceneInfo(s.Id, s.Description));
        _sim.Load(_scenes[0]);
        CurrentSceneId = null;
    }

    /// <summary>The live simulation (tests and tools in this package may read it directly).</summary>
    public Simulation Sim => _sim;

    private bool _recordFrames = true;

    /// <summary>
    /// Record event frames, backgrounds and replay snapshots (default on; see <see cref="Simulation.RecordFrames"/>). Off
    /// gives the same simulation and component health with no frames recorded, for callers that need only the outcome.
    /// Kept across scene loads.
    /// </summary>
    public bool RecordFrames
    {
        get => _recordFrames;
        set { _recordFrames = value; _sim.RecordFrames = value; }
    }

    private static SceneSpec FallbackScene() => SceneSpec.Parse("""
        { "id": "plate-fallback", "description": "steel plate (built in; no scenes folder found)", "widthM": 2, "heightM": 1, "cellSizeM": 0.02,
          "components": [ { "tag": "plate" } ],
          "ops": [ { "op": "rect", "component": "plate", "material": "steel", "xM": 0.9, "yM": 0.1, "wM": 0.1, "hM": 0.8 } ] }
        """);

    public string Name => "sandsim-v2";
    public IReadOnlyList<SceneInfo> Scenes => _sceneInfos;
    public string? CurrentSceneId { get; private set; }
    public GridInfo Grid => _sim.W.Grid;
    public double SimTime => _sim.Time;
    public double SuggestedDt => 1e-3;
    public IReadOnlyList<MaterialInfo> Materials => _materials;
    public IReadOnlyList<OverlayKind> SupportedOverlays => Simulation.SupportedOverlays;

    public void LoadScene(string sceneId)
    {
        var s = _scenes.FirstOrDefault(x => x.Id == sceneId) ?? SceneFiles.Find(sceneId)
            ?? throw new ArgumentException($"unknown scene '{sceneId}'");
        Load(s);
    }

    private void Load(SceneSpec s)
    {
        _sim = new Simulation(_data) { RecordFrames = _recordFrames };
        _sim.Load(s);
        CurrentSceneId = s.Id;
        _mutations++;
    }

    public bool SupportsSceneSpec => true;

    /// <summary>"boundary": "ambient" scenes get ambient air beyond the grid edges (Simulation.Ambient.cs).</summary>
    public bool SupportsAmbientBoundary => true;

    public bool TryLoadSceneSpec(SceneSpec spec, out string? error)
    {
        try { Load(spec); error = null; return true; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { error = ex.Message; return false; }
    }

    public StepResult Step(double dt) { _mutations++; return _sim.Step(dt); }

    public OverlayInfo DescribeOverlay(OverlayKind kind) => kind switch
    {
        OverlayKind.Material => new(kind, "id", true, 0, _materials.Count, false),
        OverlayKind.Temperature => new(kind, "K", false, 0, 3000, false),
        OverlayKind.Pressure => new(kind, "Pa", false, 1, 1e7, true),
        OverlayKind.Density => new(kind, "kg/m^3", false, 1e-3, 2e4, true),
        OverlayKind.ComponentId => new(kind, "id", true, 0, Math.Max(1, Components.Count), false),
        OverlayKind.Damage => new(kind, "0..1", false, 0, 1, false),
        OverlayKind.Speed => new(kind, "m/s", false, 0.01, 1e4, true),
        OverlayKind.ChunkDebug => new(kind, "id", true, 0, _materials.Count, false),
        OverlayKind.BodyId => new(kind, "id", true, 0, 64, false),
        OverlayKind.Dust => new(kind, "dust id + opacity", false, OverlayColorizer.DustMinKgM3, OverlayColorizer.DustMaxKgM3, true),
        _ => new(kind, "", false, 0, 1, false),
    };

    private float[][]? _scratch;

    // Render renders every overlay at once, so reading several overlays of one state (a snapshot reads Material, Density
    // and the view overlay) reuses the first render. Key: the simulation, its Version and time, and a count of every
    // mutating call through this harness; any of them changing renders again. Reading only, so results are unchanged.
    private long _mutations;
    private Simulation? _scratchSim;
    private long _scratchVersion = -1, _scratchMutations = -1;
    private double _scratchTime = double.NaN;

    public bool ReadOverlay(OverlayKind kind, Span<float> dest)
    {
        int k = Simulation.OverlaySlot(kind);
        if (k < 0 || k >= Simulation.OverlayCount || dest.Length < _sim.W.N) return false;
        if (_scratch == null || _scratch[0].Length != _sim.W.N)
        {
            _scratch = new float[Simulation.OverlayCount][];
            for (int i = 0; i < _scratch.Length; i++) _scratch[i] = new float[_sim.W.N];
            _scratchSim = null;
        }
        if (!ReferenceEquals(_scratchSim, _sim) || _scratchVersion != _sim.Version || _scratchMutations != _mutations
            || !_scratchTime.Equals(_sim.Time))
        {
            _sim.Render(0, 0, _sim.W.W, _sim.W.H, _scratch);
            _scratchSim = _sim; _scratchVersion = _sim.Version; _scratchMutations = _mutations; _scratchTime = _sim.Time;
        }
        _scratch[k].AsSpan(0, _sim.W.N).CopyTo(dest);
        return true;
    }

    public void ReadDebugRects(List<DebugRect> dest) => _sim.ReadRects(dest);

    public CellInfo InspectCell(int x, int y)
    {
        var info = new CellInfo { X = x, Y = y, Rung = 1, RefineFactor = 1, MassKg = double.NaN };
        if (!_sim.W.InGrid(x, y)) return info;
        var o = new float[Simulation.OverlayCount][];
        for (int k = 0; k < o.Length; k++) o[k] = new float[1];
        _sim.Render(x, y, 1, 1, o);
        int i = _sim.W.Idx(x, y);
        info.MaterialId = (int)o[0][0];
        info.ComponentId = (int)o[4][0];
        info.BodyId = (int)o[8][0];
        info.TemperatureK = o[1][0];
        info.PressurePa = o[2][0];
        info.DensityKgM3 = o[3][0];
        info.Damage = o[5][0];
        info.Flags = (uint)_sim.W.Flags[i] | ((uint)_sim.W.Kind[i] << 8);
        info.EventId = _sim.W.TileOwner[_sim.W.TileOf(x, y)];
        info.MassKg = _sim.MassInRect(x, y, 1, 1)[0];
        var (vx, vy) = _sim.CellVelocity(x, y);
        info.VelocityXMs = vx; info.VelocityYMs = vy;
        info.RefineFactor = _sim.RefineFactorAt(x, y);
        info.Composition = _sim.CellComposition(x, y);
        return info;
    }

    public int Paint(in PaintOp op) { _mutations++; return _sim.Paint(op); }
    public PaintPlacement ResolvePlacement(int materialId, PaintPlacement requested) => _sim.ResolvePlacement(materialId, requested);
    public GravitySpec? Gravity => _sim.Spec?.Gravity;
    public bool ReadSparkCells(List<int> dest) { _sim.ReadSparks(dest); return true; }

    public bool TryLaunchEvent(EventSpec spec, out int eventId, out string? error) { _mutations++; return _sim.TryLaunch(spec, out eventId, out error); }

    public IReadOnlyList<EventStatus> Events => _sim.Events.Select(e => new EventStatus(e.Id, e.Spec.Kind, e.Spec.Name, e.State, e.T0,
        e.Active ? double.NaN : e.TEnd, e.MergedInto, e.Frames.Count > 0, !e.Active && e.Frames.Count > 0)).ToList();

    public FrameSnapshot? GetEventFrame(int eventId, EventFrameWhich which)
    {
        var ev = _sim.FindEvent(eventId);
        if (ev == null || ev.Frames.Count == 0) return null;
        if (which == EventFrameWhich.Last && ev.Active) return null;
        return _sim.BuildSnapshot(ev, which == EventFrameWhich.First ? ev.Frames[0] : ev.Frames[^1]);
    }

    public bool ReadBodies(List<BodyState> dest) { _sim.ReadBodyStates(dest); return true; }

    public IReadOnlyList<ComponentInfo> Components { get { _mutations++; _sim.FlushRebaseline(); return _sim.Components; } }

    public bool ReadComponentHealth(List<ComponentHealth> dest) { _sim.ReadHealth(dest); return true; }

    public int EventFrameCount(int eventId) => _sim.FindEvent(eventId)?.Frames.Count ?? 0;

    public FrameSnapshot? GetEventFrameAt(int eventId, int index)
    {
        var ev = _sim.FindEvent(eventId);
        if (ev == null || index < 0 || index >= ev.Frames.Count) return null;
        return _sim.BuildSnapshot(ev, ev.Frames[index]);
    }

    public ISimHarness? BeginReplay(int eventId)
    {
        var sim = _sim.ReplayFrom(eventId);
        if (sim == null) return null;
        return new SandSimHarness(this, sim);
    }

    /// <summary>A replay harness over a restored simulation (shares the scene and material lists).</summary>
    private SandSimHarness(SandSimHarness live, Simulation sim)
    {
        _data = live._data;
        _sim = sim;
        _scenes.AddRange(live._scenes);
        _sceneInfos.AddRange(live._sceneInfos);
        _materials.AddRange(live._materials);
        CurrentSceneId = live.CurrentSceneId;
    }

    public bool TryGetEventStats(int eventId, out EventStats stats)
    {
        var ev = _sim.FindEvent(eventId);
        if (ev == null) { stats = default; return false; }
        stats = new EventStats
        {
            WallMs = ev.WallTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency,
            SubSteps = ev.SubSteps,
            MinDtS = double.IsPositiveInfinity(ev.MinDt) ? 0 : ev.MinDt,
            PeakLiveCells = ev.PeakParticles,
            LargestFrameCells = ev.LargestFrameCells,
        };
        return true;
    }

    public AuditTotals ReadAudit() => _sim.ReadAudit();

    public void ReadMetrics(IDictionary<string, double> dest) => _sim.ReadMetrics(dest);

    public void Dispose() { }
}

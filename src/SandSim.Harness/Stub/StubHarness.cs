using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SandSim.Core.Harness.Stub;

/// <summary>
/// A trivial, physics-free implementation of <see cref="ISimHarness"/> so the
/// viewer, runner and tests can be exercised before a real sim exists.
///
/// What it does: static scenes; nothing moves or flows. A projectile flies in
/// a straight line until its outline touches a non-empty cell, then its
/// material is stamped there and its kinetic energy is dumped as heat into
/// the cells it hit (marked damage = 1). A laser heats the first non-empty
/// cell along each ray across its width. A blast heats and damages cells in
/// its radius. Every input is booked as injected mass / energy, so the audit
/// stays exact. Not a reference for how a real sim should behave.
///
/// Its materials come from an example JSON (names and colours only); thermal
/// numbers are fixed stub constants, not material properties.
/// </summary>
public sealed class StubHarness : ISimHarness
{
    /// <summary>Stub constant density for every non-empty cell, kg/m^3.</summary>
    public const double StubDensityKgM3 = 1000.0;
    /// <summary>Stub constant specific heat for every non-empty cell, J/(kg K).</summary>
    public const double StubHeatCapacity = 500.0;
    /// <summary>Out-of-plane depth used for cell mass, m.</summary>
    public const double SlabDepthM = 1.0;
    public const double AmbientK = 293.15;
    public const double CabinPressurePa = 101325.0;
    public const int ChunkSize = 64;

    private static readonly SceneInfo[] SceneList =
    {
        new("stub-hull", "Steel hull (12.8 x 8 m, 5 cm cells) with air inside, a rock floor and an aluminium tank (component 3). Vacuum outside."),
        new("stub-plate", "Plastic plate (8 cm thick, 1 cm cells) standing in vacuum."),
    };

    private static readonly OverlayKind[] Supported =
    {
        OverlayKind.Material, OverlayKind.Temperature, OverlayKind.Pressure, OverlayKind.Density,
        OverlayKind.ComponentId, OverlayKind.Damage, OverlayKind.ChunkDebug,
    };

    private readonly List<MaterialInfo> _materials;
    private readonly Dictionary<string, int> _materialByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<StubEvent> _events = new();
    private readonly List<EventStatus> _eventStatus = new();
    private GridInfo _grid;
    private int[] _mat = Array.Empty<int>();
    private int[] _comp = Array.Empty<int>();
    private double[] _temp = Array.Empty<double>();
    private float[] _pressure = Array.Empty<float>();
    private float[] _damage = Array.Empty<float>();
    private bool[] _chunkAwake = Array.Empty<bool>();
    private int[] _dirty = Array.Empty<int>(); // per chunk: minX, minY, maxX, maxY (cells)
    private double _injectedMass;
    private double _injectedEnergy;
    private readonly List<ComponentInfo> _components = new();
    private double[] _peakTemp = Array.Empty<double>();

    public StubHarness()
    {
        _materials = LoadExampleMaterials();
        foreach (var m in _materials)
            _materialByName[m.Name] = m.Id;
        LoadScene(SceneList[0].Id);
    }

    public string Name => "stub";
    public IReadOnlyList<SceneInfo> Scenes => SceneList;
    public string? CurrentSceneId { get; private set; }
    public GridInfo Grid => _grid;
    public double SimTime { get; private set; }
    public double SuggestedDt => 0.01;
    public IReadOnlyList<MaterialInfo> Materials => _materials;
    public IReadOnlyList<OverlayKind> SupportedOverlays => Supported;
    public IReadOnlyList<EventStatus> Events => _eventStatus;

    private double CellMass => StubDensityKgM3 * _grid.CellSizeM * _grid.CellSizeM * SlabDepthM;

    /// <summary>Material id by name, or -1.</summary>
    public int MaterialId(string name) => _materialByName.TryGetValue(name, out int id) ? id : -1;

    // ---------------------------------------------------------------- scenes

    public void LoadScene(string sceneId)
    {
        _events.Clear();
        _eventStatus.Clear();
        _injectedMass = 0;
        _injectedEnergy = 0;
        SimTime = 0;
        _components.Clear();

        switch (sceneId)
        {
            case "stub-hull":
                Allocate(new GridInfo(256, 160, 0.05));
                FillRect(64, 32, 160, 112, "steel", 1);           // hull block
                FillRect(68, 36, 152, 104, "vacuum", 0, CabinPressurePa); // cabin (air)
                FillRect(68, 124, 152, 16, "rock", 2, CabinPressurePa);
                FillRect(170, 96, 30, 28, "aluminium", 3, CabinPressurePa);
                RecordComponents("hull", "floor", "tank");
                break;
            case "stub-plate":
                Allocate(new GridInfo(256, 128, 0.01));
                FillRect(150, 16, 8, 96, "plastic", 1);
                RecordComponents("plate");
                break;
            default:
                throw new ArgumentException($"Unknown stub scene '{sceneId}'.", nameof(sceneId));
        }
        CurrentSceneId = sceneId;
    }

    public bool SupportsSceneSpec => true;

    /// <summary>
    /// Builds an official metre-based scene on the stub's grid at the spec's base cell size. Materials by name,
    /// component tags and gas pressure are kept; bonds, gravity and refinement are ignored (the stub has no physics).
    /// </summary>
    public bool TryLoadSceneSpec(SceneSpec spec, out string? error)
    {
        var problems = spec.Validate();
        if (problems.Count > 0) { error = "invalid scene: " + string.Join("; ", problems.Take(3)); return false; }
        var r = SceneRaster.Rasterize(spec);
        var ids = new int[r.Palette.Count];
        for (int i = 0; i < ids.Length; i++)
        {
            ids[i] = MaterialId(r.Palette[i]);
            if (ids[i] < 0) { error = $"stub has no material '{r.Palette[i]}'"; return false; }
        }
        _events.Clear();
        _eventStatus.Clear();
        _injectedMass = 0;
        _injectedEnergy = 0;
        SimTime = 0;
        Allocate(r.Grid);
        int n = r.Grid.CellCount;
        for (int i = 0; i < n; i++)
        {
            int m = ids[r.Material[i]];
            _mat[i] = m;
            _comp[i] = r.Component[i];
            if (m != 0) _temp[i] = r.TemperatureK[i];
            else if (r.GasSpecies[i] >= 0 && r.GasPressurePa[i] > 0)
            {
                _pressure[i] = r.GasPressurePa[i];
                _temp[i] = r.GasTemperatureK[i];
            }
        }
        _peakTemp = new double[n];
        Array.Copy(_temp, _peakTemp, n);
        _components.Clear();
        double cm = CellMass;
        foreach (var c in r.ComponentInfos)
            _components.Add(new ComponentInfo(c.Id, c.Tag, c.InitialCells, c.InitialCells * cm, 0));
        CurrentSceneId = spec.Id;
        error = null;
        return true;
    }

    private void RecordComponents(params string[] tags)
    {
        var counts = new int[tags.Length + 1];
        for (int i = 0; i < _mat.Length; i++)
            if (_mat[i] != 0 && _comp[i] > 0 && _comp[i] <= tags.Length) counts[_comp[i]]++;
        double cm = CellMass;
        for (int k = 0; k < tags.Length; k++)
            _components.Add(new ComponentInfo(k + 1, tags[k], counts[k + 1], counts[k + 1] * cm, 0));
        _peakTemp = new double[_mat.Length];
        Array.Copy(_temp, _peakTemp, _mat.Length);
    }

    public IReadOnlyList<ComponentInfo> Components => _components;

    private void UpdatePeakTemperature()
    {
        if (_peakTemp.Length != _temp.Length) return;
        for (int i = 0; i < _temp.Length; i++)
            if (_mat[i] != 0 && _temp[i] > _peakTemp[i]) _peakTemp[i] = _temp[i];
    }

    /// <summary>
    /// Stub health = cells remaining, minus half the cells the stub marked damaged, as a fraction of the initial cells.
    /// Not physics: it only exercises the plumbing (tools, bench, tests).
    /// </summary>
    public bool ReadComponentHealth(List<ComponentHealth> dest)
    {
        int nc = _components.Count;
        var cells = new int[nc + 1];
        var damaged = new int[nc + 1];
        var tsum = new double[nc + 1];
        var tmax = new double[nc + 1];
        var peak = new double[nc + 1];
        for (int i = 0; i < _mat.Length; i++)
        {
            int c = _comp[i];
            if (c <= 0 || c > nc) continue;
            if (_peakTemp.Length == _mat.Length) peak[c] = Math.Max(peak[c], Math.Max(_peakTemp[i], _mat[i] != 0 ? _temp[i] : 0));
            if (_mat[i] == 0) continue;
            cells[c]++;
            if (_damage[i] > 0) damaged[c]++;
            tsum[c] += _temp[i];
            tmax[c] = Math.Max(tmax[c], _temp[i]);
        }
        double cm = CellMass;
        foreach (var info in _components)
        {
            int c = info.Id;
            double init = Math.Max(1, info.InitialCells);
            double health = info.InitialCells == 0 ? 1 : Math.Clamp((cells[c] - 0.5 * damaged[c]) / init, 0, 1);
            dest.Add(new ComponentHealth
            {
                ComponentId = c, Health = health, CellsRemaining = cells[c], MassRemainingKg = cells[c] * cm, BondsIntact = 0,
                PeakTemperatureK = peak[c] > 0 ? peak[c] : double.NaN,
                MeanTemperatureK = cells[c] > 0 ? tsum[c] / cells[c] : double.NaN,
                MaxTemperatureK = tmax[c] > 0 ? tmax[c] : double.NaN,
                VacuumExposedFraction = double.NaN, ContentsRetainedFraction = double.NaN,
            });
        }
        return true;
    }

    /// <summary>
    /// In-flight projectiles only, with CellCount 0: the stub does not draw a projectile until it stamps it at impact,
    /// so it does NOT meet the brief's "bodies are real cells" rule. It reports positions so tools can be exercised.
    /// </summary>
    public bool ReadBodies(List<BodyState> dest)
    {
        foreach (var ev in _events)
        {
            if (ev.State is not (EventState.Pending or EventState.Running) || ev.Spec is not ProjectileSpec p) continue;
            dest.Add(new BodyState
            {
                Id = ev.Id, Kind = BodyKind.Projectile, EventId = ev.Id, MaterialId = Math.Max(0, MaterialId(p.Material)),
                XM = ev.PosX, YM = ev.PosY, AngleRad = ev.Angle * Math.PI / 180.0, VxMs = ev.VelX, VyMs = ev.VelY, OmegaRadS = p.SpinRadS,
                MassKg = EventGeometry.Mass(p, StubDensityKgM3, SlabDepthM), CellCount = 0,
            });
        }
        return true;
    }

    public int EventFrameCount(int eventId)
    {
        if (eventId < 1 || eventId > _events.Count) return 0;
        var ev = _events[eventId - 1];
        return (ev.First != null ? 1 : 0) + (ev.Last != null ? 1 : 0);
    }

    public FrameSnapshot? GetEventFrameAt(int eventId, int index)
    {
        if (eventId < 1 || eventId > _events.Count) return null;
        var ev = _events[eventId - 1];
        var frames = new List<FrameSnapshot>(2);
        if (ev.First != null) frames.Add(ev.First);
        if (ev.Last != null) frames.Add(ev.Last);
        return (uint)index < (uint)frames.Count ? frames[index] : null;
    }

    private void Allocate(GridInfo g)
    {
        _grid = g;
        int n = g.CellCount;
        _mat = new int[n];
        _comp = new int[n];
        _temp = new double[n];
        _pressure = new float[n];
        _damage = new float[n];
        Array.Fill(_temp, AmbientK);
        int chunks = ChunksX * ChunksY;
        _chunkAwake = new bool[chunks];
        _dirty = new int[chunks * 4];
        ClearDirty();
    }

    private int ChunksX => (_grid.Width + ChunkSize - 1) / ChunkSize;
    private int ChunksY => (_grid.Height + ChunkSize - 1) / ChunkSize;

    private void FillRect(int x0, int y0, int w, int h, string material, int component, double pressure = 0)
    {
        int id = MaterialId(material);
        for (int y = y0; y < y0 + h; y++)
        {
            for (int x = x0; x < x0 + w; x++)
            {
                int i = y * _grid.Width + x;
                _mat[i] = id;
                _comp[i] = component;
                _pressure[i] = id == 0 ? (float)pressure : 0;
            }
        }
    }

    // ------------------------------------------------------------------ step

    public StepResult Step(double dt)
    {
        if (dt <= 0 || double.IsNaN(dt))
            return new StepResult { Status = StepStatus.Failed };
        ClearDirty();
        int subSteps = 1;
        double minDt = dt;
        foreach (var ev in _events)
        {
            if (ev.State is EventState.Settled or EventState.Aborted)
                continue;
            switch (ev.Spec)
            {
                case ProjectileSpec p:
                    var (n, sdt) = StepProjectile(ev, p, dt);
                    subSteps = Math.Max(subSteps, n);
                    minDt = Math.Min(minDt, sdt);
                    break;
                case LaserSpec l:
                    StepLaser(ev, l, dt);
                    break;
            }
        }
        SimTime += dt;
        UpdatePeakTemperature();
        foreach (var ev in _events)
        {
            if (ev.PendingLastFrame)
            {
                ev.PendingLastFrame = false;
                ev.TEnd = SimTime;
                ev.Last = CaptureFrame(ev);
            }
        }
        RefreshStatus();
        return new StepResult { Status = StepStatus.Ok, SubSteps = subSteps, AdvancedS = dt, MinDtS = minDt };
    }

    private (int SubSteps, double Dt) StepProjectile(StubEvent ev, ProjectileSpec p, double dt)
    {
        double speed = Math.Max(p.SpeedMs, 1e-9);
        // CFL-style: move at most half a cell per sub-step.
        double sub = Math.Min(dt, 0.5 * _grid.CellSizeM / speed);
        int steps = (int)Math.Min(Math.Ceiling(dt / sub), 1_000_000);
        sub = dt / steps;
        var hits = new List<(int X, int Y)>();
        for (int s = 0; s < steps; s++)
        {
            ev.PosX += ev.VelX * sub;
            ev.PosY += ev.VelY * sub;
            ev.Angle += p.SpinRadS * sub;
            var outline = EventGeometry.WorldOutline(p, ev.PosX, ev.PosY, ev.Angle);
            hits.Clear();
            EventGeometry.CellsInPolygon(outline, _grid, hits);
            bool touched = false;
            foreach (var (x, y) in hits)
            {
                if (_mat[y * _grid.Width + x] != 0) { touched = true; break; }
            }
            if (touched)
            {
                Impact(ev, p, outline);
                return (s + 1, sub);
            }
            if (!OutlineMayEnterGrid(outline, ev.VelX, ev.VelY))
            {
                ev.State = EventState.Aborted;
                ev.PendingLastFrame = true;
                return (s + 1, sub);
            }
        }
        if (ev.State == EventState.Pending && hits.Count > 0)
            ev.State = EventState.Running; // inside the grid, approaching
        return (steps, sub);
    }

    private bool OutlineMayEnterGrid(List<(double X, double Y)> outline, double vx, double vy)
    {
        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        foreach (var (x, y) in outline)
        {
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
        }
        double gx0 = _grid.OriginXM, gx1 = gx0 + _grid.WidthM, gy0 = _grid.OriginYM, gy1 = gy0 + _grid.HeightM;
        if (maxX < gx0 && vx <= 0) return false;
        if (minX > gx1 && vx >= 0) return false;
        if (maxY < gy0 && vy <= 0) return false;
        if (minY > gy1 && vy >= 0) return false;
        return true;
    }

    private void Impact(StubEvent ev, ProjectileSpec p, List<(double X, double Y)> outline)
    {
        var cells = new List<(int X, int Y)>();
        EventGeometry.CellsInPolygon(outline, _grid, cells);
        int projMat = MaterialId(p.Material);
        if (projMat <= 0)
            projMat = MaterialId("steel");

        // Hit set: occupied cells under the outline plus a one-cell ring.
        var hit = new HashSet<int>();
        var stamped = new List<int>();
        foreach (var (x, y) in cells)
        {
            int i = y * _grid.Width + x;
            if (_mat[i] == 0) stamped.Add(i);
            else hit.Add(i);
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if ((uint)nx >= (uint)_grid.Width || (uint)ny >= (uint)_grid.Height) continue;
                    int j = ny * _grid.Width + nx;
                    if (_mat[j] != 0) hit.Add(j);
                }
            }
        }

        double cellMass = CellMass;
        foreach (int i in stamped)
        {
            _mat[i] = projMat;
            _comp[i] = 0;
            _temp[i] = AmbientK;
            _pressure[i] = 0;
            _injectedMass += cellMass;
            _injectedEnergy += cellMass * StubHeatCapacity * AmbientK;
            hit.Add(i);
            MarkDirty(i);
        }

        double mass = EventGeometry.Mass(p, StubDensityKgM3, SlabDepthM);
        double ke = EventGeometry.KineticEnergy(p, mass);
        if (hit.Count > 0 && ke > 0)
        {
            double dT = ke / (hit.Count * cellMass * StubHeatCapacity);
            foreach (int i in hit)
            {
                _temp[i] += dT;
                _damage[i] = 1f;
                MarkDirty(i);
            }
            // Book the energy actually stored (float rounding of T).
            _injectedEnergy += ke;
        }
        ev.State = EventState.Settled;
        ev.PendingLastFrame = true;
        ev.Touched = Bounds(hit);
    }

    private void StepLaser(StubEvent ev, LaserSpec l, double dt)
    {
        double end = l.Continuous ? double.PositiveInfinity : ev.T0 + l.PulseDurationS;
        double on = Math.Min(SimTime + dt, end) - SimTime;
        if (on > 0)
        {
            ev.State = EventState.Running;
            double absorbed = l.PowerW * on * Math.Clamp(l.AbsorptivityHint ?? 1.0, 0, 1);
            var (dx, dy) = EventGeometry.Direction(l.DirectionDeg);
            double nx = -dy, ny = dx;
            int rays = Math.Max(1, (int)Math.Round(l.BeamWidthM / _grid.CellSizeM));
            var targets = new List<int>();
            for (int r = 0; r < rays; r++)
            {
                double off = rays == 1 ? 0 : (r / (double)(rays - 1) - 0.5) * l.BeamWidthM;
                int i = FirstSurface(l.OriginXM + nx * off, l.OriginYM + ny * off, dx, dy, l.RangeM);
                if (i >= 0) targets.Add(i);
            }
            if (targets.Count > 0)
            {
                double cellMass = CellMass;
                double per = absorbed / targets.Count;
                foreach (int i in targets)
                {
                    _temp[i] += per / (cellMass * StubHeatCapacity);
                    _damage[i] = (float)Math.Clamp((_temp[i] - AmbientK) / 2000.0, _damage[i], 1.0);
                    MarkDirty(i);
                }
                _injectedEnergy += absorbed;
                ev.Touched = Union(ev.Touched, Bounds(targets));
            }
        }
        if (SimTime + dt >= end)
        {
            ev.State = EventState.Settled;
            ev.PendingLastFrame = true;
        }
    }

    private int FirstSurface(double ox, double oy, double dx, double dy, double? range)
    {
        double maxLen = range ?? (EventGeometry.RayExitDistance(ox, oy, dx, dy, _grid) + _grid.CellSizeM);
        // Start where the ray enters the grid, if the origin is outside.
        double step = _grid.CellSizeM * 0.5;
        for (double s = 0; s <= maxLen; s += step)
        {
            if (_grid.TryWorldToCellIndex(ox + dx * s, oy + dy * s, out int cx, out int cy))
            {
                int i = cy * _grid.Width + cx;
                if (_mat[i] != 0) return i;
            }
        }
        return -1;
    }

    private void Blast(StubEvent ev, BlastSpec b)
    {
        var cells = new List<(int Index, double Weight)>();
        double total = 0;
        double r2max = b.RadiusM * b.RadiusM;
        for (int y = 0; y < _grid.Height; y++)
        {
            for (int x = 0; x < _grid.Width; x++)
            {
                var (wx, wy) = _grid.CellCentreToWorld(x, y);
                double ddx = wx - b.CenterXM, ddy = wy - b.CenterYM, d2 = ddx * ddx + ddy * ddy;
                if (d2 > r2max) continue;
                int i = y * _grid.Width + x;
                double w = 1.0 - Math.Sqrt(d2) / Math.Max(b.RadiusM, 1e-12);
                if (_mat[i] != 0)
                {
                    cells.Add((i, w));
                    total += w;
                }
                else if (_pressure[i] > 0)
                {
                    _pressure[i] *= 1f + (float)(10 * w); // cosmetic marker only, not audited
                    MarkDirty(i);
                }
            }
        }
        if (cells.Count > 0 && total > 0)
        {
            double cellMass = CellMass;
            var idx = new List<int>(cells.Count);
            foreach (var (i, w) in cells)
            {
                _temp[i] += b.EnergyJ * w / total / (cellMass * StubHeatCapacity);
                _damage[i] = (float)Math.Max(_damage[i], w);
                MarkDirty(i);
                idx.Add(i);
            }
            _injectedEnergy += b.EnergyJ;
            ev.Touched = Bounds(idx);
        }
        ev.State = EventState.Settled;
        ev.PendingLastFrame = true;
    }

    // ---------------------------------------------------------------- events

    public bool TryLaunchEvent(EventSpec spec, out int eventId, out string? error)
    {
        eventId = -1;
        error = null;
        if (spec is ProjectileSpec p && EventGeometry.LocalOutline(p).Count < 3)
        {
            error = "Projectile outline needs at least 3 vertices.";
            return false;
        }
        var ev = new StubEvent { Id = _events.Count + 1, Spec = spec, T0 = SimTime, State = EventState.Pending };
        if (spec is ProjectileSpec ps)
        {
            (ev.PosX, ev.PosY) = EventGeometry.ProjectileStart(ps);
            (ev.VelX, ev.VelY) = EventGeometry.ProjectileVelocity(ps);
        }
        ev.First = CaptureFrame(ev);
        _events.Add(ev);
        eventId = ev.Id;
        if (spec is BlastSpec b)
        {
            Blast(ev, b);
            ev.PendingLastFrame = false;
            ev.TEnd = SimTime;
            ev.Last = CaptureFrame(ev);
        }
        RefreshStatus();
        return true;
    }

    public FrameSnapshot? GetEventFrame(int eventId, EventFrameWhich which)
    {
        if (eventId < 1 || eventId > _events.Count) return null;
        var ev = _events[eventId - 1];
        return which == EventFrameWhich.First ? ev.First : ev.Last;
    }

    private FrameSnapshot CaptureFrame(StubEvent ev)
    {
        var snap = FrameSnapshot.Capture(this);
        snap.Rects.Add(EventRect(ev));
        return snap;
    }

    private DebugRect EventRect(StubEvent ev)
    {
        (int x0, int y0, int x1, int y1) b = ev.Touched ?? (0, 0, -1, -1);
        if (ev.Spec is ProjectileSpec p && b.x1 < b.x0)
        {
            var cells = new List<(int X, int Y)>();
            EventGeometry.CellsInPolygon(EventGeometry.WorldOutline(p, ev.PosX, ev.PosY, ev.Angle), _grid, cells);
            b = Bounds(cells.ConvertAll(c => c.Y * _grid.Width + c.X)) ?? b;
        }
        if (b.x1 < b.x0)
        {
            var (fx, fy) = ev.Spec switch
            {
                BlastSpec bl => _grid.WorldToCell(bl.CenterXM, bl.CenterYM),
                LaserSpec l => _grid.WorldToCell(l.OriginXM, l.OriginYM),
                ProjectileSpec => _grid.WorldToCell(ev.PosX, ev.PosY),
                _ => (0.0, 0.0),
            };
            b = ((int)fx, (int)fy, (int)fx, (int)fy);
        }
        const int halo = 4;
        int x = Math.Max(0, b.x0 - halo), y = Math.Max(0, b.y0 - halo);
        int xe = Math.Min(_grid.Width - 1, b.x1 + halo), ye = Math.Min(_grid.Height - 1, b.y1 + halo);
        return new DebugRect(x, y, Math.Max(1, xe - x + 1), Math.Max(1, ye - y + 1), DebugRectKind.EventFrame, ev.Id);
    }

    private void RefreshStatus()
    {
        _eventStatus.Clear();
        foreach (var ev in _events)
        {
            _eventStatus.Add(new EventStatus(ev.Id, ev.Spec.Kind, ev.Spec.Name, ev.State, ev.T0,
                ev.Last != null ? ev.TEnd : double.NaN, 0, ev.First != null, ev.Last != null));
        }
    }

    // -------------------------------------------------------------- overlays

    public OverlayInfo DescribeOverlay(OverlayKind kind)
    {
        var (min, max, log) = OverlayColorizer.DefaultRange(kind);
        string units = kind switch
        {
            OverlayKind.Temperature => "K",
            OverlayKind.Pressure => "Pa",
            OverlayKind.Density => "kg/m^3",
            OverlayKind.Damage => "0-1",
            OverlayKind.Speed => "m/s",
            _ => "id",
        };
        return new OverlayInfo(kind, units, OverlayColorizer.IsCategorical(kind), min, max, log);
    }

    public bool ReadOverlay(OverlayKind kind, Span<float> dest)
    {
        int n = _grid.CellCount;
        if (dest.Length < n) throw new ArgumentException("Destination too small.", nameof(dest));
        switch (kind)
        {
            case OverlayKind.Material:
            case OverlayKind.ChunkDebug:
                for (int i = 0; i < n; i++) dest[i] = _mat[i];
                return true;
            case OverlayKind.ComponentId:
                for (int i = 0; i < n; i++) dest[i] = _comp[i];
                return true;
            case OverlayKind.Temperature:
                for (int i = 0; i < n; i++) dest[i] = _mat[i] != 0 || _pressure[i] > 0 ? (float)_temp[i] : float.NaN;
                return true;
            case OverlayKind.Pressure:
                for (int i = 0; i < n; i++) dest[i] = _mat[i] == 0 && _pressure[i] > 0 ? _pressure[i] : float.NaN;
                return true;
            case OverlayKind.Density:
                for (int i = 0; i < n; i++)
                    dest[i] = _mat[i] != 0 ? (float)StubDensityKgM3 : _pressure[i] > 0 ? (float)(_pressure[i] / (287.0 * _temp[i])) : float.NaN;
                return true;
            case OverlayKind.Damage:
                _damage.AsSpan(0, n).CopyTo(dest);
                return true;
            default:
                return false;
        }
    }

    public void ReadDebugRects(List<DebugRect> dest)
    {
        int cx = ChunksX, cy = ChunksY;
        for (int j = 0; j < cy; j++)
        {
            for (int i = 0; i < cx; i++)
            {
                int c = j * cx + i;
                int w = Math.Min(ChunkSize, _grid.Width - i * ChunkSize), h = Math.Min(ChunkSize, _grid.Height - j * ChunkSize);
                dest.Add(new DebugRect(i * ChunkSize, j * ChunkSize, w, h, _chunkAwake[c] ? DebugRectKind.ChunkAwake : DebugRectKind.ChunkSleeping, 1));
                if (_chunkAwake[c])
                {
                    int o = c * 4;
                    dest.Add(new DebugRect(_dirty[o], _dirty[o + 1], _dirty[o + 2] - _dirty[o] + 1, _dirty[o + 3] - _dirty[o + 1] + 1, DebugRectKind.DirtyRect));
                }
            }
        }
        foreach (var ev in _events)
        {
            if (ev.State is EventState.Pending or EventState.Running)
                dest.Add(EventRect(ev));
        }
    }

    public CellInfo InspectCell(int x, int y)
    {
        if ((uint)x >= (uint)_grid.Width || (uint)y >= (uint)_grid.Height)
            throw new ArgumentOutOfRangeException(nameof(x), $"Cell ({x}, {y}) is outside the grid.");
        int i = y * _grid.Width + x;
        bool solid = _mat[i] != 0;
        bool gas = !solid && _pressure[i] > 0;
        return new CellInfo
        {
            X = x, Y = y, MaterialId = _mat[i], ComponentId = _comp[i], BodyId = 0, Rung = 1, Flags = 0,
            EventId = 0,
            TemperatureK = solid || gas ? _temp[i] : double.NaN,
            PressurePa = gas ? _pressure[i] : 0,
            DensityKgM3 = solid ? StubDensityKgM3 : gas ? _pressure[i] / (287.0 * _temp[i]) : 0,
            Damage = _damage[i],
            MassKg = solid ? CellMass : 0,
        };
    }

    // ----------------------------------------------------------------- paint

    public int Paint(in PaintOp op)
    {
        int changed = 0;
        double cellMass = CellMass;
        int r = Math.Max(0, op.RadiusCells);
        for (int y = op.CenterY - r; y <= op.CenterY + r; y++)
        {
            for (int x = op.CenterX - r; x <= op.CenterX + r; x++)
            {
                if ((uint)x >= (uint)_grid.Width || (uint)y >= (uint)_grid.Height) continue;
                int ddx = x - op.CenterX, ddy = y - op.CenterY;
                if (ddx * ddx + ddy * ddy > r * r) continue;
                int i = y * _grid.Width + x;
                switch (op.Kind)
                {
                    case PaintKind.SetMaterial:
                        if (op.MaterialId < 0 || op.MaterialId >= _materials.Count) continue;
                        if (_mat[i] == op.MaterialId)
                        {
                            if (op.MaterialId == 0 || op.ComponentId == 0 || _comp[i] == op.ComponentId) continue;
                            _comp[i] = op.ComponentId; // same material, new component tag
                            break;
                        }
                        RemoveCell(i, cellMass);
                        if (op.MaterialId != 0)
                        {
                            _mat[i] = op.MaterialId;
                            if (op.ComponentId != 0) _comp[i] = op.ComponentId; // 0 = leave unchanged
                            _temp[i] = AmbientK;
                            _injectedMass += cellMass;
                            _injectedEnergy += cellMass * StubHeatCapacity * AmbientK;
                        }
                        break;
                    case PaintKind.SetComponent:
                        if (_mat[i] == 0 || _comp[i] == op.ComponentId) continue;
                        _comp[i] = op.ComponentId;
                        break;
                    case PaintKind.AddHeat:
                        if (_mat[i] == 0) continue;
                        double before = _temp[i];
                        _temp[i] = Math.Max(1.0, _temp[i] + op.DeltaTemperatureK);
                        _injectedEnergy += cellMass * StubHeatCapacity * ((double)_temp[i] - before);
                        break;
                    case PaintKind.SetVacuum:
                        if (_mat[i] == 0 && _pressure[i] == 0) continue;
                        RemoveCell(i, cellMass);
                        _pressure[i] = 0;
                        break;
                }
                MarkDirty(i);
                changed++;
            }
        }
        return changed;
    }

    private void RemoveCell(int i, double cellMass)
    {
        if (_mat[i] == 0) return;
        _injectedMass -= cellMass;
        _injectedEnergy -= cellMass * StubHeatCapacity * _temp[i];
        _mat[i] = 0;
        _damage[i] = 0;
        _temp[i] = AmbientK;
    }

    // ----------------------------------------------------------------- audit

    public AuditTotals ReadAudit()
    {
        double cellMass = CellMass;
        double mass = 0, energy = 0;
        for (int i = 0; i < _mat.Length; i++)
        {
            if (_mat[i] == 0) continue;
            mass += cellMass;
            energy += cellMass * StubHeatCapacity * _temp[i];
        }
        return new AuditTotals
        {
            SimTimeS = SimTime, MassKg = mass, EnergyJ = energy,
            InjectedMassKg = _injectedMass, InjectedEnergyJ = _injectedEnergy, EnergyLostJ = 0,
        };
    }

    public void ReadMetrics(IDictionary<string, double> dest)
    {
        double maxT = 0;
        int nonEmpty = 0, damaged = 0;
        for (int i = 0; i < _mat.Length; i++)
        {
            if (_mat[i] == 0) continue;
            nonEmpty++;
            maxT = Math.Max(maxT, _temp[i]);
            if (_damage[i] > 0) damaged++;
        }
        int running = 0;
        foreach (var ev in _events)
            if (ev.State is EventState.Pending or EventState.Running) running++;
        dest["max_temperature_k"] = maxT;
        dest["nonempty_cells"] = nonEmpty;
        dest["damaged_cells"] = damaged;
        dest["events_active"] = running;
    }

    public void Dispose()
    {
    }

    // --------------------------------------------------------------- helpers

    private void ClearDirty()
    {
        Array.Fill(_chunkAwake, false);
        for (int c = 0; c < _chunkAwake.Length; c++)
        {
            _dirty[c * 4] = int.MaxValue; _dirty[c * 4 + 1] = int.MaxValue;
            _dirty[c * 4 + 2] = int.MinValue; _dirty[c * 4 + 3] = int.MinValue;
        }
    }

    private void MarkDirty(int i)
    {
        int x = i % _grid.Width, y = i / _grid.Width;
        int c = (y / ChunkSize) * ChunksX + x / ChunkSize;
        _chunkAwake[c] = true;
        int o = c * 4;
        _dirty[o] = Math.Min(_dirty[o], x); _dirty[o + 1] = Math.Min(_dirty[o + 1], y);
        _dirty[o + 2] = Math.Max(_dirty[o + 2], x); _dirty[o + 3] = Math.Max(_dirty[o + 3], y);
    }

    private (int, int, int, int)? Bounds(IEnumerable<int> indices)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        foreach (int i in indices)
        {
            int x = i % _grid.Width, y = i / _grid.Width;
            x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y);
        }
        return x1 < x0 ? null : (x0, y0, x1, y1);
    }

    private static (int, int, int, int)? Union((int, int, int, int)? a, (int, int, int, int)? b)
    {
        if (a is not { } p) return b;
        if (b is not { } q) return a;
        return (Math.Min(p.Item1, q.Item1), Math.Min(p.Item2, q.Item2), Math.Max(p.Item3, q.Item3), Math.Max(p.Item4, q.Item4));
    }

    private static List<MaterialInfo> LoadExampleMaterials()
    {
        using Stream s = typeof(StubHarness).Assembly.GetManifestResourceStream("SandSim.Core.Harness.Stub.stub-materials.example.json")
            ?? throw new InvalidOperationException("Embedded stub-materials.example.json is missing.");
        using var doc = JsonDocument.Parse(s);
        var list = new List<MaterialInfo>();
        foreach (var m in doc.RootElement.GetProperty("materials").EnumerateArray())
        {
            string name = m.GetProperty("name").GetString() ?? "?";
            string hex = (m.GetProperty("color").GetString() ?? "#ff00ff").TrimStart('#');
            uint rgb = Convert.ToUInt32(hex, 16);
            list.Add(new MaterialInfo(list.Count, name, (rgb << 8) | 0xFF));
        }
        return list;
    }

    private sealed class StubEvent
    {
        public int Id;
        public EventSpec Spec = null!;
        public EventState State;
        public double T0;
        public double TEnd = double.NaN;
        public double PosX, PosY, VelX, VelY, Angle;
        public (int x0, int y0, int x1, int y1)? Touched;
        public bool PendingLastFrame;
        public FrameSnapshot? First;
        public FrameSnapshot? Last;
    }
}

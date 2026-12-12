using System;
using System.Collections.Generic;

namespace SandSim.Core.Harness;

/// <summary>
/// The small, sim-agnostic surface the testing tools (SandSim.App viewer,
/// SandSim.Runner, harness tests) drive. Each model's sim implements this in
/// an adapter. The adapter may extend the interface (new overlays, new
/// metrics) but must not break existing members.
///
/// Rules of the contract:
/// - All units SI. Coordinates and array layout are described in HarnessTypes.cs.
/// - Flat arrays are row-major, Width * Height, top-left origin.
/// - Materials are referred to by id and name only (see MaterialInfo); the sim
///   owns its own material properties and materials file schema.
/// - Paint ops and event sources are external inputs. Their mass and energy
///   must be added to AuditTotals.Injected*, so the tools can tell a real
///   input from energy the sim created by mistake.
/// - Methods are called from one thread, between steps.
/// </summary>
public interface ISimHarness : IDisposable
{
    /// <summary>Short name of the sim, e.g. "stub".</summary>
    string Name { get; }

    IReadOnlyList<SceneInfo> Scenes { get; }

    /// <summary>Load (or reload) a scene by id. Resets sim time to 0 and the audit.</summary>
    void LoadScene(string sceneId);

    /// <summary>Id of the loaded scene, or null.</summary>
    string? CurrentSceneId { get; }

    /// <summary>View-grid geometry of the loaded scene.</summary>
    GridInfo Grid { get; }

    /// <summary>Shared sim-time axis, seconds since the scene was loaded.</summary>
    double SimTime { get; }

    /// <summary>A sensible outer step for tools to request (e.g. the slow-layer dt). Seconds.</summary>
    double SuggestedDt { get; }

    /// <summary>
    /// Advance sim time by <paramref name="dt"/> seconds. The sim takes whatever
    /// internal sub-steps it needs (CFL, slow layer) and should land on
    /// SimTime + dt.
    /// </summary>
    StepResult Step(double dt);

    /// <summary>Material ids, names and display colours. Id 0 should be vacuum.</summary>
    IReadOnlyList<MaterialInfo> Materials { get; }

    IReadOnlyList<OverlayKind> SupportedOverlays { get; }

    OverlayInfo DescribeOverlay(OverlayKind kind);

    /// <summary>
    /// Copy one overlay into <paramref name="dest"/> (length Grid.CellCount).
    /// Categorical overlays write integer ids as floats. Returns false if the
    /// overlay is not supported. ChunkDebug writes the material ids.
    /// </summary>
    bool ReadOverlay(OverlayKind kind, Span<float> dest);

    /// <summary>Append chunk, dirty-rect and event-frame outlines (view-grid cells).</summary>
    void ReadDebugRects(List<DebugRect> dest);

    /// <summary>Everything about one view-grid cell.</summary>
    CellInfo InspectCell(int x, int y);

    /// <summary>Apply a brush edit. Returns the number of cells changed.</summary>
    int Paint(in PaintOp op);

    /// <summary>
    /// Launch an event now (at SimTime). Returns false with a reason if the
    /// sim cannot (yet) handle that kind of spec. The spec is plain data; see
    /// EventSpecs.cs and EventGeometry.cs for how to read it.
    /// </summary>
    bool TryLaunchEvent(EventSpec spec, out int eventId, out string? error);

    /// <summary>All events launched since the scene was loaded.</summary>
    IReadOnlyList<EventStatus> Events { get; }

    /// <summary>
    /// The stored first or last frame of an event rendered as overlays, or
    /// null if the sim has not stored it (yet).
    /// </summary>
    FrameSnapshot? GetEventFrame(int eventId, EventFrameWhich which);

    // ---- v2 additions. All have defaults, so existing adapters still compile and load. ----

    /// <summary>True if <see cref="TryLoadSceneSpec"/> is implemented (official metre-based scenes load natively).</summary>
    bool SupportsSceneSpec => false;

    /// <summary>
    /// Load an official metre-based scene (see SceneSpec). Builds the grid at spec.CellSizeM (the base rung),
    /// materials by name, component tags, gas and bond hints. Resets sim time to 0 and the audit.
    /// Returns false with a reason if unsupported or if the scene cannot be built.
    /// SceneRaster is a ready-made helper that turns a spec into per-cell arrays.
    /// </summary>
    bool TryLoadSceneSpec(SceneSpec spec, out string? error) { error = "this sim does not implement TryLoadSceneSpec"; return false; }

    /// <summary>
    /// True if the sim honours SceneSpec.Boundary = "ambient" (ambient air beyond the grid edges). A sim without it
    /// loads such a scene with its usual (vacuum) edges, so an open atmosphere drains out; tools note this on load.
    /// </summary>
    bool SupportsAmbientBoundary => false;

    /// <summary>
    /// Append the state of every body the sim moves as a unit: the projectile(s), rigid shards, loose
    /// crates, bodies handed to the slow layer. Reads live state. Every body listed must exist as real grid
    /// cells (BodyState.CellCount &gt; 0) and show in the BodyId overlay. Returns false if unsupported.
    /// </summary>
    bool ReadBodies(List<BodyState> dest) => false;

    /// <summary>Components declared by the loaded scene (id, tag, initial counts). Empty if none.</summary>
    IReadOnlyList<ComponentInfo> Components => Array.Empty<ComponentInfo>();

    /// <summary>
    /// Append one <see cref="ComponentHealth"/> per tagged component (a block or region of cells, not a per-cell
    /// value), computed from the current state; callable any time. OverlayKind.Damage may optionally carry a
    /// per-cell map for visuals; it is not this report. Returns false if unsupported.
    /// </summary>
    bool ReadComponentHealth(List<ComponentHealth> dest) => false;

    /// <summary>Number of recorded frames for an event, first and last included. 2 = first and last only, 0 = none.</summary>
    int EventFrameCount(int eventId) => 0;

    /// <summary>Recorded frame i (0 = first, Count-1 = last), with bodies. Null if unsupported or out of range.</summary>
    FrameSnapshot? GetEventFrameAt(int eventId, int index) => null;

    /// <summary>
    /// Return a NEW, independent harness restored to the first frame of the event, with only that event live, so a
    /// tool can step it at any outer dt and read overlays, bodies and health from it. The caller disposes it. The
    /// live world is unchanged. Null if unsupported.
    /// </summary>
    ISimHarness? BeginReplay(int eventId) => null;

    /// <summary>Per-event cost figures. Returns false if unsupported.</summary>
    bool TryGetEventStats(int eventId, out EventStats stats) { stats = default; return false; }

    /// <summary>Extension: the placement a SetMaterial paint with <paramref name="requested"/> would use for this
    /// material (Auto resolved). Default: Auto means Solid.</summary>
    PaintPlacement ResolvePlacement(int materialId, PaintPlacement requested) =>
        requested == PaintPlacement.Auto ? PaintPlacement.Solid : requested;

    /// <summary>Extension: the gravity of the loaded scene, or null if the sim does not report it.</summary>
    GravitySpec? Gravity => null;

    /// <summary>Extension: append the view-grid cells (y * Width + x) still glowing from a Spark paint, so tools can
    /// draw them bright. Returns false if unsupported.</summary>
    bool ReadSparkCells(List<int> dest) => false;

    /// <summary>Current conservation audit totals.</summary>
    AuditTotals ReadAudit();

    /// <summary>
    /// Optional extra numeric metrics for the runner CSV (e.g. max temperature,
    /// vaporised mass, broken bonds, rigid bodies). Keys should be stable
    /// snake_case names. May add nothing.
    /// </summary>
    void ReadMetrics(IDictionary<string, double> dest);
}

/// <summary>An event's first or last frame as overlay arrays on the view grid.</summary>
public sealed class FrameSnapshot
{
    public FrameSnapshot(double simTime, GridInfo grid)
    {
        SimTime = simTime;
        Grid = grid;
    }

    public double SimTime { get; }
    public GridInfo Grid { get; }

    /// <summary>Overlay arrays (length Grid.CellCount each). Include at least Material.</summary>
    public Dictionary<OverlayKind, float[]> Overlays { get; } = new();

    /// <summary>Optional outlines (event window, chunks) at that time.</summary>
    public List<DebugRect> Rects { get; } = new();

    /// <summary>v2: bodies at that time. Empty if the sim cannot report bodies.</summary>
    public List<BodyState> Bodies { get; } = new();

    /// <summary>v2: component health at that time. Empty if the sim does not report it.</summary>
    public List<ComponentHealth> Health { get; } = new();

    /// <summary>Capture every supported overlay of a harness right now.</summary>
    public static FrameSnapshot Capture(ISimHarness sim)
    {
        var snap = new FrameSnapshot(sim.SimTime, sim.Grid);
        foreach (OverlayKind kind in sim.SupportedOverlays)
        {
            if (kind == OverlayKind.ChunkDebug)
                continue;
            var data = new float[sim.Grid.CellCount];
            if (sim.ReadOverlay(kind, data))
                snap.Overlays[kind] = data;
        }
        sim.ReadDebugRects(snap.Rects);
        if (!sim.ReadBodies(snap.Bodies)) snap.Bodies.Clear();
        if (!sim.ReadComponentHealth(snap.Health)) snap.Health.Clear();
        return snap;
    }
}

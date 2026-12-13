using System;
using System.Collections.Generic;
using SandSim.Core.Harness;

namespace SandSim.Core.Sim;

/// <summary>One launched event: its spec, state, own clock, the bodies and region it owns, and its recorded frames.</summary>
public sealed class SimEvent
{
    public int Id;
    public EventSpec Spec = null!;
    public EventState State;
    public double T0, TEnd = float.NaN;
    public int MergedInto;
    /// <summary>Event clock (s). Event work runs on its own sub-step sequence, independent of the caller's outer step.</summary>
    public double Clock;

    // Refinement and fidelity corridor.
    public int Rung;
    public float ProjWidth;
    public float PathX, PathY, PathDx, PathDy;
    public bool HasPath;

    public readonly List<Body> Owned = new();
    /// <summary>Bodies this event released to the slow layer (still shown in its frames while they exist).</summary>
    public readonly HashSet<int> Related = new();
    public readonly HashSet<int> Tiles = new();
    /// <summary>Most tiles this event owned at once.</summary>
    public int PeakTiles;
    public bool Contacted;
    public double ParticleStartTime = float.NaN;
    /// <summary>Where the event first went to particles (m); NaN before.</summary>
    public float OriginX = float.NaN, OriginY = float.NaN;

    // Frames
    public readonly List<EventFrame> Frames = new();
    /// <summary>With <see cref="Simulation.RecordFrames"/> off: the frames' times and crop sizes only (no overlays, bodies
    /// or health), so the frame cadence, the decimation and the health reads it drives stay those of a recorded run.</summary>
    public readonly List<EventFrame> UnrecordedFrames = new();
    /// <summary>Older events keep only their first and last frame (memory bound).</summary>
    public bool FramesTrimmed;
    public FrameBackground? Background;
    public double NextFrameTime;
    public float FrameMinInterval;

    // Stats
    public long WallTicks;
    public int SubSteps;
    public float MinDt = float.PositiveInfinity;
    public int PeakParticles;
    public int LargestFrameCells;
    public int FinestRung;
    public int Decimations;
    public float ImpactSpeed;
    /// <summary>Raised by the simulation itself (a loose body's impact, a structural failure), not launched by a caller.
    /// M6c: no replay snapshot is kept for it (a full copy of the simulation each time a debris piece hits).</summary>
    public bool Internal;
    /// <summary>Largest kinetic energy of a body that took this event to particles (J): the scale for ending it early.</summary>
    public float ImpactEnergy;
    /// <summary>Index of the first frame recorded at or after first contact (frames before it are never decimated).</summary>
    public int ContactFrame = -1;

    // Laser / blast state
    public double SourceEndTime;
    public float DepositedJ;
    public double FirstSurfaceTime = float.NaN;
    /// <summary>Frame region of a source event, in view-grid cells (BoxX1 &lt; 0: none).</summary>
    public int BoxX0, BoxY0, BoxX1 = -1, BoxY1;
    internal Dictionary<long, Simulation.Skin>? Skins;
    public List<int>? BlastCells;
    /// <summary>Share of the blast energy released as products gas into BlastCells (1 for a plain gas blast).</summary>
    public float BlastGasFrac = 1;
    /// <summary>Liquid coupling of a blast in / touching a liquid (null: none). See Simulation.Blast.</summary>
    public BlastLiquid? Liquid;
    /// <summary>Contact charge: energy that went into the touched plate (J), and the kinetic energy of the spall it
    /// threw off (J); spall pieces and cells.</summary>
    public float ContactJ, SpallKineticJ;
    public int SpallBodies, SpallCells;
    public float VapourMass, SkinMoltenJ, PeakSkinT;

    public bool Active => State is EventState.Pending or EventState.Running;
}

/// <summary>
/// A blast's coupling into a liquid region: the connected liquid cells it loads, the share of the blast energy that
/// heats them, and the hydraulic pressure pulse they carry to the walls around them.
/// </summary>
public sealed class BlastLiquid
{
    /// <summary>Connected liquid cells (at launch).</summary>
    public List<int> Cells = new();
    /// <summary>Gas cells of the closed ullage (gas space connected to the liquid inside the same container).</summary>
    public int UllageCells;
    /// <summary>True if the gas space over the liquid is not closed (open pool, holed tank, too big to follow).</summary>
    public bool OpenSurface;
    /// <summary>Share of the blast energy that goes into the liquid (heat), and the share stored as compression.</summary>
    public float HeatFrac, CompressFrac;
    /// <summary>Liquid volume (m^3, slab depth), bulk modulus K = rho c^2 (Pa), relief factor (1 full tank, less with
    /// ullage) and pulse decay time (s).</summary>
    public float Volume, BulkModulus, Relief, Tau;
    /// <summary>Peak pressure reached so far (Pa) and the sim time of the last wall check (s).</summary>
    public float PeakPa;
    public double LastScanT;
}

/// <summary>A recorded frame: overlays for a crop of the view grid, plus bodies and health at that time.</summary>
public sealed class EventFrame
{
    public double Time;
    public int X0, Y0, W, H;
    public int[] CropBy = new int[4]; // diagnostics: part that set each edge (0 tiles, 1 bodies, 2 particles, 3 source box)
    public float[][] Overlays = Array.Empty<float[]>(); // indexed by FrameOverlayKinds order
    public List<BodyState> Bodies = new();
    public List<ComponentHealth> Health = new();
    public List<DebugRect> Rects = new();
}

/// <summary>Full-grid overlays captured when the event launched; frames paste their crop over it.</summary>
public sealed class FrameBackground
{
    public float[][] Overlays = Array.Empty<float[]>();
}

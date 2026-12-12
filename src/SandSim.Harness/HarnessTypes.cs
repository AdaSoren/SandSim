using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SandSim.Core.Harness;

// Plain, blittable data exchanged between a sim and the testing tools
// (viewer, headless runner). See ISimHarness for the contract.
//
// Coordinates
// -----------
// The harness exposes the scene on one uniform "view grid" of Width x Height
// cells at Grid.CellSizeM (normally the scene's base cell size). Cell (0, 0)
// is the TOP-LEFT cell; x grows right, y grows DOWN the screen. Flat arrays
// are row-major: index = y * Width + x.
//
// World coordinates are SI metres with +x right and +y UP; the world origin
// is the bottom-left corner of the view grid unless OriginXM / OriginYM move
// it. Angles are degrees, counter-clockwise from +x (so straight down the
// screen is -90).

/// <summary>Which per-cell field an overlay shows.</summary>
public enum OverlayKind
{
    /// <summary>Material id per cell (categorical). 0 = vacuum / empty.</summary>
    Material = 0,
    /// <summary>Kelvin. NaN where there is nothing to measure.</summary>
    Temperature = 1,
    /// <summary>Pascal (coarse gas field sampled per cell). NaN or 0 in vacuum.</summary>
    Pressure = 2,
    /// <summary>kg/m^3 (solid / powder density, or gas density where only gas).</summary>
    Density = 3,
    /// <summary>component_id per cell (categorical). 0 = unassigned.</summary>
    ComponentId = 4,
    /// <summary>0..1 bond / integrity damage (or component damage_fraction).</summary>
    Damage = 5,
    /// <summary>Speed magnitude in m/s (CA, gas or rigid-body velocity).</summary>
    Speed = 6,
    /// <summary>Not a field: material view dimmed, with chunk / dirty-rect / event-frame outlines from ReadDebugRects.</summary>
    ChunkDebug = 7,
    /// <summary>v2: body id per cell (categorical). 0 = not part of a moving body. The projectile has its own ids.</summary>
    BodyId = 8,
    // 9 and 10 are the workbench-only composite views (Game, Phase); this model's tools do not use them.
    /// <summary>Suspended dust and smoke, drawn translucently over the material view. Packed per cell: whole part =
    /// material id of the dominant dust, fraction = opacity from the dust concentration (see OverlayColorizer.EncodeDust).
    /// 0 = no dust.</summary>
    Dust = 11,
}

/// <summary>Kinds of outline returned by <see cref="ISimHarness.ReadDebugRects"/>.</summary>
public enum DebugRectKind : int
{
    ChunkAwake = 0,
    ChunkSleeping = 1,
    DirtyRect = 2,
    EventFrame = 3,
    /// <summary>Extension (Grok Build, round 2): a region refined below the view-grid cell size; Id = refinement factor K.</summary>
    RefinedWindow = 4,
}

/// <summary>An axis-aligned rectangle in view-grid cells (top-left origin).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct DebugRect
{
    public int X;
    public int Y;
    public int W;
    public int H;
    public DebugRectKind Kind;
    /// <summary>Event id for EventFrame, chunk rung for chunk rects, else 0.</summary>
    public int Id;

    public DebugRect(int x, int y, int w, int h, DebugRectKind kind, int id = 0)
    {
        X = x; Y = y; W = w; H = h; Kind = kind; Id = id;
    }
}

/// <summary>View-grid geometry. Blittable.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct GridInfo
{
    public int Width;
    public int Height;
    /// <summary>Edge length of one view-grid cell, metres.</summary>
    public double CellSizeM;
    /// <summary>World x (metres) of the left edge of the grid.</summary>
    public double OriginXM;
    /// <summary>World y (metres) of the bottom edge of the grid.</summary>
    public double OriginYM;

    public GridInfo(int width, int height, double cellSizeM, double originXM = 0, double originYM = 0)
    {
        Width = width; Height = height; CellSizeM = cellSizeM; OriginXM = originXM; OriginYM = originYM;
    }

    public readonly int CellCount => Width * Height;
    public readonly double WidthM => Width * CellSizeM;
    public readonly double HeightM => Height * CellSizeM;

    /// <summary>World position (metres) of the centre of cell (x, y).</summary>
    public readonly (double X, double Y) CellCentreToWorld(int x, int y) =>
        (OriginXM + (x + 0.5) * CellSizeM, OriginYM + (Height - y - 0.5) * CellSizeM);

    /// <summary>Fractional cell coordinates (top-left origin) of a world point.</summary>
    public readonly (double X, double Y) WorldToCell(double wx, double wy) =>
        ((wx - OriginXM) / CellSizeM, Height - (wy - OriginYM) / CellSizeM);

    public readonly bool TryWorldToCellIndex(double wx, double wy, out int cx, out int cy)
    {
        var (fx, fy) = WorldToCell(wx, wy);
        cx = (int)Math.Floor(fx);
        cy = (int)Math.Floor(fy);
        return cx >= 0 && cy >= 0 && cx < Width && cy < Height;
    }
}

/// <summary>
/// One material as the tools see it: id, name and display colour only. The
/// sim owns every physical property and its own materials file schema.
/// </summary>
public readonly record struct MaterialInfo(int Id, string Name, uint ColorRgba)
{
    public byte R => (byte)(ColorRgba >> 24);
    public byte G => (byte)(ColorRgba >> 16);
    public byte B => (byte)(ColorRgba >> 8);
    public byte A => (byte)ColorRgba;

    public static uint Pack(byte r, byte g, byte b, byte a = 255) =>
        ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | a;
}

/// <summary>An authored scene the harness can load.</summary>
public readonly record struct SceneInfo(string Id, string Description);

/// <summary>Describes an overlay so tools can draw a legend.</summary>
public readonly record struct OverlayInfo(OverlayKind Kind, string Units, bool Categorical, double SuggestedMin, double SuggestedMax, bool LogScale);

/// <summary>Phase of one part of a cell's contents (<see cref="CellComponentInfo"/>).</summary>
public enum CellComponentKind : int
{
    Solid = 0,
    Liquid = 1,
    Gas = 2,
    /// <summary>Dust or smoke suspended in the cell's gas.</summary>
    Dust = 3,
}

/// <summary>Extension: one species in a cell's contents. Fraction is this part's share (0..1) of the listed total.</summary>
public readonly record struct CellComponentInfo(string Name, CellComponentKind Kind, double MassKg, double Fraction);

/// <summary>Everything known about one view-grid cell. All value fields, except the optional
/// <see cref="Composition"/> list (null unless the sim fills it); nothing marshals or copies this struct as bytes.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct CellInfo
{
    public int X;
    public int Y;
    public int MaterialId;
    public int ComponentId;
    /// <summary>Rigid body id, 0 if none.</summary>
    public int BodyId;
    /// <summary>Power-of-two rung of the chunk that owns this cell (1, 2, 4, ...).</summary>
    public int Rung;
    /// <summary>Extension (round 2): 1 for a view-grid cell; K when the view cell is refined K x K (the readout is
    /// then the fine cell at the block centre, and MassKg the whole block's mass).</summary>
    public int RefineFactor;
    /// <summary>Sim-defined flag bits (structural, on fire, ...).</summary>
    public uint Flags;
    /// <summary>Id of an event frame that owns this cell, 0 if the slow layer owns it.</summary>
    public int EventId;
    public double TemperatureK;
    public double PressurePa;
    public double DensityKgM3;
    public double Damage;
    public double VelocityXMs;
    public double VelocityYMs;
    /// <summary>Mass of this cell's material, kg (NaN if unknown).</summary>
    public double MassKg;
    /// <summary>Extension (optional): what the cell holds, one entry per species and phase (solid or liquid matter, gas
    /// species, suspended dust). Null when the sim does not report it (older models, recorded frames).</summary>
    public IReadOnlyList<CellComponentInfo>? Composition;
}

/// <summary>What a paint operation does.</summary>
public enum PaintKind : int
{
    /// <summary>Fill cells with MaterialId (at the sim's default temperature).</summary>
    SetMaterial = 0,
    /// <summary>Raise temperature of non-empty cells by DeltaTemperatureK (energy counted as injected).</summary>
    AddHeat = 1,
    /// <summary>Make cells empty (vacuum), removing material and any gas there.</summary>
    SetVacuum = 2,
    /// <summary>v2: write ComponentId onto non-empty cells in the brush (0 clears it). Mass and energy unchanged.</summary>
    SetComponent = 3,
    /// <summary>A brief ignition source: gas and matter in the disc are raised to DeltaTemperatureK (the spark
    /// temperature, K; 0 = the sim's default, about 1400 K) if colder. Energy counted as injected. Sims may draw the
    /// spot bright for a short time.</summary>
    Spark = 4,
}

/// <summary>How SetMaterial places matter (extension; 0 = Solid, the original behaviour).</summary>
public enum PaintPlacement : int
{
    /// <summary>Bonded, anchored structure (liquids and gases still take their natural state).</summary>
    Solid = 0,
    /// <summary>Unbonded loose cells: powder / rubble of a solid that falls and piles up; liquids and gases as they are.</summary>
    Loose = 1,
    /// <summary>The material's dust suspended in the gas of each cell (DustKgM3 per stroke, no pressure). Condensed
    /// cells are left alone.</summary>
    Dust = 2,
    /// <summary>The sim picks: dust and smoke materials as Dust, liquids and gases at the paint temperature as Loose
    /// (their natural state), everything else Solid. See ISimHarness.ResolvePlacement.</summary>
    Auto = 3,
}

/// <summary>A brush stroke, applied to a disc of cells. Blittable.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct PaintOp
{
    public PaintKind Kind;
    public int CenterX;
    public int CenterY;
    /// <summary>Brush radius in view-grid cells (0 = a single cell).</summary>
    public int RadiusCells;
    public int MaterialId;
    /// <summary>Used by AddHeat (may be negative to cool).</summary>
    public double DeltaTemperatureK;
    /// <summary>
    /// v2. SetMaterial: 0 = leave each cell's component unchanged, &gt; 0 = write this component id.
    /// SetComponent: written as is (0 clears). Other kinds ignore it.
    /// </summary>
    public int ComponentId;
    /// <summary>Extension. SetMaterial: how the matter is placed (default Solid, the original behaviour).</summary>
    public PaintPlacement Placement;
    /// <summary>Extension. SetMaterial with Placement Dust: dust added per stroke, kg/m^3 (0 = the sim's default).</summary>
    public double DustKgM3;

    public static PaintOp Material(int x, int y, int radius, int materialId, int componentId = 0, PaintPlacement placement = PaintPlacement.Solid) =>
        new() { Kind = PaintKind.SetMaterial, CenterX = x, CenterY = y, RadiusCells = radius, MaterialId = materialId, ComponentId = componentId, Placement = placement };
    /// <summary>Spark: raise the disc to sparkK (0 = the sim's default spark temperature).</summary>
    public static PaintOp Spark(int x, int y, int radius, double sparkK = 0) =>
        new() { Kind = PaintKind.Spark, CenterX = x, CenterY = y, RadiusCells = radius, DeltaTemperatureK = sparkK };
    public static PaintOp Component(int x, int y, int radius, int componentId) =>
        new() { Kind = PaintKind.SetComponent, CenterX = x, CenterY = y, RadiusCells = radius, ComponentId = componentId };
    public static PaintOp Heat(int x, int y, int radius, double deltaK) =>
        new() { Kind = PaintKind.AddHeat, CenterX = x, CenterY = y, RadiusCells = radius, DeltaTemperatureK = deltaK };
    public static PaintOp Vacuum(int x, int y, int radius) =>
        new() { Kind = PaintKind.SetVacuum, CenterX = x, CenterY = y, RadiusCells = radius };
}

/// <summary>
/// Conservation audit totals. Blittable. Injected terms are cumulative
/// external inputs since the scene was loaded (event sources, brush edits,
/// projectiles entering the scene). The tools check:
/// mass drift   = MassKg - (initial mass + InjectedMassKg)  (should be ~0)
/// energy gain  = EnergyJ - (initial energy + InjectedEnergyJ) (must not be &gt; 0)
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct AuditTotals
{
    public double SimTimeS;
    /// <summary>Total mass in the scene (including any off-scene store the sim audits), kg.</summary>
    public double MassKg;
    /// <summary>Total energy (internal + kinetic + gas), J.</summary>
    public double EnergyJ;
    /// <summary>Cumulative mass added from outside (projectiles, brush), kg. May be negative (brush removal).</summary>
    public double InjectedMassKg;
    /// <summary>Cumulative energy added from outside (sources, projectile KE, brush), J. May be negative.</summary>
    public double InjectedEnergyJ;
    /// <summary>Cumulative energy the sim knowingly removed (radiation to space, accounted dissipation), J. Informational.</summary>
    public double EnergyLostJ;
}

public enum StepStatus : int
{
    Ok = 0,
    /// <summary>The sim refused or failed the step (see message).</summary>
    Failed = 1,
}

/// <summary>Result of ISimHarness.Step. Blittable.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct StepResult
{
    public StepStatus Status;
    /// <summary>Number of internal sub-steps actually taken (CFL, slow layer, ...).</summary>
    public int SubSteps;
    /// <summary>Sim time actually advanced, seconds.</summary>
    public double AdvancedS;
    /// <summary>Smallest internal dt used, seconds.</summary>
    public double MinDtS;
}

public enum EventState
{
    /// <summary>Launched, pre-roll / approach, nothing touched yet.</summary>
    Pending = 0,
    Running = 1,
    Settled = 2,
    MergedInto = 3,
    Aborted = 4,
}

/// <summary>Status of one launched event.</summary>
public readonly record struct EventStatus(int Id, string Kind, string Name, EventState State, double T0, double TEnd, int MergedIntoId, bool HasFirstFrame, bool HasLastFrame);

public enum EventFrameWhich
{
    First = 0,
    Last = 1,
}


// ---------------------------------------------------------------------------
// v2 additions: bodies, components and health, event statistics.
// All additive. A sim that does not implement them returns "unsupported"
// (empty / false) and never fabricates data.
// ---------------------------------------------------------------------------

/// <summary>What kind of moving body a <see cref="BodyState"/> describes.</summary>
public enum BodyKind : int
{
    /// <summary>The incoming object launched by an event.</summary>
    Projectile = 0,
    /// <summary>Broken-off structure.</summary>
    Fragment = 1,
    /// <summary>An authored loose object (crate, panel) that was freed or never bonded.</summary>
    Loose = 2,
    /// <summary>Small pieces the sim tracks as one body.</summary>
    Debris = 3,
}

/// <summary>One moving body, in world coordinates (metres, +y up). Blittable.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct BodyState
{
    /// <summary>Matches the BodyId overlay and <see cref="CellInfo.BodyId"/>.</summary>
    public int Id;
    public BodyKind Kind;
    /// <summary>Event that created or owns it, 0 = the slow layer.</summary>
    public int EventId;
    /// <summary>Dominant component id of its cells, 0 = none.</summary>
    public int ComponentId;
    /// <summary>Dominant material id.</summary>
    public int MaterialId;
    /// <summary>Centre of mass, world metres.</summary>
    public double XM, YM;
    /// <summary>CCW from +x, radians.</summary>
    public double AngleRad;
    /// <summary>Centre-of-mass velocity, m/s.</summary>
    public double VxMs, VyMs;
    /// <summary>Spin, rad/s, CCW positive.</summary>
    public double OmegaRadS;
    public double MassKg;
    /// <summary>About the centre of mass, per metre of depth (as the sim defines it).</summary>
    public double MomentOfInertiaKgM2;
    /// <summary>Grid cells that currently belong to it (view-grid equivalents). Must be &gt; 0 for a sim that draws its bodies.</summary>
    public int CellCount;

    public readonly double Speed => Math.Sqrt(VxMs * VxMs + VyMs * VyMs);
}

/// <summary>A component declared by the scene. The tag is opaque to the sim.</summary>
public readonly record struct ComponentInfo(int Id, string Tag, int InitialCells, double InitialMassKg, int InitialBonds);

/// <summary>
/// Damage report for one tagged component (a block or region of cells, not a cell).
/// Health 1 = untouched, 0 = gone. Not a functional verdict. The formula is the model's own.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct ComponentHealth
{
    public int ComponentId;
    /// <summary>0..1.</summary>
    public double Health;
    public int CellsRemaining;
    public double MassRemainingKg;
    public int BondsIntact;
    /// <summary>Peak over the sim so far (or since load), kelvin. NaN if unknown.</summary>
    public double PeakTemperatureK;
    /// <summary>Mass-weighted mean over remaining cells, kelvin. NaN if no cells remain.</summary>
    public double MeanTemperatureK;
    public double MaxTemperatureK;
    /// <summary>Fraction of remaining cells with a face on vacuum.</summary>
    public double VacuumExposedFraction;
    /// <summary>NaN if the component holds no gas or liquid.</summary>
    public double ContentsRetainedFraction;
}

/// <summary>Cost of one event, from the sim's own counters. Blittable.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct EventStats
{
    /// <summary>Launch to settled, wall milliseconds.</summary>
    public double WallMs;
    public int SubSteps;
    public double MinDtS;
    public int PeakLiveCells;
    /// <summary>Biggest event-frame window, in view-grid cells.</summary>
    public int LargestFrameCells;
}

/// <summary>Stable metric keys (ReadMetrics). A sim fills what it can; tests and the bench read them.</summary>
public static class MetricKeys
{
    public const string MomentumX = "momentum_x_kgms";
    public const string MomentumY = "momentum_y_kgms";
    public const string AngularMomentum = "angular_momentum_kgm2s";
    public const string InjectedMomentumX = "injected_momentum_x_kgms";
    public const string InjectedMomentumY = "injected_momentum_y_kgms";
    public const string BondsTotal = "bonds_total";
    public const string BondsBroken = "bonds_broken";
    public const string BodiesTotal = "bodies_total";
    public const string LiveCells = "live_cells";
    public const string PeakLiveCells = "peak_live_cells";
    public const string ChemEnergyReleasedJ = "chem_energy_released_j";
    public const string VaporMassKg = "vapor_store_mass_kg";
}

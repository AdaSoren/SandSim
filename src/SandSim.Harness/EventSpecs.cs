using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SandSim.Core.Harness;

// Event specs are plain data, saved and loaded as JSON (see SpecJson).
// They say WHAT comes in, not how a sim models it. Coordinates are world
// metres (+y up), angles in degrees CCW from +x, times in seconds.

/// <summary>Base class for every launchable event.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(ProjectileSpec), "projectile")]
[JsonDerivedType(typeof(LaserSpec), "laser")]
[JsonDerivedType(typeof(BlastSpec), "blast")]
public abstract class EventSpec
{
    /// <summary>Free label shown in tools and CSVs.</summary>
    public string Name { get; set; } = "";

    /// <summary>Scenario time (s) at which a scenario launches this spec. The viewer launches immediately and ignores it.</summary>
    public double AtTimeS { get; set; }

    [JsonIgnore]
    public abstract string Kind { get; }
}

public enum ProjectileShape
{
    Circle,
    Rectangle,
    /// <summary>A long thin rectangle along the direction of travel (Length x Diameter).</summary>
    Rod,
    /// <summary>Custom outline in local metres (Vertices), +x = direction of travel.</summary>
    Polygon,
}

/// <summary>Where a projectile starts.</summary>
public enum StartMode
{
    /// <summary>Use StartXM / StartYM directly.</summary>
    Position,
    /// <summary>Start StartDistanceM back from the target point along the direction of travel.</summary>
    DistanceBeforeTarget,
    /// <summary>Start Speed * TimeToTargetS back from the target point.</summary>
    TimeBeforeTarget,
}

/// <summary>An incoming body (bullet, shell, debris, asteroid).</summary>
public sealed class ProjectileSpec : EventSpec
{
    public override string Kind => "projectile";

    public ProjectileShape Shape { get; set; } = ProjectileShape.Circle;
    /// <summary>Circle radius, m.</summary>
    public double RadiusM { get; set; } = 0.05;
    /// <summary>Rectangle width (along travel) / rod length, m.</summary>
    public double LengthM { get; set; } = 0.2;
    /// <summary>Rectangle height (across travel) / rod diameter, m.</summary>
    public double WidthM { get; set; } = 0.1;
    /// <summary>Polygon outline in local metres; +x points along the direction of travel. Used when Shape = Polygon.</summary>
    public List<double[]> Vertices { get; set; } = new();

    /// <summary>Material by name (as listed by the sim). The sim maps it to its own table.</summary>
    public string Material { get; set; } = "steel";
    /// <summary>Optional density override, kg/m^3. Null = the sim's value for Material.</summary>
    public double? DensityKgM3 { get; set; }
    /// <summary>Optional mass override, kg. Null = derived (area x thickness x density).</summary>
    public double? MassKg { get; set; }
    /// <summary>Out-of-plane thickness used only to derive mass, m. Null = the sim's slab depth.</summary>
    public double? ThicknessM { get; set; }

    /// <summary>Speed along the direction of travel, m/s.</summary>
    public double SpeedMs { get; set; } = 300;
    /// <summary>Direction of travel, degrees CCW from +x.</summary>
    public double DirectionDeg { get; set; } = 0;
    /// <summary>Extra rotation of the shape relative to the direction of travel, degrees.</summary>
    public double OrientationDeg { get; set; }
    /// <summary>Spin, rad/s, CCW positive.</summary>
    public double SpinRadS { get; set; }

    public StartMode Start { get; set; } = StartMode.DistanceBeforeTarget;
    public double StartXM { get; set; }
    public double StartYM { get; set; }
    /// <summary>Aim point (expected contact), world metres.</summary>
    public double TargetXM { get; set; }
    public double TargetYM { get; set; }
    public double StartDistanceM { get; set; } = 1.0;
    public double TimeToTargetS { get; set; } = 0.01;
}

/// <summary>An incoming beam.</summary>
public sealed class LaserSpec : EventSpec
{
    public override string Kind => "laser";

    public double OriginXM { get; set; }
    public double OriginYM { get; set; }
    /// <summary>Beam direction, degrees CCW from +x.</summary>
    public double DirectionDeg { get; set; }
    /// <summary>Delivered power, W.</summary>
    public double PowerW { get; set; } = 1e5;
    /// <summary>Beam width (full), m.</summary>
    public double BeamWidthM { get; set; } = 0.05;
    /// <summary>True = on until the scenario ends (PulseDurationS ignored).</summary>
    public bool Continuous { get; set; }
    /// <summary>Pulse length, s.</summary>
    public double PulseDurationS { get; set; } = 0.1;
    /// <summary>Optional wavelength hint, nm.</summary>
    public double? WavelengthNm { get; set; }
    /// <summary>Optional absorptivity hint 0..1 for the first surface. Null = the sim decides.</summary>
    public double? AbsorptivityHint { get; set; }
    /// <summary>Maximum beam length for previews / ray marching, m. Null = to the scene edge.</summary>
    public double? RangeM { get; set; }
}

/// <summary>A blast: heat plus a pressure spike in a region.</summary>
public sealed class BlastSpec : EventSpec
{
    public override string Kind => "blast";

    public double CenterXM { get; set; }
    public double CenterYM { get; set; }
    /// <summary>Total energy released, J.</summary>
    public double EnergyJ { get; set; } = 1e6;
    /// <summary>Initial radius of the energy deposit, m.</summary>
    public double RadiusM { get; set; } = 0.25;
    /// <summary>Release duration, s (0 = instantaneous).</summary>
    public double DurationS { get; set; }
    /// <summary>How the charge couples to its surroundings. Default <see cref="BlastMode.Gas"/> (the original
    /// behaviour); left out of the JSON when it is the default, so older readers and files are unaffected.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public BlastMode Mode { get; set; } = BlastMode.Gas;
}

/// <summary>How a blast's energy reaches the scene.</summary>
public enum BlastMode
{
    /// <summary>Detonation products as hot gas (pressure wave through the gas solver); couples into a liquid it is in.</summary>
    Gas = 0,
    /// <summary>Contact charge (HESH / squash head): part of the energy enters the nearest solid surface as a stress
    /// wave that spalls the plate's far face inward; the rest is released as products gas as in <see cref="Gas"/>.</summary>
    Contact = 1,
}

/// <summary>JSON helpers shared by specs and scenarios.</summary>
public static class SpecJson
{
    public static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var o = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            IncludeFields = true, // blittable result structs (AuditTotals, StepResult) use fields
        };
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return o;
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T Deserialize<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException($"JSON did not contain a {typeof(T).Name}.");
}

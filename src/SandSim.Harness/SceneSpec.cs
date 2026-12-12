using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SandSim.Core.Harness;

// Official v2 scenes: metre-based, self-contained JSON (grid size, base cell size, gravity, components, ops).
// Format notes live in scenes/README.md. A model builds its own world from a SceneSpec (ISimHarness.TryLoadSceneSpec);
// SceneRaster is a ready-made helper that turns a spec into per-cell arrays at any base cell size.

public enum GravityKind { None, Uniform, Point }

public sealed class GravitySpec
{
    [JsonPropertyName("kind")] public GravityKind Kind { get; set; } = GravityKind.None;
    /// <summary>Uniform: acceleration, m/s^2 (world axes, +y up).</summary>
    [JsonPropertyName("ax")] public double Ax { get; set; }
    [JsonPropertyName("ay")] public double Ay { get; set; }
    /// <summary>Point: centre (world metres) and magnitude at the surface scale, m/s^2.</summary>
    [JsonPropertyName("xM")] public double XM { get; set; }
    [JsonPropertyName("yM")] public double YM { get; set; }
    [JsonPropertyName("g")] public double G { get; set; }
}

public sealed class SceneComponentSpec
{
    [JsonPropertyName("tag")] public string Tag { get; set; } = "";
}

/// <summary>How a solid op is bonded.</summary>
public enum BondKind : byte
{
    /// <summary>Not bonded (liquids, powders, anything that should not join its neighbours).</summary>
    None = 0,
    /// <summary>Ordinary structure: bonded to neighbouring structure.</summary>
    Structure = 1,
    /// <summary>A thin link meant to break (cargo straps).</summary>
    Strap = 2,
    /// <summary>Bonded within itself, not to neighbouring components (a loose crate).</summary>
    Free = 3,
}

public sealed class SceneOpSpec
{
    /// <summary>rect | shell | disc | gas</summary>
    [JsonPropertyName("op")] public string Op { get; set; } = "rect";
    [JsonPropertyName("label")] public string? Label { get; set; }
    /// <summary>Component tag (must be declared in the scene's components).</summary>
    [JsonPropertyName("component")] public string? Component { get; set; }
    [JsonPropertyName("material")] public string? Material { get; set; }
    /// <summary>gas op: species (a required material name, usually air).</summary>
    [JsonPropertyName("species")] public string? Species { get; set; }
    /// <summary>Lower-left corner (rect, shell, gas) or centre (disc), world metres.</summary>
    [JsonPropertyName("xM")] public double XM { get; set; }
    [JsonPropertyName("yM")] public double YM { get; set; }
    [JsonPropertyName("wM")] public double WM { get; set; }
    [JsonPropertyName("hM")] public double HM { get; set; }
    [JsonPropertyName("thicknessM")] public double ThicknessM { get; set; } = 0.02;
    [JsonPropertyName("radiusM")] public double RadiusM { get; set; } = 0.05;
    [JsonPropertyName("temperatureK")] public double? TemperatureK { get; set; }
    [JsonPropertyName("pressurePa")] public double? PressurePa { get; set; }
    /// <summary>structure | strap | free | none. Default structure.</summary>
    [JsonPropertyName("bond")] public string? Bond { get; set; }

    public BondKind BondKind => (Bond ?? "structure").ToLowerInvariant() switch
    {
        "none" => BondKind.None,
        "strap" => BondKind.Strap,
        "free" => BondKind.Free,
        _ => BondKind.Structure,
    };
}

/// <summary>An official metre-based scene.</summary>
public sealed class SceneSpec
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("widthM")] public double WidthM { get; set; }
    [JsonPropertyName("heightM")] public double HeightM { get; set; }
    /// <summary>Base (coarse) cell size at rest, metres. Events refine below it.</summary>
    [JsonPropertyName("cellSizeM")] public double CellSizeM { get; set; } = 0.02;
    [JsonPropertyName("originXM")] public double OriginXM { get; set; }
    [JsonPropertyName("originYM")] public double OriginYM { get; set; }
    [JsonPropertyName("gravity")] public GravitySpec Gravity { get; set; } = new();
    [JsonPropertyName("exterior")] public string Exterior { get; set; } = "vacuum";
    /// <summary>
    /// Optional. What lies beyond the grid edges for gas. Absent (null) or "exterior": the exterior material (vacuum in
    /// practice), as before. "ambient": ambient air held at each edge cell's state at load (its pressure, temperature
    /// and species: a hydrostatic atmosphere stays hydrostatic), so air at rest neither leaks out nor sleeps less,
    /// while waves, gas and matter still cross the edge. Edge cells holding no gas at load (vacuum) stay open to
    /// vacuum; edge cells holding matter at load (ground cut by the edge) are closed to gas beyond them (the ground
    /// continues). Matter leaving the grid leaves the scene either way. Models without support load the scene with
    /// the exterior (vacuum) edges (ISimHarness.SupportsAmbientBoundary).
    /// </summary>
    [JsonPropertyName("boundary")] public string? Boundary { get; set; }
    /// <summary>True when <see cref="Boundary"/> is "ambient".</summary>
    [JsonIgnore] public bool AmbientBoundary => string.Equals(Boundary, "ambient", StringComparison.OrdinalIgnoreCase);
    [JsonPropertyName("defaultTemperatureK")] public double DefaultTemperatureK { get; set; } = 293;
    [JsonPropertyName("components")] public List<SceneComponentSpec> Components { get; set; } = new();
    [JsonPropertyName("ops")] public List<SceneOpSpec> Ops { get; set; } = new();

    public int WidthCells => (int)Math.Round(WidthM / CellSizeM);
    public int HeightCells => (int)Math.Round(HeightM / CellSizeM);

    /// <summary>Harness view-grid geometry at the scene's base cell size.</summary>
    public GridInfo Grid => new(WidthCells, HeightCells, CellSizeM, OriginXM, OriginYM);

    /// <summary>Component id (1-based, in declaration order) for a tag, or 0.</summary>
    public int ComponentId(string? tag)
    {
        if (string.IsNullOrEmpty(tag)) return 0;
        for (int i = 0; i < Components.Count; i++)
            if (string.Equals(Components[i].Tag, tag, StringComparison.Ordinal)) return i + 1;
        return 0;
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static SceneSpec Parse(string json) =>
        JsonSerializer.Deserialize<SceneSpec>(json, Json) ?? throw new JsonException("Not a scene.");

    public static SceneSpec Load(string path) => Parse(File.ReadAllText(path));

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    private static readonly HashSet<string> OpNames = new(StringComparer.OrdinalIgnoreCase) { "rect", "shell", "disc", "gas" };
    private static readonly HashSet<string> BoundaryNames = new(StringComparer.OrdinalIgnoreCase) { "exterior", "ambient" };

    /// <summary>Problems with the file (empty list = fine). Checks names against the fixed material list.</summary>
    public List<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Id)) errors.Add("missing id");
        if (!(WidthM > 0) || !(HeightM > 0)) errors.Add("widthM and heightM must be > 0");
        if (!(CellSizeM > 0)) errors.Add("cellSizeM must be > 0");
        else
        {
            if (Math.Abs(WidthM / CellSizeM - Math.Round(WidthM / CellSizeM)) > 1e-6) errors.Add("widthM is not a whole number of cells");
            if (Math.Abs(HeightM / CellSizeM - Math.Round(HeightM / CellSizeM)) > 1e-6) errors.Add("heightM is not a whole number of cells");
        }
        if (V2Materials.Canonical(Exterior) == null) errors.Add($"exterior '{Exterior}' is not a required material name");
        if (Boundary != null && !BoundaryNames.Contains(Boundary)) errors.Add($"boundary '{Boundary}' is not one of: exterior, ambient");
        var tags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in Components)
        {
            if (string.IsNullOrWhiteSpace(c.Tag)) errors.Add("component with empty tag");
            else if (!tags.Add(c.Tag)) errors.Add($"duplicate component tag '{c.Tag}'");
        }
        for (int i = 0; i < Ops.Count; i++)
        {
            var op = Ops[i];
            string what = $"op {i} ({op.Label ?? op.Op})";
            if (!OpNames.Contains(op.Op)) errors.Add($"{what}: unknown op '{op.Op}'");
            bool gas = string.Equals(op.Op, "gas", StringComparison.OrdinalIgnoreCase);
            string? name = gas ? op.Species : op.Material;
            if (string.IsNullOrEmpty(name)) errors.Add($"{what}: missing {(gas ? "species" : "material")}");
            else if (V2Materials.Canonical(name) == null) errors.Add($"{what}: '{name}' is not a required material name");
            if (op.Component != null && !tags.Contains(op.Component)) errors.Add($"{what}: component '{op.Component}' is not declared");
            bool disc = string.Equals(op.Op, "disc", StringComparison.OrdinalIgnoreCase);
            if (!disc && (!(op.WM > 0) || !(op.HM > 0))) errors.Add($"{what}: wM and hM must be > 0");
            if (disc && !(op.RadiusM > 0)) errors.Add($"{what}: radiusM must be > 0");
            if (!disc)
            {
                if (op.XM < OriginXM - 1e-9 || op.YM < OriginYM - 1e-9 ||
                    op.XM + op.WM > OriginXM + WidthM + 1e-9 || op.YM + op.HM > OriginYM + HeightM + 1e-9)
                    errors.Add($"{what}: outside the grid");
            }
            if (gas && !(op.PressurePa > 0)) errors.Add($"{what}: gas needs pressurePa > 0");
        }
        return errors;
    }
}

/// <summary>
/// A scene rasterised to per-cell arrays at a chosen cell size (default the scene's base). Row-major, top-left
/// origin, matching the harness view grid. Later ops overwrite earlier ones. A rect or shell thinner than one cell
/// still gets one cell. Gas ops fill only cells that are empty at that point. Models may use this as is.
/// </summary>
public sealed class SceneRaster
{
    public int Width { get; private set; }
    public int Height { get; private set; }
    public double CellSizeM { get; private set; }
    public GridInfo Grid { get; private set; }
    /// <summary>Palette: index 0 is the exterior (vacuum); names are canonical.</summary>
    public List<string> Palette { get; } = new();
    /// <summary>Palette index per cell.</summary>
    public int[] Material { get; private set; } = Array.Empty<int>();
    /// <summary>Component id per cell (0 = none). Only solid / liquid cells carry one.</summary>
    public int[] Component { get; private set; } = Array.Empty<int>();
    public float[] TemperatureK { get; private set; } = Array.Empty<float>();
    public BondKind[] Bond { get; private set; } = Array.Empty<BondKind>();
    /// <summary>Gas species palette index per cell, -1 = no gas.</summary>
    public int[] GasSpecies { get; private set; } = Array.Empty<int>();
    public float[] GasPressurePa { get; private set; } = Array.Empty<float>();
    public float[] GasTemperatureK { get; private set; } = Array.Empty<float>();
    /// <summary>Component tag a gas cell belongs to (for contents-retained figures), 0 = none.</summary>
    public int[] GasComponent { get; private set; } = Array.Empty<int>();
    public List<ComponentInfo> ComponentInfos { get; } = new();

    public int Index(int x, int y) => y * Width + x;

    private int PaletteIndex(string canonical)
    {
        int i = Palette.IndexOf(canonical);
        if (i >= 0) return i;
        Palette.Add(canonical);
        return Palette.Count - 1;
    }

    /// <summary>Rasterise. <paramref name="cellSizeM"/> null = the spec's base cell size; larger sizes coarsen (used to paint onto older sims).</summary>
    public static SceneRaster Rasterize(SceneSpec spec, double? cellSizeM = null)
    {
        double c = cellSizeM ?? spec.CellSizeM;
        var r = new SceneRaster { CellSizeM = c };
        r.Width = Math.Max(1, (int)Math.Round(spec.WidthM / c));
        r.Height = Math.Max(1, (int)Math.Round(spec.HeightM / c));
        r.Grid = new GridInfo(r.Width, r.Height, c, spec.OriginXM, spec.OriginYM);
        int n = r.Width * r.Height;
        r.Palette.Add(V2Materials.Canonical(spec.Exterior) ?? "vacuum");
        r.Material = new int[n];
        r.Component = new int[n];
        r.TemperatureK = new float[n];
        r.Bond = new BondKind[n];
        r.GasSpecies = new int[n];
        r.GasPressurePa = new float[n];
        r.GasTemperatureK = new float[n];
        r.GasComponent = new int[n];
        Array.Fill(r.TemperatureK, (float)spec.DefaultTemperatureK);
        Array.Fill(r.GasSpecies, -1);

        foreach (var op in spec.Ops)
        {
            string kind = op.Op.ToLowerInvariant();
            bool gas = kind == "gas";
            string? name = V2Materials.Canonical((gas ? op.Species : op.Material) ?? "");
            if (name == null) continue; // Validate() reports it
            int pal = r.PaletteIndex(name);
            int comp = spec.ComponentId(op.Component);
            float temp = (float)(op.TemperatureK ?? spec.DefaultTemperatureK);
            bool isVacuum = name == "vacuum";

            int x0, x1, y0, y1; // cell ranges, half-open, top-left origin
            double cx = 0, cy = 0, rad = 0;
            if (kind == "disc")
            {
                cx = (op.XM - spec.OriginXM) / c;
                cy = r.Height - (op.YM - spec.OriginYM) / c;
                rad = Math.Max(0.5, op.RadiusM / c);
                x0 = (int)Math.Floor(cx - rad); x1 = (int)Math.Ceiling(cx + rad) + 1;
                y0 = (int)Math.Floor(cy - rad); y1 = (int)Math.Ceiling(cy + rad) + 1;
            }
            else
            {
                x0 = (int)Math.Round((op.XM - spec.OriginXM) / c);
                x1 = (int)Math.Round((op.XM + op.WM - spec.OriginXM) / c);
                y0 = r.Height - (int)Math.Round((op.YM + op.HM - spec.OriginYM) / c);
                y1 = r.Height - (int)Math.Round((op.YM - spec.OriginYM) / c);
                if (x1 <= x0) x1 = x0 + 1;
                if (y1 <= y0) y0 = y1 - 1;
            }
            int t = Math.Max(1, (int)Math.Round(op.ThicknessM / c));
            int sx0 = x0, sx1 = x1, sy0 = y0, sy1 = y1;
            x0 = Math.Clamp(x0, 0, r.Width); x1 = Math.Clamp(x1, 0, r.Width);
            y0 = Math.Clamp(y0, 0, r.Height); y1 = Math.Clamp(y1, 0, r.Height);
            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    bool inside = kind switch
                    {
                        "shell" => x < sx0 + t || x >= sx1 - t || y < sy0 + t || y >= sy1 - t,
                        "disc" => (x + 0.5 - cx) * (x + 0.5 - cx) + (y + 0.5 - cy) * (y + 0.5 - cy) <= rad * rad,
                        _ => true,
                    };
                    if (!inside) continue;
                    int i = y * r.Width + x;
                    if (gas)
                    {
                        if (r.Material[i] != 0) continue;
                        r.GasSpecies[i] = pal;
                        r.GasPressurePa[i] = (float)(op.PressurePa ?? 0);
                        r.GasTemperatureK[i] = temp;
                        r.GasComponent[i] = comp;
                    }
                    else
                    {
                        r.Material[i] = isVacuum ? 0 : pal;
                        r.Component[i] = isVacuum ? 0 : comp;
                        r.TemperatureK[i] = temp;
                        r.Bond[i] = isVacuum ? BondKind.None : op.BondKind;
                        r.GasSpecies[i] = -1;
                        r.GasPressurePa[i] = 0;
                        r.GasComponent[i] = 0;
                    }
                }
            }
        }

        var counts = new int[spec.Components.Count + 1];
        for (int i = 0; i < n; i++)
            if (r.Material[i] != 0 && r.Component[i] > 0) counts[r.Component[i]]++;
        for (int k = 0; k < spec.Components.Count; k++)
            r.ComponentInfos.Add(new ComponentInfo(k + 1, spec.Components[k].Tag, counts[k + 1], 0, 0));
        return r;
    }

    public int SolidCells { get { int s = 0; foreach (int m in Material) if (m != 0) s++; return s; } }
}

/// <summary>Finds official scene files on disk.</summary>
public static class SceneFiles
{
    /// <summary>Directories that look like a scenes folder, walking up from the working directory and the app folder.</summary>
    public static IEnumerable<string> DefaultDirs()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            string? d = start;
            for (int up = 0; d != null && up < 10; up++, d = Path.GetDirectoryName(d))
            {
                string s = Path.Combine(d, "scenes");
                if (Directory.Exists(s) && seen.Add(Path.GetFullPath(s)) && Directory.GetFiles(s, "*.json").Any(IsSceneFile))
                    yield return Path.GetFullPath(s);
            }
        }
    }

    public static bool IsSceneFile(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("widthM", out _) && doc.RootElement.TryGetProperty("ops", out _);
        }
        catch { return false; }
    }

    public static List<SceneSpec> LoadFolder(string dir)
    {
        var list = new List<SceneSpec>();
        if (!Directory.Exists(dir)) return list;
        foreach (string f in Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal))
            if (IsSceneFile(f)) list.Add(SceneSpec.Load(f));
        return list;
    }

    /// <summary>A path to a scene file, or an id found in <paramref name="dirs"/> (default dirs if null). Null if neither.</summary>
    public static SceneSpec? Find(string idOrPath, IEnumerable<string>? dirs = null)
    {
        if (File.Exists(idOrPath) && IsSceneFile(idOrPath)) return SceneSpec.Load(idOrPath);
        foreach (string d in dirs ?? DefaultDirs())
        {
            string p = Path.Combine(d, idOrPath + ".json");
            if (File.Exists(p) && IsSceneFile(p)) return SceneSpec.Load(p);
        }
        return null;
    }

    /// <summary>
    /// Load a scene into a sim: an official scene by id or path through TryLoadSceneSpec, otherwise the sim's own
    /// scene id through LoadScene. Throws if the sim cannot load an official scene it was asked for.
    /// </summary>
    public static void Load(ISimHarness sim, string idOrPath, IEnumerable<string>? dirs = null)
    {
        var spec = Find(idOrPath, dirs);
        if (spec == null) { sim.LoadScene(idOrPath); return; }
        if (!sim.SupportsSceneSpec)
            throw new InvalidOperationException($"Scene '{idOrPath}' is an official metre-based scene, but '{sim.Name}' does not implement TryLoadSceneSpec.");
        spec = V2Materials.WithFallbacks(spec, sim.Materials);
        if (!sim.TryLoadSceneSpec(spec, out string? err))
            throw new InvalidOperationException($"'{sim.Name}' could not load official scene '{spec.Id}': {err}");
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace SandSim.Core.Materials;

/// <summary>
/// One material, read from materials.json. Plain numbers; the solver never looks at the name.
/// Internal energy is per kg, referenced to 0 J at 0 K in the solid state, with constant heat capacities per phase
/// and latent plateaus at the melting and boiling points (see NOTES.md, Materials).
/// </summary>
public sealed class MaterialDef
{
    public int Id;
    public string Name = "";
    public string[] Aliases = Array.Empty<string>();
    public uint ColorRgba;
    public bool IsVacuum;
    /// <summary>Gas mixture by mass fraction (material ids), e.g. air. Null for pure materials.</summary>
    public (int Species, float Fraction)[]? GasMixture;

    public float Density = 1000, LiquidDensity = 1000;
    public float CpSolid = 1000, CpLiquid = 1000, CvGas = 700, MolarMass = 0.03f;
    public float MeltK = 1000, LatentFusion, BoilK = 2000, LatentVapour;
    public float Conductivity = 1, LiquidConductivity = 1, Emissivity = 0.5f;
    public float SoundSpeed = 3000, LiquidSoundSpeed = 1000;
    public float YieldPa = 1e7f, TensilePa = 1e7f, CompressivePa = 1e7f, FailureStrain = 0.01f, WeibullModulus = 20;
    public float Restitution = 0.3f, Friction = 0.5f, SoftenStartK = 500, LaserAbsorptivity = 0.5f;
    public float GranularPacking = 0.6f, AngleOfReposeDeg = 35;
    public float? PaintTemperatureK;
    public bool Oxidiser, Fuel;
    /// <summary>Dust / smoke: a particulate species of the gas field (fine solid grains carried by the gas). It has mass,
    /// momentum and heat capacity (CvGas = the source's solid cp, energy referenced like the solid: e = cp T) but no
    /// gas pressure (GasR = 0). Particulate materials are generated at load, one per source material that is solid at
    /// room temperature ("rock_dust", ...); they are never cell materials (settled dust becomes the source material).</summary>
    public bool Particulate;
    /// <summary>For a particulate material: the material it is dust of. Otherwise 0.</summary>
    public int DustSource;
    /// <summary>For a source material: the id of its dust material, -1 if it has none.</summary>
    public int DustId = -1;
    /// <summary>Settling speed of the dust in still air under 1 g (m/s); 0: from SimConfig.DustSettleSpeedMs scaled by
    /// density. From the source's "dustSettleSpeedMs".</summary>
    public float SettleSpeedMs;
    /// <summary>Charring fuel (wood): when the cell reaches BoilK (its pyrolysis temperature) and has taken up the
    /// pyrolysis heat, this fraction of its mass stays as a cell of CharMaterialName (char) and the rest leaves as this
    /// material's vapour (the combustible "wood gas"). 0: an ordinary material. See Simulation.Pyrolyse.</summary>
    public float CharFraction;
    public string? CharMaterialName;

    // Derived energies (J/kg).
    public float EMeltStart => CpSolid * MeltK;
    public float EMeltEnd => EMeltStart + LatentFusion;
    public float EBoilStart => EMeltEnd + CpLiquid * (BoilK - MeltK);
    public float EBoilEnd => EBoilStart + LatentVapour;
    /// <summary>Gas internal energy is GasH0 + CvGas * T (J/kg).</summary>
    public float GasH0 => Particulate ? 0 : EBoilEnd - CvGas * BoilK;
    /// <summary>Specific gas constant (J/kg K); 0 for particulate dust (no pressure).</summary>
    public float GasR => Particulate ? 0 : 8.314462618f / MolarMass;
    public float Gamma => (CvGas + GasR) / CvGas;

    /// <summary>Temperature of condensed matter (or vapour beyond EBoilEnd) with specific internal energy e.</summary>
    public float TemperatureFromE(float e)
    {
        if (e < EMeltStart) return Math.Max(0, e / CpSolid);
        if (e < EMeltEnd) return MeltK;
        if (e < EBoilStart) return MeltK + (e - EMeltEnd) / CpLiquid;
        if (e < EBoilEnd) return BoilK;
        return BoilK + (e - EBoilEnd) / CvGas;
    }

    /// <summary>Specific internal energy of condensed matter at temperature T (solid below MeltK, liquid above; no vapour).</summary>
    public float CondensedEFromT(float t)
    {
        if (t <= MeltK) return CpSolid * Math.Max(0, t);
        if (t <= BoilK) return EMeltEnd + CpLiquid * (t - MeltK);
        return EBoilStart; // capped at the start of boiling
    }

    /// <summary>Gas specific internal energy at temperature T.</summary>
    public float GasEFromT(float t) => GasH0 + CvGas * t;

    // Float trial: double entry points for callers outside the solver (tests, tools).
    public float TemperatureFromE(double e) => TemperatureFromE((float)e);
    public float CondensedEFromT(double t) => CondensedEFromT((float)t);
    public float GasEFromT(double t) => GasEFromT((float)t);

    /// <summary>0 = solid, 1 = fully molten (by energy).</summary>
    public float LiquidFraction(float e)
    {
        if (e <= EMeltStart) return 0;
        if (e >= EMeltEnd) return 1;
        return LatentFusion > 0 ? (e - EMeltStart) / LatentFusion : 1;
    }

    /// <summary>Strength multiplier from temperature: 1 below SoftenStartK, falling linearly to 0 at the melting point.</summary>
    public float StrengthScale(float t)
    {
        if (t <= SoftenStartK) return 1;
        if (t >= MeltK) return 0;
        return 1 - (t - SoftenStartK) / Math.Max(1e-9f, MeltK - SoftenStartK);
    }

    public float Impedance => Density * SoundSpeed;

    /// <summary>Temperature used when this material is painted or placed without an explicit temperature.</summary>
    public float DefaultPlacementK(float ambientK)
    {
        if (PaintTemperatureK is float p) return p;
        return ambientK;
    }

    /// <summary>The particulate (dust) material made from this one: same numbers, gas heat capacity = solid cp, no gas
    /// pressure, same colour.</summary>
    internal MaterialDef CloneAsDust(int id)
    {
        var d = (MaterialDef)MemberwiseClone();
        d.Id = id; d.Name = Name + "_dust"; d.Aliases = Array.Empty<string>();
        d.Particulate = true; d.DustSource = Id; d.DustId = -1;
        d.CvGas = CpSolid; d.Oxidiser = false; d.PaintTemperatureK = null;
        return d;
    }

    /// <summary>True if at temperature T this pure material is a gas.</summary>
    public bool IsGasAt(float t) => GasMixture != null || t >= BoilK;
}

/// <summary>Material table loaded from JSON. Id 0 is vacuum.</summary>
public sealed class MaterialTable
{
    /// <summary>Materials melting above this (K) get a dust material ("name_dust").</summary>
    public const float DustMinMeltK = 300;
    private readonly List<MaterialDef> _list = new();
    private readonly Dictionary<string, int> _byName = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<MaterialDef> All => _list;
    public int Count => _list.Count;
    public MaterialDef this[int id] => _list[id];
    public string SourcePath { get; private set; } = "";

    public int IdOf(string name) => _byName.TryGetValue(name, out int id) ? id : -1;

    public static MaterialTable Load(string path)
    {
        var t = Parse(File.ReadAllText(path));
        t.SourcePath = path;
        return t;
    }

    public static MaterialTable Parse(string json)
    {
        var t = new MaterialTable();
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var mats = doc.RootElement.GetProperty("materials");
        var pendingMix = new List<(MaterialDef Def, JsonElement Mix)>();
        List<(MaterialDef, string)>? dustAliases = null;
        HashSet<MaterialDef>? noDust = null;
        // Vacuum first, whatever its position in the file.
        var vac = new MaterialDef { Id = 0, Name = "vacuum", IsVacuum = true };
        t._list.Add(vac);
        t._byName["vacuum"] = 0;
        foreach (var m in mats.EnumerateArray())
        {
            string name = m.GetProperty("name").GetString() ?? throw new JsonException("material without name");
            if (Bool(m, "isVacuum") || string.Equals(name, "vacuum", StringComparison.OrdinalIgnoreCase))
            {
                vac.ColorRgba = Color(m);
                continue;
            }
            if (t._byName.ContainsKey(name)) throw new JsonException($"duplicate material '{name}'");
            var d = new MaterialDef { Id = t._list.Count, Name = name, ColorRgba = Color(m) };
            d.Density = Num(m, "density", d.Density);
            d.LiquidDensity = Num(m, "liquidDensity", d.Density);
            d.CpSolid = Num(m, "cpSolid", d.CpSolid);
            d.CpLiquid = Num(m, "cpLiquid", d.CpSolid);
            d.CvGas = Num(m, "cvGas", d.CvGas);
            d.MolarMass = Num(m, "molarMass", d.MolarMass);
            d.MeltK = Num(m, "meltK", d.MeltK);
            d.LatentFusion = Num(m, "latentFusion", 0);
            d.BoilK = Math.Max(d.MeltK, Num(m, "boilK", d.BoilK));
            d.LatentVapour = Num(m, "latentVapour", 0);
            d.Conductivity = Num(m, "conductivity", d.Conductivity);
            d.LiquidConductivity = Num(m, "liquidConductivity", d.Conductivity);
            d.Emissivity = Num(m, "emissivity", d.Emissivity);
            d.SoundSpeed = Num(m, "soundSpeed", d.SoundSpeed);
            d.LiquidSoundSpeed = Num(m, "liquidSoundSpeed", d.SoundSpeed * 0.5f);
            d.YieldPa = Num(m, "yieldPa", d.YieldPa);
            d.TensilePa = Num(m, "tensilePa", d.YieldPa);
            d.CompressivePa = Num(m, "compressivePa", d.YieldPa);
            d.FailureStrain = Num(m, "failureStrain", d.FailureStrain);
            d.WeibullModulus = Num(m, "weibullModulus", d.WeibullModulus);
            d.Restitution = Num(m, "restitution", d.Restitution);
            d.Friction = Num(m, "friction", d.Friction);
            d.SoftenStartK = Num(m, "softenStartK", 0.5f * d.MeltK);
            d.LaserAbsorptivity = Num(m, "laserAbsorptivity", d.LaserAbsorptivity);
            d.GranularPacking = Num(m, "granularPacking", d.GranularPacking);
            d.AngleOfReposeDeg = Num(m, "angleOfReposeDeg", d.AngleOfReposeDeg);
            d.Oxidiser = Bool(m, "oxidiser");
            d.Fuel = Bool(m, "fuel");
            if (m.TryGetProperty("paintTemperatureK", out var pt) && pt.ValueKind == JsonValueKind.Number) d.PaintTemperatureK = (float)pt.GetDouble();
            if (m.TryGetProperty("aliases", out var al) && al.ValueKind == JsonValueKind.Array)
            {
                var a = new List<string>();
                foreach (var x in al.EnumerateArray()) if (x.GetString() is string s) a.Add(s);
                d.Aliases = a.ToArray();
            }
            d.SettleSpeedMs = Num(m, "dustSettleSpeedMs", 0);
            d.CharFraction = Num(m, "charFraction", 0);
            if (m.TryGetProperty("charMaterial", out var cm) && cm.GetString() is string cms) d.CharMaterialName = cms;
            if (m.TryGetProperty("dustAliases", out var da) && da.ValueKind == JsonValueKind.Array)
                foreach (var x in da.EnumerateArray()) if (x.GetString() is string s) (dustAliases ??= new()).Add((d, s));
            if (m.TryGetProperty("dust", out var dz) && dz.ValueKind == JsonValueKind.False) (noDust ??= new()).Add(d);
            if (m.TryGetProperty("gasMixture", out var mix) && mix.ValueKind == JsonValueKind.Object) pendingMix.Add((d, mix));
            t._list.Add(d);
            t._byName[name] = d.Id;
            foreach (string a in d.Aliases) t._byName.TryAdd(a, d.Id);
        }
        foreach (var (d, mix) in pendingMix)
        {
            var parts = new List<(int, float)>();
            float sum = 0;
            foreach (var p in mix.EnumerateObject())
            {
                int sid = t.IdOf(p.Name);
                if (sid <= 0) throw new JsonException($"gas mixture of '{d.Name}' names unknown material '{p.Name}'");
                float f = (float)p.Value.GetDouble();
                parts.Add((sid, f));
                sum += f;
            }
            for (int i = 0; i < parts.Count; i++) parts[i] = (parts[i].Item1, parts[i].Item2 / sum);
            d.GasMixture = parts.ToArray();
            // A mixture's own numbers (used only for overlays) are the mass-weighted average.
            float cv = 0, invM = 0;
            foreach (var (sid, f) in d.GasMixture) { cv += f * t[sid].CvGas; invM += f / t[sid].MolarMass; }
            d.CvGas = cv; d.MolarMass = 1 / invM; d.MeltK = 0; d.BoilK = 0; d.Density = 1.2f;
        }
        // Dust: one particulate material per pure material that is solid at room temperature (melts above
        // DustMinMeltK), appended after the file's materials so their ids do not move. "dust": false opts out.
        int nFile = t._list.Count;
        for (int id = 1; id < nFile; id++)
        {
            var src = t._list[id];
            if (src.GasMixture != null || src.MeltK < DustMinMeltK || (noDust != null && noDust.Contains(src))) continue;
            var d = src.CloneAsDust(t._list.Count);
            t._list.Add(d);
            if (!t._byName.TryAdd(d.Name, d.Id)) throw new JsonException($"dust material name '{d.Name}' is taken");
            src.DustId = d.Id;
        }
        if (dustAliases != null)
            foreach (var (src, a) in dustAliases)
                if (src.DustId > 0 && !t._byName.TryAdd(a, src.DustId)) throw new JsonException($"dust alias '{a}' is taken");
        return t;
    }

    private static float Num(JsonElement m, string key, float def) =>
        m.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? (float)v.GetDouble() : def;

    private static bool Bool(JsonElement m, string key) =>
        m.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;

    private static uint Color(JsonElement m)
    {
        string hex = m.TryGetProperty("color", out var c) ? (c.GetString() ?? "#ff00ff") : "#ff00ff";
        uint rgb = uint.Parse(hex.TrimStart('#'), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (rgb << 8) | 0xFF;
    }
}

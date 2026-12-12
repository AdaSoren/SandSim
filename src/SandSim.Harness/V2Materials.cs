using System;
using System.Collections.Generic;
using System.Linq;

namespace SandSim.Core.Harness;

/// <summary>
/// The fixed material names every v2 model must define (brief section 2.2). Official scenes use exactly
/// these names. A model chooses every property and its own schema, but not the names.
/// Phases and states belong to one name: ice and steam are water; a sand pile or rubble cloud is rock.
/// </summary>
public static class V2Materials
{
    public static readonly IReadOnlyList<string> Required = new[]
    {
        "vacuum", "steel", "aluminium", "titanium", "copper", "plastic", "ceramic", "water", "lox", "lh2", "air", "rock",
    };

    /// <summary>Accepted spellings, mapped to the canonical name.</summary>
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["aluminum"] = "aluminium",
        ["liquid_oxygen"] = "lox",
        ["liquid_hydrogen"] = "lh2",
    };

    private static readonly HashSet<string> RequiredSet = new(Required, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Extension: optional names a scene may use, each with the required material that stands in for it in a model
    /// that does not define it (see <see cref="WithFallbacks"/>). "glass": window glass (soda-lime), ceramic before;
    /// "rp1" (kerosene, liquid), "wood", "nitrogen" (a gas without oxygen), "carbon" (char, soot).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> Optional = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["glass"] = "ceramic",
        ["rp1"] = "water",
        ["wood"] = "plastic",
        ["nitrogen"] = "air",
        ["carbon"] = "rock",
    };

    /// <summary>Canonical name for a name or alias (required or optional), or null if it is neither.</summary>
    public static string? Canonical(string name)
    {
        if (RequiredSet.Contains(name)) return Required.First(r => string.Equals(r, name, StringComparison.OrdinalIgnoreCase));
        if (Optional.ContainsKey(name)) return Optional.Keys.First(r => string.Equals(r, name, StringComparison.OrdinalIgnoreCase));
        return Aliases.TryGetValue(name, out var c) ? c : null;
    }

    /// <summary>
    /// The scene as a model with these materials can load it: every optional material the model does not define is
    /// replaced by its stand-in (glass -> ceramic). Returns the same spec when nothing changes; otherwise a copy, and
    /// the replacements are added to <paramref name="notes"/>.
    /// </summary>
    public static SceneSpec WithFallbacks(SceneSpec spec, IEnumerable<MaterialInfo> simMaterials, List<string>? notes = null)
    {
        var have = new HashSet<string>(simMaterials.Select(m => m.Name), StringComparer.OrdinalIgnoreCase);
        bool Missing(string? n) => n != null && Optional.ContainsKey(n) && !have.Contains(n);
        if (!spec.Ops.Any(o => Missing(o.Material) || Missing(o.Species))) return spec;
        var copy = SceneSpec.Parse(spec.ToJson());
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var op in copy.Ops)
        {
            if (Missing(op.Material)) { done.Add(op.Material!); op.Material = Optional[op.Material!]; }
            if (Missing(op.Species)) { done.Add(op.Species!); op.Species = Optional[op.Species!]; }
        }
        foreach (var n in done) notes?.Add($"{n} -> {Optional[n]} (the model has no {n})");
        return copy;
    }

    public static bool IsRequiredName(string name) => Canonical(name) != null;

    /// <summary>Names the given sim materials do not cover (aliases count).</summary>
    public static List<string> Missing(IEnumerable<string> simMaterialNames)
    {
        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in simMaterialNames)
        {
            have.Add(n);
            if (Canonical(n) is { } c) have.Add(c);
        }
        return Required.Where(r => !have.Contains(r)).ToList();
    }
}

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

    /// <summary>Canonical name for a name or alias, or null if it is neither.</summary>
    public static string? Canonical(string name)
    {
        if (RequiredSet.Contains(name)) return Required.First(r => string.Equals(r, name, StringComparison.OrdinalIgnoreCase));
        return Aliases.TryGetValue(name, out var c) ? c : null;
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

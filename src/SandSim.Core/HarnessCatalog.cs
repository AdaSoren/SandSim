using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness.Stub;

namespace SandSim.Core.Harness;

/// <summary>
/// Registry of sims the tools can drive. A model adds one line for its own
/// adapter and sets <see cref="DefaultName"/> to it; keep the stub entry.
/// </summary>
public static class HarnessCatalog
{
    public static readonly IReadOnlyList<(string Name, Func<ISimHarness> Create)> Entries = new (string, Func<ISimHarness>)[]
    {
        ("stub", () => new StubHarness()),
        ("sandsim-v2", () => new SandSimHarness()),
    };

    /// <summary>Harness the app and runner use when none is named.</summary>
    public static string DefaultName => "sandsim-v2";

    public static IEnumerable<string> Names => Entries.Select(e => e.Name);

    public static ISimHarness Create(string? name = null)
    {
        name ??= DefaultName;
        foreach (var (n, create) in Entries)
        {
            if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
                return create();
        }
        throw new ArgumentException($"Unknown harness '{name}'. Known: {string.Join(", ", Names)}", nameof(name));
    }
}

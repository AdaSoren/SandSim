using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;

namespace SandSim.Tests.Model;

/// <summary>InspectCell lists what a cell holds (CellInfo.Composition): gas mixtures, suspended dust and smoke, and
/// solid or liquid matter sharing a cell with gas.</summary>
public class InspectCompositionTests
{
    // The sealed box of DustTests: 40 x 30 cells of 2 cm, air inside 0.12-0.68 m by 0.12-0.48 m. (20, 15) is inside.
    private const int X = 20, Y = 15;

    private static SandSimHarness AirBox(string id) => DustTests.Box(id, "air@101325@293", gravity: false);

    /// <summary>Put m kg of gas species mat into cell (x, y) (Total kept in sync, as the gas step keeps it).</summary>
    private static void AddGas(Simulation s, int x, int y, string mat, float m)
    {
        int c = s.W.Idx(x, y);
        int slot = s.Gas.Slot(s.Mats.IdOf(mat));
        s.Gas.Rho[slot][c] += m;
        s.Gas.Total[c] += m;
        s.Gas.En[c] += m * s.Mats[s.Mats.IdOf(mat)].GasEFromT(293f);
    }

    private static float Rho(Simulation s, int x, int y, string mat) =>
        s.Gas.Rho[s.Gas.SpeciesIndex[s.Mats.IdOf(mat)]][s.W.Idx(x, y)];

    private static void CheckWellFormed(CellInfo ci)
    {
        var comp = ci.Composition;
        Assert.NotNull(comp);
        Assert.NotEmpty(comp!);
        Assert.Equal(1.0, comp!.Sum(p => p.Fraction), 9);
        for (int k = 1; k < comp.Count; k++) Assert.True(comp[k - 1].MassKg >= comp[k].MassKg, "sorted heaviest first");
        foreach (var p in comp)
        {
            Assert.True(p.MassKg >= Simulation.CompositionMinKg, $"{p.Name}: {p.MassKg}");
            Assert.InRange(p.Fraction, 0.0, 1.0);
        }
        // Without settled beds the listed parts are exactly what MassKg counts.
        Assert.Equal(1.0, comp.Sum(p => p.MassKg) / ci.MassKg, 5);
    }

    private static CellComponentInfo Part(CellInfo ci, string name) => Assert.Single(ci.Composition!, p => p.Name == name);

    [Fact, Trait("Speed", "fast")]
    public void A_gas_mixture_lists_every_species_with_its_mass()
    {
        using var sim = AirBox("inspect-gas-mix");
        var s = sim.Sim;
        AddGas(s, X, Y, "rp1", 2e-6f);
        AddGas(s, X, Y, "lh2", 5e-7f);
        AddGas(s, X, Y, "water", 1e-6f);
        AddGas(s, X, Y, "carbon_dioxide", 3e-6f);
        var ci = sim.InspectCell(X, Y);
        CheckWellFormed(ci);
        var names = ci.Composition!.Select(p => p.Name).ToHashSet();
        foreach (string n in new[] { "nitrogen", "rp1", "lh2", "water", "carbon_dioxide" }) Assert.Contains(n, names);
        Assert.All(ci.Composition!, p => Assert.Equal(CellComponentKind.Gas, p.Kind));
        foreach (string n in new[] { "rp1", "lh2", "water", "carbon_dioxide", "nitrogen" })
        {
            var p = Part(ci, n);
            Assert.Equal(Rho(s, X, Y, n), p.MassKg, 12);
            Assert.Equal(p.MassKg / ci.Composition!.Sum(q => q.MassKg), p.Fraction, 12);
        }
        Assert.Equal("nitrogen", ci.Composition![0].Name); // air is mostly nitrogen
    }

    [Fact, Trait("Speed", "fast")]
    public void Suspended_dust_and_smoke_are_listed_as_dust()
    {
        using var sim = AirBox("inspect-dust");
        var s = sim.Sim;
        s.AddDustRect(0.12, 0.12, 0.56, 0.36, s.Mats.IdOf("rock"), 2.0, 293);
        s.AddDustRect(0.12, 0.12, 0.56, 0.36, s.Mats.IdOf("carbon"), 0.05, 293);
        var ci = sim.InspectCell(X, Y);
        CheckWellFormed(ci);
        var rock = Part(ci, "rock_dust");
        var soot = Part(ci, "carbon_dust");
        Assert.Equal(CellComponentKind.Dust, rock.Kind);
        Assert.Equal(CellComponentKind.Dust, soot.Kind);
        Assert.Equal(Rho(s, X, Y, "rock_dust"), rock.MassKg, 12);
        Assert.Equal(Rho(s, X, Y, "carbon_dust"), soot.MassKg, 12);
        Assert.Equal(2.0 * s.W.CellVolume, rock.MassKg, 6);
        Assert.Equal(CellComponentKind.Gas, Part(ci, "nitrogen").Kind);
    }

    [Fact, Trait("Speed", "fast")]
    public void Solid_and_liquid_cells_list_their_matter_and_any_gas_sharing_the_cell()
    {
        using var sim = AirBox("inspect-condensed");
        var s = sim.Sim;
        // Bonded wall of the box: solid aluminium only.
        var wall = sim.InspectCell(10, 24);
        CheckWellFormed(wall);
        var al = Assert.Single(wall.Composition!);
        Assert.Equal(("aluminium", CellComponentKind.Solid, 1.0), (al.Name, al.Kind, al.Fraction));
        Assert.Equal(s.W.Mass[s.W.Idx(10, 24)], al.MassKg, 9);

        // Loose rock and a liquid water cell in the air; then a little vapour sharing the water cell.
        Assert.True(sim.Paint(PaintOp.Material(X - 3, Y, 0, s.Mats.IdOf("rock"), placement: PaintPlacement.Loose)) > 0);
        Assert.True(sim.Paint(PaintOp.Material(X + 3, Y, 0, s.Mats.IdOf("water"), placement: PaintPlacement.Loose)) > 0);
        var rock = sim.InspectCell(X - 3, Y);
        CheckWellFormed(rock);
        var r = Part(rock, "rock");
        Assert.Equal(CellComponentKind.Solid, r.Kind);
        Assert.Equal(s.W.Mass[s.W.Idx(X - 3, Y)], r.MassKg, 9);

        int wc = s.W.Idx(X + 3, Y);
        Assert.Equal(CellKind.Liquid, s.W.Kind[wc]);
        AddGas(s, X + 3, Y, "carbon_dioxide", 4e-5f);
        var wet = sim.InspectCell(X + 3, Y);
        CheckWellFormed(wet);
        var w = Part(wet, "water");
        var co2 = Part(wet, "carbon_dioxide");
        Assert.Equal(CellComponentKind.Liquid, w.Kind);
        Assert.Equal(CellComponentKind.Gas, co2.Kind);
        Assert.Equal(s.W.Mass[wc], w.MassKg, 9);
        Assert.Equal(4e-5, co2.MassKg, 9);
        Assert.Equal(w.MassKg / (w.MassKg + wet.Composition!.Where(p => p.Kind == CellComponentKind.Gas).Sum(p => p.MassKg)), w.Fraction, 9);
    }

    [Fact, Trait("Speed", "fast")]
    public void Negligible_traces_and_empty_cells_list_nothing()
    {
        using var sim = AirBox("inspect-traces");
        var s = sim.Sim;
        AddGas(s, X, Y, "lh2", 1e-14f);
        var ci = sim.InspectCell(X, Y);
        CheckWellFormed(ci);
        Assert.DoesNotContain(ci.Composition!, p => p.Name == "lh2");
        Assert.True(Rho(s, X, Y, "lh2") > 0); // it is there, just below the listing threshold

        var vac = sim.InspectCell(0, 0); // outside the box: vacuum
        Assert.NotNull(vac.Composition);
        Assert.Empty(vac.Composition!);
        var off = sim.InspectCell(-1, -1);
        Assert.Null(off.Composition);
    }
}

using System;
using System.Linq;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Model;

/// <summary>Window glass (soda-lime, annealed, 40 MPa): a thrown rock breaks a one-cell pane that alumina ceramic
/// (300 MPa) shrugs off. Same 0.25 m cells as planet-city's windows.</summary>
public class GlassTests
{
    private readonly ITestOutputHelper _log;
    public GlassTests(ITestOutputHelper log) { _log = log; }

    /// <summary>A one-cell (0.25 m) pane of <paramref name="material"/>, 1.5 m tall, held by steel above and below,
    /// in air, under 1 g.</summary>
    private static SandSimHarness Pane(string material, double thickM) => DustTests.LoadSpec($$"""
        {
          "id": "pane-{{material}}", "description": "window pane",
          "widthM": 6, "heightM": 4, "cellSizeM": 0.25, "originXM": 0, "originYM": 0,
          "gravity": { "kind": "uniform", "ax": 0, "ay": -9.81 }, "exterior": "vacuum", "defaultTemperatureK": 293,
          "components": [ { "tag": "frame" }, { "tag": "pane" }, { "tag": "air" } ],
          "ops": [
            { "label": "floor", "component": "frame", "xM": 0, "yM": 0, "wM": 6, "hM": 0.5, "material": "rock", "bond": "structure", "op": "rect" },
            { "label": "lower frame", "component": "frame", "xM": 3.0, "yM": 0.5, "wM": 0.25, "hM": 0.75, "material": "steel", "bond": "structure", "op": "rect" },
            { "label": "pane", "component": "pane", "xM": 3.0, "yM": 1.25, "wM": {{thickM}}, "hM": 1.5, "material": "{{material}}", "bond": "structure", "op": "rect" },
            { "label": "upper frame", "component": "frame", "xM": 3.0, "yM": 2.75, "wM": 0.25, "hM": 1.0, "material": "steel", "bond": "structure", "op": "rect" },
            { "label": "air", "component": "air", "xM": 0, "yM": 0, "wM": 6, "hM": 4, "species": "air", "pressurePa": 101325, "temperatureK": 293, "op": "gas" }
          ]
        }
        """);

    private (int failed, double health, int cells) Hit(string material, double massKg, double speed, double thickM)
    {
        using var sim = Pane(material, thickM);
        var s = sim.Sim;
        int pane = sim.Components.First(c => c.Tag == "pane").Id;
        var h0 = Kit.Health(sim)[pane];
        var a0 = sim.ReadAudit();
        // A rock the size its mass gives at rock density in the slab (radius = sqrt(m / (rho pi depth))).
        double r = Math.Sqrt(massKg / (2700 * Math.PI * s.Depth));
        var rock = Kit.Slug(speed, 3.0, 2.0, 0, radius: r, mass: massKg, startDistance: 1.0, material: "rock");
        Assert.True(sim.TryLaunchEvent(rock, out int id, out string? err), err);
        Kit.RunEvent(sim, id, 1e-3, 0.3);
        for (int k = 0; k < 20; k++) Assert.Equal(StepStatus.Ok, sim.Step(1e-3).Status);
        var h = Kit.Health(sim)[pane];
        _log.WriteLine($"{material} {thickM * 1000:F0} mm: {massKg} kg rock (r {r * 100:F1} cm) at {speed} m/s -> pane health {h.Health:F3}, cells {h0.CellsRemaining} -> {h.CellsRemaining}, bonds {h0.BondsIntact} -> {h.BondsIntact}");
        Assert.InRange(h.Health, 0, 1);
        Assert.True(h.CellsRemaining <= h0.CellsRemaining && h.BondsIntact <= h0.BondsIntact);
        Kit.AssertAuditClean(sim, a0, _log);
        return (h0.BondsIntact - h.BondsIntact, h.Health, h.CellsRemaining);
    }

    /// <summary>The planet-city windows: one full 0.25 m cell of glass, 1.5 m tall. Breaking shows as broken bonds and a
    /// drop in the pane's health (cell damage stays below 1 for a brittle bond break in this solver).</summary>
    [Fact, Trait("Speed", "fast")]
    public void A_thrown_rock_breaks_a_glass_pane_but_not_a_ceramic_one()
    {
        // Jon's case: a ~0.1 kg rock fragment at 140 m/s.
        var g1 = Hit("glass", 0.1, 140, 0.25);
        var c1 = Hit("ceramic", 0.1, 140, 0.25);
        Assert.True(g1.failed > 0 && g1.health < 1, "a 0.1 kg rock at 140 m/s did not break the glass pane");
        Assert.Equal(0, c1.failed);
        Assert.Equal(1.0, c1.health, 6);
        // The 0.85 kg rock at 300 m/s (38 kJ): the glass pane is wrecked; alumina cracks too, but far less.
        var g2 = Hit("glass", 0.85, 300, 0.25);
        var c2 = Hit("ceramic", 0.85, 300, 0.25);
        Assert.True(g2.failed > 0 && g2.health < 0.5, "a 0.85 kg rock at 300 m/s did not wreck the glass pane");
        Assert.True(c2.health > g2.health + 0.2 && c2.failed < g2.failed, "ceramic should stand up much better than glass");
    }

    [Fact, Trait("Speed", "fast")]
    public void Glass_is_in_the_table_with_a_dust_twin_and_the_scene_fallback_works()
    {
        var data = SimData.LoadDefault();
        int g = data.Materials.IdOf("glass");
        Assert.True(g > 0);
        var md = data.Materials[g];
        Assert.Equal(2500, md.Density);
        Assert.InRange(md.TensilePa, 30e6, 50e6);
        Assert.True(data.Materials.IdOf("glass_dust") > 0);
        // A model without glass gets ceramic in its place; with glass the scene is unchanged.
        var spec = SceneSpec.Parse("""{ "id": "g", "widthM": 1, "heightM": 1, "cellSizeM": 0.25, "ops": [ { "op": "rect", "material": "glass", "xM": 0, "yM": 0, "wM": 0.25, "hM": 0.25 } ] }""");
        Assert.Empty(spec.Validate());
        var notes = new System.Collections.Generic.List<string>();
        var old = V2Materials.WithFallbacks(spec, new[] { new MaterialInfo(1, "ceramic", 0) }, notes);
        Assert.Equal("ceramic", old.Ops[0].Material);
        Assert.Single(notes);
        using var sim = new SandSimHarness();
        Assert.Same(spec, V2Materials.WithFallbacks(spec, sim.Materials));
    }
}

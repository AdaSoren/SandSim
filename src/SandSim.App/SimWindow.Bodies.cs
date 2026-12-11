using System;
using System.Collections.Generic;
using System.Numerics;
using ImGuiNET;
using SandSim.Core.Harness;

namespace SandSim.App;

// v2 additions: rigid bodies and per-component health. Both come from optional ISimHarness members, so old models
// simply show "not reported". Works on the live view and on timeline frames.
public sealed partial class SimWindow
{
    private bool _showBodies = true;

    // The starter app is single-threaded and drives the sim directly, so it reads live state once per frame.
    private readonly List<BodyState> _bodies = new();
    private readonly List<ComponentHealth> _health = new();
    private long _bodiesFrame = -1;

    private void RefreshBodiesAndHealth()
    {
        long f = ImGui.GetFrameCount();
        if (f == _bodiesFrame) return;
        _bodiesFrame = f;
        _bodies.Clear();
        _health.Clear();
        if (ViewedFrame is { } fr)
        {
            _bodies.AddRange(fr.Bodies);
            _health.AddRange(fr.Health);
            return;
        }
        if (!_sim.ReadBodies(_bodies)) _bodies.Clear();
        if (!_sim.ReadComponentHealth(_health)) _health.Clear();
    }

    private IReadOnlyList<BodyState> ShownBodies() { RefreshBodiesAndHealth(); return _bodies; }

    private IReadOnlyList<ComponentHealth> ShownHealth() { RefreshBodiesAndHealth(); return _health; }

    private static Vector4 HealthColour(double h) =>
        h >= 0.75 ? new Vector4(0.4f, 1f, 0.5f, 1f) : h >= 0.4 ? new Vector4(1f, 0.85f, 0.3f, 1f) : new Vector4(1f, 0.35f, 0.3f, 1f);

    private void DrawComponentsPanel()
    {
        ImGui.SetNextWindowPos(new Vector2(1230, 480), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(360, 240), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Components + bodies"))
        {
            ImGui.End();
            return;
        }
        var health = ShownHealth();
        var bodies = ShownBodies();
        ImGui.Checkbox("Body markers", ref _showBodies);
        ImGui.Separator();
        if (_sim.Components.Count == 0)
            ImGui.TextDisabled("This model/scene reports no components (ISimHarness.Components).");
        else if (health.Count == 0)
            ImGui.TextDisabled("This model does not report component health (ReadComponentHealth).");
        else
        {
            var names = new Dictionary<int, ComponentInfo>();
            foreach (var c in _sim.Components) names[c.Id] = c;
            foreach (var h in health)
            {
                names.TryGetValue(h.ComponentId, out var info);
                string tag = info.Tag is { Length: > 0 } ? info.Tag : "component " + h.ComponentId;
                ImGui.PushStyleColor(ImGuiCol.PlotHistogram, HealthColour(h.Health));
                ImGui.ProgressBar((float)Math.Clamp(h.Health, 0, 1), new Vector2(120, 0), $"{h.Health:0.00}");
                ImGui.PopStyleColor();
                ImGui.SameLine();
                ImGui.Text(tag);
                string cells = info.InitialCells > 0 ? $"{h.CellsRemaining}/{info.InitialCells} cells" : $"{h.CellsRemaining} cells";
                string temp = double.IsNaN(h.PeakTemperatureK) ? "" : $", peak {h.PeakTemperatureK:F0} K";
                string vac = double.IsNaN(h.VacuumExposedFraction) ? "" : $", vacuum-exposed {h.VacuumExposedFraction * 100:F0}%";
                string ret = double.IsNaN(h.ContentsRetainedFraction) ? "" : $", contents kept {h.ContentsRetainedFraction * 100:F0}%";
                ImGui.TextDisabled($"   {cells}, {h.MassRemainingKg:G4} kg{temp}{vac}{ret}");
            }
        }
        ImGui.Separator();
        if (bodies.Count == 0)
            ImGui.TextDisabled("No bodies reported.");
        else
        {
            ImGui.Text($"{bodies.Count} bod{(bodies.Count == 1 ? "y" : "ies")}");
            int shown = 0;
            foreach (var b in bodies)
            {
                if (shown++ >= 40) { ImGui.TextDisabled("..."); break; }
                double sp = Math.Sqrt(b.VxMs * b.VxMs + b.VyMs * b.VyMs);
                ImGui.Text($"#{b.Id} {b.Kind}  m {b.MassKg:G4} kg  v {sp:G4} m/s  cells {b.CellCount}");
            }
        }
        ImGui.End();
    }

    private void DrawBodyMarkers(ImDrawListPtr dl)
    {
        if (!_showBodies) return;
        foreach (var b in ShownBodies())
        {
            var p = WorldToScreen(b.XM, b.YM);
            uint col = b.Kind == BodyKind.Projectile ? Col(255, 170, 40) : b.Kind == BodyKind.Fragment ? Col(180, 180, 255) : Col(120, 220, 255);
            dl.AddCircle(p, 5, col, 16, 1.5f);
            double sp = Math.Sqrt(b.VxMs * b.VxMs + b.VyMs * b.VyMs);
            if (sp > 1e-9)
            {
                // Velocity arrow, length compressed so 20 km/s does not leave the screen: 12 px at 1 m/s, +40 px per decade.
                double len = 12 + 40 * Math.Max(0, Math.Log10(sp));
                float ex = p.X + (float)(b.VxMs / sp * len), ey = p.Y - (float)(b.VyMs / sp * len);
                dl.AddLine(p, new Vector2(ex, ey), col, 1.5f);
            }
            dl.AddText(p + new Vector2(7, 3), col, $"#{b.Id} {b.MassKg:G3} kg");
        }
    }
}

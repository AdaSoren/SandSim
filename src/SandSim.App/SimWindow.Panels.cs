using System;
using System.Numerics;
using ImGuiNET;

namespace SandSim.App;

// Inside the namespace on purpose: these names win over same-named types a sim adds to SandSim.Core.
using SandSim.Core.Harness;

public sealed partial class SimWindow
{
    // Brush settings.
    private int _brushMode;              // 0 material, 1 heat, 2 vacuum, 3 spark
    private int _brushPlacement = (int)PaintPlacement.Auto;
    private static readonly string[] PlacementNames = { "Solid (anchored)", "Loose (falls / flows)", "Dust (in the air)", "Auto" };
    private int _brushMaterial = 1;
    private int _brushRadius = 3;
    private float _brushDeltaK = 100f;

    // ------------------------------------------------------- overlay + legend

    private void ResetRangeToDefault()
    {
        var info = _sim.DescribeOverlay(_overlay);
        if (info.SuggestedMax > info.SuggestedMin)
        {
            _rangeMin = info.SuggestedMin;
            _rangeMax = info.SuggestedMax;
            _useLog = info.LogScale;
        }
        else
        {
            (_rangeMin, _rangeMax, _useLog) = OverlayColorizer.DefaultRange(_overlay);
        }
    }

    private void DrawOverlayPanel()
    {
        ImGui.SetNextWindowPos(new Vector2(10, 350), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(360, 300), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("View"))
        {
            ImGui.End();
            return;
        }

        foreach (var k in AllOverlays)
        {
            bool avail = IsOverlayAvailable(k);
            if (!avail) ImGui.BeginDisabled();
            if (ImGui.RadioButton(k.ToString(), _overlay == k) && avail)
            {
                _overlay = k;
                ResetRangeToDefault();
            }
            if (!avail) ImGui.EndDisabled();
            if (k != AllOverlays[^1] && ((int)k % 3) != 2) ImGui.SameLine();
        }
        ImGui.Separator();
        ImGui.Checkbox("Chunks", ref _showChunks);
        ImGui.SameLine();
        ImGui.Checkbox("Dirty rects", ref _showDirty);
        ImGui.SameLine();
        ImGui.Checkbox("Event frames", ref _showFrames);
        ImGui.Separator();

        var info = _sim.DescribeOverlay(_overlay);
        if (_overlay is OverlayKind.Material or OverlayKind.ChunkDebug)
        {
            ImGui.Text("Materials");
            foreach (var m in _sim.Materials)
            {
                ImGui.ColorButton($"##mat{m.Id}", new Vector4(m.R / 255f, m.G / 255f, m.B / 255f, 1f), ImGuiColorEditFlags.NoTooltip, new Vector2(14, 14));
                ImGui.SameLine();
                ImGui.Text($"{m.Id}: {m.Name}");
            }
            if (_overlay == OverlayKind.ChunkDebug)
            {
                foreach (var kind in new[] { DebugRectKind.ChunkAwake, DebugRectKind.ChunkSleeping, DebugRectKind.DirtyRect, DebugRectKind.EventFrame })
                {
                    var (r, g, b) = OverlayColorizer.RectColor(kind);
                    ImGui.TextColored(new Vector4(r / 255f, g / 255f, b / 255f, 1), "■ " + kind);
                }
            }
        }
        else if (_overlay == OverlayKind.ComponentId)
        {
            ImGui.TextWrapped("Each component_id gets a stable colour; 0 (unassigned) is grey. Hover a cell for its id.");
        }
        else
        {
            ImGui.Checkbox("Auto range", ref _autoRange);
            ImGui.SameLine();
            ImGui.Checkbox("Log scale", ref _useLog);
            ImGui.SameLine();
            if (ImGui.SmallButton("Default")) { _autoRange = false; ResetRangeToDefault(); }
            ImGui.InputDouble("Min", ref _rangeMin, 0, 0, "%.5g");
            ImGui.InputDouble("Max", ref _rangeMax, 0, 0, "%.5g");
            DrawColourBar(info.Units);
        }
        ImGui.End();
    }

    private void DrawColourBar(string units)
    {
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        float w = Math.Max(100, ImGui.GetContentRegionAvail().X - 10), h = 16;
        const int segs = 64;
        for (int i = 0; i < segs; i++)
        {
            var (r, g, b) = OverlayColorizer.Ramp((i + 0.5) / segs, _overlay == OverlayKind.Damage);
            dl.AddRectFilled(new Vector2(p.X + w * i / segs, p.Y), new Vector2(p.X + w * (i + 1) / segs + 1, p.Y + h), Col(r, g, b));
        }
        var nd = OverlayColorizer.NoData;
        ImGui.Dummy(new Vector2(w, h));
        string Lab(double t) => $"{OverlayColorizer.Denormalise(t, _rangeMin, _rangeMax, _useLog):G3}";
        ImGui.Text($"{Lab(0)}");
        ImGui.SameLine(w * 0.45f);
        ImGui.Text(Lab(0.5));
        ImGui.SameLine(Math.Max(w - 50, 0));
        ImGui.Text(Lab(1));
        ImGui.ColorButton("##nodata", new Vector4(nd.R / 255f, nd.G / 255f, nd.B / 255f, 1), ImGuiColorEditFlags.NoTooltip, new Vector2(14, 14));
        ImGui.SameLine();
        ImGui.Text($"no data / vacuum      units: {units}");
    }

    // ------------------------------------------------------ inspect + brush

    private void DrawInspectPanel()
    {
        ImGui.SetNextWindowPos(new Vector2(10, 660), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(360, 290), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Tools"))
        {
            ImGui.End();
            return;
        }
        int t = (int)_tool;
        ImGui.RadioButton("Inspect", ref t, 0); ImGui.SameLine();
        ImGui.RadioButton("Brush", ref t, 1); ImGui.SameLine();
        ImGui.RadioButton("Aim launcher", ref t, 2);
        _tool = (Tool)t;

        if (ImGui.BeginTabBar("tools"))
        {
            if (ImGui.BeginTabItem("Inspect"))
            {
                if (_selectedCell is { } c)
                {
                    var g = _sim.Grid;
                    if (c.X < g.Width && c.Y < g.Height)
                    {
                        var ci = _sim.InspectCell(c.X, c.Y);
                        var (wx, wy) = g.CellCentreToWorld(c.X, c.Y);
                        ImGui.Text($"Cell ({ci.X}, {ci.Y})  world ({wx:G5}, {wy:G5}) m");
                        ImGui.Text($"Material:   {MaterialName(ci.MaterialId)}");
                        ImGui.Text($"Component:  {ci.ComponentId}    Body: {ci.BodyId}    Rung: {ci.Rung}x");
                        ImGui.Text($"Event:      {ci.EventId}    Flags: 0x{ci.Flags:X}");
                        ImGui.Text($"Temp:       {ci.TemperatureK:G6} K");
                        ImGui.Text($"Pressure:   {ci.PressurePa:G6} Pa");
                        ImGui.Text($"Density:    {ci.DensityKgM3:G6} kg/m^3");
                        ImGui.Text($"Mass:       {ci.MassKg:G6} kg");
                        ImGui.Text($"Damage:     {ci.Damage:G4}");
                        ImGui.Text($"Velocity:   ({ci.VelocityXMs:G4}, {ci.VelocityYMs:G4}) m/s");
                    }
                }
                else
                {
                    ImGui.TextWrapped("Pick the Inspect tool and click a cell. Hovering shows the current overlay value.");
                }
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("Brush"))
            {
                ImGui.RadioButton("Material", ref _brushMode, 0); ImGui.SameLine();
                ImGui.RadioButton("Add heat", ref _brushMode, 1); ImGui.SameLine();
                ImGui.RadioButton("Vacuum", ref _brushMode, 2); ImGui.SameLine();
                ImGui.RadioButton("Spark", ref _brushMode, 3);
                var names = MaterialNames();
                if (names.Length > 0)
                {
                    _brushMaterial = Math.Clamp(_brushMaterial, 0, names.Length - 1);
                    ImGui.Combo("Paint material", ref _brushMaterial, names, names.Length);
                    ImGui.Combo("Placement", ref _brushPlacement, PlacementNames, PlacementNames.Length);
                    if (_brushPlacement == (int)PaintPlacement.Auto && _sim.Materials.Count > 0)
                        ImGui.TextDisabled($"Auto paints this as {_sim.ResolvePlacement(_sim.Materials[_brushMaterial].Id, PaintPlacement.Auto)}");
                }
                ImGui.SliderInt("Radius (cells)", ref _brushRadius, 0, 64);
                ImGui.DragFloat("Heat dT (K)", ref _brushDeltaK, 5f, -5000f, 50000f, "%.1f");
                ImGui.TextWrapped("Select the Brush tool, then left-drag on the view. Brush edits are booked as injected mass/energy in the audit. Spark: heats the disc to the spark temperature (1400 K) and lights fuel, fuel gas and dust clouds.");
                ImGui.EndTabItem();
            }
            ImGui.EndTabBar();
        }
        ImGui.End();
    }

    private string[] MaterialNames()
    {
        var mats = _sim.Materials;
        var names = new string[mats.Count];
        for (int i = 0; i < names.Length; i++) names[i] = $"{mats[i].Id}: {mats[i].Name}";
        return names;
    }

    private void ApplyBrush(int x, int y)
    {
        PaintOp op = _brushMode switch
        {
            0 => PaintOp.Material(x, y, _brushRadius, _sim.Materials.Count > 0 ? _sim.Materials[Math.Clamp(_brushMaterial, 0, _sim.Materials.Count - 1)].Id : 0,
                placement: (PaintPlacement)_brushPlacement),
            1 => PaintOp.Heat(x, y, _brushRadius, _brushDeltaK),
            3 => PaintOp.Spark(x, y, _brushRadius),
            _ => PaintOp.Vacuum(x, y, _brushRadius),
        };
        _sim.Paint(op);
        _audit.Record(_sim.ReadAudit());
    }

    // --------------------------------------------------------- events panel

    private void DrawEventsPanel()
    {
        ImGui.SetNextWindowPos(new Vector2(1230, 520), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(360, 200), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Events + frames"))
        {
            ImGui.End();
            return;
        }
        if (_viewEventId > 0)
        {
            ImGui.TextColored(new Vector4(1, 0.5f, 0.9f, 1), $"Viewing event {_viewEventId} {_viewWhich} frame");
            ImGui.SameLine();
            if (ImGui.SmallButton("Back to live")) _viewEventId = 0;
        }
        if (ImGui.BeginTable("events", 5, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY))
        {
            ImGui.TableSetupColumn("id");
            ImGui.TableSetupColumn("kind / name");
            ImGui.TableSetupColumn("state");
            ImGui.TableSetupColumn("t0 .. tEnd (s)");
            ImGui.TableSetupColumn("frames");
            ImGui.TableHeadersRow();
            foreach (var e in _sim.Events)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.Text(e.Id.ToString());
                ImGui.TableNextColumn(); ImGui.Text($"{e.Kind} {e.Name}");
                ImGui.TableNextColumn(); ImGui.Text(e.State == EventState.MergedInto ? $"merged->{e.MergedIntoId}" : e.State.ToString());
                ImGui.TableNextColumn(); ImGui.Text($"{e.T0:G4} .. {(double.IsNaN(e.TEnd) ? "" : e.TEnd.ToString("G4"))}");
                ImGui.TableNextColumn();
                if (!e.HasFirstFrame) ImGui.BeginDisabled();
                if (ImGui.SmallButton($"first##{e.Id}")) { _viewEventId = e.Id; _viewWhich = EventFrameWhich.First; _playing = false; }
                if (!e.HasFirstFrame) ImGui.EndDisabled();
                ImGui.SameLine();
                if (!e.HasLastFrame) ImGui.BeginDisabled();
                if (ImGui.SmallButton($"last##{e.Id}")) { _viewEventId = e.Id; _viewWhich = EventFrameWhich.Last; _playing = false; }
                if (!e.HasLastFrame) ImGui.EndDisabled();
            }
            ImGui.EndTable();
        }
        ImGui.End();
    }

    // ---------------------------------------------------------- audit graph

    private void DrawAuditPanel()
    {
        ImGui.SetNextWindowPos(new Vector2(1230, 730), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(360, 220), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Audit"))
        {
            ImGui.End();
            return;
        }
        var samples = _audit.Samples;
        if (samples.Count == 0)
        {
            ImGui.End();
            return;
        }
        var last = samples[^1];
        ImGui.Text($"Mass   {last.Totals.MassKg:G8} kg   (injected {last.Totals.InjectedMassKg:G4})");
        ImGui.Text($"Energy {last.Totals.EnergyJ:G8} J   (injected {last.Totals.InjectedEnergyJ:G4}, lost {last.Totals.EnergyLostJ:G4})");
        if (_audit.EnergyGainCount > 0)
            ImGui.TextColored(new Vector4(1, 0.25f, 0.25f, 1), $"ENERGY CREATED: {_audit.EnergyGainCount} samples, first at t={_audit.FirstEnergyGainTime:G6} s, max {_audit.MaxUnexplainedEnergyJ:G4} J");
        else
            ImGui.TextColored(new Vector4(0.4f, 1, 0.5f, 1), $"No energy gain. Unexplained energy {last.UnexplainedEnergyJ:G4} J (<= 0 is loss)");
        if (_audit.MassDriftCount > 0)
            ImGui.TextColored(new Vector4(1, 0.6f, 0.2f, 1), $"MASS DRIFT: {_audit.MassDriftCount} samples, max |drift| {_audit.MaxAbsMassDriftKg:G4} kg");

        float w = Math.Max(100, ImGui.GetContentRegionAvail().X);
        DrawSeries("Energy - (E0 + injected) [J]", w, 60, i => samples[i].UnexplainedEnergyJ, i => samples[i].EnergyGainFlag, samples.Count);
        DrawSeries("Mass drift [kg]", w, 40, i => samples[i].MassDriftKg, i => samples[i].MassDriftFlag, samples.Count);
        if (ImGui.SmallButton("Clear graph")) { _audit.Reset(); _audit.Record(_sim.ReadAudit()); }
        ImGui.End();
    }

    private void DrawSeries(string label, float w, float h, Func<int, double> value, Func<int, bool> flagged, int count)
    {
        ImGui.Text(label);
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        dl.AddRectFilled(p, p + new Vector2(w, h), Col(20, 20, 26));
        double mn = 0, mx = 0;
        for (int i = 0; i < count; i++) { double v = value(i); if (double.IsFinite(v)) { mn = Math.Min(mn, v); mx = Math.Max(mx, v); } }
        if (mx - mn < 1e-30) { mx += 1; mn -= 1; }
        float Y(double v) => p.Y + h - (float)((v - mn) / (mx - mn)) * h;
        dl.AddLine(new Vector2(p.X, Y(0)), new Vector2(p.X + w, Y(0)), Col(80, 80, 90));
        for (int i = 1; i < count; i++)
        {
            float x0 = p.X + w * (i - 1) / Math.Max(1, count - 1), x1 = p.X + w * i / Math.Max(1, count - 1);
            uint c = flagged(i) ? Col(255, 60, 60) : Col(90, 220, 120);
            dl.AddLine(new Vector2(x0, Y(value(i - 1))), new Vector2(x1, Y(value(i))), c, flagged(i) ? 2.5f : 1.2f);
        }
        dl.AddText(p + new Vector2(3, 1), Col(160, 160, 170), $"{mx:G3}");
        dl.AddText(p + new Vector2(3, h - 14), Col(160, 160, 170), $"{mn:G3}");
        ImGui.Dummy(new Vector2(w, h));
    }
}

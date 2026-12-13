using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using ImGuiNET;

namespace SandSim.App;

// Inside the namespace on purpose: these names win over same-named types a sim adds to SandSim.Core.
using SandSim.Core.Harness;

public sealed partial class SimWindow
{
    private int _launchTab;              // 0 projectile, 1 laser, 2 blast
    private ProjectileSpec _proj = new() { Name = "projectile" };
    private LaserSpec _laser = new() { Name = "laser" };
    private BlastSpec _blast = new() { Name = "blast" };
    private bool _showPreview = true;
    private bool _useDensity, _useMass, _useThickness, _useWavelength, _useAbsorptivity, _useRange;
    private double _density = 7850, _mass = 0.01, _thickness = 0.01, _wavelength = 1064, _absorptivity = 0.5, _range = 10;
    private string _polygonText = "0.1,0; -0.05,0.04; -0.05,-0.04";
    private string _specPath = "specs/event.json";
    private string _launchMessage = "";
    private bool _launchFailed;

    private static readonly string[] ShapeNames = { "Circle", "Rectangle", "Rod", "Polygon" };
    private static readonly string[] StartNames = { "Start position", "Distance before target", "Time before target" };

    /// <summary>Sensible defaults: a few cells across, starting on the grid, aimed at the first surface.</summary>
    private void ResetLauncherForScene()
    {
        bool Solid(int x, int y) => _sim.InspectCell(x, y).MaterialId != 0;
        LauncherDefaults.Apply(_proj, _laser, _blast, _sim.Grid, Solid);
    }

    private EventSpec CurrentSpec()
    {
        switch (_launchTab)
        {
            case 0:
                _proj.DensityKgM3 = _useDensity ? _density : null;
                _proj.MassKg = _useMass ? _mass : null;
                _proj.ThicknessM = _useThickness ? _thickness : null;
                _proj.Vertices = ParsePolygon(_polygonText);
                return _proj;
            case 1:
                _laser.WavelengthNm = _useWavelength ? _wavelength : null;
                _laser.AbsorptivityHint = _useAbsorptivity ? Math.Clamp(_absorptivity, 0, 1) : null;
                _laser.RangeM = _useRange ? _range : null;
                return _laser;
            default:
                return _blast;
        }
    }

    private static List<double[]> ParsePolygon(string text)
    {
        var list = new List<double[]>();
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var xy = part.Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (xy.Length >= 2 &&
                double.TryParse(xy[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double x) &&
                double.TryParse(xy[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double y))
                list.Add(new[] { x, y });
        }
        return list;
    }

    private void DrawLauncherPanel()
    {
        ImGui.SetNextWindowPos(new Vector2(1230, 10), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(360, 500), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Event launcher"))
        {
            ImGui.End();
            return;
        }
        ImGui.RadioButton("Projectile", ref _launchTab, 0); ImGui.SameLine();
        ImGui.RadioButton("Laser", ref _launchTab, 1); ImGui.SameLine();
        ImGui.RadioButton("Blast", ref _launchTab, 2);
        ImGui.Checkbox("Show preview", ref _showPreview);
        ImGui.TextDisabled("Aim tool: left-click = target / origin / centre,\nright-click = direction (projectile comes FROM there).");
        ImGui.Separator();

        switch (_launchTab)
        {
            case 0: DrawProjectileFields(); break;
            case 1: DrawLaserFields(); break;
            default: DrawBlastFields(); break;
        }

        ImGui.Separator();
        if (ImGui.Button("Launch now"))
        {
            var spec = CurrentSpec();
            spec.AtTimeS = _sim.SimTime;
            if (_sim.TryLaunchEvent(spec, out int id, out string? err))
            {
                _launchFailed = false;
                _launchMessage = $"Launched {spec.Kind} as event {id} at t={_sim.SimTime:G6} s.";
                _status = _launchMessage;
                _audit.Record(_sim.ReadAudit());
            }
            else
            {
                _launchFailed = true;
                _launchMessage = "Sim refused: " + (string.IsNullOrWhiteSpace(err) ? "(no reason given)" : err);
                _status = _launchMessage;
            }
            // Keep editing a fresh copy so the launched spec is not mutated later.
            CloneCurrentSpec();
        }
        ImGui.SameLine();
        if (ImGui.Button("Copy JSON"))
            ImGui.SetClipboardText(SpecJson.Serialize<EventSpec>(CurrentSpec()));
        ImGui.InputText("Spec file", ref _specPath, 512);
        if (ImGui.Button("Save spec"))
        {
            try
            {
                string? dir = Path.GetDirectoryName(Path.GetFullPath(_specPath));
                if (dir != null) Directory.CreateDirectory(dir);
                File.WriteAllText(_specPath, SpecJson.Serialize<EventSpec>(CurrentSpec()));
                _launchMessage = $"Saved {_specPath}";
            }
            catch (Exception e) { _launchMessage = "Save failed: " + e.Message; }
        }
        ImGui.SameLine();
        if (ImGui.Button("Load spec"))
        {
            try { LoadSpec(SpecJson.Deserialize<EventSpec>(File.ReadAllText(_specPath))); _launchMessage = $"Loaded {_specPath}"; }
            catch (Exception e) { _launchMessage = "Load failed: " + e.Message; }
        }
        if (_launchMessage.Length > 0)
        {
            if (_launchFailed) ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1f, 0.35f, 0.3f, 1f));
            ImGui.TextWrapped(_launchMessage);
            if (_launchFailed) ImGui.PopStyleColor();
        }
        ImGui.End();
    }

    private void CloneCurrentSpec()
    {
        string json = SpecJson.Serialize<EventSpec>(CurrentSpec());
        LoadSpec(SpecJson.Deserialize<EventSpec>(json));
    }

    private void LoadSpec(EventSpec spec)
    {
        switch (spec)
        {
            case ProjectileSpec p:
                _proj = p; _launchTab = 0;
                _useDensity = p.DensityKgM3.HasValue; if (_useDensity) _density = p.DensityKgM3!.Value;
                _useMass = p.MassKg.HasValue; if (_useMass) _mass = p.MassKg!.Value;
                _useThickness = p.ThicknessM.HasValue; if (_useThickness) _thickness = p.ThicknessM!.Value;
                if (p.Vertices.Count > 0)
                    _polygonText = string.Join("; ", p.Vertices.ConvertAll(v => string.Format(CultureInfo.InvariantCulture, "{0},{1}", v[0], v[1])));
                break;
            case LaserSpec l:
                _laser = l; _launchTab = 1;
                _useWavelength = l.WavelengthNm.HasValue; if (_useWavelength) _wavelength = l.WavelengthNm!.Value;
                _useAbsorptivity = l.AbsorptivityHint.HasValue; if (_useAbsorptivity) _absorptivity = l.AbsorptivityHint!.Value;
                _useRange = l.RangeM.HasValue; if (_useRange) _range = l.RangeM!.Value;
                break;
            case BlastSpec b:
                _blast = b; _launchTab = 2;
                break;
        }
    }

    private static void Num(string label, ref double v, string fmt = "%.6g") => ImGui.InputDouble(label, ref v, 0, 0, fmt);

    private static void OptNum(string label, ref bool on, ref double v)
    {
        ImGui.Checkbox($"##{label}on", ref on);
        ImGui.SameLine();
        if (!on) ImGui.BeginDisabled();
        ImGui.InputDouble(label, ref v, 0, 0, "%.6g");
        if (!on) ImGui.EndDisabled();
    }

    private void DrawProjectileFields()
    {
        var p = _proj;
        string name = p.Name;
        if (ImGui.InputText("Name", ref name, 64)) p.Name = name;
        int shape = (int)p.Shape;
        if (ImGui.Combo("Shape", ref shape, ShapeNames, ShapeNames.Length)) p.Shape = (ProjectileShape)shape;
        double v;
        switch (p.Shape)
        {
            case ProjectileShape.Circle:
                v = p.RadiusM; Num("Radius (m)", ref v); p.RadiusM = Math.Max(v, 1e-6);
                break;
            case ProjectileShape.Rectangle:
            case ProjectileShape.Rod:
                v = p.LengthM; Num(p.Shape == ProjectileShape.Rod ? "Length (m)" : "Length along travel (m)", ref v); p.LengthM = Math.Max(v, 1e-6);
                v = p.WidthM; Num(p.Shape == ProjectileShape.Rod ? "Diameter (m)" : "Width across (m)", ref v); p.WidthM = Math.Max(v, 1e-6);
                break;
            case ProjectileShape.Polygon:
                ImGui.InputText("Vertices x,y; ... (m)", ref _polygonText, 1024);
                ImGui.TextDisabled("Local metres, +x = direction of travel.");
                break;
        }
        var names = new List<string>();
        int sel = 0;
        foreach (var m in _sim.Materials)
        {
            if (m.Id == 0) continue;
            if (string.Equals(m.Name, p.Material, StringComparison.OrdinalIgnoreCase)) sel = names.Count;
            names.Add(m.Name);
        }
        if (names.Count > 0 && ImGui.Combo("Material", ref sel, names.ToArray(), names.Count)) p.Material = names[sel];
        OptNum("Density override (kg/m^3)", ref _useDensity, ref _density);
        OptNum("Mass override (kg)", ref _useMass, ref _mass);
        OptNum("Thickness for mass (m)", ref _useThickness, ref _thickness);

        v = p.SpeedMs; Num("Speed (m/s)", ref v); p.SpeedMs = Math.Max(0, v);
        float dir = (float)p.DirectionDeg;
        if (ImGui.SliderFloat("Direction (deg)", ref dir, -180f, 180f, "%.1f")) p.DirectionDeg = dir;
        float ori = (float)p.OrientationDeg;
        if (ImGui.SliderFloat("Orientation (deg)", ref ori, -180f, 180f, "%.1f")) p.OrientationDeg = ori;
        v = p.SpinRadS; Num("Spin (rad/s)", ref v); p.SpinRadS = v;

        int start = (int)p.Start;
        if (ImGui.Combo("Start", ref start, StartNames, StartNames.Length)) p.Start = (StartMode)start;
        if (p.Start == StartMode.Position)
        {
            v = p.StartXM; Num("Start x (m)", ref v); p.StartXM = v;
            v = p.StartYM; Num("Start y (m)", ref v); p.StartYM = v;
        }
        else
        {
            v = p.TargetXM; Num("Target x (m)", ref v); p.TargetXM = v;
            v = p.TargetYM; Num("Target y (m)", ref v); p.TargetYM = v;
            if (p.Start == StartMode.DistanceBeforeTarget) { v = p.StartDistanceM; Num("Distance before (m)", ref v); p.StartDistanceM = Math.Max(0, v); }
            else { v = p.TimeToTargetS; Num("Time before (s)", ref v); p.TimeToTargetS = Math.Max(0, v); }
        }

        double area = EventGeometry.Area(CurrentSpecAsProjectile());
        var g = _sim.Grid;
        ImGui.Text($"Area {area:G4} m^2");
        ImGui.TextDisabled($"Scene cell size {g.CellSizeM * 100:0.##} cm  ({g.Width} × {g.Height} cells, {g.WidthM:G4} × {g.HeightM:G4} m).");
        if (g.CellSizeM > 0)
        {
            double across = p.Shape == ProjectileShape.Circle ? 2 * p.RadiusM / g.CellSizeM
                : Math.Min(p.LengthM, p.WidthM) / g.CellSizeM;
            ImGui.TextDisabled($"This projectile is about {across:0.#} cells across.");
        }
        if (_useMass) ImGui.Text($"Mass {_mass:G4} kg, KE {0.5 * _mass * p.SpeedMs * p.SpeedMs:G4} J");
        else if (_useDensity) ImGui.Text($"Mass/thickness {area * _density:G4} kg/m (sim sets thickness unless overridden)");
        else ImGui.TextDisabled("Mass: derived by the sim from its material.");
        var warn = EventGeometry.Place(CurrentSpecAsProjectile(), g).Problem;
        if (warn != null)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1f, 0.7f, 0.2f, 1f));
            ImGui.TextWrapped("Will not launch as-is: " + warn);
            ImGui.PopStyleColor();
        }
    }

    private ProjectileSpec CurrentSpecAsProjectile()
    {
        _proj.Vertices = ParsePolygon(_polygonText);
        return _proj;
    }

    private void DrawLaserFields()
    {
        var l = _laser;
        string name = l.Name;
        if (ImGui.InputText("Name", ref name, 64)) l.Name = name;
        double v;
        v = l.OriginXM; Num("Origin x (m)", ref v); l.OriginXM = v;
        v = l.OriginYM; Num("Origin y (m)", ref v); l.OriginYM = v;
        float dir = (float)l.DirectionDeg;
        if (ImGui.SliderFloat("Direction (deg)", ref dir, -180f, 180f, "%.1f")) l.DirectionDeg = dir;
        v = l.PowerW; Num("Power (W)", ref v); l.PowerW = Math.Max(0, v);
        v = l.BeamWidthM; Num("Beam width (m)", ref v); l.BeamWidthM = Math.Max(1e-6, v);
        ImGui.TextDisabled($"Scene cell size {_sim.Grid.CellSizeM * 100:0.##} cm.");
        bool cont = l.Continuous;
        if (ImGui.Checkbox("Continuous", ref cont)) l.Continuous = cont;
        if (!cont) { v = l.PulseDurationS; Num("Pulse duration (s)", ref v); l.PulseDurationS = Math.Max(0, v); }
        OptNum("Wavelength hint (nm)", ref _useWavelength, ref _wavelength);
        OptNum("Absorptivity hint (0-1)", ref _useAbsorptivity, ref _absorptivity);
        OptNum("Range (m)", ref _useRange, ref _range);
        if (!cont) ImGui.Text($"Pulse energy {l.PowerW * l.PulseDurationS:G4} J");
    }

    private void DrawBlastFields()
    {
        var b = _blast;
        string name = b.Name;
        if (ImGui.InputText("Name", ref name, 64)) b.Name = name;
        double v;
        v = b.CenterXM; Num("Centre x (m)", ref v); b.CenterXM = v;
        v = b.CenterYM; Num("Centre y (m)", ref v); b.CenterYM = v;
        v = b.EnergyJ; Num("Energy (J)", ref v); b.EnergyJ = Math.Max(0, v);
        v = b.RadiusM; Num("Radius (m)", ref v); b.RadiusM = Math.Max(1e-6, v);
        ImGui.TextDisabled($"Scene cell size {_sim.Grid.CellSizeM * 100:0.##} cm.");
        v = b.DurationS; Num("Duration (s, 0 = instant)", ref v); b.DurationS = Math.Max(0, v);
        bool contactMode = b.Mode == BlastMode.Contact;
        if (ImGui.Checkbox("Contact charge (spall the plate it touches)", ref contactMode)) b.Mode = contactMode ? BlastMode.Contact : BlastMode.Gas;
        ImGui.Text($"TNT equivalent ~{b.EnergyJ / 4.184e6:G3} kg");
    }

    private void AimPrimary((double X, double Y) w)
    {
        switch (_launchTab)
        {
            case 0:
                if (_proj.Start == StartMode.Position) { _proj.StartXM = w.X; _proj.StartYM = w.Y; }
                else { _proj.TargetXM = w.X; _proj.TargetYM = w.Y; }
                break;
            case 1: _laser.OriginXM = w.X; _laser.OriginYM = w.Y; break;
            default: _blast.CenterXM = w.X; _blast.CenterYM = w.Y; break;
        }
    }

    private void AimSecondary((double X, double Y) w)
    {
        switch (_launchTab)
        {
            case 0:
            {
                // Projectile comes FROM the clicked point toward the target (or start position).
                double tx = _proj.Start == StartMode.Position ? _proj.StartXM : _proj.TargetXM;
                double ty = _proj.Start == StartMode.Position ? _proj.StartYM : _proj.TargetYM;
                _proj.DirectionDeg = Math.Atan2(ty - w.Y, tx - w.X) / EventGeometry.DegToRad;
                if (_proj.Start == StartMode.DistanceBeforeTarget)
                    _proj.StartDistanceM = Math.Sqrt((tx - w.X) * (tx - w.X) + (ty - w.Y) * (ty - w.Y));
                break;
            }
            case 1:
                _laser.DirectionDeg = Math.Atan2(w.Y - _laser.OriginYM, w.X - _laser.OriginXM) / EventGeometry.DegToRad;
                break;
            default:
                _blast.RadiusM = Math.Sqrt((w.X - _blast.CenterXM) * (w.X - _blast.CenterXM) + (w.Y - _blast.CenterYM) * (w.Y - _blast.CenterYM));
                break;
        }
    }

    private void DrawLaunchPreview(ImDrawListPtr dl)
    {
        uint cyan = Col(80, 220, 255, 230), faint = Col(80, 220, 255, 110);
        switch (_launchTab)
        {
            case 0:
            {
                var p = CurrentSpecAsProjectile();
                var placed = EventGeometry.Place(p, _sim.Grid);
                uint body = placed.Problem != null ? Col(255, 80, 70, 240) : cyan;
                var (sx, sy) = (placed.StartX, placed.StartY);
                DrawOutline(dl, EventGeometry.WorldOutline(p, sx, sy), body, 2f);
                if (p.Start != StartMode.Position)
                {
                    DrawOutline(dl, EventGeometry.WorldOutline(p, p.TargetXM, p.TargetYM), faint, 1f);
                    dl.AddLine(WorldToScreen(sx, sy), WorldToScreen(p.TargetXM, p.TargetYM), faint, 1f);
                    dl.AddCircle(WorldToScreen(p.TargetXM, p.TargetYM), 4, cyan);
                }
                var (vx, vy) = EventGeometry.Direction(p.DirectionDeg);
                double len = Math.Max(_sim.Grid.WidthM * 0.05, 3 * _sim.Grid.CellSizeM);
                DrawArrow(dl, sx, sy, sx + vx * len, sy + vy * len, cyan);
                break;
            }
            case 1:
            {
                var l = (LaserSpec)CurrentSpec();
                var q = EventGeometry.LaserQuad(l, _sim.Grid);
                dl.AddQuadFilled(WorldToScreen(q[0].X, q[0].Y), WorldToScreen(q[1].X, q[1].Y), WorldToScreen(q[2].X, q[2].Y), WorldToScreen(q[3].X, q[3].Y), Col(255, 60, 60, 70));
                var (ex, ey) = EventGeometry.LaserEnd(l, _sim.Grid);
                dl.AddLine(WorldToScreen(l.OriginXM, l.OriginYM), WorldToScreen(ex, ey), Col(255, 80, 80, 220), 1.5f);
                dl.AddCircleFilled(WorldToScreen(l.OriginXM, l.OriginYM), 4, Col(255, 80, 80));
                break;
            }
            default:
            {
                var c = WorldToScreen(_blast.CenterXM, _blast.CenterYM);
                var e = WorldToScreen(_blast.CenterXM + _blast.RadiusM, _blast.CenterYM);
                dl.AddCircle(c, Math.Max(2, e.X - c.X), Col(255, 170, 40, 230), 48, 2f);
                dl.AddCircleFilled(c, 3, Col(255, 170, 40));
                break;
            }
        }
    }

    private void DrawOutline(ImDrawListPtr dl, List<(double X, double Y)> pts, uint col, float thick)
    {
        for (int i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            dl.AddLine(WorldToScreen(a.X, a.Y), WorldToScreen(b.X, b.Y), col, thick);
        }
    }

    private void DrawArrow(ImDrawListPtr dl, double x0, double y0, double x1, double y1, uint col)
    {
        var a = WorldToScreen(x0, y0);
        var b = WorldToScreen(x1, y1);
        dl.AddLine(a, b, col, 2f);
        var d = b - a;
        if (d.Length() < 1e-3f) return;
        d = Vector2.Normalize(d) * 8f;
        var n = new Vector2(-d.Y, d.X) * 0.5f;
        dl.AddTriangleFilled(b, b - d + n, b - d - n, col);
    }
}

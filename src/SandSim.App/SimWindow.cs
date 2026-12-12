using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using ImGuiNET;
using SandSim.Core;
using Sdl3ImGui;
using SDL3;

namespace SandSim.App;

// Inside the namespace on purpose: these names win over same-named types a sim adds to SandSim.Core.
using SandSim.Core.Harness;

/// <summary>
/// Host window and testing tools. Everything here drives the sim only through
/// <see cref="ISimHarness"/>, so it works with any sim that has an adapter.
/// Simulation logic belongs in <c>SandSim.Core</c>.
/// </summary>
public sealed partial class SimWindow : SDL3Window
{
    private enum Tool { Inspect, Brush, Aim }

    private float[] _dustField = Array.Empty<float>();
    private static readonly OverlayKind[] AllOverlays = (OverlayKind[])Enum.GetValues(typeof(OverlayKind));

    private SimFramebuffer _framebuffer;
    private readonly ViewportTexture _viewport;
    private readonly string[] _harnessNames;
    private readonly AuditTracker _audit = new() { Capacity = 4000 };
    private readonly List<DebugRect> _rects = new();
    private float[] _field = Array.Empty<float>();
    private readonly Stopwatch _wall = Stopwatch.StartNew();

    private ISimHarness _sim;
    private int _harnessIndex;
    private int _sceneIndex;
    private readonly List<SceneSpec> _official = new();
    private ScenarioPlayer? _scenario;
    private string _status = "";

    // Run controls.
    private bool _playing;
    private double _simSpeed = 0.1;      // sim seconds per wall second
    private double _stepDt;              // outer dt per Step call
    private int _maxStepsPerFrame = 64;
    private StepResult _lastStep;
    private double _wallAtLoad;

    // View.
    private OverlayKind _overlay = OverlayKind.Material;
    private bool _autoRange;
    private bool _useLog;
    private double _rangeMin, _rangeMax;
    private bool _showChunks, _showDirty, _showFrames = true;
    private int _viewEventId;            // 0 = live
    private EventFrameWhich _viewWhich = EventFrameWhich.First;

    // Tools.
    private Tool _tool = Tool.Inspect;
    private (int X, int Y)? _selectedCell;
    private (int X, int Y)? _hoverCell;

    public SimWindow()
        : base("SandSim", 1600, 960)
    {
        foreach (string dir in SceneFiles.DefaultDirs()) { _official.AddRange(SceneFiles.LoadFolder(dir)); break; }
        _harnessNames = new List<string>(HarnessCatalog.Names).ToArray();
        _harnessIndex = Math.Max(0, Array.IndexOf(_harnessNames, HarnessCatalog.DefaultName));
        _sim = HarnessCatalog.Create(_harnessNames[_harnessIndex]);
        _framebuffer = new SimFramebuffer(Math.Max(1, _sim.Grid.Width), Math.Max(1, _sim.Grid.Height));
        _viewport = new ViewportTexture(Renderer);
        AfterSceneLoaded();
        ResetRangeToDefault();
    }

    public override void Update()
    {
        if (!_playing)
            return;
        double frameDt = Math.Clamp(ImGui.GetIO().DeltaTime, 0, 0.1);
        double budget = _simSpeed * frameDt;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < _maxStepsPerFrame && budget > 1e-15 && sw.Elapsed.TotalMilliseconds < 30; i++)
        {
            double dt = Math.Min(_stepDt, budget);
            budget -= dt;
            if (!StepSim(dt))
                break;
        }
    }

    public override void Render()
    {
        RenderFramebuffer();
        _viewport.BlitToWindow(Width, Height);
        HandleViewportMouse();
        DrawViewportOverlays();
        DrawControlPanel();
        DrawOverlayPanel();
        DrawInspectPanel();
        DrawLauncherPanel();
        DrawEventsPanel();
        DrawAuditPanel();
        DrawComponentsPanel();
    }

    public override void HandleEvent(SDL.Event ev)
    {
        if (ImGui.GetIO().WantCaptureKeyboard)
            return;
        if ((SDL.EventType)ev.Type != SDL.EventType.KeyDown || ev.Key.Repeat)
            return;
        if (ev.Key.Key == SDL.Keycode.Space)
            _playing = !_playing;
        else if (ev.Key.Key == SDL.Keycode.Period)
        {
            _playing = false;
            StepSim(_stepDt);
        }
    }

    public override void Dispose()
    {
        _viewport.Dispose();
        _sim.Dispose();
        base.Dispose();
    }

    // ------------------------------------------------------------ sim control

    /// <summary>Advance the sim by dt (through the scenario player if one is loaded). Returns false on failure.</summary>
    private bool StepSim(double dt)
    {
        if (_scenario != null && !_scenario.Finished)
            _lastStep = _scenario.StepOnce(_sim.SimTime + dt);
        else
            _lastStep = _sim.Step(dt);
        _audit.Record(_sim.ReadAudit());
        if (_lastStep.Status != StepStatus.Ok)
        {
            _playing = false;
            _status = $"Step failed at t={_sim.SimTime:G6} s.";
            return false;
        }
        return true;
    }

    private void SwitchHarness(int index)
    {
        _sim.Dispose();
        _harnessIndex = index;
        _sim = HarnessCatalog.Create(_harnessNames[index]);
        _sceneIndex = 0;
        if (_sim.Scenes.Count > 0)
            _sim.LoadScene(_sim.Scenes[0].Id);
        _scenario = null;
        AfterSceneLoaded();
        ResetLauncherForScene();
    }

    /// <summary>The sim's own scenes, then (if it can load them) the official metre-based v2 scenes.</summary>
    private int SceneCount => _sim.Scenes.Count + (_sim.SupportsSceneSpec ? _official.Count : 0);

    private string SceneLabel(int i) => i < _sim.Scenes.Count ? _sim.Scenes[i].Id : "v2: " + _official[i - _sim.Scenes.Count].Id;

    private string SceneDescription(int i) => i < _sim.Scenes.Count ? _sim.Scenes[i].Description : _official[i - _sim.Scenes.Count].Description;

    private void LoadScene(int index)
    {
        _sceneIndex = index;
        if (index < _sim.Scenes.Count) _sim.LoadScene(_sim.Scenes[index].Id);
        else if (!_sim.TryLoadSceneSpec(_official[index - _sim.Scenes.Count], out string? err))
            _status = "Could not load official scene: " + err;
        _scenario = null;
        AfterSceneLoaded();
        ResetLauncherForScene();
    }

    private void LoadScenarioFile(string path)
    {
        try
        {
            var sc = Scenario.Load(path);
            if (sc.Harness != null && !string.Equals(sc.Harness, _sim.Name, StringComparison.OrdinalIgnoreCase))
            {
                int hi = Array.FindIndex(_harnessNames, n => string.Equals(n, sc.Harness, StringComparison.OrdinalIgnoreCase));
                if (hi < 0) { _status = $"Scenario wants harness '{sc.Harness}', which is not registered."; return; }
                SwitchHarness(hi);
            }
            _scenario = new ScenarioPlayer(_sim, sc);
            for (int i = 0; i < SceneCount; i++)
                if (SceneLabel(i) == sc.Scene || SceneLabel(i) == "v2: " + sc.Scene) _sceneIndex = i;
            AfterSceneLoaded();
            if (sc.StepDtS is > 0) _stepDt = sc.StepDtS.Value;
            _status = $"Scenario '{sc.Name}' loaded: {sc.Events.Count} events over {sc.DurationS:G4} s.";
        }
        catch (Exception e)
        {
            _status = "Scenario load failed: " + e.Message;
        }
    }

    private void AfterSceneLoaded()
    {
        var g = _sim.Grid;
        if (g.Width > 0 && g.Height > 0 && (_framebuffer.Width != g.Width || _framebuffer.Height != g.Height))
            _framebuffer = new SimFramebuffer(g.Width, g.Height);
        _field = new float[Math.Max(1, g.CellCount)];
        _stepDt = _sim.SuggestedDt > 0 ? _sim.SuggestedDt : 0.01;
        _audit.Reset();
        _audit.Record(_sim.ReadAudit());
        _viewEventId = 0;
        _selectedCell = null;
        _wallAtLoad = _wall.Elapsed.TotalSeconds;
        if (!IsOverlayAvailable(_overlay))
            _overlay = OverlayKind.Material;
        if (_sim.CurrentSceneId != null)
        {
            for (int i = 0; i < _sim.Scenes.Count; i++)
                if (_sim.Scenes[i].Id == _sim.CurrentSceneId) { _sceneIndex = i; break; }
        }
        ResetLauncherForScene();
    }

    private bool IsOverlayAvailable(OverlayKind k)
    {
        foreach (var o in _sim.SupportedOverlays)
            if (o == k) return true;
        return false;
    }

    // ------------------------------------------------------------- rendering

    private FrameSnapshot? ViewedFrame => _viewEventId > 0 ? _sim.GetEventFrame(_viewEventId, _viewWhich) : null;

    private void RenderFramebuffer()
    {
        var g = _sim.Grid;
        if (g.CellCount <= 0)
            return;
        bool ok;
        var frame = ViewedFrame;
        if (frame != null)
        {
            var src = _overlay is OverlayKind.ChunkDebug ? OverlayKind.Material : _overlay;
            ok = frame.Overlays.TryGetValue(src, out var data) && data.Length >= g.CellCount;
            if (ok) data.AsSpan(0, g.CellCount).CopyTo(_field);
            else if (src == OverlayKind.Dust) { Array.Clear(_field); ok = true; } // frames store Dust only once there is dust
        }
        else
        {
            ok = _sim.ReadOverlay(_overlay, _field);
        }
        if (!ok)
        {
            Array.Fill(_field, float.NaN);
        }
        if (_autoRange && !OverlayColorizer.IsCategorical(_overlay))
        {
            double mn = double.MaxValue, mx = double.MinValue;
            foreach (float v in _field)
            {
                if (!float.IsFinite(v)) continue;
                mn = Math.Min(mn, v); mx = Math.Max(mx, v);
            }
            if (mn <= mx) { _rangeMin = mn; _rangeMax = mx > mn ? mx : mn + 1; }
        }
        if (_overlay == OverlayKind.Dust && ok)
        {
            // dust is drawn see-through over the material view
            _dustField = _dustField.Length == g.CellCount ? _dustField : new float[g.CellCount];
            _field.AsSpan(0, g.CellCount).CopyTo(_dustField);
            bool matOk = frame != null
                ? frame.Overlays.TryGetValue(OverlayKind.Material, out var md) && md.Length >= g.CellCount && md.AsSpan(0, g.CellCount).TryCopyTo(_field)
                : _sim.ReadOverlay(OverlayKind.Material, _field);
            if (!matOk) Array.Fill(_field, 0f);
            OverlayColorizer.Render(OverlayKind.Material, _field.AsSpan(0, g.CellCount), _sim.Materials, 0, 1, false, _framebuffer.Pixels);
            OverlayColorizer.BlendDust(_dustField, _sim.Materials, _framebuffer.Pixels);
            _dustField.CopyTo(_field, 0); // hover readout shows the dust value
        }
        else
            OverlayColorizer.Render(_overlay, _field.AsSpan(0, g.CellCount), _sim.Materials, _rangeMin, _rangeMax, _useLog, _framebuffer.Pixels);
        _viewport.Upload(_framebuffer);
    }

    private Vector4 Dest => _viewport.LastDestRect;

    private Vector2 CellToScreen(double cx, double cy)
    {
        var d = Dest;
        var g = _sim.Grid;
        return new Vector2(d.X + (float)(cx / g.Width) * d.Z, d.Y + (float)(cy / g.Height) * d.W);
    }

    private Vector2 WorldToScreen(double wx, double wy)
    {
        var (cx, cy) = _sim.Grid.WorldToCell(wx, wy);
        return CellToScreen(cx, cy);
    }

    private (double X, double Y) ScreenToWorld(Vector2 p)
    {
        var d = Dest;
        var g = _sim.Grid;
        double cx = (p.X - d.X) / d.Z * g.Width, cy = (p.Y - d.Y) / d.W * g.Height;
        return (g.OriginXM + cx * g.CellSizeM, g.OriginYM + (g.Height - cy) * g.CellSizeM);
    }

    private (int X, int Y)? ScreenToCell(Vector2 p)
    {
        var d = Dest;
        if (d.Z <= 0 || d.W <= 0) return null;
        var g = _sim.Grid;
        int cx = (int)Math.Floor((p.X - d.X) / d.Z * g.Width), cy = (int)Math.Floor((p.Y - d.Y) / d.W * g.Height);
        return cx >= 0 && cy >= 0 && cx < g.Width && cy < g.Height ? (cx, cy) : null;
    }

    private void HandleViewportMouse()
    {
        var io = ImGui.GetIO();
        _hoverCell = null;
        if (io.WantCaptureMouse)
            return;
        var mouse = ImGui.GetMousePos();
        _hoverCell = ScreenToCell(mouse);

        if (_hoverCell is { } hc)
        {
            ImGui.BeginTooltip();
            ImGui.Text($"cell ({hc.X}, {hc.Y})  {FormatOverlayValue(hc.X, hc.Y)}");
            ImGui.EndTooltip();
        }

        switch (_tool)
        {
            case Tool.Inspect:
                if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && _hoverCell != null)
                    _selectedCell = _hoverCell;
                break;
            case Tool.Brush:
                if (_hoverCell is { } c && ViewedFrame == null && (ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseClicked(ImGuiMouseButton.Left)))
                    ApplyBrush(c.X, c.Y);
                break;
            case Tool.Aim:
                if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                    AimPrimary(ScreenToWorld(mouse));
                else if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                    AimSecondary(ScreenToWorld(mouse));
                break;
        }
    }

    private string FormatOverlayValue(int x, int y)
    {
        var g = _sim.Grid;
        int i = y * g.Width + x;
        if (i < 0 || i >= _field.Length) return "";
        float v = _field[i];
        return _overlay switch
        {
            OverlayKind.Material or OverlayKind.ChunkDebug => $"material {MaterialName((int)v)}",
            OverlayKind.ComponentId => $"component {(int)v}",
            OverlayKind.Dust => v > 0 ? $"dust {MaterialName((int)v)} ~{OverlayColorizer.DustConcentration(v):G2} kg/m^3" : "no dust",
            _ => float.IsNaN(v) ? $"{_overlay}: n/a" : $"{_overlay}: {v:G5} {_sim.DescribeOverlay(_overlay).Units}",
        };
    }

    private string MaterialName(int id)
    {
        foreach (var m in _sim.Materials)
            if (m.Id == id) return $"{m.Name} ({id})";
        return id.ToString();
    }

    private void DrawViewportOverlays()
    {
        var dl = ImGui.GetBackgroundDrawList();
        var d = Dest;
        if (d.Z <= 0) return;
        dl.AddRect(new Vector2(d.X, d.Y), new Vector2(d.X + d.Z, d.Y + d.W), Col(90, 90, 110));

        _rects.Clear();
        var frame = ViewedFrame;
        if (frame != null) _rects.AddRange(frame.Rects);
        else _sim.ReadDebugRects(_rects);
        bool debugView = _overlay == OverlayKind.ChunkDebug;
        foreach (var r in _rects)
        {
            bool show = r.Kind switch
            {
                DebugRectKind.ChunkAwake or DebugRectKind.ChunkSleeping => _showChunks || debugView,
                DebugRectKind.DirtyRect => _showDirty || debugView,
                DebugRectKind.EventFrame => _showFrames || debugView,
                _ => false,
            };
            if (!show) continue;
            var (cr, cg, cb) = OverlayColorizer.RectColor(r.Kind);
            var a = CellToScreen(r.X, r.Y);
            var b = CellToScreen(r.X + r.W, r.Y + r.H);
            dl.AddRect(a, b, Col(cr, cg, cb), 0, ImDrawFlags.None, r.Kind == DebugRectKind.EventFrame ? 2f : 1f);
            if (r.Kind == DebugRectKind.EventFrame)
                dl.AddText(a + new Vector2(3, 2), Col(cr, cg, cb), $"event {r.Id}");
        }

        if (_selectedCell is { } s)
            dl.AddRect(CellToScreen(s.X, s.Y), CellToScreen(s.X + 1, s.Y + 1), Col(255, 255, 255), 0, ImDrawFlags.None, 2f);

        if (_tool == Tool.Brush && _hoverCell is { } h)
        {
            var c = CellToScreen(h.X + 0.5, h.Y + 0.5);
            float rad = (_brushRadius + 0.5f) * d.Z / _sim.Grid.Width;
            dl.AddCircle(c, Math.Max(rad, 2f), Col(255, 255, 255, 180), 32, 1.5f);
        }

        if (_showPreview)
            DrawLaunchPreview(dl);
        DrawBodyMarkers(dl);

        string label = frame != null
            ? $"VIEWING event {_viewEventId} {_viewWhich.ToString().ToUpperInvariant()} frame at t = {frame.SimTime:G6} s"
            : $"LIVE  t = {_sim.SimTime:G6} s";
        dl.AddText(new Vector2(d.X + 6, d.Y + 4), frame != null ? Col(255, 120, 220) : Col(220, 220, 220), label);
    }

    private static uint Col(int r, int g, int b, int a = 255) =>
        ImGui.GetColorU32(new Vector4(r / 255f, g / 255f, b / 255f, a / 255f));

    // ----------------------------------------------------------- run panel

    private void DrawControlPanel()
    {
        ImGui.SetNextWindowPos(new Vector2(10, 10), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(360, 330), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Sim"))
        {
            ImGui.End();
            return;
        }

        int hi = _harnessIndex;
        if (ImGui.Combo("Harness", ref hi, _harnessNames, _harnessNames.Length) && hi != _harnessIndex)
            SwitchHarness(hi);

        var scenes = new string[SceneCount];
        for (int i = 0; i < scenes.Length; i++) scenes[i] = SceneLabel(i);
        if (scenes.Length > 0)
        {
            int si = Math.Min(_sceneIndex, scenes.Length - 1);
            if (ImGui.Combo("Scene", ref si, scenes, scenes.Length)) _sceneIndex = si;
            if (ImGui.Button("Load / reset scene")) LoadScene(_sceneIndex);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(SceneDescription(Math.Min(_sceneIndex, scenes.Length - 1)));
        }
        ImGui.InputText("Scenario", ref _scenarioPath, 512);
        if (ImGui.Button("Load scenario")) LoadScenarioFile(_scenarioPath);
        if (_scenario != null)
        {
            ImGui.SameLine();
            ImGui.Text($"{_scenario.Scenario.Name}: {(_scenario.Finished ? "done" : $"to {_scenario.Scenario.DurationS:G4} s")}");
        }

        ImGui.Separator();
        if (ImGui.Button(_playing ? "Pause" : "Play")) _playing = !_playing;
        ImGui.SameLine();
        if (ImGui.Button("Step")) { _playing = false; StepSim(_stepDt); }
        ImGui.SameLine();
        if (ImGui.Button("Step x10")) { _playing = false; for (int i = 0; i < 10 && StepSim(_stepDt); i++) { } }

        ImGui.InputDouble("Step dt (s)", ref _stepDt, 0, 0, "%.6g");
        if (_stepDt <= 0) _stepDt = 1e-6;
        ImGui.SameLine();
        if (ImGui.SmallButton("sim")) _stepDt = _sim.SuggestedDt;
        float logSpeed = (float)Math.Log10(_simSpeed);
        if (ImGui.SliderFloat("Speed (log10 sim s / wall s)", ref logSpeed, -7f, 3f, "%.2f"))
            _simSpeed = Math.Pow(10, logSpeed);
        ImGui.Text($"= {_simSpeed:G3} sim s per wall s");
        ImGui.SliderInt("Max steps / frame", ref _maxStepsPerFrame, 1, 1000);

        ImGui.Separator();
        ImGui.Text($"Sim time:  {_sim.SimTime:G8} s");
        ImGui.Text($"Wall time: {_wall.Elapsed.TotalSeconds - _wallAtLoad:F1} s since load");
        ImGui.Text($"Last step: {_lastStep.SubSteps} sub-steps, min dt {_lastStep.MinDtS:G4} s");
        ImGui.Text($"Grid: {_sim.Grid.Width} x {_sim.Grid.Height} cells @ {_sim.Grid.CellSizeM:G4} m");
        if (_status.Length > 0) ImGui.TextWrapped(_status);
        ImGui.TextDisabled("Space: play/pause    .: step");
        ImGui.End();
    }

    private string _scenarioPath = "scenarios/stub/stub-bullet-hull.json";
}

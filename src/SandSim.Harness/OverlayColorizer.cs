using System;
using System.Collections.Generic;

namespace SandSim.Core.Harness;

/// <summary>
/// Turns overlay arrays into RGBA8 pixels (one pixel per cell, same layout as
/// SimFramebuffer). Shared by the viewer and the headless runner so both use
/// the same colour scales.
/// </summary>
public static class OverlayColorizer
{
    /// <summary>Colour for NaN / no data / vacuum in continuous overlays.</summary>
    public static readonly (byte R, byte G, byte B) NoData = (12, 12, 16);

    /// <summary>Default fixed ranges so pictures from different sims compare.</summary>
    public static (double Min, double Max, bool Log) DefaultRange(OverlayKind kind) => kind switch
    {
        OverlayKind.Temperature => (200, 3000, false),
        OverlayKind.Pressure => (1, 1e7, true),
        OverlayKind.Density => (0.01, 20000, true),
        OverlayKind.Damage => (0, 1, false),
        OverlayKind.Speed => (0.01, 3000, true),
        OverlayKind.Dust => (DustMinKgM3, DustMaxKgM3, true),
        _ => (0, 1, false),
    };

    public static bool IsCategorical(OverlayKind kind) =>
        kind is OverlayKind.Material or OverlayKind.ComponentId or OverlayKind.BodyId or OverlayKind.ChunkDebug;

    /// <summary>Colourise <paramref name="values"/> into <paramref name="rgba"/> (length values.Length * 4).</summary>
    public static void Render(OverlayKind kind, ReadOnlySpan<float> values, IReadOnlyList<MaterialInfo> materials,
        double min, double max, bool log, Span<byte> rgba)
    {
        if (rgba.Length < values.Length * 4)
            throw new ArgumentException("RGBA buffer too small.", nameof(rgba));

        var palette = BuildMaterialPalette(materials);
        for (int i = 0; i < values.Length; i++)
        {
            float v = values[i];
            (byte r, byte g, byte b) c;
            switch (kind)
            {
                case OverlayKind.Material:
                    c = MaterialColor(palette, v);
                    break;
                case OverlayKind.ChunkDebug:
                    var m = MaterialColor(palette, v);
                    c = ((byte)(m.r / 3), (byte)(m.g / 3), (byte)(m.b / 3));
                    break;
                case OverlayKind.Dust:
                {
                    // standalone: the dust colour over the no-data backdrop; BlendDust puts it over another view
                    var (id, a) = DecodeDust(v);
                    (byte r, byte g, byte b) d = id > 0 ? MaterialColor(palette, id) : NoData;
                    c = ((byte)(NoData.R + (d.r - NoData.R) * a), (byte)(NoData.G + (d.g - NoData.G) * a), (byte)(NoData.B + (d.b - NoData.B) * a));
                    break;
                }
                case OverlayKind.ComponentId:
                case OverlayKind.BodyId:
                    c = float.IsNaN(v) || v <= 0 ? ((byte)40, (byte)40, (byte)44) : CategoryColor((int)v);
                    break;
                default:
                    c = float.IsNaN(v) ? NoData : Ramp(Normalise(v, min, max, log), kind == OverlayKind.Damage);
                    break;
            }
            int o = i * 4;
            rgba[o] = c.r; rgba[o + 1] = c.g; rgba[o + 2] = c.b; rgba[o + 3] = 255;
        }
    }

    // ------------------------------------------------------------------ dust
    // The Dust overlay packs two things into one float per cell: the whole part is the material id of the dust that
    // dominates the cell (by mass), the fraction is its opacity 0..0.999, from the total suspended dust concentration
    // on a log scale between DustMinKgM3 (invisible) and DustMaxKgM3 (as opaque as dust gets). 0 = no dust.

    /// <summary>Dust concentration that starts to show (kg of dust per m^3 of cell).</summary>
    public const double DustMinKgM3 = 1e-4;
    /// <summary>Dust concentration drawn at full opacity.</summary>
    public const double DustMaxKgM3 = 10;
    /// <summary>Opacity at DustMaxKgM3 (a thick cloud still lets a little of the scene behind show).</summary>
    public const double DustMaxAlpha = 0.92;

    /// <summary>Pack a dust material id and a concentration (kg/m^3) into one Dust overlay value.</summary>
    public static float EncodeDust(int materialId, double kgPerM3)
    {
        if (materialId <= 0 || !(kgPerM3 > DustMinKgM3)) return 0f;
        double t = Normalise(kgPerM3, DustMinKgM3, DustMaxKgM3, true);
        return materialId + (float)Math.Min(t, 0.999);
    }

    /// <summary>Unpack a Dust overlay value: (material id, opacity 0..DustMaxAlpha).</summary>
    public static (int Id, double Alpha) DecodeDust(float v)
    {
        if (!(v > 0)) return (0, 0);
        int id = (int)v;
        return (id, Math.Clamp(v - id, 0, 1) / 0.999 * DustMaxAlpha);
    }

    /// <summary>Concentration (kg/m^3) a Dust overlay value stands for (approximate: the opacity is quantised by float precision).</summary>
    public static double DustConcentration(float v)
    {
        if (!(v > 0)) return 0;
        int id = (int)v;
        return Denormalise(Math.Clamp((v - id) / 0.999, 0, 1), DustMinKgM3, DustMaxKgM3, true);
    }

    /// <summary>Alpha-blend a Dust overlay over an RGBA image already drawn (e.g. the Material view), cell for cell.
    /// Each dusty cell is mixed toward its dust material's colour by the dust opacity.</summary>
    public static void BlendDust(ReadOnlySpan<float> dust, IReadOnlyList<MaterialInfo> materials, Span<byte> rgba)
    {
        if (rgba.Length < dust.Length * 4)
            throw new ArgumentException("RGBA buffer too small.", nameof(rgba));
        Dictionary<int, (byte, byte, byte)>? palette = null;
        for (int i = 0; i < dust.Length; i++)
        {
            var (id, a) = DecodeDust(dust[i]);
            if (id <= 0 || a <= 0) continue;
            palette ??= BuildMaterialPalette(materials);
            var d = MaterialColor(palette, id);
            int o = i * 4;
            rgba[o] = (byte)(rgba[o] + (d.r - rgba[o]) * a);
            rgba[o + 1] = (byte)(rgba[o + 1] + (d.g - rgba[o + 1]) * a);
            rgba[o + 2] = (byte)(rgba[o + 2] + (d.b - rgba[o + 2]) * a);
        }
    }

    public static double Normalise(double v, double min, double max, bool log)
    {
        if (log)
        {
            double lmin = Math.Log10(Math.Max(min, 1e-30)), lmax = Math.Log10(Math.Max(max, 1e-30));
            double lv = Math.Log10(Math.Max(v, 1e-30));
            return lmax > lmin ? Math.Clamp((lv - lmin) / (lmax - lmin), 0, 1) : 0;
        }
        return max > min ? Math.Clamp((v - min) / (max - min), 0, 1) : 0;
    }

    /// <summary>Inverse of Normalise, for legend tick labels.</summary>
    public static double Denormalise(double t, double min, double max, bool log)
    {
        if (log)
        {
            double lmin = Math.Log10(Math.Max(min, 1e-30)), lmax = Math.Log10(Math.Max(max, 1e-30));
            return Math.Pow(10, lmin + t * (lmax - lmin));
        }
        return min + t * (max - min);
    }

    private static readonly (double t, byte r, byte g, byte b)[] Heat =
    {
        (0.00, 0, 0, 4), (0.15, 40, 11, 84), (0.35, 120, 28, 109), (0.55, 196, 60, 78),
        (0.75, 245, 125, 21), (0.90, 250, 200, 50), (1.00, 252, 255, 164),
    };

    private static readonly (double t, byte r, byte g, byte b)[] Damage =
    {
        (0.0, 30, 70, 40), (0.3, 120, 170, 60), (0.6, 240, 200, 40), (1.0, 220, 30, 30),
    };

    /// <summary>Colour for a normalised value 0..1 (inferno-like, or green→red for damage).</summary>
    public static (byte r, byte g, byte b) Ramp(double t, bool damage = false)
    {
        var stops = damage ? Damage : Heat;
        if (t <= stops[0].t) return (stops[0].r, stops[0].g, stops[0].b);
        for (int i = 1; i < stops.Length; i++)
        {
            if (t <= stops[i].t)
            {
                var a = stops[i - 1];
                var b = stops[i];
                double f = (t - a.t) / (b.t - a.t);
                return ((byte)(a.r + (b.r - a.r) * f), (byte)(a.g + (b.g - a.g) * f), (byte)(a.b + (b.b - a.b) * f));
            }
        }
        var l = stops[^1];
        return (l.r, l.g, l.b);
    }

    /// <summary>Stable distinct colour per category id.</summary>
    public static (byte r, byte g, byte b) CategoryColor(int id)
    {
        uint h = (uint)id * 2654435761u;
        double hue = (h % 360) / 360.0;
        return Hsv(hue, 0.65, 0.95);
    }

    private static (byte, byte, byte) Hsv(double h, double s, double v)
    {
        double i = Math.Floor(h * 6), f = h * 6 - i, p = v * (1 - s), q = v * (1 - f * s), t = v * (1 - (1 - f) * s);
        (double r, double g, double b) = ((int)i % 6) switch
        {
            0 => (v, t, p), 1 => (q, v, p), 2 => (p, v, t), 3 => (p, q, v), 4 => (t, p, v), _ => (v, p, q),
        };
        return ((byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
    }

    private static Dictionary<int, (byte, byte, byte)> BuildMaterialPalette(IReadOnlyList<MaterialInfo> materials)
    {
        var d = new Dictionary<int, (byte, byte, byte)>(materials.Count);
        foreach (var m in materials)
            d[m.Id] = (m.R, m.G, m.B);
        return d;
    }

    private static (byte r, byte g, byte b) MaterialColor(Dictionary<int, (byte, byte, byte)> palette, float v)
    {
        if (float.IsNaN(v) || v <= 0)
            return palette.TryGetValue(0, out var vac) ? vac : ((byte)0, (byte)0, (byte)0);
        return palette.TryGetValue((int)v, out var c) ? c : CategoryColor((int)v);
    }

    public static (byte r, byte g, byte b) RectColor(DebugRectKind kind) => kind switch
    {
        DebugRectKind.ChunkAwake => (80, 200, 255),
        DebugRectKind.ChunkSleeping => (60, 60, 80),
        DebugRectKind.DirtyRect => (255, 230, 60),
        DebugRectKind.EventFrame => (255, 60, 200),
        DebugRectKind.RefinedWindow => (60, 255, 120),
        _ => (255, 255, 255),
    };

    /// <summary>Draw rectangle outlines into an RGBA image of width x height pixels at <paramref name="scale"/> px per cell.</summary>
    public static void DrawRects(IEnumerable<DebugRect> rects, Span<byte> rgba, int width, int height, int scale)
    {
        foreach (var r in rects)
        {
            var (cr, cg, cb) = RectColor(r.Kind);
            int x0 = r.X * scale, y0 = r.Y * scale, x1 = (r.X + r.W) * scale - 1, y1 = (r.Y + r.H) * scale - 1;
            for (int x = x0; x <= x1; x++) { Put(rgba, width, height, x, y0, cr, cg, cb); Put(rgba, width, height, x, y1, cr, cg, cb); }
            for (int y = y0; y <= y1; y++) { Put(rgba, width, height, x0, y, cr, cg, cb); Put(rgba, width, height, x1, y, cr, cg, cb); }
        }
    }

    private static void Put(Span<byte> rgba, int w, int h, int x, int y, byte r, byte g, byte b)
    {
        if ((uint)x >= (uint)w || (uint)y >= (uint)h) return;
        int o = (y * w + x) * 4;
        rgba[o] = r; rgba[o + 1] = g; rgba[o + 2] = b; rgba[o + 3] = 255;
    }

    /// <summary>Nearest-neighbour upscale of an RGBA image.</summary>
    public static byte[] Upscale(ReadOnlySpan<byte> rgba, int width, int height, int scale)
    {
        if (scale <= 1)
            return rgba.ToArray();
        int w2 = width * scale, h2 = height * scale;
        var dst = new byte[w2 * h2 * 4];
        for (int y = 0; y < h2; y++)
        {
            int sy = y / scale;
            for (int x = 0; x < w2; x++)
            {
                int s = (sy * width + x / scale) * 4, d = (y * w2 + x) * 4;
                dst[d] = rgba[s]; dst[d + 1] = rgba[s + 1]; dst[d + 2] = rgba[s + 2]; dst[d + 3] = rgba[s + 3];
            }
        }
        return dst;
    }
}

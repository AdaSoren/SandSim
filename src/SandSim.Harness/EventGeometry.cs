using System;
using System.Collections.Generic;

namespace SandSim.Core.Harness;

/// <summary>
/// Shared, sim-independent reading of event specs: where a projectile starts,
/// its velocity and outline, a laser's beam polygon, a blast's disc. Used by
/// the viewer preview, the stub, and (optionally) model adapters, so every sim
/// reads a spec the same way.
/// </summary>
public static class EventGeometry
{
    public const double DegToRad = Math.PI / 180.0;

    public static (double X, double Y) Direction(double deg) => (Math.Cos(deg * DegToRad), Math.Sin(deg * DegToRad));

    /// <summary>Start position (world metres) of a projectile at launch.</summary>
    public static (double X, double Y) ProjectileStart(ProjectileSpec p)
    {
        var (dx, dy) = Direction(p.DirectionDeg);
        double back = p.Start switch
        {
            StartMode.Position => double.NaN,
            StartMode.DistanceBeforeTarget => p.StartDistanceM,
            StartMode.TimeBeforeTarget => p.SpeedMs * p.TimeToTargetS,
            _ => 0,
        };
        if (double.IsNaN(back))
            return (p.StartXM, p.StartYM);
        return (p.TargetXM - dx * back, p.TargetYM - dy * back);
    }

    /// <summary>
    /// Largest start distance that keeps the projectile's start point inside the
    /// scene, backing up from the target against the direction of travel.
    /// Returns 0 if the target is already on or outside that edge. If the
    /// direction is degenerate, returns the scene diagonal.
    /// </summary>
    public static double MaxDistanceBeforeTargetInside(ProjectileSpec p, in GridInfo g) =>
        MaxDistanceBeforeTargetInside(p.TargetXM, p.TargetYM, p.DirectionDeg, g);

    public static double MaxDistanceBeforeTargetInside(double targetXM, double targetYM, double directionDeg, in GridInfo g)
    {
        var (dx, dy) = Direction(directionDeg);
        double diag = Math.Sqrt(g.WidthM * g.WidthM + g.HeightM * g.HeightM);
        const double eps = 1e-12;
        double max = double.PositiveInfinity;
        double x0 = g.OriginXM, y0 = g.OriginYM, x1 = x0 + g.WidthM, y1 = y0 + g.HeightM;
        if (Math.Abs(dx) > eps) max = Math.Min(max, dx > 0 ? (targetXM - x0) / dx : (targetXM - x1) / dx);
        if (Math.Abs(dy) > eps) max = Math.Min(max, dy > 0 ? (targetYM - y0) / dy : (targetYM - y1) / dy);
        if (!double.IsFinite(max)) return diag;
        return Math.Max(0, max);
    }

    /// <summary>Velocity vector, m/s.</summary>
    public static (double X, double Y) ProjectileVelocity(ProjectileSpec p)
    {
        var (dx, dy) = Direction(p.DirectionDeg);
        return (dx * p.SpeedMs, dy * p.SpeedMs);
    }

    /// <summary>Outline in local metres (+x = direction of travel, before OrientationDeg).</summary>
    public static List<(double X, double Y)> LocalOutline(ProjectileSpec p, int circleSegments = 24)
    {
        var pts = new List<(double, double)>();
        switch (p.Shape)
        {
            case ProjectileShape.Circle:
                for (int i = 0; i < circleSegments; i++)
                {
                    double a = 2 * Math.PI * i / circleSegments;
                    pts.Add((Math.Cos(a) * p.RadiusM, Math.Sin(a) * p.RadiusM));
                }
                break;
            case ProjectileShape.Rectangle:
            case ProjectileShape.Rod:
                double hl = p.LengthM * 0.5, hw = p.WidthM * 0.5;
                pts.Add((-hl, -hw)); pts.Add((hl, -hw)); pts.Add((hl, hw)); pts.Add((-hl, hw));
                break;
            case ProjectileShape.Polygon:
                foreach (var v in p.Vertices)
                {
                    if (v.Length >= 2)
                        pts.Add((v[0], v[1]));
                }
                break;
        }
        return pts;
    }

    /// <summary>Outline in world metres at a given centre position (rotation = direction + orientation + spin * t).</summary>
    public static List<(double X, double Y)> WorldOutline(ProjectileSpec p, double cx, double cy, double extraRotationRad = 0)
    {
        double rot = (p.DirectionDeg + p.OrientationDeg) * DegToRad + extraRotationRad;
        double c = Math.Cos(rot), s = Math.Sin(rot);
        var local = LocalOutline(p);
        var world = new List<(double, double)>(local.Count);
        foreach (var (x, y) in local)
            world.Add((cx + x * c - y * s, cy + x * s + y * c));
        return world;
    }

    /// <summary>Area of the 2D outline, m^2.</summary>
    public static double Area(ProjectileSpec p)
    {
        if (p.Shape == ProjectileShape.Circle)
            return Math.PI * p.RadiusM * p.RadiusM;
        return Math.Abs(SignedArea(LocalOutline(p)));
    }

    /// <summary>Mass: explicit MassKg, else area x thickness x density (density from spec or the sim's value).</summary>
    public static double Mass(ProjectileSpec p, double simDensityKgM3, double defaultThicknessM)
    {
        if (p.MassKg is double m)
            return m;
        double rho = p.DensityKgM3 ?? simDensityKgM3;
        return Area(p) * (p.ThicknessM ?? defaultThicknessM) * rho;
    }

    public static double KineticEnergy(ProjectileSpec p, double massKg, double momentOfInertia = 0) =>
        0.5 * massKg * p.SpeedMs * p.SpeedMs + 0.5 * momentOfInertia * p.SpinRadS * p.SpinRadS;

    /// <summary>Beam end point: RangeM, or where the ray leaves the grid.</summary>
    public static (double X, double Y) LaserEnd(LaserSpec l, GridInfo grid)
    {
        var (dx, dy) = Direction(l.DirectionDeg);
        double range = l.RangeM ?? RayExitDistance(l.OriginXM, l.OriginYM, dx, dy, grid);
        return (l.OriginXM + dx * range, l.OriginYM + dy * range);
    }

    /// <summary>Beam as a quad (world metres): origin-left, end-left, end-right, origin-right.</summary>
    public static (double X, double Y)[] LaserQuad(LaserSpec l, GridInfo grid)
    {
        var (dx, dy) = Direction(l.DirectionDeg);
        var (ex, ey) = LaserEnd(l, grid);
        double hw = Math.Max(l.BeamWidthM, grid.CellSizeM) * 0.5;
        double nx = -dy * hw, ny = dx * hw;
        return new[] { (l.OriginXM + nx, l.OriginYM + ny), (ex + nx, ey + ny), (ex - nx, ey - ny), (l.OriginXM - nx, l.OriginYM - ny) };
    }

    /// <summary>Distance along a ray from a point until it leaves the grid rectangle (0 if already outside and moving away).</summary>
    public static double RayExitDistance(double ox, double oy, double dx, double dy, GridInfo g)
    {
        double x0 = g.OriginXM, x1 = g.OriginXM + g.WidthM, y0 = g.OriginYM, y1 = g.OriginYM + g.HeightM;
        double tmin = 0, tmax = double.PositiveInfinity;
        if (!Slab(ox, dx, x0, x1, ref tmin, ref tmax) || !Slab(oy, dy, y0, y1, ref tmin, ref tmax))
            return 0;
        return double.IsPositiveInfinity(tmax) ? 0 : tmax;
    }

    private static bool Slab(double o, double d, double lo, double hi, ref double tmin, ref double tmax)
    {
        if (Math.Abs(d) < 1e-15)
            return o >= lo && o <= hi;
        double t0 = (lo - o) / d, t1 = (hi - o) / d;
        if (t0 > t1) (t0, t1) = (t1, t0);
        tmin = Math.Max(tmin, t0);
        tmax = Math.Min(tmax, t1);
        return tmin <= tmax;
    }

    public static double SignedArea(IReadOnlyList<(double X, double Y)> poly)
    {
        double a = 0;
        for (int i = 0; i < poly.Count; i++)
        {
            var (x0, y0) = poly[i];
            var (x1, y1) = poly[(i + 1) % poly.Count];
            a += x0 * y1 - x1 * y0;
        }
        return a * 0.5;
    }

    public static bool PointInPolygon(IReadOnlyList<(double X, double Y)> poly, double px, double py)
    {
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var (xi, yi) = poly[i];
            var (xj, yj) = poly[j];
            if ((yi > py) != (yj > py) && px < (xj - xi) * (py - yi) / (yj - yi) + xi)
                inside = !inside;
        }
        return inside;
    }

    /// <summary>View-grid cells whose centres lie inside a world polygon.</summary>
    public static void CellsInPolygon(IReadOnlyList<(double X, double Y)> poly, GridInfo g, List<(int X, int Y)> dest)
    {
        if (poly.Count < 3)
            return;
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var (x, y) in poly)
        {
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
        }
        var (cx0, cy1) = g.WorldToCell(minX, minY);
        var (cx1, cy0) = g.WorldToCell(maxX, maxY);
        int ix0 = Math.Max(0, (int)Math.Floor(cx0)), ix1 = Math.Min(g.Width - 1, (int)Math.Ceiling(cx1));
        int iy0 = Math.Max(0, (int)Math.Floor(cy0)), iy1 = Math.Min(g.Height - 1, (int)Math.Ceiling(cy1));
        for (int y = iy0; y <= iy1; y++)
        {
            for (int x = ix0; x <= ix1; x++)
            {
                var (wx, wy) = g.CellCentreToWorld(x, y);
                if (PointInPolygon(poly, wx, wy))
                    dest.Add((x, y));
            }
        }
    }

    /// <summary>How large the projectile is in its thinnest extent, metres.</summary>
    public static double MinExtentM(ProjectileSpec p) => p.Shape switch
    {
        ProjectileShape.Circle => 2 * p.RadiusM,
        ProjectileShape.Rectangle or ProjectileShape.Rod => Math.Min(p.LengthM, p.WidthM),
        _ => Math.Sqrt(Math.Max(Area(p), 0)),
    };

    /// <summary>
    /// Rasterise a projectile onto the view grid and, if that yields no (or too few) cells, explain why.
    /// Distinguishes "start is off the grid" from "the body is smaller than a cell" — both used to look the same.
    /// </summary>
    public static ProjectilePlacement Place(ProjectileSpec p, GridInfo g)
    {
        var (sx, sy) = ProjectileStart(p);
        var cells = new List<(int X, int Y)>();
        var outline = WorldOutline(p, sx, sy);
        CellsInPolygon(outline, g, cells);
        string? problem = Diagnose(p, g, sx, sy, outline, cells);
        return new ProjectilePlacement(sx, sy, cells, problem);
    }

    public static string? Diagnose(ProjectileSpec p, GridInfo g, double sx, double sy,
        IReadOnlyList<(double X, double Y)> outline, IReadOnlyList<(int X, int Y)> cells)
    {
        double area = Area(p);
        double cellArea = g.CellSizeM * g.CellSizeM;
        string cell = $"{g.CellSizeM * 100:0.##} cm";
        string bounds = $"{g.OriginXM:G4}–{g.OriginXM + g.WidthM:G4} × {g.OriginYM:G4}–{g.OriginYM + g.HeightM:G4} m";
        bool startIn = g.TryWorldToCellIndex(sx, sy, out _, out _);
        bool overlaps = OverlapsGrid(outline, g);
        if (cells.Count == 0)
        {
            if (!startIn || !overlaps)
                return $"Projectile start ({sx:G4}, {sy:G4}) m is outside the scene ({bounds}, cell size {cell}). " +
                       "Move the start onto the grid, or reduce the distance before the target.";
            if (area < 0.5 * cellArea || MinExtentM(p) < g.CellSizeM)
                return $"Projectile is smaller than one cell ({cell}). Increase the size to at least 2–3 cells across. " +
                       "Before Phase 6 a sim may refuse a sub-cell projectile; from Phase 6 on it should refine around the path instead. " +
                       "This scene is a uniform grid and cannot subdivide below its cell size.";
            return $"No cell centres fall inside the projectile outline (cell size {cell}). " +
                   "The shape may sit on a seam or be thinner than a cell in one dimension; nudge the start or increase the size.";
        }
        if (cells.Count * cellArea < 0.5 * area)
            return $"Projectile start is partly outside the scene (only {cells.Count} cells are on the grid). Scene is {bounds}, cell size {cell}.";
        return null;
    }

    private static bool OverlapsGrid(IReadOnlyList<(double X, double Y)> outline, GridInfo g)
    {
        if (outline.Count == 0) return false;
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var (x, y) in outline)
        {
            if (x < minX) minX = x; if (x > maxX) maxX = x;
            if (y < minY) minY = y; if (y > maxY) maxY = y;
        }
        return maxX > g.OriginXM && minX < g.OriginXM + g.WidthM && maxY > g.OriginYM && minY < g.OriginYM + g.HeightM;
    }
}

/// <summary>Result of <see cref="EventGeometry.Place"/>.</summary>
public readonly record struct ProjectilePlacement(double StartX, double StartY, List<(int X, int Y)> Cells, string? Problem);

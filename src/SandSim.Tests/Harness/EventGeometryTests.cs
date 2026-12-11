using System;
using SandSim.Core.Harness;
using Xunit;

namespace SandSim.Tests.Harness;

public class EventGeometryTests
{
    [Fact]
    public void ProjectileStart_HonoursEachStartMode()
    {
        var p = new ProjectileSpec { DirectionDeg = 0, SpeedMs = 100, TargetXM = 10, TargetYM = 2 };
        p.Start = StartMode.DistanceBeforeTarget; p.StartDistanceM = 3;
        Assert.Equal(7, EventGeometry.ProjectileStart(p).X, 9);
        p.Start = StartMode.TimeBeforeTarget; p.TimeToTargetS = 0.05;
        Assert.Equal(5, EventGeometry.ProjectileStart(p).X, 9);
        p.Start = StartMode.Position; p.StartXM = 1; p.StartYM = 1;
        Assert.Equal((1.0, 1.0), EventGeometry.ProjectileStart(p));

        p.DirectionDeg = -90; p.Start = StartMode.DistanceBeforeTarget; p.StartDistanceM = 2;
        var (_, y) = EventGeometry.ProjectileStart(p);
        Assert.Equal(4, y, 9); // falling down the screen: starts above the target
    }

    [Fact]
    public void MassAndArea_FollowShape()
    {
        var c = new ProjectileSpec { Shape = ProjectileShape.Circle, RadiusM = 0.1 };
        Assert.Equal(Math.PI * 0.01, EventGeometry.Area(c), 9);
        Assert.Equal(Math.PI * 0.01 * 0.5 * 1000, EventGeometry.Mass(c, 1000, 0.5), 9);
        c.MassKg = 3;
        Assert.Equal(3, EventGeometry.Mass(c, 1000, 0.5));
        var rod = new ProjectileSpec { Shape = ProjectileShape.Rod, LengthM = 0.5, WidthM = 0.02 };
        Assert.Equal(0.01, EventGeometry.Area(rod), 9);
    }

    [Fact]
    public void LaserEnd_StopsAtGridEdge()
    {
        var g = new GridInfo(100, 50, 0.1);
        var l = new LaserSpec { OriginXM = 1, OriginYM = 2, DirectionDeg = 0 };
        var (x, y) = EventGeometry.LaserEnd(l, g);
        Assert.Equal(10, x, 9);
        Assert.Equal(2, y, 9);
    }

    [Fact]
    public void Grid_CellWorldMapping_IsTopLeftCellsAndYUpWorld()
    {
        var g = new GridInfo(10, 4, 0.5);
        Assert.Equal((0.25, 1.75), g.CellCentreToWorld(0, 0));
        Assert.True(g.TryWorldToCellIndex(0.25, 0.25, out int cx, out int cy));
        Assert.Equal((0, 3), (cx, cy));
    }

    [Fact]
    public void Place_OffGridStart_IsOutsideNotSmallerThanACell()
    {
        // App startup used to leave Target at (0,0) and StartDistance at 1 m, so a
        // "Distance before target" projectile started at (-1, 0) — off the grid.
        // The adapter used to report that as "smaller than one cell".
        var g = new GridInfo(256, 128, 0.01);
        var p = new ProjectileSpec { Name = "projectile" }; // the app's field defaults
        var placed = EventGeometry.Place(p, g);
        Assert.Equal((-1.0, 0.0), (placed.StartX, placed.StartY));
        Assert.Empty(placed.Cells);
        Assert.Contains("outside the scene", placed.Problem);
        Assert.DoesNotContain("smaller than one cell", placed.Problem);

        var rect = new ProjectileSpec { Shape = ProjectileShape.Rectangle, LengthM = 0.3, WidthM = 0.1 };
        placed = EventGeometry.Place(rect, g);
        Assert.Empty(placed.Cells);
        Assert.Contains("outside the scene", placed.Problem);
    }

    [Theory]
    [InlineData(0.01)]
    [InlineData(0.05)]
    [InlineData(0.1)]
    public void Place_Rectangle30By10cm_OnGrid_FillsCells(double cell)
    {
        var g = new GridInfo((int)(2.56 / cell), (int)(1.28 / cell), cell);
        var p = new ProjectileSpec
        {
            Shape = ProjectileShape.Rectangle, LengthM = 0.3, WidthM = 0.1,
            Start = StartMode.Position, StartXM = 0.5, StartYM = 0.64,
        };
        var placed = EventGeometry.Place(p, g);
        Assert.Null(placed.Problem);
        Assert.True(placed.Cells.Count >= 2, $"cell={cell} m, cells={placed.Cells.Count}");
    }

    [Fact]
    public void Place_GenuinelySubCell_NamesTheCellSize()
    {
        var g = new GridInfo(100, 100, 0.05);
        var p = new ProjectileSpec
        {
            Shape = ProjectileShape.Circle, RadiusM = 0.005,
            Start = StartMode.Position, StartXM = 1, StartYM = 1,
        };
        var placed = EventGeometry.Place(p, g);
        Assert.Empty(placed.Cells);
        Assert.Contains("smaller than one cell (5 cm)", placed.Problem);
        Assert.Contains("Phase 6", placed.Problem);
    }

    [Fact]
    public void LauncherDefaults_PutTheProjectileOnTheGrid()
    {
        var g = new GridInfo(256, 128, 0.01);
        var p = new ProjectileSpec { Name = "projectile" };
        var l = new LaserSpec();
        var b = new BlastSpec();
        // A "wall" down the middle, like the first surface a default +x aim should hit.
        LauncherDefaults.Apply(p, l, b, g, (x, y) => x == 120);
        var placed = EventGeometry.Place(p, g);
        Assert.Null(placed.Problem);
        Assert.True(placed.Cells.Count >= 3);
        Assert.True(placed.StartX > g.OriginXM);
        Assert.True(p.TargetXM > placed.StartX);
        Assert.True(EventGeometry.MinExtentM(p) >= LauncherDefaults.MinCellsAcross * 0.5 * g.CellSizeM);
    }
}

using System;
using System.IO;

namespace SandSim.Tests.Harness;

internal static class TestPaths
{
    /// <summary>Repository root (folder containing SandSim.sln).</summary>
    public static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SandSim.sln")))
                dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("SandSim.sln not found above the test output folder.");
        }
    }

    public static string NewTempDir(string tag)
    {
        string d = Path.Combine(Path.GetTempPath(), "sandsim-tests", tag + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }
}

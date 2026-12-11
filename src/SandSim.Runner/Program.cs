using System;
using System.IO;
using SandSim.Core.Harness;
using SandSim.Runner;

// SandSim.Runner: headless scenario runner. No display needed.
//
//   SandSim.Runner run <scenario.json> [--out DIR] [--harness NAME] [--fail-on-audit]
//   SandSim.Runner bench --scenario FILE [--scene S] [--harness NAME] [--runs N] [--warmup N] [--seed K]
//                        [--threads T|off] [--parallel N] [--battle N] [--out DIR]
//                                       times launch-to-health-ready at seeded aim points; writes bench.csv and bench.json
//   SandSim.Runner list                 harnesses and their scenes
//   SandSim.Runner example <kind>       print an example spec (projectile | laser | blast) or scenario

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine("Usage:\n  SandSim.Runner run <scenario.json> [--out DIR] [--harness NAME] [--fail-on-audit]\n  SandSim.Runner bench --scenario FILE [--scene S] [--harness NAME] [--runs N] [--warmup N] [--seed K] [--threads T|off] [--parallel N] [--battle N] [--out DIR]\n  SandSim.Runner list\n  SandSim.Runner example projectile|laser|blast|scenario");
    return 0;
}

string? Opt(string name)
{
    for (int i = 1; i < args.Length - 1; i++)
        if (args[i] == name) return args[i + 1];
    return null;
}

switch (args[0])
{
    case "list":
        foreach (string name in HarnessCatalog.Names)
        {
            using var h = HarnessCatalog.Create(name);
            Console.WriteLine($"{name}{(name == HarnessCatalog.DefaultName ? " (default)" : "")}{(h.SupportsSceneSpec ? "  [loads official scenes]" : "")}");
            foreach (var s in h.Scenes)
                Console.WriteLine($"  {s.Id}: {s.Description}");
        }
        return 0;

    case "bench":
    {
        string? scenarioPath = Opt("--scenario") ?? (args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null);
        if (scenarioPath == null) { Console.Error.WriteLine("bench needs --scenario FILE."); return 1; }
        var benchScenario = Scenario.Load(scenarioPath);
        if (Opt("--scene") is string sceneOverride) benchScenario.Scene = sceneOverride;
        string? benchHarness = Opt("--harness") ?? benchScenario.Harness;
        int I(string name, int def) => int.TryParse(Opt(name), out int v) ? v : def;
        string? thr = Opt("--threads");
        int? threads = thr == "off" ? null : int.TryParse(thr, out int tv) ? tv : 6;
        string benchOut = Opt("--out") ?? Path.Combine("bench-output", benchScenario.Name);
        var opts = new BenchOptions
        {
            Factory = () => HarnessCatalog.Create(benchHarness),
            Scenario = benchScenario,
            Runs = I("--runs", 30), Warmup = I("--warmup", 3), Seed = I("--seed", 1), Threads = threads,
            Parallel = I("--parallel", 0), Battle = I("--battle", 0),
            OutDir = benchOut, ModelLabel = benchHarness ?? HarnessCatalog.DefaultName,
            Log = Console.WriteLine,
        };
        var summary = BenchRunner.Run(opts);
        Console.Write(BenchRunner.Format(summary));
        Console.WriteLine($"  wrote {Path.Combine(benchOut, "bench.csv")} and bench.json");
        return summary.Failures > 0 ? 3 : 0;
    }

    case "example":
        string kind = args.Length > 1 ? args[1] : "scenario";
        Console.WriteLine(kind switch
        {
            "projectile" => SpecJson.Serialize<EventSpec>(new ProjectileSpec { Name = "bullet" }),
            "laser" => SpecJson.Serialize<EventSpec>(new LaserSpec { Name = "laser" }),
            "blast" => SpecJson.Serialize<EventSpec>(new BlastSpec { Name = "blast" }),
            _ => new Scenario { Name = "example", Scene = "stub-hull", Events = { new ProjectileSpec { Name = "bullet" } } }.ToJson(),
        });
        return 0;

    case "run":
        if (args.Length < 2)
        {
            Console.Error.WriteLine("run needs a scenario path.");
            return 1;
        }
        string path = args[1];
        string? outDir = null, harness = null;
        bool failOnAudit = false;
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--out" && i + 1 < args.Length) outDir = args[++i];
            else if (args[i] == "--harness" && i + 1 < args.Length) harness = args[++i];
            else if (args[i] == "--fail-on-audit") failOnAudit = true;
            else { Console.Error.WriteLine($"Unknown argument '{args[i]}'."); return 1; }
        }
        var scenario = Scenario.Load(path);
        outDir ??= Path.Combine("runner-output", scenario.Name);
        using (var sim = HarnessCatalog.Create(harness ?? scenario.Harness))
        {
            var summary = ScenarioRunner.Run(sim, scenario, outDir, Console.WriteLine);
            foreach (var e in summary.LaunchErrors)
                Console.WriteLine("  launch error: " + e);
            if (summary.StepFailed) return 3;
            return failOnAudit && !summary.AuditOk ? 2 : 0;
        }

    default:
        Console.Error.WriteLine($"Unknown command '{args[0]}'. Try --help.");
        return 1;
}

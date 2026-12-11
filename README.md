# SandSim v2 starter

A blank host for a 2D falling-sand / material-damage engine, for a model-comparison exercise. There is **no simulation
yet**: `SandSim.Core` is empty. Start at [`BRIEF.md`](BRIEF.md), then
[`HARNESS-CHANGES.md`](HARNESS-CHANGES.md), [`scenes/README.md`](scenes/README.md) and [`docs/FAQ.md`](docs/FAQ.md).

## Layout

| Path | What |
| --- | --- |
| `BRIEF.md` | the brief (the only spec) |
| `HARNESS-CHANGES.md` | the shared testing contract, as implemented |
| `scenes/` | official metre-based scenes every model loads. Do not edit |
| `scenarios/` | bench and acceptance scenarios: `bench/` (slow rows), `ship/` (modular-ship rows and the K2 ship scenarios), `accept/` (P, B, D, G tests), `stub/` (examples for the stub) |
| `docs/FAQ.md` | shared answers (coordinator maintains; starts empty). Read it, do not edit it |
| `docs/RESULTS-TEMPLATE.md` | results log the coordinator fills; models do not touch it |
| `src/SandSim.Core` | **your simulation goes here.** Empty apart from `HarnessCatalog` (register your adapter) and a CPU framebuffer. No SDL or ImGui references |
| `src/SandSim.Harness` | the shared contract: `ISimHarness`, plain-data types, event specs, scenes, the audit tracker, the bench, and a physics-free stub. Extend it, do not break it |
| `src/SandSim.App` | thin ImGui tools: overlays, inspect, brush, event launcher, event frames, audit graph, components and bodies |
| `src/SandSim.Runner` | headless `run` (PNGs and CSV) and `bench` (timing) |
| `src/SandSim.Tests` | xUnit tests, including contract tests that run against every registered harness |
| `src/Sdl3ImGui` | the vendored SDL3 + ImGui window library. Leave the natives in `Libs` alone |

## Build, test and run

Requires the .NET 10 SDK (`global.json` rolls forward to a newer one).

```bash
export PATH="$HOME/.dotnet:$PATH"; export DOTNET_ROOT="$HOME/.dotnet"
dotnet build SandSim.sln -m:2
dotnet test SandSim.sln -m:2
dotnet run --project src/SandSim.App
dotnet run --project src/SandSim.Runner -- run scenarios/ship/k2-1-cryo-slug.json --out runner-output/k2-1
dotnet run --project src/SandSim.Runner -- bench --scene ship-modular --scenario scenarios/ship/kinetic-3kms.json --runs 30 --seed 1 --threads 6
```

On Linux, if SDL or cimgui do not load: `export LD_LIBRARY_PATH="$PWD/src/SandSim.App/bin/Debug/net10.0:${LD_LIBRARY_PATH:-}"`, and
`SDL_VIDEODRIVER=x11` if there is no Wayland session. Space plays and pauses, `.` steps once.

The stub (`HarnessCatalog` entry `stub`) has no physics. Its bench numbers only show that the plumbing works.
Your adapter registers itself in `src/SandSim.Core/HarnessCatalog.cs`; keep the `stub` entry.

## Third-party components

The UI stack vendors native libraries and C# bindings rather than NuGet packages. Versions, sources and licenses are in
[`THIRD_PARTY.md`](THIRD_PARTY.md); the license texts are in [`LICENSE`](LICENSE) and [`licenses/`](licenses/).
`src/Sdl3ImGui` is adapted from an MIT-licensed project (see `THIRD_PARTY.md`). Do not change the vendored libraries.

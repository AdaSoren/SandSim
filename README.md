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

## C core (claude-v2-c)

This checkout is the C port of claude-v2-gas-leftovers: the hot per-cell kernels run in C11 (`native/`, built into
`libsandsim_c.so`); everything else is the reference C#. See [`STATUS.md`](STATUS.md) for what runs where.

| Path | What |
| --- | --- |
| `native/include/sandsim_c.h` | the stable C ABI (plain structs of pointers; `SS_ABI_VERSION`) |
| `native/src/thermal.c` | conduction, gas-solid exchange, radiation, phase-change candidates |
| `native/src/loose.c` | granular/liquid moves, an exact copy of .NET's `Array.Sort(float[], int[])` |
| `native/src/gas_faces.c`, `gas_cells.c` | gas fluxes per face; open cache, primitives, Euler update, finish |
| `native/src/contacts.c` | event-solver contact pair search (sorted cell grid) and Verlet-list filter |
| `native/src/solve.c` | event solve: bond prepare, strip partition, bond/contact passes, bond failures, post-step scan |
| `native/src/health.c` | component health grid pass, max component id |
| `native/tests/test_kernels.c` | C-only checks (conservation, heat direction, threads) |
| `src/SandSim.Core/Native/CNative.cs` | P/Invoke mirror of the header, library resolver |
| `src/SandSim.Core/Sim/Simulation.Native.cs` | the C# side: pins arrays, calls a kernel, books results |
| `src/SandSim.Core/Sim/Simulation.NativeSolve.cs` | the C# side of the event solve (strips, release callback) |

**Build.** Needs cmake, gcc and OpenMP. `dotnet build SandSim.sln -c Release` builds the library too (the
`SandSimNativeBuild` target of SandSim.Core runs cmake in `native/build` and copies the .so next to the assembly);
`-p:SandSimNative=false` skips it and the C# kernels run. Flags: `-O3 -march=native -ffp-contract=off`, no fast-math.

**Results.** Each kernel keeps the C# operation order, so the C path gives the same floats as the C# path, at any
thread count (parallel loops are gathers or write disjoint cells; order-dependent passes stay serial or are merged in
order). `SANDSIM_CFG="CThermal=False;CLoose=False;CGas=False;CContacts=False;CSolve=False;CHealth=False"` runs the C# kernels for comparison.
The gas kernels are called per tile from the C# gas worker pool; OpenMP threads are made passive
(`OMP_WAIT_POLICY=passive` unless set) so they do not spin against the C# phases.

**Tests** (Release):

```bash
dotnet test src/SandSim.Tests -c Release --filter "Speed!=slow&Speed!=tool"   # fast set
dotnet test src/SandSim.Tests -c Release --filter "Speed=slow"                # slow set
ctest --test-dir native/build -L fast                                         # C kernel checks
```

`Speed=tool` marks diagnostic helpers (e.g. `NativeDiffTool`, the first-difference finder), not tests.

## Third-party components

The UI stack vendors native libraries and C# bindings rather than NuGet packages. Versions, sources and licenses are in
[`THIRD_PARTY.md`](THIRD_PARTY.md); the license texts are in [`LICENSE`](LICENSE) and [`licenses/`](licenses/).
`src/Sdl3ImGui` is adapted from an MIT-licensed project (see `THIRD_PARTY.md`). Do not change the vendored libraries.

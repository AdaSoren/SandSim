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
| `native/src/dust.c` | dust settling sweep (moves suspended dust down along gravity, deposits it on surfaces) |
| `native/tests/test_kernels.c` | C-only checks (conservation, heat direction, threads) |
| `src/SandSim.Core/Native/CNative.cs` | P/Invoke mirror of the header, library resolver |
| `src/SandSim.Core/Sim/Simulation.Native.cs` | the C# side: pins arrays, calls a kernel, books results |
| `src/SandSim.Core/Sim/Simulation.NativeSolve.cs` | the C# side of the event solve (strips, release callback) |

**Build.** Needs cmake, gcc and OpenMP. `dotnet build SandSim.sln -c Release` builds the library too (the
`SandSimNativeBuild` target of SandSim.Core runs cmake in `native/build` and copies the .so next to the assembly);
`-p:SandSimNative=false` skips it and the C# kernels run. Flags: `-O3 -march=native -ffp-contract=off`, no fast-math.

**Results.** Each kernel keeps the C# operation order, so the C path gives the same floats as the C# path, at any
thread count (parallel loops are gathers or write disjoint cells; order-dependent passes stay serial or are merged in
order). `SANDSIM_CFG="CThermal=False;CLoose=False;CGas=False;CContacts=False;CSolve=False;CHealth=False;CDust=False"` runs the C# kernels for comparison.
The gas kernels are called per tile from the C# gas worker pool; OpenMP threads are made passive
(`OMP_WAIT_POLICY=passive` unless set) so they do not spin against the C# phases.

**Tests** (Release):

```bash
dotnet test src/SandSim.Tests -c Release --filter "Speed!=slow&Speed!=tool"   # fast set
dotnet test src/SandSim.Tests -c Release --filter "Speed=slow"                # slow set
ctest --test-dir native/build -L fast                                         # C kernel checks
```

`Speed=tool` marks diagnostic helpers (e.g. `NativeDiffTool`, the first-difference finder), not tests.

## Dust and smoke (branch feature/dust-smoke)

Fine particles (dust, smoke) are carried by the gas, like an extra gas species, but they add no pressure.
Code: `src/SandSim.Core/Sim/Simulation.Dust.cs`; the settling sweep also has a C version (`native/src/dust.c`).

**Dust materials.** Every pure material that is solid at room temperature (melting point at least 300 K) gets a
generated twin `<name>_dust` (for example `rock_dust`, `steel_dust`, `plastic_dust`). It has the same colour and
heat capacity, and its gas constant is 0. Its mass, momentum and heat move with the gas, but it does not push.
`carbon` is new; its dust is soot (the names `soot` and `smoke` also find it). A material can opt out with
`"dust": false` in materials.json, or set its own settling speed with `"dustSettleSpeedMs"`.

**Settling.** Under gravity, suspended dust drifts down through the gas at a fixed speed: `DustSettleSpeedMs`
(0.5 m/s) for dust as dense as rock, scaled by density (clamped to 0.1x–4x). Soot has its own 0.005 m/s, so smoke
hangs in the air. The drop in potential energy becomes heat, so energy is conserved. Momentum is kept too, and
the momentum of dust that lands goes to the ground's account (the audit's anchor ledger). Dust that reaches a
surface (condensed matter that is not a moving body) builds up in a per-cell **bed**. A full bed becomes a real
loose rubble cell of that material: the bed fills at the mass of one rubble cell (density x packing x cell volume
x `DustBedFillFraction`). A bed whose support goes away is lifted back into the air. Without gravity, nothing
settles.

**Fragments to dust.** A free fragment, or a small loose body, lighter than `DustMaxMassKg` (0.1 kg) becomes
suspended dust of its material, with its mass, momentum and heat, instead of a tiny rigid body. This applies at
the event handoff, at the mid-event cluster check, at debris folding and at unjam. Pieces of 0.1 kg or more stay
rigid bodies. Before this change, small leftover pieces were folded into the grid where they were. That could
leave a solid speck hanging in mid-air. Now they become dust and settle. The old folding is kept in three cases:
projectile matter (it never becomes dust); materials with no dust twin, such as water ice; and bodies of 0.1 kg
or more that go over the cap on loose bodies (a speed limit kept as before).

**Condensing vapour.** The vapour of a material that boils above `DustCondenseMinBoilK` (1000 K: metals, rock,
ceramics) condenses into dust when the gas cools below its boiling point. Plastic vapour does not condense.

**Fires.** Dust can be fuel: `polyethylene-dust-oxygen` in reactions.json burns a plastic dust cloud (ignites at
713 K). Below its lean limit (`minFuelKgM3`, 0.03 kg/m^3) it does not burn. Burning polyethylene now gives off
2 % of its mass as soot. Inert dust (rock) in the cloud soaks up heat and damps the flame.

**Seeing it.** The `Dust` overlay (in the viewer, the runner and the workbench) draws the dust over the material
view, partly see-through. The colour is the colour of the dust that dominates the cell. The opacity follows the
concentration, on a log scale from 1e-4 kg/m^3 (invisible) to 10 kg/m^3 (92 % opaque).

**Settings** (`SimConfig`; any of them through `SANDSIM_CFG="Name=value"`):

| Setting | Default | Meaning |
| --- | --- | --- |
| `DustMaxMassKg` | 0.1 | fragments lighter than this become dust; 0 = off (every fragment stays a body) |
| `DustSettleSpeedMs` | 0.5 | settling speed of rock-density dust in m/s (scaled by density) |
| `DustBedFillFraction` | 1 | how full a bed must be (in rubble cells) to turn into one |
| `DustCondense` | true | vapour condenses into dust |
| `DustCondenseMinBoilK` | 1000 | only materials boiling above this condense |
| `CDust` | true | settling sweep in C (false: the C# loop, same floats) |

`HighFidelity()` sets `DustMaxMassKg = 0`. Dust does not count toward a component's health mass (a fragment body
did), and the high-fidelity damage comparisons depend on that.

**Known limits.**
- When a whole row of rubble cells forms at once, it pushes the gas out of the way. The gas limiter absorbs
  that small pressure wave (tens of joules in the tests). It is booked as lost energy in the audit, never
  created.
- A bed holding more than one kind of dust becomes rubble of the kind it holds the most of.
- Each kind of dust present is one more gas species (at most about 8 plus soot in practice; the gas field
  allows 64).
- Speed: moving dust keeps the gas around it awake. Without gravity it never settles, so a debris-heavy fight in
  space runs slower: battle-100 takes 25.6 s against 18.3 s. A haze over a whole planet-city atmosphere costs
  about 45 times a clean step. A local cloud costs 1.5-3 times. `DustMaxMassKg=0` gives the old speed back.
  Numbers are in STATUS.md.
- A nearly-pure dust cell next to vacuum has gamma just above 1. The vacuum escape speed 2c/(gamma-1) is
  computed with gamma-1 of at least 0.1 (every real gas here has 0.157 or more). Without that floor the gas
  step collapsed.

## Third-party components

The UI stack vendors native libraries and C# bindings rather than NuGet packages. Versions, sources and licenses are in
[`THIRD_PARTY.md`](THIRD_PARTY.md); the license texts are in [`LICENSE`](LICENSE) and [`licenses/`](licenses/).
`src/Sdl3ImGui` is adapted from an MIT-licensed project (see `THIRD_PARTY.md`). Do not change the vendored libraries.

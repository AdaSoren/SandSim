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

## Sandbox tools, glass and fuels (branch feature/sandbox-fixes-and-fuels)

**Brush placement modes.** `PaintOp.Material(x, y, r, material, placement)` takes a `PaintPlacement`:
- `Solid`: an anchored, bonded cell. It stays where it is painted, like part of a building.
- `Loose`: an unbonded cell. Powders fall and pile up; liquids flow.
- `Dust`: the material's `<name>_dust` twin, suspended in the air at 0.5 kg/m^3 per stroke. Only cells that are
  open to gas take it, and it then settles. A material with no dust twin is painted Loose instead.
- `Auto` (the workbench default): a dust material gives Dust; a liquid or gas at the placement temperature gives
  Loose; anything else gives Solid.

A dust material such as `copper_dust` asked for as Solid becomes Dust, so "powdered copper" never hangs in mid-air
as an anchored block. `ResolvePlacement` on the harness tells the UI what Auto will do. The workbench brush panel
has a Placement box (Auto / Solid / Loose / Dust) and a dust-per-stroke field.

**Loose and liquid cells fall at once.** A resting loose or liquid cell used to need about 50 s of sim time before
its first move. It gained speed only after it moved, so its fall distance grew by ½·g·dt² per step. Now the speed
used each step is sqrt(v² + 2·g·travel), the speed of a body that has fallen that far from rest. A cell that is
blocked resets its travel to 0. So a freshly painted cell, or one whose support goes away, falls at g from rest
(within 2 cells of ½·g·t²), and an air pocket painted into a water tank rises. The C kernel (`native/src/loose.c`)
gives the same floats.

**Spark tool.** `PaintOp.Spark(x, y, r)` heats a small disc to `SparkTemperatureK` (1400 K) and marks it as lit for
0.2 s:
- gas in the disc is raised to that temperature;
- fuel cells (wood, RP-1) are raised to it, and wood gets at least enough heat to pyrolyse;
- other condensed cells stop 1 K below their melting point, so a spark never melts metal.

The heat is booked as injected energy. While the cells are marked lit, chemistry treats them as burning, which
lights dust clouds, fuel gases, RP-1 vapour and wood. In the workbench the Spark tool has its own radius and
temperature sliders, and the sparked cells glow for 0.2 s.

**Glass.** `glass` is soda-lime window glass: 2500 kg/m^3, tensile strength 40 MPa (alumina ceramic is 300 MPa),
brittle, softening from 800 K, melting 1100 K. Tower A's twelve windows in the workbench planet-city scenes are now
glass. A 0.1 kg rock at 140 m/s cracks a glass pane and leaves a ceramic one untouched.

**Fuels.**
- `rp1` (aliases `rp-1`, `kerosene`) is a liquid fuel: 810 kg/m^3, boils at 490 K. Its vapour burns with oxygen
  (`rp1-oxygen`: 42.5 MJ/kg, ignites at 500 K) to CO2, water and 2 % soot.
- `wood` is a solid fuel: 600 kg/m^3. It **pyrolyses** (breaks down under heat without burning) at 550 K: a cell
  that has taken in enough heat turns 75 % of its mass into wood gas, and the rest stays as a cell of `carbon`
  (char). Set by `charFraction` and `charMaterial` in materials.json.
- Wood gas burns with oxygen (`wood-gas-oxygen`, 11.4 MJ/kg, ignites at 600 K).
- Char burns only at its surface (`char-oxygen`, 32.8 MJ/kg, from 700 K, at most 0.01 kg per m^2 of face per
  second). This uses the new reaction kind `"surface": true` with `"surfaceRateKgM2s"`.
- In nitrogen or vacuum, wood only chars.
- Each reaction's products add up to 1 + oxidiserPerFuel, so mass is conserved.

**Lakes.** planet-city-atmosphere and planet-city-dome (workbench) have a lake left of the city: 22 m wide, 3.5 m
deep, with sloped sides on a bonded rock bed (so the loose topsoil cannot slump in), and water up to 0.5 m below
the rim. In the dome scene the dome is wider (inner radius 67 m, was 52) and its centre is 15 m left of the city, so
the lake fits inside it.

**Saturated air over liquids at load.** At scene load, the gas touching a liquid surface gets the liquid's vapour
at its saturation pressure, with the other gases scaled down so total pressure and temperature are unchanged.
Without this, dry air over the lake soaked up its vapour in the first step. That 2 % pressure kick sent sound
waves through the whole sleeping atmosphere and kept it awake: clean air went from 12 to 440 ms/step.

**Optional scene materials.** Scenes may name `glass`, `rp1`, `wood`, `nitrogen` and `carbon` on top of the twelve
required v2 materials. `V2Materials.WithFallbacks` gives a model that lacks one a stand-in (ceramic, water,
plastic, air, rock), and the workbench reports the swap.

**Gravity readout.** The workbench shows the scene's gravity in the LIVE label and the Sim panel, and
`SandSim.Runner pack info` prints it.

**Settings** (`SimConfig`, also through `SANDSIM_CFG`):

| Setting | Default | Meaning |
| --- | --- | --- |
| `SparkTemperatureK` | 1400 | temperature a spark brings gas and fuel to |
| `SaturateLiquidSurfacesAtLoad` | true | the gas over liquid surfaces starts saturated with their vapour |

**Known limits.**
- Wood fire spreads slowly. The gas-to-solid heat transfer is a flat 10 W/m^2K, so the wood-gas flame heats the
  next wood cells slowly. In the 0.6 s test, a sparked block pyrolyses about 10 g and its char hardly burns.
- A heat-brush hot spot of about 3000 K over a few hundred cells is a real blast (about 1 MPa). Its pressure wave
  wakes the atmosphere tile by tile, and the step cost climbs from about 40 to about 500 ms as the wave spreads.
  This is not a solver fault: a dusty hot spot takes about the same number of sub-steps as a dust-free one
  (`SandboxTests`). Details are in STATUS.md.

## Third-party components

The UI stack vendors native libraries and C# bindings rather than NuGet packages. Versions, sources and licenses are in
[`THIRD_PARTY.md`](THIRD_PARTY.md); the license texts are in [`LICENSE`](LICENSE), [`COPYING.LESSER`](COPYING.LESSER),
[`COPYING`](COPYING) and [`licenses/`](licenses/).
`src/Sdl3ImGui` is adapted from an MIT-licensed project (see `THIRD_PARTY.md`). Do not change the vendored libraries.

## License

This repository's own code is licensed under the GNU Lesser General Public License version 3
(LGPL-3.0); see [`LICENSE`](LICENSE). Portions adapted from Pulsar4X remain under the MIT License
([`licenses/Pulsar4X.LICENSE`](licenses/Pulsar4X.LICENSE)).

# claude-v2-c status

C port of claude-v2-gas-leftovers (feature/ambient-boundary f26675a). Hybrid design: the reference C# simulation is
kept whole (every feature, scene, event, overlay, replay and audit), and its hot kernels run in C
(`native/`, `libsandsim_c.so`) behind `SimConfig` switches. Without the library, or with a switch off, the C# loop
runs. The C kernels give the same floats as the C# loops (bit-identical state fingerprints, checked by tests at 1
and 6 threads).

## Milestones

| # | Milestone | State |
| --- | --- | --- |
| 1 | Import of the reference; native build (CMake, -O3 -march=native, OpenMP) driven by the SandSim.Core build | done |
| 2 | Thermal kernel (conduction, gas-solid exchange, radiation, phase-change candidate list) | done |
| 3 | Loose kernel (granular/liquid moves, exact .NET Array.Sort, sorted-order cache) | done |
| 4 | Gas face kernel (HLLC/Riemann, walls, ambient ghosts, sleeping-face balance) | done |
| 5 | Gas cell passes (open cache, primitives, Euler update, finish with FrontClamp) | done |
| 6 | Workbench model `models/claude-v2-c` (workbench branch feature/c-version) | done |
| 7 | Test split (fast/slow), README | done |
| 8 | Gas kernels per tile on the gas worker pool; passive OpenMP | done |
| 9 | Event-solver contact search and Verlet filter in C | done |
| 10 | Pass-1 benchmarks vs the reference | runner-output/bench-final (not committed) |
| 11 | Contact search on a sorted cell grid in C (radix-built, per-cell boxes, members in the C# chain order) | done |
| 12 | Event solve in C: bond prepare, strip partition (stable counting sort), serial and strip passes (bonds, contacts, releases), dynamic-list collect, bond failures, post-step scan (CSolve, ABI 12) | done |
| 13 | Component health grid pass and max component id in C (CHealth, ABI 13) | done |
| 14 | Gas active-tile scans vectorised; thermal pass C skips non-surface cells eight at a time | done |
| 15 | Pass-2 benchmarks vs the reference and pass 1 | done: runner-output/bench-pass2/SUMMARY.md (not committed). Same-run medians vs the reference: hold 39 → 13 ms/step, heavy rod 5317 → 3159 ms (1.68x), battle 22.3 → 18.8 s (1.19x), small impact scenes 1.06–1.16x; physics identical in all 70 hits |
| 16 | Replay snapshot copy: [NoDeepCopy] looked up once per type (battle snapshot 2.2 → 0.9 s, same copy) | done |
| 17 | Dust species: generated `<name>_dust` materials with no gas pressure; carbon/soot (branch feature/dust-smoke) | done |
| 18 | Dust settling into rubble piles, fragments to dust, dust fires and soot, C settling kernel (CDust, ABI 14) | done |
| 19 | Dust overlay (see-through over the material view), in the model and the workbench | done |

Event solver in C: the C pass calls back into C# (`ReleaseCb`, an `UnmanagedCallersOnly` function pointer) for the
rare release that changes state (waking a sleeper, freeing a held cell); the post-step scan hands back to the C#
code the particles with side effects (leaving the world, phase change, growing into a region), in the original order. Off
when `AuditTrace` or `TraceLite` is on (those paths log from inside the C# loop).

Still C# (same results, not ported): the release/wake side effects above, two-stage gas (GasRk2) and gathered faces
(GasGather), gas nodes, chemistry, structure/stress, rigid bodies, frames (render, overlays), health apart from the
grid pass, the dust bookkeeping (beds, condensation, fragments to dust; only the settling sweep is in C).

## Threading

- Thermal, loose and the open-cell cache: OpenMP inside the C call (gathers or disjoint writes; ordered merges).
- Gas faces and cell passes: the C# gas worker pool (`ForTiles`) calls C per tile on one thread. One OpenMP team
  per gas sub-step cost more than the work on the impact scenes (many small sub-step tile lists).
- Contacts: the C# loop's own chunks (`Parallel.For`), C per chunk, joined in order. The grid is built once per
  search on one thread.
- Event solve: the C# strip loop (`Parallel.For` over the ten strip colours) calls C per strip; bond prepare and
  health run C per chunk. No OpenMP team per sub-step.
- `OMP_WAIT_POLICY=passive` is set (libc setenv, before the library loads) unless already set: spinning OpenMP
  threads slowed the C# event solver by ~12 %.

## Switches

`SANDSIM_CFG="CThermal=False;CLoose=False;CGas=False;CContacts=False;CSolve=False;CHealth=False;CDust=False"` turns kernels off (C# path). The library is
found next to SandSim.Core.dll, then `$SANDSIM_C_LIB`, then the default search path; ABI version 14.

Dust switches (SimConfig, also through `SANDSIM_CFG`): `DustMaxMassKg=0` turns fragment-to-dust off (the old
behaviour: every fragment stays a rigid body); `DustCondense=False` stops vapour condensing into dust;
`CDust=False` runs the C# settling loop.

## Tests

- Fast: `dotnet test src/SandSim.Tests -c Release --filter "Speed!=slow&Speed!=tool"`: 176 pass (~50 s; 165 before
  the dust work, plus 11 in DustTests).
  The native parity tests also switch CSolve/CHealth and assert that the C solve ran.
- Slow: `dotnet test src/SandSim.Tests -c Release --filter "Speed=slow"`: 40 pass (pass 2: a3a9480 in 46 min, cf05838 in 41 min); dust job: 2b41380 in 13 min, 38 pass;
  the two k2-6 bay hits failed "no debris" because their fragments now become dust; the check now accepts fragment
  bodies or fragment dust, and both pass at the next commit).
- C: `ctest --test-dir native/build -L fast`.

## Dust and smoke (branch feature/dust-smoke)

How it works, the settings and the known limits are in README.md ("Dust and smoke"). In short: generated
`<name>_dust` materials ride in the gas field with no pressure. They settle along gravity into per-cell beds,
and a full bed becomes a loose rubble cell. Fragments under 0.1 kg become dust. Metal and rock vapour condenses
to dust. Plastic dust burns, and has a lean limit. Burning polyethylene makes soot. Inert dust damps flames.
There is a Dust overlay.

Where the code is:
- `Simulation.Dust.cs`: all the dust bookkeeping.
- `native/src/dust.c`: the settling sweep (CDust, ABI 14).
- Riemann guards for pure-dust cells (no pressure, no sound speed) in GasFlow, GasGather, GasSimd and gas_faces.c.
  The floats of normal gas are unchanged.
- Hooks in ClusterToBody (handoff and the mid-event cluster check), FoldDebris, the body cap and Unjam.

Tests (DustTests, all fast):
- settling to a rubble pile, with conservation;
- soot is slow and nothing settles in zero g;
- no pressure but heat capacity;
- small pieces become dust while big ones stay bodies;
- impact fragments;
- dust explosion and lean limit;
- inert dust damps the flame;
- soot and condensation;
- C vs C# parity;
- the overlay;
- dense dust next to vacuum keeps a normal gas step.

DustDiag (Speed=tool) has ledger and cost probes.

Decisions to know:
- HighFidelity() turns fragment-to-dust off, because dust does not count toward component health. With it on,
  the D2 damage ordering broke.
- Projectile matter never becomes dust.
- The workbench uses OverlayKind.Dust = 11. The model keeps its arrays by slot (Dust in slot 9).

Workbench (branch feature/dust-smoke):
- models/claude-v2-c builds from feature/dust-smoke.
- The plugin is now in SandSim.Workbench.sln, and the app's wildcard plugin reference passes the configuration.
  With both, `dotnet build SandSim.Workbench.sln -c Release` puts it in plugin/bin/Release/net10.0.

Performance (workbench runner, Release, 6 threads, two paired rounds each of feature/c-version a59245f and
feature/dust-smoke e10638d, same machine, one at a time; runner-output/dust-smoke/bench3, not committed):

| Run | c-version | dust-smoke | Change |
| --- | --- | --- | --- |
| planet-city-atmosphere hold, 3 s clean air | 13-14 ms/step, peak RSS 718-721 MB | 13 ms/step, 730-731 MB | same speed, +1.5 % memory |
| heavy rod 8 km/s, 10 hits, median | 3046-3099 ms (p95 9.4-9.6 s), 69 s total | 629-650 ms (p95 3.7-3.8 s), 19 s total | 4.8x faster: fragments become dust, so hits end sooner |
| heavy rod peak RSS | 596-655 MB | 495-547 MB | -17 % |
| battle-100, 20 hits, total | 18.3-18.4 s | 25.3-25.9 s (25.6 s at 2b41380) | +39 % slower |
| battle-100 peak RSS | 1.09-1.30 GB (three runs) | 1.73 GB (every run) | +35-60 % |

Why the battle is slower: the ship has no gravity, so dust from fragments never settles. It carries the fragments'
momentum into the cabin air, and the cabin stays awake. About 4,800 gas tiles are active per cycle, against about
1,000-1,600 with `DustMaxMassKg=0`, and gas tile-steps double. With `DustMaxMassKg=0` the battle takes 18.7 s
again. Peak memory in the battle varies a lot between runs and settings (1.15-1.52 GB with fragment-to-dust off).

Cost of a dusty scene (DustDiag.DustCost, SANDSIM_PROF=1, planet-city-atmosphere 2560x1024 cells):
- Clean: 13.7 ms/step (gas 6.5).
- A local rock-dust cloud, 40 m x 20 m at 0.5 kg/m^3: 21 ms/step at first, then 41 ms/step as the stirred air
  spreads (gas 34, dust pass 1.7-2.4).
- A haze in all 1.27 million air cells (rock 0.05 plus soot 0.01 kg/m^3): 605 ms/step (gas 410, dust pass 190).
  Settling dust keeps the whole atmosphere awake.

The dust pass is a serial C# loop over every dusty cell: gravity and potential per cell, then the C kernel. Next
steps if this matters: cache gravity and potential per cell, make the listing parallel, and skip settled
(sleeping) tiles.

Fixed on the way (e10638d): the vacuum escape speed 2c/(gamma-1) of a nearly-pure dust cell with a trace of gas
came out at about 1e6 m/s. The gas sub-step collapsed, to 100k sub-steps in some hits. gamma-1 is now floored at
0.1. Every real gas has 0.157 or more, so floats without dust are unchanged.

Workbench note: switching models/claude-v2-c/model.json to an older branch does not rebuild the plugin. The git
archive export stamps files with the commit time, so the old outputs look newer. Delete the plugin's obj/ and
bin/Release first (dust-smoke-job/dsbench.sh did this for the paired runs).

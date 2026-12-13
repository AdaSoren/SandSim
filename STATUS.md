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
| 20 | Sandbox fixes and fuels: brush placement modes, loose cells fall from rest, glass windows, Spark tool, RP-1 and wood, lakes, gravity readout (branch feature/sandbox-fixes-and-fuels) | done |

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

- Fast: `dotnet test src/SandSim.Tests -c Release --filter "Speed!=slow&Speed!=tool"`: 190 pass (~70 s; 176 before
  the sandbox-fixes job, 165 before the dust work).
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
(sleeping) tiles. *Done in the optimisation pass (14 Dec), see below; settled tiles are not skipped.*

Fixed on the way (e10638d): the vacuum escape speed 2c/(gamma-1) of a nearly-pure dust cell with a trace of gas
came out at about 1e6 m/s. The gas sub-step collapsed, to 100k sub-steps in some hits. gamma-1 is now floored at
0.1. Every real gas has 0.157 or more, so floats without dust are unchanged.

Workbench note: switching models/claude-v2-c/model.json to an older branch does not rebuild the plugin. The git
archive export stamps files with the commit time, so the old outputs look newer. Delete the plugin's obj/ and
bin/Release first (dust-smoke-job/dsbench.sh did this for the paired runs).

## Sandbox fixes and fuels (branch feature/sandbox-fixes-and-fuels)

What changed for each item of the brief, and what was found. User-facing details are in README.md ("Sandbox tools,
glass and fuels").

1. **Powdered copper hung in mid-air: confirmed.** Paint placed every cell as an anchored solid, and turned dust
   materials back into their source metal. Fixed with brush placement modes (Solid / Loose / Dust / Auto) in
   `PaintOp`, `Simulation.Paint` and the workbench brush panel. A dust material asked for as Solid becomes Dust.
2. **Air band in the water tank never moved: confirmed.** A resting loose or liquid cell gained only ½·g·dt² of fall
   distance per step (about 50 s to its first move). Now it uses the speed of a body that has fallen that far from
   rest, sqrt(v² + 2·g·travel), and a blocked cell restarts from 0. Changed in both C# StepLoose and
   `native/src/loose.c`; the parity tests pass. Clean air got a little faster (resting cells try to move less
   often).
3. **NaN-temperature vacuum cell: not reproduced.** Forty copper and copper-dust strokes over the planet-city air,
   with 0.1 s of stepping, leave every overlay finite (`Planet_city_brush_strokes_leave_no_nan_cells`, slow). A
   vacuum cell (no matter at all) has temperature NaN by design. A new check, `AssertFinite`, also fails any gas
   cell with mass but no species. Every brush mode is tested for finite values on a small scene (fast).
4. **Windows did not break: confirmed.** The windows were alumina ceramic at 300 MPa. Added `glass` (soda-lime,
   40 MPa) and made tower A's windows glass in planet-city and its three variants (regenerated). In `GlassTests`, a
   0.1 kg rock at 140 m/s cracks glass and leaves ceramic at health 1. The 0.85 kg rock at 300 m/s wrecks glass
   (health 0.0) and cracks ceramic as well (health 0.72). Block D's roof lights are still ceramic.
5. **Hot dusty cloud slowdown: a real blast wave, not a solver collapse.** The heat brush put +3000 K on about 500
   cells, about 1 MPa. The wave wakes the sleeping atmosphere tile by tile: active gas tiles go from 1,164 to about
   33,000 by t = 0.42 s, and gas is about 95 % of the step. Sub-steps stay at about 20 per step.
   - The same happens with `DustCondense=False`, and a looser sleep tolerance does not help.
   - The "0.1 µs smallest sub-step" is the last sub-step of each step, which only takes the time left over. It is
     harmless.
   - Repro speed (SandboxDiag.HotCloud, tool): 42 ms/step at t = 0.07 s, rising to 525 ms/step at 0.52 s. The
     limit is a fully awake atmosphere.
   - No change was made, so this speed is the same before and after.
   - Regression test (fast): a dusty hot spot needs at most 1.5 times the sub-steps of a dust-free one (measured
     1.28 times).
6. **Gravity readout:** shown in the workbench LIVE label and Sim panel, and printed by `Runner pack info`.
7. **Spark tool and fuels:**
   - A spark raises its cells to 1400 K (condensed non-fuels stop 1 K below melting) and marks them lit for 0.2 s,
     so chemistry treats them as burning. Its energy is booked as injected.
   - New materials: `rp1` (liquid) and `wood` (solid, pyrolyses into wood gas plus 25 % char).
   - New reactions: `rp1-oxygen`, `wood-gas-oxygen` and `char-oxygen` (a surface reaction, the new
     `"surface": true` kind).
   - Code: `Simulation.Fuels.cs`, plus hooks in PhaseChanges (both the C# and C paths) and in StepChemistry.
   - FuelTests (fast):
     - RP-1 puddle and spark: 0.15 g burned, peak 3305 K, soot made, oxygen used.
     - Wood and spark: about 10 g pyrolysed, 2.4 g char, 0.6 g wood gas burned.
     - Wood in nitrogen only chars.
     - Nothing burns without a spark.
     - A spark lights plastic dust and hydrogen; on inert matter it only makes booked heat.
8. **Lakes** in planet-city-atmosphere and planet-city-dome (workbench generator):
   - The lake is 22 m wide and 3.5 m deep, with a bonded rock bed.
   - The dome is wider (inner radius 67 m, was 52) and its centre is 15 m left of the city. The old dome left only
     6 m on each side of the city, so a lake could not fit inside it.
   - **Found while doing this:** dry air over water evaporated it at once. The 2 % pressure kick woke the whole
     atmosphere, and clean air went from 12 to 440 ms/step.
   - Fix: at load, the gas touching a liquid surface starts saturated (`SaturateLiquidSurfacesAtLoad`, default
     on). It affects every scene with liquid next to gas, including the tower A tank.
   - LakeTests (slow): 2 s at rest in each scene. The water mass changes by −0.0002 %, the water does not move, and
     the audit is clean.
   - The big-hit rod (planet-city-big-hit, moved with the city) with and without the lake: tower A health 0.685 and
     0.682, 569 and 572 bonds. Fracture is chaotic, so the check is a 2 % band.

Speed, 3 s clean-air hold of planet-city-atmosphere (workbench runner, Release, 6 threads; same machine, one run
each, sandbox-fixes-job/bench, not committed):
- Before (2e051e1): 13 ms/step, 46.1 s, peak 730 MB.
- After the loose fix: 11–12 ms/step, 40.6 s, peak 741 MB.
- Final, with the lake: 13 ms/step, 46.6 s, peak 751 MB.

So clean air did not regress. The lake scene has more gas cells awake near the water.

Tests at the end of the job:
- Fast: 190 pass, 176 before the job. New: SandboxTests, GlassTests, FuelTests.
- Slow: 44 pass in 16 min (at 127b0ea). New: the planet-city brush-stroke check and the three LakeTests.

Not done:
- claude-v2-c's own `src/SandSim.App` (an older, simpler viewer) got the Placement box and a Spark brush mode only.
  The spark glow, the gravity readout and the separate spark sliders are in the workbench app alone.
- Wood fires spread slowly, and char hardly burns in the tests, because gas-to-solid heat transfer is a flat
  10 W/m²K.

## Optimisation pass (14 Dec)

1. **`RecordFrames`** (`Simulation.RecordFrames`, `SandSimHarness.RecordFrames`, default on). Off: no crop overlays
   rendered, no body states read, no frames kept, no full-grid backgrounds at launch, no replay snapshots. The frame
   cadence (`SimEvent.UnrecordedFrames`: times and crop sizes) and the health read at each frame time are kept,
   because a frame's health read updates the running minimum that component health reports; skipping it changes
   damage. Same state, health and audit as with recording on (`RecordFramesTests`: slug with decimation, blast, laser).
2. **Dust pass** (`Simulation.Dust.cs`): the listing is counted and then filled in parallel over fixed chunks (same
   list, same order); point gravity is tabulated per cell (uniform gravity is a constant); the listing that chose the
   sub-step count is reused for the first sub-step (only the move fractions are recomputed); waking is done once per
   tile per pass. **Bug fixed on the way:** `EnsureDustScratch` grew its arrays mid-listing without copying, so
   whenever the dusty-cell count outgrew the scratch, the cells already listed in that sub-step were dropped
   (in the planet-city haze bench: the first haze step). With the fix the old code gives the same floats as the new.
   Settled (sleeping) tiles are not skipped: dust in a quiet tile still drifts below the wake threshold, so skipping
   would change results, and the dusty scenes that cost keep their air awake anyway.
3. **Gas finish** (`FrontClamp`, C# and `gas_cells.c`): the compression cap t_max (rho/rho0)^(gamma-1) is at least
   t_max, so its `powf` is skipped where the cap is decided by t_max or the entropy cap anyway (a thin or front
   cell, or the entropy cap at or below t_max). Same floats. Small gain (finish 13.6 -> 13.4 s at 1 thread on the haze
   bench): the finish is memory-bound, not `powf`-bound.
   - Measured and not done: caching each cell's cv and h0 from the apply pass for the finish (exact, but finish
     -12 % and apply +7 %, about 2 % of gas time, and it needs a C ABI change); merging the apply and finish loops
     (the clip repayment, pushes and node absorption between them touch other cells).
4. `SANDSIM_PROF` has dust sub-phases (`d:list`, `d:settle`, `d:post`, `d:beds`, `d:condense`).

Planet-city-atmosphere, 1 ms steps (50 warm-up, 100 clean air, 100 with a local rock-dust cloud, 30 with a haze in all
air; `SANDSIM_PROF=1`), wall seconds and haze ms/step before -> after:

| Threads | Total | Haze step | Dust pass in haze |
| --- | --- | --- | --- |
| 6 | 25.1 -> 20.4 s | 678 -> 497 ms | 193 -> 86 ms |
| 1 | 73.3 -> 66.3 s | 2088 -> 1856 ms | 211 -> 122 ms |

Clean air and the local cloud are unchanged within noise (6 threads on this laptop vary by 10-20 % run to run). The end
state differs from before only by the dust-listing fix (fingerprint identical to the old code with the fix, at 1 and 6
threads).

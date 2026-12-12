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

Event solver in C: the C pass calls back into C# (`ReleaseCb`, an `UnmanagedCallersOnly` function pointer) for the
rare release that changes state (waking a sleeper, freeing a held cell); the post-step scan hands back to the C#
code the particles with side effects (leaving the world, phase change, growing into a region), in the original order. Off
when `AuditTrace` or `TraceLite` is on (those paths log from inside the C# loop).

Still C# (same results, not ported): the release/wake side effects above, two-stage gas (GasRk2) and gathered faces
(GasGather), gas nodes, chemistry, structure/stress, rigid bodies, frames (render, overlays), health apart from the
grid pass. Suspended dust/smoke: out of scope.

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

`SANDSIM_CFG="CThermal=False;CLoose=False;CGas=False;CContacts=False;CSolve=False;CHealth=False"` turns kernels off (C# path). The library is
found next to SandSim.Core.dll, then `$SANDSIM_C_LIB`, then the default search path; ABI version 13.

## Tests

- Fast: `dotnet test src/SandSim.Tests -c Release --filter "Speed!=slow&Speed!=tool"`: 165 pass (~35 s).
  The native parity tests also switch CSolve/CHealth and assert that the C solve ran.
- Slow: `dotnet test src/SandSim.Tests -c Release --filter "Speed=slow"`: 40 pass (pass 2: a3a9480 in 46 min, cf05838 in 41 min).
- C: `ctest --test-dir native/build -L fast`.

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
| 10 | Benchmarks vs the reference | see the final report (runner-output/bench-final, not committed) |

Still C# (same results, not ported): event solver apart from the contact search (bonds, strips, contacts solve,
post-step), two-stage gas (GasRk2) and gathered faces (GasGather), gas nodes, chemistry, structure/stress, rigid
bodies, health, frames. Suspended dust/smoke: out of scope.

## Threading

- Thermal, loose and the open-cell cache: OpenMP inside the C call (gathers or disjoint writes; ordered merges).
- Gas faces and cell passes: the C# gas worker pool (`ForTiles`) calls C per tile on one thread. One OpenMP team
  per gas sub-step cost more than the work on the impact scenes (many small sub-step tile lists).
- Contacts: the C# loop's own chunks (`Parallel.For`), C per chunk, joined in order.
- `OMP_WAIT_POLICY=passive` is set (libc setenv, before the library loads) unless already set: spinning OpenMP
  threads slowed the C# event solver by ~12 %.

## Switches

`SANDSIM_CFG="CThermal=False;CLoose=False;CGas=False;CContacts=False"` turns kernels off (C# path). The library is
found next to SandSim.Core.dll, then `$SANDSIM_C_LIB`, then the default search path; ABI version 9.

## Tests

- Fast: `dotnet test src/SandSim.Tests -c Release --filter "Speed!=slow&Speed!=tool"`: 165 pass (~35 s).
- Slow: `dotnet test src/SandSim.Tests -c Release --filter "Speed=slow"` (~50 min).
- C: `ctest --test-dir native/build -L fast`.

# claude-v2-c status

C port of claude-v2-gas-leftovers (feature/ambient-boundary f26675a). Hybrid design: the reference C# simulation is
kept whole (every feature, scene, event, overlay, replay and audit), and its hot per-cell kernels run in C
(`native/`, `libsandsim_c.so`) behind `SimConfig` switches. Without the library, or with a switch off, the C# loop
runs. The C kernels give the same floats as the C# loops (bit-identical fingerprints, checked by tests).

## Milestones

| # | Milestone | State |
| --- | --- | --- |
| 1 | Import of the reference; native build (CMake, -O3 -march=native, OpenMP) driven by the SandSim.Core build | done |
| 2 | Thermal kernel (conduction, gas-solid exchange, radiation, phase-change candidate list) | done |
| 3 | Loose kernel (granular/liquid moves, exact .NET Array.Sort, sorted-order cache) | done |
| 4 | Gas face kernel (HLLC/Riemann, walls, ambient ghosts, sleeping-face balance) | done |
| 5 | Gas cell passes (open cache, primitives, Euler update, finish with FrontClamp) | done |
| 6 | Workbench model `models/claude-v2-c` (workbench branch feature/c-version) | done |
| 7 | Test split (fast/slow), README, benchmarks | in progress |

Not ported to C (run on the C# path, same results): two-stage gas (GasRk2), gathered faces (GasGather), gas nodes,
event solver and particles, chemistry, structure/stress, rigid bodies, health. Suspended dust/smoke: out of scope.

## Switches

`SANDSIM_CFG="CThermal=False;CLoose=False;CGas=False"` turns kernels off (C# path). The library is found next to
SandSim.Core.dll, then `$SANDSIM_C_LIB`, then the default search path; ABI version 8.

# Harness changes for v2

**Status: implemented** in this starter (`src/SandSim.Harness`, 6 Dec 2026, Pacific/Auckland). This file lists what
was added to the shared testing contract in the pass-1 starter and how to use it. Read it with the brief (section 5).

Design rules (all kept):

- **Additive only.** Existing members keep their meaning. New interface members have default implementations
  (C# default interface members) that return "unsupported", so a sim can adopt them in stages and earlier
  adapters still compile and load.
- **Never fabricate.** An unimplemented member returns empty or `false`. It never returns made-up data.
- **Blittable** value types and caller-supplied lists, so reading costs no allocation per call.
- Coordinates as before: world metres, +y up; view-grid cells have a top-left origin (`GridInfo`).
- You may extend the contract further and you may not break existing members. The starter's stub implements
  everything below (without physics) as a worked example; read `Stub/StubHarness.cs`.

Where things live:

| File | v2 additions |
| --- | --- |
| `ISimHarness.cs` | the new members (section 1), `FrameSnapshot.Bodies` and `.Health` |
| `HarnessTypes.cs` | `OverlayKind.BodyId`, `PaintKind.SetComponent`, `PaintOp.ComponentId`, `BodyKind`, `BodyState`, `ComponentInfo`, `ComponentHealth`, `EventStats`, `MetricKeys` |
| `SceneSpec.cs` | `SceneSpec` (the metre-based scene file), `SceneRaster` (spec to per-cell arrays at any cell size), `SceneFiles` (find and load official scenes) |
| `V2Materials.cs` | the required material names and their aliases |
| `Scenario.cs` | scenario fields for the bench: `aim`, `targets`, `battle`, `maxSimTimeS`, `expect` |
| `Bench.cs` | `BenchRunner`, used by `SandSim.Runner bench` |

## 1. `ISimHarness` members

```csharp
bool SupportsSceneSpec => false;
bool TryLoadSceneSpec(SceneSpec spec, out string? error);   // load an official metre-based scene natively
bool ReadBodies(List<BodyState> dest) => false;
IReadOnlyList<ComponentInfo> Components => Array.Empty<ComponentInfo>();
bool ReadComponentHealth(List<ComponentHealth> dest) => false;
int EventFrameCount(int eventId) => 0;
FrameSnapshot? GetEventFrameAt(int eventId, int index) => null;   // 0 = first, Count-1 = last
ISimHarness? BeginReplay(int eventId) => null;
bool TryGetEventStats(int eventId, out EventStats stats);
```

- `TryLoadSceneSpec` builds the grid at `spec.CellSizeM` (the base rung), with materials by name, component tags,
  gas fills and bond hints. It resets sim time and the audit. `SceneRaster.Rasterize(spec)` gives you the per-cell
  arrays (material, component, temperature, bond hint, gas species / pressure / temperature) so you need not
  re-implement the file format; `SceneRaster.Rasterize(spec, coarserCellSizeM)` coarsens for you if useful.
  The stub's implementation is about 40 lines.
- `ReadBodies` lists the projectile and every loose or rigid body. **Every listed body must be real grid cells**
  (`CellCount > 0`) and appear in the `BodyId` overlay. A sim that cannot draw its bodies as cells is not yet
  conforming; the stub reports an approaching projectile with `CellCount = 0` and says so.
- `Components` is filled from the scene's `components` list. `ReadComponentHealth` appends one `ComponentHealth`
  per component (per block or region, not per cell), callable at any time. Untouched = exactly 1; no cells left = 0;
  health never rises as damage accumulates. The formula is yours and is documented in `NOTES.md`.
- `EventFrameCount` / `GetEventFrameAt` expose every recorded frame of an event, not only first and last.
  `FrameSnapshot.Capture` now also records `Bodies` and `Health`.
- `BeginReplay` returns a new, independent harness restored to the event's first frame; the caller disposes it.
  Same machine, same inputs, same result is the goal; bit equality is best effort, say what drifts.

`ReadMetrics` gains **stable keys** (`MetricKeys.*`). A sim fills what it can; the bench and tests read them:
`momentum_x_kgms`, `momentum_y_kgms`, `angular_momentum_kgm2s`, `injected_momentum_x_kgms`,
`injected_momentum_y_kgms`, `bonds_total`, `bonds_broken`, `bodies_total`, `live_cells`, `peak_live_cells`,
`chem_energy_released_j`, `vapor_store_mass_kg`. Laser recoil is not external momentum: it is the departing vapour.

## 2. `HarnessTypes.cs`

- `OverlayKind.BodyId = 8`: body id per cell (categorical). 0 = not part of a moving body.
- `BodyKind { Projectile, Fragment, Loose, Debris }`; `BodyState` (id, kind, event id, component, material, centre of
  mass, angle, velocity, spin, mass, moment of inertia, cell count). `CellInfo.BodyId` already existed.
- `ComponentInfo(Id, Tag, InitialCells, InitialMassKg, InitialBonds)`;
  `ComponentHealth` (health, cells, mass, bonds, peak / mean / max temperature, vacuum-exposed fraction,
  contents retained fraction). Use NaN for a value you do not have, never a guess.
- `EventStats` (wall ms, sub-steps, min dt, peak live cells, largest frame cells).
- **`PaintOp.ComponentId`** and `PaintKind.SetComponent`. For `SetMaterial`, **0 = leave each cell's component
  unchanged** and a positive id writes that component (a struct defaults to 0, so a plain `PaintOp` keeps the old
  behaviour). `SetComponent` writes the id as given onto non-empty cells; mass and energy unchanged.
  `PaintOp.Material(x, y, r, materialId, componentId = 0)` and `PaintOp.Component(x, y, r, componentId)`.
- Paint rule (brief test B7): solids placed by `Paint` get the same bonds as solids loaded from a scene.

## 3. Official scene files (`scenes/*.json`)

Metre-based and self-contained: grid size, base cell size, gravity, components, and ops. Full field notes are in
`scenes/README.md`. `ops` are `rect | shell | disc | gas`; each op may carry `component`, a single `material` name
from the brief's required list, `temperatureK`, and `bond: structure | strap | free | none`. `gas` fills **empty**
cells with `species`, `pressurePa`, `temperatureK` and never overwrites a solid. Do not edit the official files;
`SceneSpec.Validate()` checks a file (required material names only, tags exist, ops inside the grid).

`cellSizeM` is the coarse base resolution. Features thinner than the base cell and every event's active region
are handled by adaptive subdivision (brief section 2.1).

## 4. `SandSim.Runner`

```
bench --scenario FILE [--scene ID] [--harness NAME] [--runs N] [--warmup W] [--seed K]
      [--threads T|off] [--parallel P] [--battle N] [--out DIR]
```

- Loads the scene fresh for each hit, runs `W` (default 3) warm-up hits (the first hit's time is reported as
  `coldFirstHitMs`), then `N` (default 30) timed hits. Aim points, and the speed when the scenario gives a range,
  come from a seeded RNG over the scenario's `aim` window (same seed, same hits).
- `--battle N` keeps one persistent scene and fires N hits at it, so damage accumulates; first and last hit
  times are reported. `--parallel P` runs P harness instances at once in P threads and reports the batch time against
  the single-hit p95. `--threads T` sets `SANDSIM_THREADS` (default 6, the performance cores) and a sim must honour it.
- Times with a `Stopwatch` from `TryLaunchEvent` through stepping until every event of the hit is `Settled`, then
  `ReadComponentHealth`. Overlays, PNGs and UI are not timed. The outer step is fixed per scenario (`stepDtS`).
  A hit that runs past `maxSimTimeS` is recorded as a timeout; a refused launch or a failed step is a failed hit
  (counted, not timed).
- Writes `bench.csv` (one row per hit: wall ms, steps, sub-steps, aim, speed, min health, per-component health,
  peak live cells, error) and `bench.json` (median, p95, max, cold, timeouts, failures, threads, CPU model, cores,
  commit, target comparison). **A missed `targets` entry is reported, not an error.** The exit code is non-zero only
  if a hit failed.

Scenario fields used by the bench: `aim` `{ xM, yM, wM, hM, standoffM, speedRangeMs }` (a window in scene metres;
laser origins start `standoffM` back along the beam), `targets` `{ medianMs, p95Ms, ceilingMs, battleTotalMs }`,
`battle`, `maxSimTimeS`. `SandSim.Runner run` ignores them and plays the scenario's own events.

## 5. Contract tests (`SandSim.Tests/Harness/V2ContractTests.cs`)

Run against every harness registered in `HarnessCatalog`, so your adapter gets them for free:

- the required material names are present;
- every official ship and coupon scene loads through `TryLoadSceneSpec` with its component tags, an untouched health
  of exactly 1 for every component, a positive mass, and a first step that succeeds;
- a hit on `hull-box` reports the projectile through `ReadBodies` with the spec mass (within 5%), per-component
  health stays in [0, 1] and never rises, event frames can be read back;
- no launch is refused at 5 m/s, 300 m/s, 3, 8, 15 or 20 km/s, or for a 2.5 mm slug;
- `PaintOp.ComponentId` sticks, and 0 leaves the component alone;
- metrics reported under the stable keys are finite.

Not in the contract tests (the brief's section 6 tests do these): physics, conservation, the `BodyId` overlay
matching `CellCount`, and `BeginReplay` independence. Add yours to `SandSim.Tests`.

## 6. Workbench

The workbench keeps working with the pass-1 entrants through the defaults: official scenes are painted onto their
canvas scenes (gas, bonds and component tags are skipped and listed in the load report), and they report no bodies
and no health. A model that implements the members above loads the official scenes natively and shows bodies and
per-component health in the workbench's "Components + bodies" window and as viewport markers.

## 7. Ambient-air boundary (12 Dec, branch `feature/ambient-boundary`)

Additive, as above:

- `SceneSpec.Boundary` (JSON `"boundary"`, optional): absent or `"exterior"` = everything beyond the grid edges is the
  `exterior` material, as before; `"ambient"` = ambient air beyond the edges, held at each edge cell's load state
  (see NOTES, "Ambient-air boundary"). `SceneSpec.AmbientBoundary` is the parsed flag (not serialised). `Validate()`
  rejects other values; old scenes need no change.
- `ISimHarness.SupportsAmbientBoundary` (default `false`): true if the sim honours it. A sim without it loads an
  ambient scene with its usual vacuum edges; the workbench adds a load warning.


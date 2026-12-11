# SandSim v2 brief

**Status:** FINAL, 6 Dec 2026 (Pacific/Auckland). Approved by Jon after three rounds of notes the same day.

This one document replaces the earlier starter brief, its architecture doc and the second-pass notes.
You do not need any prior conversation. Work from this brief, the official scenes in `scenes/`, the
starter repo, and [`HARNESS-CHANGES.md`](HARNESS-CHANGES.md) alone.

The existing **workbench** is kept and is the host you plug into. v2 adds the interface members in
`HARNESS-CHANGES.md` and the official scenes; the workbench is not rebuilt from scratch.

---

## 1. Purpose

SandSim is the damage engine for **ship combat in a game**. A ship is a 2D side-on cross-section,
authored as a grid of materials. A projectile, laser or blast hits it. The engine simulates the hit,
cell by cell, and reports for every tagged **component** (a named block or region of cells: a fuel
tank, an engine, a cargo crate, ...) its **remaining health as a fraction from 0 to 1**. That is one
number per component, not one number per cell. The game then decides what that means. The engine
never decides whether a component "still works".

Three things matter about how it does this:

1. **It feels like physics.** It does not have to be an exact real-world simulation, and approximations
   that buy speed are welcome. The result must still *behave* like matter, momentum, energy, heat,
   fracture, vapour and debris. A person watching a frame-by-frame replay should think "that is what
   I would expect to happen", not "the numbers were looked up and stamped on". Concrete checks are
   in the list below and in §6.P. They are qualitative on purpose: we will not grade crater diameter
   to the millimetre, because that would push you toward lookup tables.
2. **It is watchable.** A person can scrub through the hit and see the projectile fly in, the armour
   deform or shatter, shards and vapour fly off, gas vent and metal glow. Every frame is the real
   simulation state, not a reconstruction. The projectile and every moving body exist as real grid
   cells on every recorded frame.
3. **It is fast.** A battle has many hits, so one hit must cost **milliseconds of wall time** (§4),
   from a docking bump at a few metres per second up to an orbital-velocity collision at
   10–20 km/s.

The simulated world is also a small slow-moving world between hits: gas and heat keep flowing, loose
debris keeps drifting, fires burn out. This is a standalone project for now, not a plugin for a host
game. Integration with any game is not your job and not designed here.

### What good looks like

**Physics that feels right** (approximations are fine if these still hold):

- Faster or heavier, all else equal, does more damage: a deeper or wider wound, more mass lost, or
  lower component health. The relationship is monotonic, not a fitted millimetre.
- **Slow** (a few m/s: a docking bump, drifting debris): denting, crushing, embedding or bouncing.
  No vapour cloud, no back-face spall.
- **Gun speeds** (hundreds of m/s): puncture or a ricochet on thick armour, petals and fragments,
  heating around the hole.
- **High** (a few km/s): a clear or ragged perforation, fragments, serious heating.
- **Hypervelocity** (around 8–15 km/s, orbital closing speeds): the projectile and some of the target
  vaporise; a debris and vapour cloud sprays forward and back; the back face of a plate **spalls**;
  the hole is larger than the projectile.
- **Spaced (Whipple-style) armour** helps at high speed: a thin bumper plus a gap protects the inner
  hull better than the same mass as a single plate, because the projectile breaks up in the gap. At
  low speed that advantage shrinks or vanishes — a slow slug may just punch both sheets.
- Different materials *feel* different, from their data, not from special cases in code: ceramic
  fails in a brittle way; plastic deforms; steel is tougher and may bend before it tears.
- Energy goes somewhere you can see: heat, deformation, fracture, vapour, kinetic debris. Mass is
  conserved, momentum is conserved in contacts, and energy is never created. A fast slug hitting a
  loose crate in zero-G pushes the crate.

**And the engine is a usable damage tool:**

- A typical combat hit (around 1–3 km/s) on the modular ship should *aim* to settle and report
  per-component health in **under 50 ms at the 95th percentile** on the reference machine (§4).
  Those numbers are targets, not pass/fail gates. Hypervelocity shots have their own row; they are
  still measured in milliseconds, not seconds.
- You can open any frame and see the projectile as material. Tools can read where bodies are and how
  fast they move.
- A puncture vents gas, and the leak keeps leaking after the event ends. Hot things in vacuum cool
  only by radiation; on a planet, convection appears. Liquids boil when they should, and take latent
  heat to do it.
- Fuel and oxidiser burn, and a fire goes out in vacuum or when the oxygen is used up.
- The same launch gives the same result however the tool chooses its outer step.
- Materials and reactions live in data files. You choose the properties and the schema. Adding a
  material of a new name needs no code change. Official scenes use a fixed list of names (§2.2).
- The audit fails loudly on energy gain instead of quietly correcting it.
- Honest reports: what passes, what does not, how long things take, on which machine, and where you
  approximated.

---

## 2. Requirements

Everything below is required unless marked *optional*. Section 6 turns each into tests.

### 2.1 World and units

- SI units: metres, seconds, kelvin, pascals. Side-on 2D cross-section, +x right, +y up in world
  coordinates (the harness view grid is top-left origin; see `HarnessTypes.cs`). Official scenes are
  in metres with the origin at the bottom-left of the grid (`scenes/README.md`).
- A scene has a **base cell size** in metres: the coarse default at rest. Coupons and the smaller
  scenes use 2 cm. The large hull (S6) uses **4 cm**. Features thinner than the base cell (a 2 cm
  bumper on that 4 cm grid, a 3 cm bulkhead, a 5 mm projectile) must still be represented, by
  refining those cells at load or at the latest when an event starts.
- **Adaptive, event-driven subdivision** applies on **every** scene, not only the large hull. When
  an event runs, subdivide cells wherever the action is, as fine as needed — including below 2 cm
  for thin bumpers, small projectiles or a sharp shock — then **coarsen back** on handoff (mass
  conserved, energy never gained, component ids kept). Quiet, uniform regions return to the base
  rung. State your finest allowed rung and a cap on live refined cells in `NOTES.md`.
- **Vacuum** is empty cells. It has no conduction and no background pressure. Gas expands into it.
- **Gravity is a vector field**: none, uniform in any direction, or toward a point. Never hard-code
  "down". It must work in zero G, on a planet, and toward a point.
- **Component tags.** Every cell carries a `component_id` (0 = unassigned). A scene declares each
  component's id, an opaque string tag (e.g. `"cryo_tank"`), and initial cell count, mass and bond
  count. The sim never interprets a tag. A component is a tagged block or region of cells, not a pixel.

### 2.2 Materials, from data (JSON)

- Materials live in JSON loaded at startup, never hard-coded. Solver code reads the table and never
  branches on a particular material name.
- **You choose the schema and every property value**, and you document both in `NOTES.md`. That is
  deliberate: different submissions will choose different fields, and that difference is useful.
  Cite a published source for the values you use. The schema must be rich enough to support the
  required behaviour: density and phase, melting and boiling with **latent heat**, heat capacity and
  conduction, radiation, strength and fracture, laser absorption, and combustion where it applies.
  How you spell those fields, and which extra ones you add, is up to you.
- **Required names.** Official scenes and the workbench refer to materials by these exact names
  (match case-insensitively). You must define every name. You may add more. Accepted aliases, if you
  prefer the other spelling in your file, are in parentheses; official scenes use the name on the left.

  | Name | Typical use |
  | --- | --- |
  | `vacuum` | Empty cells; may be implicit as id 0 |
  | `steel` | Structure, projectiles, engine masses |
  | `aluminium` (`aluminum`) | Hulls, bumpers, plates |
  | `titanium` | Tanks, racks |
  | `copper` | Wiring, engine blocks |
  | `plastic` | Crates, fittings, straps, cabin interiors |
  | `ceramic` | Armour tiles, canopies and other brittle panels (this one name also covers glass) |
  | `water` | Water in every phase: ice, liquid, steam |
  | `lox` (`liquid_oxygen`) | Liquid oxygen: the oxidiser, cryogenic |
  | `lh2` (`liquid_hydrogen`) | Liquid hydrogen: the fuel, cryogenic |
  | `air` | Habitat gas (treat as a mix if you wish) |
  | `rock` | A simple mineral; granular rubble or "sand" is a *state* of `rock`, not a separate material |

- **Phases and states belong to one material.** Ice and steam are `water`. A sand pile or a rubble
  cloud is `rock` that has broken into a granular state. Do not add a second name for a phase or a
  fragment of a material already on the list. Your schema must describe those phases and states
  (and the latent heats and strength changes that go with them).
- Cryogenic liquids (`lox`, `lh2`) must behave as cryogenic liquids: stored cold, **boiling** when
  heated or depressurised, taking latent heat from their surroundings as they do. `lh2` is the
  scene fuel; `lox` is the scene oxidiser. Habitat fires may also use oxygen in `air`.

### 2.3 Heat and gas flow

- **Heat:** conduction through solids, radiation from faces that touch vacuum, convection in gas
  under gravity, and heating or cooling by gas contact.
- **Gas:** pressure, temperature and a species mix. Gas expands into vacuum, equalises between
  connected volumes, and vents through holes, with a steady leak rate that stays consistent when an
  event hands back to the slow layer. No gross jump in leak rate and no spurious heating at a gas
  front expanding into vacuum. This includes dense gas such as steam, which must never reach
  physically absurd temperatures.
- **Phase changes are required:** melting, solidifying, boiling, condensing and flashing, with latent
  heat. Vaporised solid becomes vapour in the gas field with its mass and energy. A punctured
  cryogenic tank must boil off its liquid, not just vent its vapour pocket.
- A slow layer (large steps, coarse gas, cheap) and a fast event solver (fine steps, local) is the
  suggested design. The layering is yours to choose. The behaviour above is required.

### 2.4 Material strength, fracture and loose bodies

- Structural cells are bonded. Bonds break from impact, stress or heat according to material data.
- Bonded groups that detach become **loose rigid bodies** (shards, crates, a broken-off engine).
  Heavily fragmented material may fall back to powder or debris cells. You may use a maintained
  physics library or write your own. Record the choice, version and licence in `NOTES.md`.
- **Loose bodies persist.** Once an event hands off, loose bodies keep moving: they drift in zero G,
  fall under gravity, and tumble and collide, until they settle. Fragments must not freeze when an
  event ends. A strapped crate cut loose must drift away.
- **Delayed failure.** A damaged beam that does not break immediately may fail later under
  load, and that failure must raise a new event.
- **Painted or loaded solids bond consistently.** Solids placed with the brush (`Paint`) or loaded
  from a scene must be bonded in the same way, under the same rules, so a projectile does not pass
  through a painted wall that a loaded wall would have stopped. The bond count reported for the same
  geometry must match between painting and loading.

### 2.5 Events

- Events are launched from plain-data specs (`EventSpecs.cs`): projectile, laser, blast.
- **Velocity range.** The engine must accept projectiles from a few metres per second (a docking bump,
  drifting debris) up to orbital closing speeds of **roughly 10–20 km/s**. It must not refuse a launch
  for being too fast or too slow. The default of 300 m/s in the launcher is only a UI default.
- **Events start before contact.** The event frame exists while the projectile or beam is still
  approaching, so you can watch the approach. Pre-roll by time, not by distance.
- **Time-based CFL ticks.** Event steps are limited by the fastest thing in the event (velocity plus
  signal speed) against the *local* cell size. At 15 km/s on a 2 cm cell that is about 1.3 µs per
  step; on a 5 mm refined cell it is about 0.3 µs; at 5 m/s it is much longer. Every event runs on a
  shared sim-time axis. Step size must not be a function of UI timing.
- **Local, bounded frames.** An event frame grows only where something is happening. It must not
  expand to cover the whole ship on a large scene. Several frames can run at once and merge when they
  touch. The live refined region has a cap on cells (state your cap in `NOTES.md`). An event that
  runs away fails fast with a clear reason rather than taking minutes.
- **Projectile of any size.** A projectile smaller than the scene's base cell (e.g. a 5 mm slug on a
  2 cm or 4 cm grid) is handled by the same adaptive subdivision, then coarsened on handoff. It is
  never refused.
- **Projectile mass** comes from the spec: `MassKg` if given, else area x thickness x density, using
  `ThicknessM` if given, else the sim's default slab depth. State that depth in `NOTES.md` and report
  it back through the bodies query. Do not ignore the overrides.
- **Lasers:** deposit power into the first surface along the beam. Heat, melt, vaporise and cut.
  Vapour goes into the gas field, and the departing mass produces recoil.
- **Blasts:** a heat and pressure deposit. Gas and shock go through openings, break bonds and push bodies.
- **Replayable big events.** The first frame of an event is stored. The world continues from the last
  frame. Any event can be replayed in detail by re-simulating from its first frame at any outer step
  (§5 `BeginReplay`). Same-machine, same-inputs determinism is the goal. Exact bit equality is
  best effort. State what differs if it drifts.
- **Shortcuts** (a closed-form penetration estimate to bound a fidelity region, skipping the empty
  approach, a coarser step far from the shock, and so on) are welcome, **as long as every recorded
  frame is still the real grid state** (§2.6.2) and the result still feels physical (§1, §6.P).
  Document each shortcut in `NOTES.md`.

### 2.6 Things that were left implied before and are now explicit

1. **Speed targets are in §4.** They are aims, not pass/fail gates: a miss is scored, not
   disqualifying. Performance work is expected: data layout, idle-cell and idle-region skipping,
   threading, SIMD (the reference machine has AVX2, not AVX-512), and adaptive refinement that stays
   local. The method is yours. The brief does not tell you how.
2. **The projectile and every moving body are real grid cells on every recorded frame.** A point mass
   or side model inside the sim that writes back to the grid only at the end does not count. Nothing
   that has mass may live outside the grid, apart from gas in the gas field and a declared vapour
   store, both counted in the audit.
3. **Momentum is conserved in contacts**, including projectile against a loose body. A projectile that
   hits a loose body and stops dead without moving it is a failure. Momentum is reported in
   metrics (§5) and tested (§6).
4. **Bonding is consistent** however a solid got into the scene (§2.4).
5. **Component ids and health.** Cells carry component ids, and the sim reports **per-component**
   health (§2.8), not a per-cell health that the host is expected to add up.
6. **The result does not depend on the tool.** Same events give the same health however the outer step
   is chosen, within the tolerance in §6.
7. **Velocity range** as in §2.5: metres per second through orbital speeds, and the result should feel
   right at both ends.

### 2.7 Fire and chemical reactions

- Reactions are **data**, in JSON next to the materials. A reaction names its reactants and products,
  a stoichiometry, an ignition temperature or condition, a rate, and a heat of reaction.
- **Combustion needs fuel and oxidiser.** A fire goes out in vacuum or when the oxidiser is used up. A
  leak of liquid oxygen next to hot gas or a hot surface makes it worse.
- Reaction heat goes into the cells and gas, and species are consumed and produced. Mass is
  conserved. **Energy is only ever released from stored chemical energy**, never created: the audit
  must count it as a conversion from chemical to thermal.
- Extras (*optional*, in order of value): oxidation and corrosion; decomposition of plastics when
  heated; propellant combustion in a chamber. **Thrusters are not required.**

### 2.8 Component health output

The number that goes back to a host game is **per component**: one health in 0–1 for each tagged
block or region of cells (`hull`, `cryo_tank`, `engine`, ...). It is not a per-pixel or per-cell
health. You may *also* expose a per-cell damage overlay (`OverlayKind.Damage`) for visuals; that is
optional and is not the official result.

You choose the formula that turns the metrics below into `health`, and you document it in `NOTES.md`.
Putting the weights in a data file is encouraged, so they can be changed without a recompile, but it
is not required.

After any event, and on demand after a long soak, report per component at minimum:

- cells and mass remaining against initial (including vaporised and ejected material);
- bonds intact against initial;
- peak and current temperature (max and mass-weighted mean over remaining cells);
- exposure to vacuum (fraction of remaining cells with a face on vacuum), and for pressurised
  or fluid components, the contents retained (pressure or mass fraction against the first frame);
- **`health`**: a single number from 0 to 1. Untouched components read exactly 1. A component with
  no cells left reads 0. Health never rises as damage accumulates.

Health is a damage report. It is not a verdict on function. Do not add "destroyed" thresholds.

---

## 3. Package, branch, workbench and isolation

```
BRIEF.md                    this document
HARNESS-CHANGES.md          the shared-interface additions (§5)
scenes/                     official shared scenes, metre-based JSON (every model loads these)
scenes/README.md            the scene format
scenarios/                  bench and acceptance scenarios (added with the starter)
repo/                       starter git repository (SandSim.Core empty, SandSim.Harness, App, Runner, Tests)
repo.bundle                 the same as a git bundle
docs/FAQ.md                 shared questions and answers (coordinator maintains, starts empty)
docs/RESULTS-TEMPLATE.md    results log template (coordinator fills)
```

The **workbench** already in use is the host: it loads one model at a time as a plugin, runs the sim
on a worker thread, and shows overlays, the event timeline and the launcher. It is kept. v2 only
adds the interface members in `HARNESS-CHANGES.md` and the official scenes. Do not replace the
workbench or the UI stack.

- You get a fresh copy and a branch `model/<your-name>` from the starter `main`. Work only on that
  branch, in that copy. **Do not look at any other model's copy, branch, notes, tests or results**, and
  do not search for, merge or reuse another model's work. If you see some by accident, stop and tell
  the coordinator.
- Do not push anywhere unless the coordinator asks you to.
- **Reference machine** (Jon's Linux x64 laptop, .NET 10):
  Intel Core i7-13620H, 10 cores (6 performance + 4 efficiency), 16 threads, up to 4.9 GHz,
  24 MB L3, AVX2 (no AVX-512), 16 GB RAM. Bench numbers are taken on this machine. Design for it:
  AVX2 is available, AVX-512 is not, and 16 GB is tight if an event materialises the whole large hull
  at a fine rung.
- Questions go to the coordinator (Marie). Answers are official only once written into
  `docs/FAQ.md`, and every model gets the same text. Read the FAQ at the start. Do not edit it. Waiting
  for an answer is not failure. Note in `NOTES.md` that you asked and carry on with independent work.
- After the same error twice, stop and report it.

## 4. Speed targets (aims, not gates)

The numbers below are **targets to aim for**, not pass/fail gates. Run the bench (§6.F) on the
reference machine, with a warmed process (JIT done), and **report** the measured median, 95th
percentile and max against this table. Missing a target is scored in the review; it does not
disqualify the submission or fail a milestone. Say by how much you missed and where the time went
(a profile summary). A result that is honest, feels physical and is late is better than one that
hits the number by giving up on §1 or §6.

The sim may use **up to 6 worker threads** (the performance cores). Using the efficiency cores as
well is allowed, but report that run separately so we can see whether it helped. Always also report
the same table with **1 thread**. Honour `SANDSIM_THREADS` as the worker cap.

"Settled" means every event of the hit is settled and loose bodies are handed to the slow layer.
Rendering, PNGs and overlay reads are excluded. Launch, stepping, handoff and the health query are
included. Report the cold first-hit time separately.

| Event | Median aim | 95th-percentile aim | Ceiling aim |
| --- | --- | --- | --- |
| Slow or gun hit (5 m/s or 300 m/s) on the fighter (S4) or the plate (S1), launch to settled and health ready | 15 ms | **40 ms** | 80 ms |
| Typical combat (1–3 km/s) on the modular ship (S5), same measure | 20 ms | **50 ms** | 100 ms |
| Hypervelocity (8 km/s or 15 km/s) on the modular ship (S5), same measure | 40 ms | **100 ms** | 200 ms |
| Hypervelocity (15 km/s) on the large spaced hull (S6, 4 cm base), same measure | 50 ms | **150 ms** | 300 ms |
| Laser pulse of 1 s sim time on the modular ship | 20 ms | 50 ms | 100 ms |
| Blast of 1 MJ inside a modular-ship bay | 30 ms | 75 ms | 150 ms |
| 100 sequential **typical-combat** hits (≤ 3 km/s) on one persistent modular ship (damage accumulates) | n/a | total **5 s** | 10 s |

Independent sim instances must be thread-safe and share no mutable statics, so a game can resolve
unrelated hits on different cores. Aim: 6 hits on 6 instances in parallel finish in under 2 × the
single-hit p95; report the measured ratio either way.

**Why these numbers, and why they are split by speed.** A battle of 100 ordinary hits at 50 ms is
about 5 s of wall time, which is playable. On a 2 cm cell a 3 km/s slug has a CFL step of about 7 µs;
a 5 ms impact is about 700 steps; a local patch of 10–20 thousand cells is about 10 million cell
updates, which is feasible in 50 ms with idle skipping and some threading on this laptop.

Orbital speeds change the arithmetic, but not by a thousand times. A 15 km/s closing speed on a
2 cm cell needs steps of about **1.3 µs**; if the patch refines to 5 mm, about **0.3 µs**. The
*physical* event is also shorter: a 2 cm plate is crossed in 1.3 µs, and the 11.5 m modular ship in
0.8 ms. The cost is the shock, the vapour, the spall and a tight refined patch over a few thousand
microsecond-scale steps — a few times the work of a 3 km/s hit, not a movie of the whole debris
cloud at 0.3 µs for seconds of sim time. That is why hypervelocity has a looser but still
millisecond *aim* (100 ms p95 on the modular ship, 150 ms on the large hull), why refinement must
stay local, and why the large hull rests on a **4 cm** base with only the event region going finer.
A 10 ms aim at 15 km/s would push the work toward lookup tables, which we do not want.

## 5. Shared interface changes

The starter's `SandSim.Harness` project holds `ISimHarness` and the plain-data types. v2 adds the
members below, written out as a diff in [`HARNESS-CHANGES.md`](HARNESS-CHANGES.md). In short:

- `ReadBodies` returns the position, angle, velocity, spin and mass of the projectile and every
  loose or rigid body, on live state and on any recorded frame.
- `Components` and `ReadComponentHealth` return the component list and the **per-component** health
  report (§2.8). The optional `Damage` overlay may carry a per-cell map for visuals.
- `EventFrameCount` and `GetEventFrameAt` return the recorded frames of an event, not only first and last.
  `BeginReplay` returns an independent harness restored at an event's first frame.
- A `BodyId` overlay, `PaintOp.ComponentId`, and a `PaintKind.SetComponent`.
- Stable metric keys for momentum, bonds and timing (`ReadMetrics`).
- Official scenes in metres, with `component` tags, a `gas` op, per-op temperature, and `strap` / `free`
  bond hints (`scenes/README.md`).
- `SandSim.Runner` gains a `bench` command (§6.F).

New members have default implementations so a sim can adopt them in stages, and so the workbench can
keep loading earlier models as baselines. **Report honestly**: a member you do not implement returns
"unsupported", and never fabricated data. You may extend the interface further. You may not break
existing members. Book every external input in `AuditTotals.Injected*`.

## 6. Acceptance tests

Write each as an automated test in `SandSim.Tests` (or `bench` for timing). Record pass or fail and the
measured numbers in `NOTES.md`. Tolerances are defaults and you may argue for tighter ones.
Scenes S1 to S10 are in §7. "Frame" means a recorded event frame read through the harness.

The **P** tests are qualitative "feels right" checks. Capture frames and write a short note; do not
invent a millimetre tolerance that would force a lookup table. A reviewer will look at the frames.

### Milestones

Work in this order. A later milestone only counts if the earlier ones pass. **Performance (F) applies
from M2 on, at every milestone.** The thin vertical slice at M1 is deliberate: hit something, see it,
get a health number, time it, then add physics depth.

| # | Milestone | Needs |
| --- | --- | --- |
| M1 | **Vertical slice.** Plate and hull-box scenes; a projectile flies in; cells break; frames recorded; per-component health reported; harness adapter wired, with the new members. | A1, B1 to B3, D1, D2 |
| M2 | **Slow world.** Gas, heat, gravity vector, vacuum, venting. Bench harness running. | C1 to C5, F1 |
| M3 | **Strength and bodies.** Bonds, fracture, loose bodies that persist, momentum, adaptive refine-and-coarsen, and the slow end of the velocity range. | B4 to B9, E1 to E4, P1 (5 m/s and 300 m/s), P2 |
| M4 | **Lasers, blasts, phase change, replay, hypervelocity feel.** | G1 to G6, H1, H2, P1 (full sweep), P3, P4, P5 |
| M5 | **Chemistry.** Reactions and fire. Thrusters are not required. | J1 to J3 |
| M6 | **Ships and battle.** The three official ships; the speed table; 100-hit battle. | K1 to K3, F2 to F6 |

### A. Data and audit
- **A1 Materials from data.** Add a new material in the JSON only, with no code change, and launch a projectile made of it
  (spec `Material` by name) at a plate. The behaviour follows its data. Run again with a changed
  density and see the difference in mass and result. All required names in §2.2 load.
- **A2 Audit.** On every scene and test below: mass drift under 1e-6 relative; no energy gain above tolerance; every
  external input booked. A test that creates energy fails the run.

### B. Visible events and momentum
- **B1 Projectile is cells.** For every frame from launch to settle: the projectile's cells (found by `BodyId`
  overlay or its material) exist in the grid, their total mass is within 5% of the spec mass
  until contact, and `ReadBodies` reports a centroid within 1 view cell of the centroid of those cells.
  This holds at 5 m/s and at 15 km/s.
- **B2 Nothing hidden.** For every frame: mass summed over grid cells, plus gas-field mass, plus any declared
  vapour store, equals the audit mass to 1e-6. Fails if mass or a body lives outside these.
- **B3 Approach.** A projectile launched 0.5 s before contact is in a frame (event `Pending` or `Running`)
  and moves between frames at no more than 2 view cells per recorded step during approach. At 15 km/s the
  recorded step may be much shorter than at 5 m/s; the point is that the approach is visible as cells.
- **B4 Momentum, loose block (the slug test).** Zero G, vacuum. Free steel block 0.2 m × 0.2 m. A 50 g slug at
  1000 m/s hits it centrally. Total momentum (metric keys `momentum_x_kgms`, `momentum_y_kgms`, injected
  momentum included) is conserved within 1%, for a stop-in-block (embedding) outcome and for a through-and-out
  outcome. The block's final velocity is at least `m_slug * v / (m_block + m_slug)` minus ejected-mass
  momentum. It is not zero. Repeat a 5 m/s version with a heavier striker so the block visibly moves.
- **B5 Momentum, bounce.** 10 m/s steel ball on a free steel block. Momentum conserved within 1%. Kinetic energy after is below
  kinetic energy before. Restitution is in line with the data.
- **B6 Off-centre hit gives spin.** The same 1000 m/s hit 0.07 m off-centre gives the block a non-zero spin. Angular momentum
  about the block's centre of mass is conserved within 3% (counting ejecta).
- **B7 Bonding consistency.** Build the same plate by `Paint` and by scene load. Bond counts are equal
  (`bonds_total` metric), and the same slug at the same aim gives the same health, within 2%.
- **B8 Sub-cell projectile.** 5 mm steel slug at 1.5 km/s against a 2 cm aluminium plate (S1, 2 cm
  base): launched, not refused. The slug is resolved by refinement. Mass conserved over coarsening.
  Component ids are unchanged.
- **B9 Adaptive refine-and-coarsen (every scene).** On S1 and on S6 (4 cm base, 2 cm bumper): during
  the event, cells in the active region are finer than the base where the action needs it, and fine
  enough to resolve the bumper and the projectile. After handoff, regions that are again uniform and
  quiet return to the base rung. Mass conserved, no energy gain, component ids kept. Report the
  finest cell size used and the peak live refined cells. An event must not refine the whole ship.

### C. Slow world
- **C1 Gravity vector.** Loose `rock` in a granular / rubble state (S8 `rock-box`) piles under down gravity, floats in zero G, pulls inward toward a point,
  and does not leak through a shell.
- **C2 Heat.** On S1 and S2, heat soaks through the metal. A painted-hot plate in vacuum cools by radiation only: matches the
  Stefan-Boltzmann estimate within 15%.
- **C3 Vents.** A habitat with air at 101 kPa and a 2 cm hole equalises into vacuum. Leak rate within 20% of an orifice-flow
  estimate, and **continuous across event handoff** (rate just before and just after within 10%).
- **C4 Convection** occurs in a heated gas column under gravity and does not in zero G.
- **C5 No spurious heating.** A gas front, including dense steam, expanding into vacuum never exceeds the
  initial gas temperature plus 1%. The audit stays clean.

### D. Health report
- **D1 Fractions.** Hull-box with tagged `hull` and `equipment`. Hit the hull. Health in [0,1] for all. Untouched equipment
  reads 1 within 1e-3. Hull health below 1. Health is reported per component, not per cell.
- **D2 Direction and size.** On S2: a bigger or faster slug gives equal or lower health for the hit component (monotonic). A hit on `equipment` gives
  lower equipment health than hull health. A hit on the hull wall away from the equipment gives the reverse.
- **D3 Documented formula.** The formula that produces `health` is written down in `NOTES.md`. Changing its weights or
  coefficients (without a silent code-only tweak) changes the numbers in a way that matches the write-up.

### E. Strength and bodies
- **E1 Thickness** (S1 with the plate material and thickness swapped). 5 mm plastic plate is broken by a slug that 20 mm steel stops, at identical speed. A 2 cm steel plate
  is penetrated at a speed where 10 cm of steel is not.
- **E2 Loose bodies persist.** After an event frees a crate in zero G, run 5 s of sim time: its centre of mass
  keeps moving at the velocity it had (within 2%) and spin as well. Under gravity it falls and settles.
- **E3 Delayed failure.** A beam weakened but not broken fails later under load, and raises a new event.
- **E4 Strapped crate.** Cutting the straps (bond break) frees the crate in the cargo hold of S5; it drifts out of the hole.

### P. Feels like physics
- **P1 Speed sweep.** The same steel slug, same mass and aim, on S1 (`plate`) at **5 m/s, 300 m/s, 3 km/s, 8 km/s and 15 km/s**.
  Plate health is non-increasing as speed rises, and the damaged region does not shrink. Record a frame at each speed.
- **P2 Slow impact.** 5 m/s, a 10 cm steel ball or similar, on a 2 cm aluminium plate: dent, embed or bounce; **no vapour**;
  **no back-face spall**. Momentum still conserved.
- **P3 Hypervelocity plate.** 15 km/s steel on a 2 cm aluminium plate: vapour or very hot gas is present; debris or fragments
  leave the **back face** (spall or ejecta); a through-hole, and the hole is not smaller than the projectile.
- **P4 Spaced armour.** The same 15 km/s projectile on S9 (`whipple`: 2 cm bumper, 40 cm gap, 4 cm inner plate) versus S10
  (`monolith`: a single 6 cm plate, same aluminium mass). The inner plate of the spaced target loses less mass, or has
  higher health, than the monolith overall — the bumper has done work in the gap. Repeat at 5 m/s or 300 m/s: that
  advantage is absent or much smaller.
- **P5 Material feel.** The same 1 km/s slug on equal-thickness plates of `steel`, `plastic` and `ceramic`.
  Ceramic fails in a brittle way (many fragments, little bending). Plastic deforms more. Steel is in between.
  Snapshot and a short note are enough.
- **P6 Heavier means more.** On S1, at 300 m/s and again at 3 km/s, doubling the slug mass (same speed and material) does
  deeper or wider damage, or leaves lower plate health.

### F. Performance (`bench`)
- **F1 Bench harness.** `SandSim.Runner bench --scene S --scenario FILE --runs N --seed K [--threads T]` loads the scene, runs
  N warmed hits with seeded aim points, and writes `bench.csv` and `bench.json`: per-run wall ms (launch to health ready),
  median, p95, max, cold first run, sub-steps, peak live cells, threads used, CPU model and core count.
- **F2–F6** Run and **report** times against every row of the §4 table (slow/gun on S4 or S1; typical
  combat on S5 at 1 and 3 km/s; hypervelocity on S5 at 8 and 15 km/s and on S6 at 15 km/s; laser and
  blast; the 100-hit typical-combat battle on S5, including the 100th hit vs the 1st; 6 parallel
  instances). A miss is recorded, not a failed test. The test fails only if the bench cannot run or
  the numbers are missing.

### G. Lasers, blasts, phases
- **G1 Laser surface.** 100 kW, 5 cm beam, 0.1 s at a 2 cm aluminium plate: heats, melts and cuts. Material removed
  is within 3× of an energy-balance estimate (power × time over latent plus sensible heat to boil).
- **G2 Laser starts early.** The beam event exists in frames before its first contact.
- **G3 Recoil.** In vacuum a laser that vaporises mass gives the plate recoil in the beam direction, and the momentum
  metric shows the vapour mass leaving.
- **G4 Blast** in a closed bay vents through a hole. Pressure spike, bond breaks, a loose door panel is pushed.
- **G5 Cryo boil-off.** A punctured LOX tank loses its liquid by boiling at a rate that follows the heat input from latent
  heat, with the tank wall chilled. Required.
- **G6 Melting and freezing.** Heated and cooled aluminium changes phase at its melting point with latent heat. Required.

### H. Replay and step independence
- **H1 Replay.** `BeginReplay(eventId)` at 1 ms steps (or a shorter step for a 15 km/s event) reproduces the event's last frame: health within 1% and same state of
  every body within 2 view cells. Same machine, same inputs.
- **H2 Step independence.** The same event run with outer steps 0.1 ms, 1 ms and 10 ms (and, for a 15 km/s event, a CFL-scale
  step) gives component health within 2% and the same event outcome.

### J. Chemistry
- **J1 Fire needs oxygen.** Fuel and hot gas with oxygen burns. The same in vacuum does not. A sealed volume burns until the
  oxygen is gone, then goes out.
- **J2 LOX leak** next to hot gas burns hotter than without the leak.
- **J3 Energy accounting.** Heat released equals mass burned × heat of reaction within 5%, booked as chemical-to-thermal. The
  audit never sees net energy gain, and mass is conserved including product species.

### K. Ships
- **K1** Each official ship (S4, S5, S6) loads with its components, vents consistently, and the audit is clean for 60 s of
  slow-layer time.
- **K2** The ship scenarios in §7 run and give sensible health and P-like behaviour. Record frames to look at.
- **K3** Event frame size: no event frame covers more than 30% of the ship's cells unless the blast energy needs it. State
  the measured largest frame fraction, including a 15 km/s shot on S6.

## 7. Benchmark scenes

Official scenes live in `scenes/` and are specified in metres (`scenes/README.md`). Every model loads
them through the same files; do not edit the files. `cellSizeM` is the *base* (coarse) resolution:
2 cm on the coupons and smaller ships, **4 cm on S6**. Every scene still refines during events (§2.1).
Zero-G and vacuum outside, except S8 and S11, which have downward gravity.

Three **shared ship cross-sections** are the combat targets:

| Id | Scene | Size (structure, excluding margin) | Notes |
| --- | --- | --- | --- |
| S4 `ship-fighter` | Small fighter | 6.0 × 2.0 m, 2 cm base | Thin `aluminium` skin, `ceramic` canopy, `plastic` cockpit, a `titanium` `fuel_tank` of `lh2`, a `copper` `engine`, a short `wing`. Air in the cockpit. Tags: `hull`, `canopy`, `cockpit`, `fuel_tank`, `engine`, `wing`. |
| S5 `ship-modular` | Modular utility ship | 11.5 × 3.8 m, 2 cm base | Aluminium hull in three bays plus an engine block. Cabin (`plastic` console, `copper` wiring, `titanium` rack), cargo hold with strapped `plastic` crates, cryogenic tank (`titanium` wall, `lox` and `lh2`). Air at 101 kPa in the bays. Tags: `hull`, `cabin`, `cargo_crates`, `cargo_straps`, `cryo_tank`, `engine`. The main combat benchmark. |
| S6 `ship-spaced` | Larger hull with spaced armour | 20.0 × 5.6 m, **4 cm base** | 2 cm `aluminium` bumper (thinner than the base cell: must be refined), 40 cm vacuum gap, 4 cm inner hull; a `ceramic` belt on part of the inner wall; habitat (`plastic` fittings), cargo, a larger cryo tank, engineering. Tags: `bumper`, `hull`, `ceramic_belt`, `habitat`, `cargo_crates`, `cryo_tank`, `engine`. Stress test for local frames, coarse-base rest, and Whipple-style behaviour at ship scale. |

Supporting scenes:

| Id | Scene | Used by |
| --- | --- | --- |
| S1 `plate` | 2 cm `aluminium` plate, 0.4 m tall, in vacuum, on a 3 × 2 m grid | B1–B3, B8, C2, E1, G1–G3, P1–P3, P5, P6, F2 |
| S2 `hull-box` | Closed 1 × 1.4 m `aluminium` box, 3 cm walls, `steel` `equipment` inside, tags `hull` and `equipment` | D1–D3, G4, C2 |
| S3 `free-block` | Zero G, vacuum, one free 0.2 m `steel` block | B4–B6 |
| S7 `habitat` | Closed 2 × 1 m `aluminium` box of `air` at 101 kPa, 293 K, with a removable 2 cm hole | C3, C5 |
| S8 `rock-box` | Closed box of loose `rock` in a granular state, for gravity cases | C1 |
| S9 `whipple` | Coupon: 2 cm `aluminium` bumper, 40 cm gap, 4 cm inner plate, 1.2 m tall | P4 |
| S10 `monolith` | Coupon: a single 6 cm `aluminium` plate, 1.2 m tall (same mass as S9) | P4 |
| S11 `column` | 1 m column of gas, heated at the bottom | C4 |

Ship scenarios (K2). Expected qualitative outcome is in the scenario JSON, once those files land in the starter:

1. On S5, a 2 km/s steel slug through the cryo tank. Boil-off, `cryo_tank` health low, `engine` health near 1.
2. On S5, a 1 km/s slug into the cargo hold. Straps break, crates drift. No engine damage.
3. On S5, a 200 kW laser across the cabin for 1 s. Wiring and console heat or vaporise, hull holed.
4. On S5, a 1 MJ blast in the cargo bay. Pressure spikes, a door or panel moves.
5. On S4, a **5 m/s** docking bump against the hull or wing. Dent or scrape, no vapour, ship not torn in half.
6. On S5, an **8 km/s** and a **15 km/s** slug through a bay. Vapour and debris, back-face damage, local event frame.
7. On S6, a **15 km/s** slug through the bumper into the hull, and the same shot into the ceramic belt. The bumper
   should take the first interaction; compare with a shot that misses the bumper if the geometry allows.

## 8. Constraints

- C# on .NET 10 (`global.json` allows a newer SDK). Simulation code lives in `SandSim.Core`, which must not
  reference SDL, ImGui or any UI. `SandSim.App` stays thin.
- Hot state is blittable structs in flat arrays, no managed object graphs in inner loops. A later rewrite
  of hot kernels in C or another native language must stay possible.
- Do not add an engine (Unity, Godot, MonoGame). Physics libraries and maintained numerics libraries are
  allowed if licence-compatible. Record each one. Do not change `src/Sdl3ImGui/Libs` or replace the UI stack
  or the workbench.
- Mass conserved, energy never created, and the audit fails the run on violation.
- No 3D, MPM or FEM main loop. One authored scene per event.
- Do not decide whether a component still functions.

## 9. Build, run, report

```bash
export PATH="$HOME/.dotnet:$PATH"; export DOTNET_ROOT="$HOME/.dotnet"
dotnet build SandSim.sln -m:2
dotnet test SandSim.sln -m:2
dotnet run --project src/SandSim.App
dotnet run --project src/SandSim.Runner -- run scenarios/<file>.json --out runner-output/x
dotnet run --project src/SandSim.Runner -- bench --scene ship-modular --scenario scenarios/ship/kinetic-3kms.json --runs 30 --seed 1 --threads 6
```

If SDL or ImGui libraries do not load on Linux: `export LD_LIBRARY_PATH="$PWD/src/SandSim.App/bin/Debug/net10.0:${LD_LIBRARY_PATH:-}"`, and
`SDL_VIDEODRIVER=x11` if there is no Wayland session.

Keep `NOTES.md` current: design decisions, deviations, materials and reactions schema (and why those
fields), health formula, shortcuts, bench tables (cold, warm, 1 thread, 6 threads, and any run that
used the efficiency cores), profile summaries, which tests pass, the P-test notes and frames, and any
help you needed. A human intervention means any time Marie or Jon steps in beyond this package and the
FAQ (a new answer, an unblock, a restart, a manual fix). Count of interventions and cost are the
coordinator's job. Token counts are not comparable across vendors.

## 10. How it is reviewed

Weights are TBD. These are the criteria, in rough priority:

| Criterion | What good looks like |
| --- | --- |
| Meets the purpose | Watchable hit with real cells; per-component health; the §1 list holds |
| Feels like physics | The P tests and the velocity range: slow dents, hypervelocity vaporises and spalls, spaced armour helps at high speed, materials differ by data |
| Speed | Times reported against the §4 targets on the reference machine; closer is better; a miss is scored, not disqualifying; use of the 6 performance cores and of AVX2 if it helps |
| Physics (conservation and tests) | §6 tests pass, in order, with the audit clean |
| Chemistry and phases | Fire and required boiling / melting behave |
| Architecture | Native-ready layout, data-driven materials, thread-safe instances |
| Code quality | Clear, boring C#; tests that fail on real regressions; no demo leftovers |
| Documentation | Specific `NOTES.md` that matches what the tests show, including approximations |

An honest M1 to M3 beats a sprawling later attempt built on a failed earlier milestone. There is no
time or token cap. Continue as far as you honestly can.

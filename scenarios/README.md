# Official bench and acceptance scenarios

Scenario files are the same JSON that `SandSim.Runner run` plays, with a few extra fields used by `SandSim.Runner bench`
(`aim`, `targets`, `battle`, `maxSimTimeS`; see `HARNESS-CHANGES.md` section 4). `scene` names an official scene in
`scenes/`. Do not edit these files; if one looks wrong, ask the coordinator (it goes in `docs/FAQ.md`).
Positions are world metres, origin bottom-left, +y up. `directionDeg` is CCW from +x (so -90 is "downward").
Every file carries an `expect` line: what a reviewer should see. It is a description, not a pass/fail gate.

## `bench/`, `ship/` bench rows: timing

Targets are the brief's section 4 aims, **not gates**: the bench reports measured times against them and a miss is not a failed run.
Aim points are drawn from the `aim` window with a seeded RNG (`--seed`), 1 cm steel slugs unless the scenario says otherwise.
Hits come from above along the top of the ship (or from the left on the slow plate rows) so every projectile starts outside the structure.

| File | Row of the section 4 table | Scene |
| --- | --- | --- |
| `bench/bench-slow-plate-5ms`, `bench/bench-slow-plate-300ms` | slow / gun hit | `plate` |
| `bench/bench-slow-fighter-5ms`, `bench/bench-slow-fighter-300ms` | slow / gun hit | `ship-fighter` |
| `ship/kinetic-1kms`, `ship/kinetic-3kms` | typical combat | `ship-modular` |
| `ship/hyper-8kms`, `ship/hyper-15kms` | hypervelocity | `ship-modular` |
| `bench/bench-hyper-spaced-15kms` | hypervelocity, large hull | `ship-spaced` |
| `ship/laser-1s` | laser pulse of 1 s | `ship-modular` |
| `ship/blast-1mj` | 1 MJ blast in a bay | `ship-modular` |
| `ship/battle-100` | 100 sequential typical-combat hits (1 to 3 km/s), one persistent ship | `ship-modular` |

Six parallel instances: add `--parallel 6` to any row (try `ship/kinetic-3kms`).

## `ship/k2-*`: ship scenarios (brief K2)

`k2-1-cryo-slug`, `k2-2-cargo-slug`, `k2-3-laser-cabin`, `k2-4-blast-cargo`, `k2-5-bump-fighter`, `k2-6-8kms-bay`,
`k2-6-15kms-bay`, `k2-7a-spaced-15kms-belt`, `k2-7b-spaced-15kms-nobelt`, `k2-7c-spaced-15kms-miss`. Run with `run`; look at the frames and the health.
7a/7b/7c are the same slug through the bumper and ceramic belt, through the bumper only, and from below where there is no bumper.

## `accept/`: acceptance scenarios (brief section 6)

| Files | Test |
| --- | --- |
| `b3-approach-*` | B3 approach |
| `b4-momentum-*`, `b5-bounce-10ms`, `b6-offcentre-1000ms` | B4 to B6 momentum, bounce, spin (scene `free-block`) |
| `b8-subcell-1500ms`, `b9-refine-plate-15kms` | B8 sub-cell projectile, B9 refine and coarsen |
| `d1-hull-hit-300ms` | D1 health fractions (`hull-box`) |
| `g1-laser-plate`, `g4-blast-habitat` | G1 to G3 laser, G4 blast |
| `p1-sweep-*` | P1 speed sweep, 5 m/s to 15 km/s, same slug and aim (`plate`) |
| `p2-slow-ball`, `p3-hyper-plate` | P2, P3 |
| `p4-whipple-*`, `p4-monolith-*` | P4 spaced armour vs monolith, at 15 km/s and 300 m/s |
| `p5-material-*` | P5 material feel (scenes `plate-steel`, `plate-plastic`, `plate-ceramic`: the `plate` in other materials) |
| `p6-mass-*` | P6 heavier means more |

Tests with no scenario here (C slow world, E strength and bodies, H replay, J chemistry, G5, G6, K1, K3) are set up in your own tests from the
official scenes. `stub/` holds three small examples that only the stub scenes understand.

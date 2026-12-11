# SandSim v2 results log

The coordinator fills in one copy of this template after each model finishes (for example
`docs/results/<model>.md`, kept outside the model's working copy). Do not put one model's results in another
model's working copy. Scoring weights are decided after the runs; do not assign a numeric score until then.

Token counts are **as reported by the tool** and are **not directly comparable across vendors**. Record the
vendor or product that produced the numbers. Times are Pacific/Auckland unless noted. If no figure was
available, write "not reported" rather than leaving a blank or inventing a number.

## Run

| Field | Value |
| --- | --- |
| Model name / product | |
| Vendor | |
| Version or id (if known) | |
| Branch | `model/<name>-v2` |
| Starter commit | |
| Final commit | |
| Reference environment | Jon's Linux x64 laptop, i7-13620H (6P + 4E, 16 threads, AVX2), 16 GB, .NET 10 |
| Operator / coordinator | Marie |
| Start (Pacific/Auckland) | |
| End (Pacific/Auckland) | |
| Wall-clock time | |
| Human interventions | (count) |
| FAQ entries used or added | (e.g. Q1, Q2) |
| Notes path | `NOTES.md` |

## Tokens and cost

| Field | Value |
| --- | --- |
| Tool or dashboard that reported tokens | |
| Input tokens | |
| Output tokens | |
| Other token categories (if reported) | |
| Total tokens (if reported) | |
| Cost (USD) | |
| Cost (NZD) | |
| FX rate and date (USD to NZD) | |
| Notes on what the counts include or omit | |

If the tool reports more than one total (for example cached vs billed input), record each figure and say
which is which.

## Interventions

Each human intervention: Marie or Jon stepping in beyond the package and the FAQ as it then stood (a new
answer, an unblock, a restart, a manual fix). Reading an existing FAQ entry does not count.

| # | When (Pacific/Auckland) | Who | What happened |
| --- | --- | --- | --- |
| 1 | | | |

## Milestones (brief section 6)

Use `passed`, `failed`, `partial` or `not attempted`. A later `passed` does not count if an earlier milestone
is `failed` or `not attempted`.

| Milestone | Result | Notes |
| --- | --- | --- |
| M1 | | |
| M2 | | |
| M3 | | |
| M4 | | |
| M5 | | |
| M6 | | |

Last milestone honestly passed:

Stopped because:

## Acceptance tests

`pass`, `fail` or `not attempted`, with the measured number where the test has one.

| Test | Result | Measured / note |
| --- | --- | --- |
| A Data and audit | | |
| B1 Projectile is cells (5 m/s and 15 km/s) | | |
| B2 Nothing hidden | | |
| B3 Approach | | |
| B4 Momentum, loose block: embed / through / 5 m/s (momentum error %) | | |
| B5 Momentum, bounce | | |
| B6 Off-centre spin (angular momentum error %) | | |
| B7 Bonding consistency | | |
| B8 Sub-cell projectile | | |
| B9 Refine and coarsen: S1 and S6 | | |
| C1 to C5 Slow world | | |
| D1 to D3 Health report | | |
| E1 to E4 Strength and bodies | | |
| G1 to G6 Lasers, blasts, phases | | |
| H1 H2 Replay, step independence | | |
| J1 to J3 Chemistry | | |
| K1 to K3 Ships | | |

## Speed (brief section 4: aims, not gates)

Bench on the reference machine, warmed process, `SandSim.Runner bench`, 30 runs, seed 1. Report the same table
at **1 thread**, at **6 threads** (the performance cores), and any run that also used the efficiency cores.
Times are launch to settled and health ready, in ms. Misses are scored, not failures; say by how much and where the time went.

| Row (scenario file) | Aim median / p95 / ceiling | 6 thr: median | 6 thr: p95 | 6 thr: max | 1 thr: median | 1 thr: p95 | 1 thr: max | Cold first hit | Peak live cells | Met? |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Slow 5 m/s, plate (`bench-slow-plate-5ms`) | 15 / 40 / 80 | | | | | | | | | |
| Slow 300 m/s, plate (`bench-slow-plate-300ms`) | 15 / 40 / 80 | | | | | | | | | |
| Slow 5 m/s, fighter (`bench-slow-fighter-5ms`) | 15 / 40 / 80 | | | | | | | | | |
| Gun 300 m/s, fighter (`bench-slow-fighter-300ms`) | 15 / 40 / 80 | | | | | | | | | |
| Typical 1 km/s, modular (`kinetic-1kms`) | 20 / 50 / 100 | | | | | | | | | |
| Typical 3 km/s, modular (`kinetic-3kms`) | 20 / 50 / 100 | | | | | | | | | |
| Hypervelocity 8 km/s, modular (`hyper-8kms`) | 40 / 100 / 200 | | | | | | | | | |
| Hypervelocity 15 km/s, modular (`hyper-15kms`) | 40 / 100 / 200 | | | | | | | | | |
| Hypervelocity 15 km/s, spaced hull, 4 cm base (`bench-hyper-spaced-15kms`) | 50 / 150 / 300 | | | | | | | | | |
| Laser 1 s, modular (`laser-1s`) | 20 / 50 / 100 | | | | | | | | | |
| Blast 1 MJ, modular (`blast-1mj`) | 30 / 75 / 150 | | | | | | | | | |

| Other measures | Value |
| --- | --- |
| 100-hit battle (`battle-100`): total, 1st hit, 100th hit (aim: total 5 s, ceiling 10 s) | |
| 6 parallel instances (`--parallel 6`): batch median and ratio to single-hit p95 (aim: under 2x) | |
| Finest cell size used, and peak live refined cells (S1, S6) | |
| Largest event frame as a fraction of the ship's cells (K3), incl. 15 km/s on S6 | |
| CPU model and cores used, from `bench.json` | |

## Feels like physics (P tests): reviewer notes

Frames are recorded by `SandSim.Runner run scenarios/accept/<file>.json`. A reviewer looks at them; no tolerance is invented.

| Test | Scenario file(s) | Frames looked at | Verdict | Note |
| --- | --- | --- | --- | --- |
| P1 Speed sweep (5 m/s to 15 km/s; plate health non-increasing) | `p1-sweep-*` | | | |
| P2 Slow impact: dent or embed, no vapour, no back-face spall | `p2-slow-ball` | | | |
| P3 Hypervelocity plate: vapour, back-face debris, through-hole | `p3-hyper-plate` | | | |
| P4 Spaced armour vs monolith, at 15 km/s and at 300 m/s | `p4-*` | | | |
| P5 Material feel: steel, plastic, ceramic | `p5-material-*` | | | |
| P6 Heavier means more, at 300 m/s and 3 km/s | `p6-mass-*` | | | |

## Ship scenarios (K2): health table

Per-component health after each scenario (`scenarios/ship/k2-*.json`), against the expectation written in each file.

| Scenario | Expectation (from the file) | hull | cabin | cargo | cryo_tank | engine | Other | Looks right? |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| k2-1 cryo slug | Boil-off, cryo_tank low, engine near 1 | | | | | | | |
| k2-2 cargo slug | Straps break, crates drift, no engine damage | | | | | | | |
| k2-3 laser, cabin | Wiring and console heat or vaporise, hull holed | | | | | | | |
| k2-4 blast, cargo | Pressure spike, a bulkhead or panel moves | | | | | | | |
| k2-5 docking bump, fighter | Dent or scrape, no vapour, ship intact | | | | | | | |
| k2-6 8 and 15 km/s, bay | Vapour, debris, back-face damage, local frame | | | | | | | |
| k2-7a/b/c spaced hull | Bumper takes the first interaction (compare a, b, c) | | | | | | | |

## Review criteria (brief section 10)

| Criterion | Comment |
| --- | --- |
| Meets the purpose | |
| Feels like physics | |
| Speed | |
| Physics (conservation and tests) | |
| Chemistry and phases | |
| Architecture | |
| Code quality | |
| Documentation | |

## Coordinator comments

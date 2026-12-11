# Official v2 scenes

Metre-based, self-contained scene files that every model loads. Coordinates are world metres:
origin at the bottom-left of the grid, +x right, +y up. Do not edit these files.

This format is new relative to the workbench's current paint-on-canvas scenes (those use fractions
of whatever grid a model happens to have, and cannot fill gas or set component tags). The workbench
is kept and now loads this format as well; it was not rebuilt.

## File fields

| Field | Meaning |
| --- | --- |
| `id` | Scene id, used by `LoadScene` and by `bench` |
| `description` | One or two sentences |
| `widthM`, `heightM` | Grid size in metres, including margin around the object |
| `cellSizeM` | Base cell size in metres (2 cm on the coupons and smaller ships; **4 cm on ship-spaced**) |
| `originXM`, `originYM` | World origin of the bottom-left corner (0, 0 in all official files) |
| `gravity` | `{ "kind": "none" }`, `{ "kind": "uniform", "ax": 0, "ay": -9.81 }`, or `{ "kind": "point", "xM", "yM", "g" }` |
| `exterior` | Material name outside any hull; official ships use `"vacuum"` |
| `defaultTemperatureK` | Used when an op omits `temperatureK` |
| `components` | List of `{ "tag": "hull" }`. Ids are assigned in order from 1. Tag `0` is unassigned. |
| `ops` | Drawing operations, applied in order |

## Ops

Common fields on every op:

- `op`: `rect` | `shell` | `disc` | `gas`
- `label`: optional, for humans
- `component`: optional tag, must be in `components`
- `material`: a single name from the brief's required list (`steel`, `aluminium`, `titanium`, `copper`, `plastic`, `ceramic`, `water`, `lox`, `lh2`, `air`, `rock`, `vacuum`). No fallback lists. Phases and states (ice, steam, rubble) are properties of these names, not extra names.
- `xM`, `yM`: lower-left of a rect/shell/gas, or centre of a disc, in metres
- `wM`, `hM`: width and height, metres (rect, shell, gas)
- `thicknessM`: wall thickness for `shell`, metres (at least one cell)
- `radiusM`: disc radius, metres
- `temperatureK`: initial temperature; default is `defaultTemperatureK`
- `bond`: `structure` (default for solids), `strap` (a thin link meant to break), `free` (bonded to itself, not to neighbouring components), `none` (liquids, powders, or anything that should not join the hull)

`gas` fills **empty** cells in the rectangle with `species` (a material name, usually `air`),
`pressurePa` and `temperatureK`. It does not overwrite solids.

Solids painted into official scenes must end up bonded the same way as the same geometry loaded
natively (brief test B7).

`cellSizeM` is the **base** (coarse) resolution at rest. Features thinner than the base cell
(the 2 cm bumper on `ship-spaced`) and every event's active region must still be represented by
**adaptive subdivision**, then coarsened back afterwards. See the brief §2.1.

## Grid sizes (base cells, before event refinement)

| File | Grid | Base cell | Base cells |
| --- | --- | --- | --- |
| plate, whipple, monolith | 3.0 × 2.0 m | 2 cm | 15 000 |
| hull-box | 2.5 × 2.4 m | 2 cm | 15 000 |
| free-block | 2.0 × 2.0 m | 2 cm | 10 000 |
| habitat | 3.0 × 2.0 m | 2 cm | 15 000 |
| rock-box | 2.0 × 2.0 m | 2 cm | 10 000 |
| column | 1.0 × 2.0 m | 2 cm | 5 000 |
| ship-fighter | 9.0 × 3.5 m | 2 cm | 78 750 |
| ship-modular | 14.5 × 5.8 m | 2 cm | 210 250 |
| ship-spaced | 24.0 × 8.4 m | **4 cm** | 126 000 |
| plate-steel, plate-plastic, plate-ceramic | 3.0 × 2.0 m | 2 cm | 15 000 |

`plate-steel`, `plate-plastic` and `plate-ceramic` are the `plate` scene in another material (same size and component tag). They exist for
P5 (material feel) and E1 (thickness and material swaps); they are not combat targets.

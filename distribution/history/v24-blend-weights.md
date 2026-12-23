# v24: how much the reader table counts (2026-12-23)

Scripts, pages and grades are in `.artifacts/reco-nine/lane-blend/` (local). Per-reader rows and pages stay local. Everything here is on tuning readers, graded with the rolling library benchmark (`v20-library-benchmark.md`). The confirm look of the values that ship is in `v25-factor-model.md`.

The reader table is the EASE channel. Since v8 it counted 1 against a best score of 1 everywhere. That was set on the first table. The momentum table (`v21-reader-table-momentum.md`) and the factor model in the same file (`v25-factor-model.md`) are better scores, and the blend passed on little of it.

## Result

Pages made from the whole shelf (Recommended, Weekly's shelf ranking, custom rails without seeds) weigh the table 16 when its factors took part. Without factors they use the installed ranker, or the blend at 8 when there is none. Every page made from chosen seeds stays at 1. Side interests asks for the whole-shelf blend, but at 1 for this channel (`PersonalShelfRow`): from 2 up the row shows more famous titles than its rule allows (`v16-side-interests.md`).

## Whole shelf, table without factors

Momentum table (`c1.db`), no ranker, weight 8 against 1. `passed` and overlap in points.

| set | weight 1 | startN@40 | new40 | old40 | `passed` | overlap |
|---|---|---|---|---|---|---|
| live `full` | 0.0276 | +0.0270 [+0.0174, +0.0387] | +0.0339 | +0.0187 | -2.01 | +0.14 [+0.03, +0.26] |
| live `small` | 0.0288 | +0.0135 [+0.0058, +0.0233] | +0.0165 | +0.0064 [-0.0023, +0.0167] | -1.35 | +0.14 [+0.04, +0.25] |
| live `reads` | 0.0289 | +0.0240 [+0.0147, +0.0357] | +0.0287 | +0.0156 | -1.53 | +0.12 [+0.03, +0.22] |
| live `nodates` | 0.0200 | +0.0169 [+0.0099, +0.0250] | +0.0192 | +0.0159 | -1.26 | -0.09 [-0.19, +0.02] |
| 2026 `full` | 0.0564 | +0.0340 [+0.0276, +0.0408] | +0.0349 | +0.0201 | -1.92 | +0.03 [-0.07, +0.11] |
| 2026 `small` | 0.0553 | +0.0240 [+0.0182, +0.0304] | +0.0264 | +0.0108 | -1.79 | +0.09 [+0.01, +0.16] |
| 2024 `full` | 0.0751 | +0.0152 [+0.0099, +0.0207] | +0.0251 | +0.0081 | -1.39 | -0.09 [-0.17, -0.01] |

- Weight 16 breaks the overlap limit of +0.3 points: upper ends +0.41 on `full`, +0.35 on `small`, +0.34 on `reads`.
- On the old reader table (without momentum) 8 still gains on live `full` (+0.0101 [+0.0029, +0.0180]) and 2026 (+0.0140), and is level on 2024 (+0.0032 [-0.0016, +0.0082]).
- The other channels' weights were tried in a replay of dumped pools and came out nearly flat, so they stay.

## Whole shelf, table with factors

`m2.db`, share 0.65, against the shipped ranker on the momentum table. Each cell is startN@40, `passed`, overlap.

| weight | live `full` | live `small` |
|---|---|---|
| 8 | +0.0081, -1.75, +0.02 | +0.0098, 0.00, +0.23 [+0.15, +0.32] |
| 12 | +0.0116, -2.26, +0.04 | +0.0127, -0.18, +0.28 [+0.20, +0.38] |
| **16** | +0.0132 [+0.0072, +0.0197], -2.40, +0.06 | +0.0123 [+0.0055, +0.0198], -0.54, +0.30 [+0.21, +0.40] |
| 24 | +0.0139, -2.61, +0.09 | +0.0124, -0.67, +0.33 [+0.23, +0.43] |

**On `small` the upper end of the overlap interval is over the +0.3 limit** at 16, live (+0.40) and in 2026 (+0.32, interval up to +0.41). The confirm rule in v25 held that limit on `full` only, and its look reads +0.26 [+0.21, +0.32] on live `small`. A page-share weight of 16 brings it to +0.21 [+0.14, +0.30] at weight 12 and costs a little there (+0.0110). Share 0.8 helps `small` and costs `full` (+0.0078).

## Mixed shelves

v8 held the weight at 1 because 4 filled a romance-heavy page with long webtoons. On 24 synthetic mixed shelves with the momentum table, going from 1 to 8 brings webtoons from 2.2 to 1.1 points above the shelf's own share, action webtoons stay at 6.2%, and top 1k titles fall from 20.8% to 14.4%. On the local library webtoons go from 25% to 30% of the first 20 (the shelf has 25%) and do not change in the first 40. This was not repeated with factors.

## Limits

- Filtered pages, the regression seeds and request time at weight 8 were not measured. `v25-factor-model.md` has the request time at 16.
- Rebuild the page-share table when the reader table or a whole-shelf weight changes. Its penalty depends on both.

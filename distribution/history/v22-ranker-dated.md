# v22: a ranker refitted on what dated readers start (2026-12-23)

**Not shipped, and its code is not in the repository.** The feature schema v2, `train-ranker.py average` and `build-page-share.py --dated-picks` named below are commit 4394151a4 on the branch `feature/reco-ranker`, which is local and was not pushed (patch in `research/recommender/2026-12-23-nine-hours/unmerged/`, local). The factor model of `v25-factor-model.md` came after it. Rankers refitted on its mixed score gained nothing on live over the plain blend (the best +0.0018 [-0.0035, +0.0069]). Two gained at the yearly cutoffs (up to +0.0075 [+0.0035, +0.0114]), with overlap up by 0.17 and 0.26 points. Live decides, so whole-shelf pages with factors use the blend. A ranker that is to come back has to beat that blend, not the shipped ranker.

Scripts, models and grades are in `.artifacts/reco-nine/lane-ranker/` (local). Per-reader rows and pages stay local. Tuning readers only, no confirm look. Graded with the rolling library benchmark (`v20-library-benchmark.md`) on top of the reader table of `v21-reader-table-momentum.md`, whose shipped-ranker arm (`c1t`) is the control here.

## Result

**Not accepted on the tuning readers, and too close to call on live.** The candidate gains startN@40 +0.0063 at the yearly cutoffs, with the interval clear of 0. On live it gains +0.0026 [-0.0010, +0.0063]: over the +0.002 bar as a point, not as an interval. On live `small` it gains nothing (+0.0005) and the lower end, -0.0028, is past the -0.002 limit. Starts of finished series rank lower, on top of what the new reader table already costs them.

With 314 tuning readers the live cutoff cannot settle a difference of this size. More arms do not help: everything tried ends up at the same level. The recipe was also chosen on these readers, so the gains lean high.

The candidate is one model: 0.6 x the shipped ranker + 0.4 x a refit on dated starts. It reads two new inputs, the signed release year and whether the series is still running (feature schema v2). Its page-share table also takes the pages of dated readers.

C# harness, five models by reader, each reader scored by the one that did not see them, each model with its own page-share table. Difference against the shipped ranker on the same reader table; first ten, `passed` and overlap in points.

| shelf | control startN@40 | startN@40 | out a year or more | a start in the first ten | `passed` | overlap |
|---|---|---|---|---|---|---|
| `full`, live | 0.0555 | +0.0026 [-0.0010, +0.0063] | +0.0024 [-0.0016, +0.0067] | -0.3 [-2.6, +1.9] | -0.7 [-1.2, -0.3] | -0.08 [-0.15, -0.02] |
| `full`, yearly | 0.0854 | +0.0063 [+0.0044, +0.0083] | +0.0016 [-0.0003, +0.0035] | +1.5 [+0.0, +3.1] | -1.1 [-1.4, -0.8] | -0.07 [-0.10, -0.05] |
| `small`, live | 0.0428 | +0.0005 [-0.0028, +0.0043] | -0.0004 [-0.0050, +0.0038] | -1.0 [-3.5, +1.3] | -0.5 [-1.0, -0.1] | -0.04 [-0.09, +0.01] |
| `small`, yearly | 0.0764 | +0.0041 [+0.0023, +0.0058] | +0.0001 [-0.0015, +0.0017] | +0.7 [-0.9, +2.2] | -1.1 [-1.4, -0.9] | -0.05 [-0.07, -0.03] |
| `reads`, live | 0.0544 | +0.0027 [+0.0001, +0.0056] | +0.0015 [-0.0011, +0.0044] | +2.2 [+0.0, +4.5] | -0.8 [-1.1, -0.4] | -0.10 [-0.17, -0.05] |
| `reads`, yearly | 0.0876 | +0.0051 [+0.0034, +0.0069] | +0.0006 [-0.0012, +0.0024] | -0.3 [-1.7, +1.1] | -1.2 [-1.4, -0.9] | -0.07 [-0.10, -0.05] |
| `nodates`, live | 0.0308 | +0.0048 [+0.0018, +0.0082] | +0.0049 [+0.0012, +0.0088] | -0.3 [-2.9, +2.2] | -1.0 [-1.5, -0.5] | +0.06 [+0.02, +0.10] |
| `nodates`, yearly | 0.0633 | +0.0058 [+0.0039, +0.0079] | +0.0023 [+0.0002, +0.0042] | +2.3 [+0.5, +4.0] | -1.0 [-1.3, -0.7] | -0.02 [-0.05, +0.00] |

The gain on live sits below the first ten: startN@10 changes by -0.0008 [-0.0052, +0.0031] there and by +0.0052 [+0.0033, +0.0073] yearly.

The older equal-weight test (`library --next`, 1,000 tuning shelves a kind, the 96 and 101 readers it was trained on left out, a diagnostic run) falls: readN@40 -0.0073 [-0.0087, -0.0059], in every third of both shelf kinds. Overlap there rises by 0.12 points [0.10, 0.15] on in-progress shelves. The fall is under the 0.010 that would need a reason of its own, and `nodates`, the case it stands for, gains. The report's own verdict is a fail.

## What the gain is

Mostly more running series, as with the reader table. startN@40 counted over the starts of one kind only:

| starts of | live | yearly |
|---|---|---|
| running titles, against `c1t` | +0.0061 [+0.0008, +0.0113] | +0.0131 [+0.0104, +0.0156] |
| finished titles, against `c1t` | -0.0053 [-0.0107, -0.0014] | -0.0067 [-0.0084, -0.0049] |
| running titles, both changes against the shipped engine | +0.0327 [+0.0222, +0.0447] | +0.0366 [+0.0324, +0.0410] |
| finished titles, both changes against the shipped engine | -0.0090 [-0.0145, -0.0043] | -0.0162 [-0.0192, -0.0132] |

Running titles in the first 20: shipped 33% live and 37% yearly, with the new reader table 56% and 53%, candidate 65% and 64%. Readers' own starts: 62% and 68%. The page moves towards what readers start, and the finished titles pay for it.

`v21` hoped a ranker that knows the shelf's own share of running titles could protect the starts of finished ones. It does not: that share, and a match between it and the candidate's status, changed neither the total nor the loss on finished starts (-0.0056 against -0.0057 live), although the share of a shelf that is running and the share of its next starts correlate at 0.52. Every third of the shelves, by running share, still gains overall.

A plain bonus for running titles on the shipped ranker is the control for the refit (offline replay, same kind of page-share table). This table, the pool figures and the arms below use the first version of the rows: 316 live readers at the cutoff 2026-09-22, a day the votes in the graph already reach past. The tables above use the corrected rows (314 readers, 2026-09-25).

| arm | live | yearly | overlap, live / yearly | readN, finished / in progress |
|---|---|---|---|---|
| running +0.2 | +0.0009 [-0.0023, +0.0043] | +0.0031 | -0.11 / -0.08 | not run |
| running +0.4 | +0.0022 [-0.0025, +0.0072] | +0.0061 | +0.02 / +0.03 | -0.0057 / -0.0069 |
| running +0.4, signed year +0.4 | +0.0049 [-0.0003, +0.0100] | +0.0090 | +0.13 / +0.09 | -0.0133 / -0.0102 |
| running +0.6, signed year +0.4 | +0.0040 [-0.0014, +0.0096] | +0.0098 | +0.24 / +0.19 | -0.0220 / -0.0150 |
| candidate (0.4 refit) | +0.0037 [-0.0003, +0.0082] | +0.0065 | -0.09 / -0.06 | -0.0072 / -0.0065 |
| the same, 0.5 refit | +0.0029 [-0.0017, +0.0076] | +0.0084 | -0.03 / -0.03 | -0.0116 / -0.0099 |

The refit is about 0.1 points of overlap better than two hand-set weights at the same accuracy. That is all the trees buy.

## The pool is not the limit

On live, 90% of the starts are in the ranked pool (89% without read dates). A perfect order of it scores 0.93; a perfect order of the shipped ranker's best 120 scores 0.25. The shipped ranker scores 0.055.

## Arms

Offline replay of the harness pools with the fame cap and the penalties (no side-taste lanes; Python and C# scores differ by 3e-6 in the median). Cross-fitted by reader, every reader weighs the same, negatives sampled with weights. "Pure" replaces the ranker, "mix" averages it with the shipped one. First round on a stand-in for the new reader table, live / yearly:

| arm | startN@40 | what happened |
|---|---|---|
| pure, same 28 inputs | +0.0067 / +0.0075 | overlap +0.6 to +1.2 points, titles out a year or more fall |
| pure, signed year | +0.0059 / +0.0150 | same |
| pure, running | +0.0050 / +0.0140 | same |
| pure, momentum (reading now / finished) | +0.0030 / +0.0114 | same, and weaker on live |
| pure, starting from the shipped score | +0.0046 / +0.0030 | same |
| pure, linear only | -0.0137 live | |
| pure, monotone in the crowd channels | -0.0155 live | |
| pure, 40 trees of depth 2 | -0.0068 live | |
| lambdarank from the shipped score | +0.0001 live, +0.0039 with running | overlap +0.22 with running |
| release age, EASE relative to its 40th best, ranks | none better | |

- A pure refit also costs readN@40 0.040 to 0.060. The mix is what keeps it.
- For the mix, depth, tree count above 120, loss, regularisation, training cutoffs and target power all land within 0.001 of each other. So do four averaged refits.
- Also training on small shelves, on shelves without dates, or on the live rows themselves (cross-fitted, up to six times the weight) stays on the same level: +0.0032 to +0.0038 live on `full`, +0.0014 to +0.0025 on `small`.
- The recipe: 160 trees of depth 3 at rate 0.1 on 15 inputs plus the two new ones, ListNet on the square root of the novelty gain, cutoffs from 2024 on, and only rows of titles out for more than a year. That last filter keeps a model from learning what a new title looks like, which the crowd files of today give away at an old cutoff. The gain at the 2022 and 2023 cutoffs, which it never trained on, is as large as at the others.

## One model for every shelf

No switch between dated and undated shelves is needed. On live the mix gains most on `nodates`, without having trained on one, so a second model would only add a boundary.

## The page-share table

With the table built as before, from pages of whole undated shelves, overlap rises by 0.4 points. Those pages do not show the running hubs that recent reading brings up. `build-page-share.py --dated-picks` adds pages of dated readers and keeps the larger share for each title. In the grades above those are the other folds' tuning readers at the same cutoff; no start is used.

Such a table ages. With dated pages about six months older, and titles released since then taken from the new one, overlap rises by about 0.1 points at penalty weight 4 and accuracy stays. That is one reason for 0.4 instead of 0.5 and for keeping the weight at 4: the candidate starts 0.07 to 0.08 points under the control. The other is readN, which 0.5 lowers by more than 0.010. The shipped ranker does not gain from such a table (-0.0030 [-0.0064, -0.0007] live).

## Cost

- Model 73 KB instead of 33 KB on disk, 240 trees instead of 80, about 40 KB more in memory (from the node count, not measured). The page-share table stays at about 10,000 rows.
- Page time, 73 live requests, three runs of each arm in turn: 147, 147 and 153 ms with the shipped ranker, 148, 192 and 136 ms with the candidate. Other jobs ran on the machine, so this shows no difference and could hide one of some 20 ms.
- An unchanged engine writes byte-identical pages with the new code (live, `full`).
- Python and C# scores of the v2 model on 1.2 million rows: median difference 2e-6, 242 rows over 0.01, the largest 0.17, as in `v14`.

## Not checked

- Confirm readers.
- The full-population bundle. The dated page dump was run with evaluation files only.
- Status at an old cutoff comes from today's status and the end date. A series that paused and came back counts as running throughout.
- A real library, and the page judge.

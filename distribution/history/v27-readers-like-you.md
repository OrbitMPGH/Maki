# v27: Readers like you, in the reader's own order (2026-12-23)

Scripts and outputs are in `.artifacts/reco-nine/lane-cohort/`, local. Per-reader rows and pages stay local. Every number is on tuning readers unless a section says otherwise. "Today" is `ReaderCohortService` as it is without this change.

## Result

Nothing ships. The row passed every test on tuning readers and failed the one confirm look, so it keeps each group's own order.

The rule was written before the look. It asked for all four library shapes to hold, live (2026-09-25) and yearly (2024 and 2026), and for `full` to gain with its interval above 0 on both startN@40 and starts among the nine shown titles. `full` live missed both. The other seven passed.

| confirm rows | today | startN@40 | starts outside Recommended's page, a reader | starts among the nine shown | rule |
|---|---|---|---|---|---|
| `full` live | 0.0106 | +0.0038 [-0.0014, +0.0086] | +0.128 [+0.082, +0.176] | +0.018 [-0.009, +0.047] | **fails** |
| `full` yearly | 0.0275 | +0.0093 [+0.0063, +0.0122] | +0.690 [+0.610, +0.771] | +0.083 [+0.043, +0.119] | holds |
| `small` live | 0.0132 | +0.0029 [-0.0025, +0.0082] | +0.150 [+0.105, +0.197] | +0.017 [-0.011, +0.047] | holds |
| `small` yearly | 0.0300 | +0.0083 [+0.0053, +0.0114] | +0.625 [+0.546, +0.702] | +0.044 [+0.008, +0.078] | holds |
| `reads` live | 0.0113 | +0.0066 [+0.0006, +0.0126] | +0.142 [+0.096, +0.191] | +0.031 [+0.002, +0.060] | holds |
| `reads` yearly | 0.0274 | +0.0086 [+0.0057, +0.0115] | +0.695 [+0.614, +0.773] | +0.070 [+0.031, +0.106] | holds |
| `nodates` live | 0.0106 | +0.0068 [+0.0013, +0.0122] | +0.154 [+0.108, +0.202] | +0.024 [-0.002, +0.050] | holds |
| `nodates` yearly | 0.0275 | +0.0072 [+0.0040, +0.0104] | +0.566 [+0.484, +0.650] | +0.047 [+0.010, +0.081] | holds |

Live is 655 readers, yearly 1,781 rows of 1,216 readers.

- Every point estimate is above 0, and `full` live kept about a third of its gain on tuning readers.
- The other conditions held on all eight: starts outside Recommended's page up, famous titles down by 5 to 24 points, overlap between two readers down by 13 to 16 points, and almost no title of Recommended's page repeated, where today 4% to 9% of the forty are.
- These confirm readers have now been used for this row. Another try at the reader's own order needs other readers, or live rows from a later cutoff.

The code was never merged. It is commit a9611e546 on the branch `feature/reco-cohort-row`, which is local and was not pushed (patch in `research/recommender/2026-12-23-nine-hours/unmerged/`, local). It holds the harness tool `build-reader-cohort-pages.cs` too, which needs the reverted code to build.

## What was tried

"Readers like you also finished" places a reader in up to five groups and draws from each group's titles in turn. A group's titles were ranked by its completion rate over the overall rate to the power 0.5, so everybody in the same groups got the same titles.

The change put each group's list in this order (`ReaderCohortService.PutInOwnOrder`):

1. The best 250 of today's order (`ReaderCohortTuning.OwnOrderHead`) that pass the filters, that the group finishes more often than readers in general, and that Recommended does not show. They are sorted by the reader's own score: the reader table with factors over the whole shelf, with the shelf weights (`EaseShelfScores`). Titles the table does not hold come last of these.
2. Everything else in today's order.
3. The titles on the first page of Recommended, in today's order.

Groups, placement, the draw, shares, names and damping stayed as they are. Placement also drives the rating hint, so it was left alone. Without the reader table, with `recommendations.ease` off, with a table from before the factor model, under two known titles or under a quarter of the shelf known, the row was today's.

## Tuning readers

`build-reader-cohort-pages.cs` calls the app's own placement, score and draw on the rows of `eval-library-dated.py`. The page of Recommended is the engine's (weight 16, page share 4). Change against today, startN@40 first:

| rows | today | startN@40 | starts outside Recommended's page, a reader | starts among the nine shown |
|---|---|---|---|---|
| `full` live | 0.0086 | +0.0105 [+0.0038, +0.0179] | 0.172, +0.185 [+0.115, +0.261] | 0.054, +0.057 [+0.019, +0.096] |
| `full` 2024 and 2026 | 0.0264 | +0.0105 [+0.0060, +0.0147] | 0.740, +0.607 [+0.504, +0.717] | 0.279, +0.080 [+0.025, +0.133] |
| `small` live | 0.0108 | +0.0034 [-0.0024, +0.0096] | 0.188, +0.105 [+0.035, +0.182] | 0.061, +0.016 [-0.022, +0.054] |
| `small` yearly | 0.0289 | +0.0078 [+0.0034, +0.0120] | 0.787, +0.519 [+0.419, +0.625] | 0.305, +0.051 [-0.013, +0.111] |
| `reads` live | 0.0094 | +0.0062 [+0.0008, +0.0116] | 0.172, +0.172 [+0.099, +0.255] | 0.054, +0.057 [+0.019, +0.096] |
| `reads` yearly | 0.0260 | +0.0124 [+0.0079, +0.0168] | 0.729, +0.649 [+0.548, +0.756] | 0.277, +0.119 [+0.065, +0.177] |
| `nodates` live | 0.0086 | +0.0051 [-0.0007, +0.0117] | 0.153, +0.134 [+0.061, +0.210] | 0.054, +0.035 [+0.003, +0.067] |
| `nodates` yearly | 0.0264 | +0.0066 [+0.0019, +0.0109] | 0.732, +0.453 [+0.354, +0.563] | 0.279, +0.014 [-0.043, +0.071] |

- The nine are what Discover shows before "See all": three titles from each of the three strongest groups.
- Repeats of Recommended's page went from 3.3% to 0 on `full` live, 5.4% to 0 among the nine.
- Famous titles went from 31% to 18%, and what two readers share from 14.2 to 1.5 points.
- The yearly rows know some of the reading they are graded on, so live was to decide.

## Did "readers like you finished it" still hold?

Yes, for fewer readers a title. On `full` live:

- No shown title was finished less often than readers in general finish it, and almost none would have printed as 0%. The rule in step 1 cost nothing.
- The mean share on the nine fell from 34% to 14%. The median lift stayed at 11.
- The three shown groups still had three different names, for every reader (`full` and `small`).
- Mixing in today's rank inside the 250 raised the shares and gave part of the gain back: at a fifth of the mix the share was 21% and startN@40 +0.0068, at K 500 and three tenths 21% and +0.0036.

## Why the real page

The first try used the reader's own 40 best titles by the same score as a stand-in for Recommended. Those are not the page: the row then repeated 7.7% of it live (17.6% among the nine), more than today. Leaving out the best 80 fixes that and takes most of the gain (+0.0047 [-0.0006, +0.0097]).

So the row asked `RecommendationService.RankAsync` for the page, with the reader's saved filters and seeds, as Discover Weekly does. It is the pool the Recommended tab reads. A cold pool was built, not skipped: reading it only when cached would change the row after a visit to Recommended.

The page's titles went last instead of out, so a narrow filter still filled the row.

## Controls and head sizes

On a Python stand-in with simpler seed weights, `full`:

| order | startN@40 live | yearly |
|---|---|---|
| today, titles unknown to the score last | 0 | 0 |
| today, page last | -0.0016 [-0.0038, +0.0000] | -0.0054 [-0.0082, -0.0025] |
| K 120 | +0.0052 [+0.0002, +0.0104] | +0.0085 [+0.0046, +0.0123] |
| **K 250** | +0.0094 [+0.0029, +0.0158] | +0.0104 [+0.0061, +0.0147] |
| K 500 | +0.0107 [+0.0035, +0.0180] | +0.0124 [+0.0079, +0.0170] |

- Against today's order with the page last, K 250 gains +0.0110 [+0.0048, +0.0171] live and +0.0159 [+0.0121, +0.0198] yearly.
- K 500 is ahead on forty titles and behind on the nine: +0.029 [-0.013, +0.073] live, where K 250 has +0.054 [+0.019, +0.092].
- Owned, listed and unreleased titles have to be masked over every id the groups hold, not only the ones the table knows.

## Parity

- Head 0 of the tool was today's row: with the app's seed weights and read set in the stand-in, all 314 live rows are the same title for title.
- With the order on, 96% of the titles are the same (`nodates` 95%). The two mix the score's halves on slightly different sets of titles.
- With its own simpler weights the stand-in shares 81% to 94% of the titles, least on `nodates`, where the app also weighs release years. The app's row grades better there.

## Cost

Two runs each on the local library (121 seeds), 8 threads, other jobs running, so read these as rough:

| | without | with |
|---|---|---|
| Discover, new process | 1.9 s | 0.9 to 2.1 s |
| Discover, warm | 50 to 59 ms | about 80 ms |
| the row alone, warm | 28 ms | 65 ms |
| Recommended, first visit after Discover | 0.4 s | 0.03 s |
| private memory after warm loads | 104 MB | 107 MB |

The score took about 22 ms a request and the page 2 ms once its pool existed.

## Not checked

- "See all" on one group used the same order. It was tested for stable paging, not graded.
- No page judge.
- The groups in the benchmark are built without the graded readers. The published ones hold every reader.

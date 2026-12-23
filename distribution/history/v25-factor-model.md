# v25: a factor model beside the reader table (2026-12-23)

Engine half. The section on how the factors are fitted is added by the lane that built them. Scripts, grades and pages are in `.artifacts/reco-nine/lane-factors/` (local). Per-reader rows and pages stay local. Everything here is on tuning readers, graded with the rolling library benchmark (`v20-library-benchmark.md`).

## What it is

`ease-table.db` keeps the top 100 weights of 20,000 titles as targets, so a small shelf reaches few titles and most pairs say nothing. The factor model fills that in. The same lists are fitted by implicit least squares into one 128-number vector a title. At request time the engine solves for the shelf's own vector and scores every title that has one:

- `A = a0 V'V + sum(w v v') + ridge (sum(w) + a0 n) I`, `u = A^-1 sum(w v)`, factor score `gain (u . v)`. `a0`, ridge, `n` and the scale of `w` come from the file (`factorUnobserved`, `factorRidge`, `factorTrainItems`, `factorSeedScale`). `w` is the seed weight the other half uses.
- The mix is `(1 - share) weights / unit + share factors / unit`. A half's unit is the mean of its 40 best titles that may be shown.
- 40,000 titles have a vector. One that is in no weight row has no first half, so 0.75 of its factor score stands in for it (`factorstandin`).
- The mixed order then takes the spread of the weight scores (`factorfit`, next section).

The best shown title is 1 and the floor is -1, as before. Card reasons still come from the weights, which can name a seed.

## Result in the engine

`m2.db` (40,000 vectors, fold 0 and the reserve held out), share 0.65, against the same table without factors under the shipped ranker. Yearly is 2024 and 2026. The blend is `easeweight=16` without the ranker. First ten, `passed` and overlap in points.

| shelf | arm | startN@40 | no shared franchise or creator | first ten | `passed` | overlap |
|---|---|---|---|---|---|---|
| `full`, live | blend | 0.0555, +0.0133 [+0.0073, +0.0197] | +0.0126 | +2.6 | -2.4 | +0.08 [-0.01, +0.16] |
| | shipped ranker | +0.0092 [+0.0037, +0.0149] | +0.0064 | +2.6 | -1.5 | -0.14 |
| `full`, yearly | blend | 0.0878, +0.0153 [+0.0115, +0.0194] | +0.0184 | +2.2 | -1.9 | +0.03 [-0.02, +0.09] |
| | shipped ranker | +0.0035 [+0.0005, +0.0063] | +0.0051 | +1.1 | -1.4 | -0.13 |
| `small`, live | blend | 0.0428, +0.0133 [+0.0071, +0.0204] | +0.0138 | +2.9 | -0.5 | +0.30 [+0.22, +0.40] |
| | shipped ranker | +0.0050 [+0.0006, +0.0095] | +0.0041 | -0.3 | -0.5 | +0.04 |
| `nodates`, live | blend | 0.0308, +0.0108 [+0.0059, +0.0166] | +0.0126 | -0.3 | -3.8 | -0.05 |
| | shipped ranker | +0.0027 [-0.0003, +0.0062] | +0.0026 | -1.3 | -3.2 | -0.18 |
| newest 3 reads, live | blend | 0.0220, +0.0092 [+0.0039, +0.0147] | +0.0093 | +3.2 | **+1.2 [+0.5, +1.9]** | +0.06 |
| | shipped ranker | +0.0054 [+0.0028, +0.0084] | +0.0055 | +2.2 | +0.4 [-0.1, +0.9] | -0.03 |

Part of the blend's rows comes from leaving the ranker out. Blend with factors against blend without:

| shelf | startN@40 | `passed` | overlap |
|---|---|---|---|
| `full`, live | +0.0108 [+0.0060, +0.0159] | -2.2 | -0.23 |
| `full`, yearly | +0.0098 [+0.0065, +0.0133] | -1.8 | -0.18 |
| `small`, live | +0.0125 [+0.0077, +0.0175] | -1.3 | +0.10 |
| `nodates`, live | +0.0025 [-0.0025, +0.0075] | -3.6 | -0.37 |
| newest 3 reads, live | +0.0068 [+0.0026, +0.0111] | +0.7 [-0.1, +1.5] | +0.02 |

On `nodates` most of the gain is the missing ranker. The shipped ranker was trained without factors and passes on less than the blend does, so it needs training on the mixed score or it holds the channel back.

## The mix is too flat on its own

On a 300-title shelf, 16 titles scored 0.6 or more from the weights and 320 from the mix. The 40th best went from 0.48 to 0.75. The blend's weight for the channel, the injection floor of 0.6 and the shipped ranker were all set on the steeper scores, so they passed on only part of the gain. The fix keeps the mixed order and gives the best title the best weight score, the second the second, and so on. Titles past the last weight score keep their mixed score, scaled to carry on from there.

`m2.db`, live `full`, against the reader table alone (shipped ranker, startN@40 0.0555):

| arm | startN@40 | no shared franchise or creator | `passed` | overlap |
|---|---|---|---|---|
| blend at weight 16, plain mix | +0.0097 [+0.0039, +0.0160] | +0.0087 | -2.0 | +0.06 |
| blend, score to the power 2 | +0.0122 [+0.0060, +0.0192] | +0.0112 | -2.2 | +0.09 |
| blend, spread kept | +0.0133 [+0.0073, +0.0197] | +0.0126 | -2.4 | +0.08 |
| shipped ranker, score to the power 2 | +0.0085 [+0.0021, +0.0150] | +0.0030 | -1.8 | -0.16 |
| shipped ranker, spread kept | +0.0092 [+0.0037, +0.0149] | +0.0064 | -1.5 | -0.14 |

The lead of the spread over the plain mix is a live `full` result (+0.0035 [+0.0008, +0.0067] on the same pages). At 2024 and 2026 the three blend forms are level (+0.0154 plain, +0.0156 power, +0.0153 spread), on `small` too, and with the shipped ranker the power does better there (+0.0058 against +0.0035). The spread was taken because it is never worse than the plain mix by more than 0.0001 in the blend, has no number to tune, and leaves the channel's other settings meaning what they did. A ranker trained on the mix may not need it.

On the first file (`f128.db`, 20,000 vectors) at share 0.5 the shipped ranker gained +0.0017 [-0.0046, +0.0070] with the plain mix and +0.0027 with the spread kept.

## Share

First file (`f128.db`, momentum 0.1 in the gain), plain mix, blend, live `full`:

| `easeweight` | share 0.3 | 0.5 | 0.7 |
|---|---|---|---|
| 8 | +0.0007 | +0.0041 | +0.0039 |
| 16 | +0.0045 | +0.0063 [+0.0001, +0.0123] | +0.0087 [+0.0019, +0.0157] |

`EaseTuning.FactorShare` is 0.65, from the stand-in, where 0.5 to 0.8 is flat. It was not swept again in the engine on the final file.

Overlap rises with the share (at weight 16 by 0.43, 0.61 and 0.79 points in that row) and with the momentum in the factor gain. `m1.db` (momentum 0.05) raised it by 0.45 points at share 0.65, `m2.db` (0.03, 40,000 vectors) by 0.06.

## Does the engine match the stand-in

Close to it with the final file. In the blend, against the blend on the table alone, factors add +0.0108 live and +0.0098 yearly (2024 and 2026), where the stand-in said +0.0130 and +0.0108. The first file without the spread fix gave +0.0039 [-0.0002, +0.0078] live, less than half. Letting the channel inject 200 titles instead of 50 changed nothing, so the candidate pool is not the limit.

Checks on the code: share 0 gives pages byte for byte those of the table alone (live `full`, `small`, `nodates`, and 2024 and 2026), and so does a file without factors. The C# scores match a numpy re-computation from the file to 1e-7 for 3 and for 300 seeds.

## Cost

The channel alone, one thread, medians, `c1.db` (no factors) against `m2.db`:

| | without | with |
|---|---|---|
| a request, 20 seeds | | 5.3 ms |
| a request, 500 seeds | 1.3 ms | 8.2 ms |
| a request, 2,000 seeds | 4.5 ms | 13.1 ms |
| memory allocated a request, 500 seeds | 13 KB | 24 KB |
| `ease-table.db` | 39.8 MB | 51.5 MB |
| snapshot on disk, mapped | 12.4 MB | 23.3 MB |
| first load, building the snapshot | 0.56 s | 0.83 s |
| load from the snapshot | 2.5 ms | 8 ms |
| working set after a request | +17 MB | +30 MB |
| private memory | +6.0 MB | +6.7 MB |

The extra working set is file pages the system can drop. No large-object allocations. The vectors are float16 in the snapshot and widened as they are scanned. `V'V` is computed once, when the snapshot is written.

## The file

- Table `factor(item_id, gain, vec)`, ids ascending, vectors as little-endian float16, and the `factor*` meta keys. A file without the table loads as before.
- `EaseInstaller` and `graph-artifact.cs ease` refuse a wrong length, a value that is not finite, a gain that is not above 0, ids out of order, fewer rows than `factorTrainItems` and settings that make no sense. In a file placed by hand, damaged factors are skipped with a warning and the weights still work.
- The snapshot magic is `MKCEASE4`. The compact download is version 2 when it has factors and 1 when it has none. A build that knows only version 1 takes the SQLite archive instead and ignores the factor table, so `formatVersion` and the release tag stay.

## Not checked

- No confirm look was taken by this lane.
- 2022, 2023 and 2025, and yearly `small`, `reads` and `nodates`, were not run with the final code.
- Rows made from two or more chosen series (Recent activity, Side interests, custom rails) read the mix too and were not graded.
- `passed` rises on shelves of 3 reads. The rows are the `small` ones cut to their newest 3 reads.
- The page-share tables were not rebuilt from the new pages.
- Request time was measured for the channel alone on a desktop, not in the app and not on a NAS.

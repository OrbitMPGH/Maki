# v26: taste vectors from a least squares factor model (2026-12-23)

**Not shipped.** The one confirm look failed its first check. `taste-vectors-latest` and `build-taste-vectors.cs` stay as they are.

The rule is in `research/recommender/2026-12-23-nine-hours/CONFIRM-4.md` (local). Vectors, scripts and pages are in `.artifacts/reco-nine/lane-taste/` (local). "Today" is the taste file in use, on the engine of `v25-factor-model.md`. Shares are in points.

## The candidate

The solver of `v25-factor-model.md` with other settings, trained on what readers finished or are reading: both at weight 1, 0.1 for a title that is not listed, ridge 0.001, 6 rounds, readers with 300 titles on their list, titles with 5 readers. Scores and drops are not used. Today's file uses finished titles only, with scores, by the older recipe in `build-taste-vectors.cs`.

The app compares taste vectors by cosine, which drops their length. The plain vectors put about one more point of top-1,000 titles on a page. So past 1,000 readers (of 12,572) a title's cosines are multiplied by (readers / 1,000)^-0.3. What that takes from its 120 learned dimensions goes into 8 spare ones, in a direction drawn from its id. File format and app stay the same.

It covers 76,736 titles where today's file has 64,426, and is 11.7 MB instead of 9.8.

## Confirm look

Taken once. 306 confirm seeds had been read by an earlier screen and were left out. "More like this" compares the files built from every reader. Three seeds and whole shelves compare builds that hold out the graded readers.

| check | result | today | difference |
|---|---|---|---|
| 1. "More like this", human pairs, nDCG@40: interval above 0 | **fails** | 0.1721 | +0.0027 [-0.0005, +0.0059], 758 seeds |
| 1. same, pairs outside the vote graph: not below 0 | passes | 0.0637 | +0.0014 [-0.0011, +0.0039] |
| 2. judged feel@10: lower end at least -0.025 | passes | 1.895 | +0.059 [+0.016, +0.096], 90 seeds |
| 2. judged enjoy@10: same | passes | 2.168 | +0.026 [-0.021, +0.065] |
| 3. leaks, top 1,000, franchise: point at most +0.5, upper end at most +1.0 | passes, all ten | | highest: audience, first 40, +0.21 [+0.04, +0.38] |
| 4. three seeds, human pairs, nDCG@40: lower end above -0.005 | passes | 0.1793 | +0.0092 [+0.0014, +0.0167], 129 requests |
| 5. `full`, yearly, startN@40: lower end above -0.001 | passes | 0.0909 | +0.0009 [+0.0003, +0.0015] |
| 5. `small`, yearly | passes | 0.0878 | +0.0007 [+0.0001, +0.0012] |
| 5. `full`, live: lower end above -0.003 | passes | 0.0675 | +0.0018 [-0.0000, +0.0036] |
| 5. `small`, live | passes | 0.0582 | +0.0005 [-0.0012, +0.0022] |
| 5. overlap and `passed`, all four | passes | | overlap at most +0.08 at the upper end, `passed` -0.2 to -0.4 |

- 758 seeds give an interval 2.5 times as wide as the 4,240 tuning seeds. The result fits both the tuning gain of +0.0043 and no gain. It does not show that the vectors are worse.
- Yearly `full` shelves with fewer than 40 reads lose: -0.0013 [-0.0025, -0.0002] over 658 rows. Longer shelves gain +0.0013 and +0.0014.
- The share of a page's first ten that the panel had judged falls from 63% to 49%, so the judged gain rests on fewer titles than today's score.

These seeds are used. Another try needs human pairs that no taste file was chosen or graded on.

## Tuning

One seed, 4,240 tuning seeds, difference against today at the rail's taste weight of 2.5:

| | builds without the graded fold | builds from every reader |
|---|---|---|
| nDCG@40 | +0.0021 [+0.0007, +0.0034] | +0.0043 [+0.0030, +0.0056] |
| nDCG@40, outside the vote graph | +0.0021 [+0.0011, +0.0032] | +0.0028 [+0.0018, +0.0038] |
| judged feel@10 | +0.041 [+0.021, +0.061] | +0.061 [+0.042, +0.082] |
| judged enjoy@10 | +0.047 [+0.028, +0.066] | +0.057 [+0.037, +0.077] |
| top 1,000, first 10 | -0.35 [-0.51, -0.19] | +0.14 [-0.02, +0.29] |
| top 1,000, first 40 | -0.00 [-0.10, +0.09] | +0.28 [+0.19, +0.37] |
| failures in the 33-seed pack | 12, was 12 | 11, was 12 |

Most of the gain is in found titles ranked 1,000 to 5,000. For seeds inside the top 1,000, pairs outside the vote graph get worse: -0.0045 [-0.0086, -0.0007].

Three seeds: 0.1685, +0.0092 [+0.0073, +0.0111]. Whole shelves, startN@40:

| shelf | today | difference |
|---|---|---|
| `full`, live | 0.0687 | +0.0012 [-0.0017, +0.0040] |
| `small`, live | 0.0551 | +0.0025 [-0.0001, +0.0055] |
| `full`, 2024 and 2026 | 0.1030 | +0.0017 [+0.0005, +0.0031] |
| `small`, 2024 and 2026 | 0.0953 | +0.0018 [+0.0006, +0.0030] |

On v0.41.0's blend the same file loses on yearly shelves: -0.0032 [-0.0051, -0.0014], live +0.0001 [-0.0031, +0.0034]. A new taste file needs its own release tag.

## Rejected on tuning

"All" is the build from every reader, "fold" the one without the graded readers.

| arm | why not |
|---|---|
| no damping | about +1.0 top-1,000 titles |
| damping 0.2 | all: nDCG@40 +0.0060, but top 1,000 in the first 10 +0.56 [+0.40, +0.71] |
| damping 0.25 | all: +0.0052, top 1,000 in the first 40 +0.43, upper end 0.52 |
| damping 0.4 | all: +0.0028, fold +0.0006 |
| damping from 637 readers | all: +0.0025, fold +0.0004 |
| ridge 0.003 with damping | +0.0014 to +0.0037 |
| 0.03 for unlisted titles | more top-1,000 titles, no gain in the engine |
| finished titles only | clearly worse on the vector screen |
| planned titles at 0.1, half weight for reading, less weight for long lists, readers from 20 titles, ridge 0.0003, 0.01 and 0.03, 0.3 and 1 for unlisted titles | no better on the vector screen |
| solving titles with few readers again afterwards | no better, worse at ridge 0.001 |
| subtracting the mean, whitening | lose more accuracy than damping for the same fall in top-1,000 titles |
| rail taste weight 1.5 at damping 0.2 | fold: +0.0044, but top 1,000 +0.54 [+0.36, +0.71] |
| rail taste weight 3.5 at damping 0.2 | fold: +0.0005 |

About 20 settings were scored on the rail, so the tuning gains are somewhat too high.

## Side tastes

The new vectors sit closer together, so splitting a shelf by taste (`TasteClusters.Build`, merge cosine 0.78) finds fewer groups: 3.5 instead of 3.9 on live shelves, 3.3 instead of 3.8 at the 2024 cutoff. A limit of 0.86 brings back about half of that (3.7 and 3.6).

It hardly matters for pages, because the app splits by taste only where type and genre show no side taste. With the new file, a limit of 0.86 changes 2 of 314 live pages and 0 of 420 pages at the 2024 cutoff. Turning the split off changes 4 and 0. The limit needs no change for a new taste file.

## If it is tried again

- A finished builder with this recipe, its tests and the solver shared with `build-ease-table.py` are saved as `builder.patch` in `research/recommender/2026-12-23-nine-hours/lane-taste/` (local, against `8f87b3176`). Run without the graded fold it gives the file the look used: same titles, 99.99% of the int8 values equal, none off by more than 1.
- The page-share tables were built on today's vectors. A new taste file needs `page-share.db`, `page-share-feel.db` and the ranker's table rebuilt from its own pages, and `reader-cohorts.db` if it is to share the space. Order: taste vectors, then page-share tables, then the ranker bundle.
- The ranker takes taste as an input. The look ran the engine with the factors, which turns the ranker off, so ranked pages were not checked with this file.

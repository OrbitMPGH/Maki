# v24: how much the reader table counts, per surface (2026-12-23)

Scripts, pages and grades are in `.artifacts/reco-nine/lane-blend/` (local). Per-reader rows and pages stay local. Everything outside "Confirm look" is on tuning readers. The confirm look of the whole-shelf values is in `v25-factor-model.md`. Whole shelves are graded with the rolling library benchmark (`v20-library-benchmark.md`), the rows with `eval-small-rows.py` (`v15-small-rows.md`).

The reader table is the EASE channel. Since v8 it counted 1 against a best score of 1 everywhere. That was set on the first table. The momentum table (`v21-reader-table-momentum.md`) and the factor model in the same file (`v25-factor-model.md`) are better scores, and the blend passed on little of it.

## Result

| surface | seeds | weights | reader table, with factors | without | factor share | page-share weight |
|---|---|---|---|---|---|---|
| Recommended, Weekly's shelf ranking, custom rails without seeds | whole shelf | `PersonalShelf` | 16 | 8, or the ranker | 0.65 | 4 |
| Recent activity | 1 to 6 | `RecentRow` | 4 | 1 | 0.85 | 20 |
| Weekly focus | 1 to 4 | `RecentRow` | 4 | 1 | 0.85 | 20 |
| Side interests | 2 or more | `PersonalShelfRow` | 4 | 1 | 0.85 | 12 |
| Chosen seeds on Recommended, custom rails with seeds, groups on the taste page | 1 or more | `ChosenSeeds` | 1 | 1 | 0.65 | 4 |
| More like this, Rabbit hole | 1 | `SeriesRail` | off | off | | off |

One seed never gets the channel (`EaseTuning.MinSeeds` 2), and the factors need two seeds the table knows. The row values apply only where the factors and a page-share table took part in the request. An install with an older reader table, without a page-share table or with `recommendations.pageshare` off ranks its rows at weight 1 with the default share, because the raised weight brings in famous titles that only the page-share penalty holds back. The numbers are constants in `EaseTuning`, and `RecommendationRequest.Row` says which row asks. The expanded view of a row sends the same value, so it ranks as the row does.

## Why seeds a reader picked stay at 1

Someone who picks three titles asks for titles like them. The table answers something else: what readers of those three went on to read. MangaUpdates' human recommendations for three seeds (400 tuning requests, nDCG@40) show the price. The page-share weight is 4 unless a row says otherwise. "Old engine" is `dev` before the new table, which no release carries either. It and the momentum table use its page-share table, the arms with factors the new one:

| arm | share 0.65 | share 0.85 |
|---|---|---|
| old engine | 0.173 | |
| momentum table, no factors, weight 1 | 0.175 | |
| with factors, **weight 1** | 0.174 | 0.173 |
| weight 2 | 0.169 | 0.166 |
| weight 3 | | 0.161 |
| weight 4 | 0.158 | 0.155 |
| weight 8 | | 0.142 |
| `RecentRow` as it ships (4, page-share weight 20) | | 0.146 |
| `SeriesRail`, for scale | 0.198 | |

**Seeds picked by hand are level with the old engine:** +0.0005 [-0.0022, +0.0034]. Weight 4 loses 0.0150 [0.0095, 0.0205] at share 0.65.

Recent activity, the weekly focus and Side interests make no such promise. They show what to read next, and there the starts decide. Weight 8 finds about 0.004 more there than 4 and costs more likeness again (0.142 against 0.155), so the rows stop at 4.

## Seeds a reader picked: share and page-share weight

Reader table weight 1, new page-share table. Human pairs as above, with the top 1k share of the first ten in points. Such requests are not in the benchmark, so for starts the seeds of Recent activity and the weekly focus stand in for them, read as a plain rail of 40 titles without relations. Differences there are against the old engine's weights and page-share table on the momentum table.

| share, page-share weight | human pairs | top 1k, first ten | startN, recent / weekly | top 1k, recent / weekly | overlap, recent / weekly |
|---|---|---|---|---|---|
| old engine (human pairs), momentum table (the rest) | 0.173 | 13% | 0.0655 / 0.0465 | 31.8% / 35.6% | 1.19 / 2.26 |
| **0.65, 4** | 0.174 | 13% | +0.0020 / +0.0014 | +0.77 / +1.44 | +0.14 / +0.38 |
| 0.85, 4 | 0.173 | 13% | +0.0031 / +0.0017 | +0.89 / +1.71 | +0.14 / +0.40 |
| 0.65, 8 | 0.168 | 12% | +0.0006 / +0.0005 | -1.57 / -1.03 | +0.02 / +0.14 |
| 0.85, 8 | 0.168 | 12% | +0.0017 / +0.0009 | -1.45 / -0.77 | +0.03 / +0.17 |
| 0.65, 12 | 0.164 | 11% | -0.0009 / -0.0008 | -3.69 / -3.33 | -0.05 / -0.05 |
| 0.85, 12 | 0.163 | 11% | +0.0008 / -0.0005 | -3.63 / -3.08 | -0.04 / -0.01 |
| 0.65, 16 | 0.160 | 10% | -0.0022 / -0.0019 | -5.66 / -5.56 | -0.10 / -0.18 |
| 0.85, 16 | 0.160 | 10% | -0.0010 / -0.0014 | -5.61 / -5.34 | -0.09 / -0.16 |

The rule asked for human pairs within 0.002 of the old engine, top 1k and overlap not above it (upper ends +0.5 and +0.05 points) and starts not below. **No setting meets it.** At 4 fame and overlap are over on the stand-in requests. At 8 the human pairs are 0.005 down and the weekly overlap is still over. So the page-share weight stays at 4. The shares are level on human pairs (0.85 against 0.65: -0.0011 [-0.0028, +0.0006]). 0.65 adds slightly fewer famous titles, needs no value of its own and is the one that ships.

A page-share table with both kinds of hubs was tried for these requests: for each title the larger share of the old engine's table and the new one. It can only raise a title's penalty, and it is worse than the new table alone. All at share 0.65:

| page-share table | human pairs | against the old engine |
|---|---|---|
| **new** | 0.174 | +0.0005 [-0.0022, +0.0034] |
| old engine's | 0.172 | -0.0007 [-0.0033, +0.0019] |
| larger share of the two | 0.171 | -0.0020 [-0.0046, +0.0007] |
| no penalty | 0.179 | |

The larger-of-two table is 0.0025 [0.0014, 0.0038] below the new one. It was not run on whole shelves or on the rows.

On the human-pair requests themselves the share of famous titles (12% of 40, 13% of ten) and overlap (0.7%) are those of the old engine. The rise shows only on the stand-in requests.

Two errors in earlier versions of this record: they quoted the harness's R@20 column (0.144) as nDCG@40, and then took 0.182 as the old engine. That run had no page-share table at all, so the loss of 0.0087 it reported came mostly from comparing a penalty with none.

## Rows

Released titles, 841 readers (Side interests 646), weekly on each reader's first week. Factor table `m2.db`, share 0.85, page-share table from the new whole-shelf pages. Against today's rows, which count repeats against today's Recommended page; the arms count them against the page that ships with them. Limits as in v15 and v16. Fame, overlap and repeats in points, with the upper end of the interval. **Bold** fails.

| row | weight, page-share weight | startN | top 1k | overlap | repeats |
|---|---|---|---|---|---|
| Recent activity (0.0609) | 4, 4 | +0.0137 [+0.0108, +0.0165] | **+0.83 (+1.32)** | **+0.09** | **+2.30** |
| | 3, 12 | +0.0108 [+0.0085, +0.0131] | -2.17 (-1.76) | -0.07 (-0.05) | -0.39 (+0.13) |
| | 4, 12 | +0.0129 [+0.0101, +0.0156] | -1.90 (-1.43) | -0.07 (-0.05) | **+1.35 (+1.88)** |
| | 4, 16 | +0.0125 [+0.0097, +0.0152] | -3.11 (-2.62) | -0.12 (-0.10) | **+0.79 (+1.32)** |
| | **4, 20** | +0.0119 [+0.0092, +0.0145] | -4.25 (-3.74) | -0.16 (-0.13) | +0.13 (+0.68) |
| | 8, 16 | +0.0172 [+0.0136, +0.0208] | -2.34 (-1.71) | -0.10 (-0.07) | **+4.19 (+4.86)** |
| | no factors, 4, 16 | +0.0026 [+0.0005, +0.0047] | -4.67 (-4.22) | -0.21 (-0.18) | -1.63 (-1.12) |
| Weekly focus (0.0739) | 4, 4 | +0.0141 [+0.0119, +0.0164] | **+5.31** | **+0.07** | +0.04 |
| | 3, 16 | +0.0084 [+0.0065, +0.0103] | -1.60 (-0.76) | -0.01 (+0.02) | -2.37 (-1.84) |
| | 4, 12 | +0.0123 [+0.0102, +0.0145] | **+1.42 (+2.31)** | -0.01 (+0.02) | -0.80 (-0.22) |
| | 4, 16 | +0.0111 [+0.0090, +0.0133] | -0.46 (+0.45) | -0.04 (-0.01) | -1.29 (-0.72) |
| | **4, 20** | +0.0102 [+0.0081, +0.0124] | -2.24 (-1.33) | -0.05 (-0.01) | -1.79 (-1.22) |
| | 8, 24 | +0.0166 | **-0.19 (+0.94)** | | +0.43 |
| | no factors, 4, 16 | **+0.0024, outside the page +0.0008** | -4.84 (-3.88) | -0.16 (-0.12) | -3.94 (-3.44) |
| Side interests (0.0912) | 4, 4 | +0.0080 [+0.0032, +0.0127] | **+2.96** | **+0.29** | +0.22 |
| | 4, 8 | +0.0067 [+0.0024, +0.0112] | **+1.32 (+1.67)** | **+0.14** | -0.07 |
| | 3, 12 | +0.0040 [-0.0003, +0.0086] | -0.87 (-0.57) | -0.00 (+0.02) | -0.25 (-0.09) |
| | **4, 12** | +0.0048 [+0.0003, +0.0092] | -0.17 (+0.18) | +0.03 (+0.048) | -0.17 (-0.01) |
| | 4, 16 | +0.0032 [-0.0013, +0.0076] | -1.64 (-1.28) | -0.06 (-0.04) | -0.28 (-0.11) |
| | 4, 20 | **-0.0001 [-0.0053, +0.0050]** | -3.01 (-2.63) | -0.13 (-0.10) | -0.36 (-0.20) |
| | 8, 16 | +0.0072 | **+0.44 (+0.88)** | | |

- The page-share weight of 4 fails in all three rows. The table counts how often a title lands on whole-shelf pages, and those pages now lean on the same scores.
- Recent activity and the weekly focus share one value. 20 is the lowest tested that keeps both inside every limit. It is the highest one tested at weight 4, and startN falls slowly toward it (0.0006 and 0.0009 below 16).
- Side interests has the least room. At 12 its overlap limit (+0.05) is just kept, at 16 the interval of the gain touches 0. A story-tag filter leaves it few titles, so a heavier penalty pushes out good ones.
- Share 0.85 against 0.65 at weight 4: Side interests level (+0.0080 and +0.0079), Recent activity +0.0137 against +0.0108, weekly +0.0141 against +0.0118.
- Without factors no row can move: Side interests breaks the fame limit from weight 2, Recent activity at 2 repeats the Recommended page 2.6 points more, and with a heavier penalty the gain is small or gone.

## Confirm look

Taken once, on 1,800 readers nobody had looked at for these two rows (v15 took no look). The rule was written before any of their pages was scored (`CONFIRM-ROWS.md`, logged in `confirm-looks.jsonl`, both in the lane's folder): startN up by at least 0.004 with the interval above 0, a start in the first ten not below -1 point, overlap up by at most 0.2 points and both top 1k shares by at most 0.5 (upper ends). One candidate, `recentrow`. **Both rows passed every point.**

| check | Recent activity | weekly focus |
|---|---|---|
| startN | 0.0552, +0.0116 [+0.0099, +0.0133] | 0.0779, +0.0096 [+0.0082, +0.0110] |
| a start in the first ten | 36.1%, +2.7 [+1.2, +4.2] | 33.6%, +3.8 [+2.5, +5.2] |
| top 1k share | 29.7%, -4.5 [-4.8, -4.1] | 29.5%, -2.2 [-2.9, -1.5] |
| top 1k share, first ten | 30.1%, -4.7 [-5.2, -4.2] | the same |
| overlap | 1.05, -0.15 [-0.17, -0.13] | 0.56, -0.07 [-0.09, -0.04] |
| starts outside the top 1k (not in the rule) | +0.0116 [+0.0100, +0.0132] | +0.0093 [+0.0081, +0.0106] |
| outside the Recommended page (not in the rule) | +0.0045 [+0.0028, +0.0062] | +0.0041 [+0.0024, +0.0059] |
| repeats (not in the rule) | 30.6%, +0.1 [-0.3, +0.5] | 36.3%, -1.4 [-1.8, -1.0] |

Both cohorts gain on both rows. Side interests got no look, because v16 already read its confirm side.

## Which seeds Recent activity uses (not changed)

Recent activity takes the six series read last. They already fade a little: `TasteWeights` gives a finished series read today 1.8, one read five months ago 1.58, and never less than 1.18 for age. More seeds and a stronger fade were tested on the 841 tuning readers with the row's shipped weights, against six seeds. To ship, an arm needed startN +0.003 with both cohorts up, or level startN with clearly more starts outside the Recommended page. The limits were repeats of that page +0.5 points, overlap +0.05 and top 1k +0.5 at the upper end. **No arm meets them.**

The fade halves a seed's weight every so many days before the reader's newest read (`dateshelf`), in place of the plain rule. **Bold** fails, and the last three columns are in points with the upper end of the interval.

| seeds | startN (0.0727) | starts outside the page (0.0351) | repeats (31.6%) | top 1k (26.3%) | overlap (1.00) |
|---|---|---|---|---|---|
| 6, halving in 90 days | **-0.0021 [-0.0040, -0.0002]** | -0.0015 [-0.0032, +0.0000] | +0.02 (+0.46) | -0.93 (-0.48) | -0.05 (-0.02) |
| 8 | +0.0050 [+0.0022, +0.0077] | +0.0017 [-0.0005, +0.0041] | **+2.70 (+3.20)** | **+0.51 (+1.09)** | **+0.06 (+0.09)** |
| 8, halving in 180 days | +0.0042 [+0.0016, +0.0069] | +0.0002 [-0.0022, +0.0025] | **+3.90 (+4.38)** | **-0.03 (+0.56)** | **+0.03 (+0.07)** |
| 8, page-share weight 28 | +0.0039 [+0.0011, +0.0067] | +0.0014 [-0.0010, +0.0039] | **+1.53 (+2.04)** | -1.51 (-0.94) | +0.01 (+0.05) |
| 8, page-share weight 40 | **+0.0018 [-0.0011, +0.0046]** | +0.0010 [-0.0013, +0.0035] | -0.17 (+0.41) | -4.02 (-3.39) | -0.02 (+0.02) |
| 10 | +0.0059 [+0.0028, +0.0091] | +0.0005 [-0.0019, +0.0030] | **+4.80 (+5.46)** | **+0.83 (+1.58)** | **+0.11 (+0.16)** |
| 10, halving in 180 days | +0.0055 [+0.0024, +0.0086] | -0.0003 [-0.0027, +0.0021] | **+6.36 (+6.94)** | **+0.19 (+0.87)** | **+0.08 (+0.12)** |

- **More seeds find more starts, and most of the gain is titles the Recommended page already shows.** Starts outside that page do not clearly rise in any arm. At page-share weight 40 eight seeds repeat no more than six do, and the gain is no longer clear. The two page-share arms were added after the first results.
- **A stronger fade finds fewer starts.** The arms above were picked with the reader table's score alone, without the engine: 3, 4, 6, 8, 10 and 15 seeds, each plain and halving in 30, 60, 90 and 180 days. Three or four seeds lost in every form, 15 repeated the page by 9 points more, and no fade beat the plain weights by more than noise. Dropping older seeds past the first six (five arms, cut at 30 to 180 days) did not beat the same number of seeds without a cut. This step used one whole cohort and every second reader of the other.
- **By reader:** eight seeds gain in every third by shelf size and by the time the last six reads span. The gain is smallest where that span is over 61 days (+0.0025 [-0.0022, +0.0072]), and repeats rise by 1.7 points or more in every group.
- **Fewer recent series:** the number of seeds changes nothing for a reader with one to five. With the list cut to two, three and five seeds, halving in 90 days gives +0.0001, -0.0009 and -0.0021 [-0.0037, -0.0005]. One seed has nothing to fade against.
- **Weekly focus:** halving in 90 days costs 0.0028 [0.0006, 0.0050], and 180 days gives -0.0014 [-0.0033, +0.0004]. Starts outside the page do not rise. The 180-day arm shows fewer famous titles (-2.9 points).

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

## Harness

- Arms `recentrow`, `siderow` and `chosenseeds` carry the weights the app sends. `easeweight`, `factorshare` and `commonweight` override them.
- Under any other name the default weights of a seeded row have to be spelled out, because library mode fills in `PersonalShelf`.
- `small` and `single` mode apply the page-share penalty only when `commonpath` (or `--common`) names a table. Without one they run unpenalised and say nothing. Name it in every arm, the baseline too. A `recentrow` or `siderow` arm without a table also drops to weight 1 and the default share, as in the app.
- Rows need `seedweights=dates`, whole shelves `dateshelf=180`.

## Limits

- Custom rails with seeds, chosen seeds and the taste page's groups were graded on human pairs of three seeds and on the seeds of the rows above, not on real requests of their own.
- Recent activity always has six seeds in the benchmark. In the app it can have one to six, and the shorter lists above are cut from longer ones.
- The rows were not graded on unreleased titles, and the weekly focus only on the 160 titles the selector reads, not on its picks.
- The rule that the factors need two known seeds came after the confirm look. On tuning readers it changes 29 of 2,439 Side interests requests (startN +0.0001 [+0.0000, +0.0002]), 5 of 4,880 weekly focus requests, none of 1,220 for Recent activity and no whole shelf.
- Side interests has no clean confirm side left (v16 read it), so its setting rests on tuning readers alone, and its interval starts at +0.0003.
- Filtered pages and the regression seeds were not run with these weights, and neither was request time for the rows. `v25-factor-model.md` has the time of a whole-shelf request.
- Rebuild the page-share table when the reader table or a whole-shelf weight changes, then check the rows' fame again. Both page-share weights depend on it.

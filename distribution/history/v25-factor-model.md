# v25: a factor model beside the reader table (2026-12-23)

Scripts and outputs are in `.artifacts/reco-nine/lane-model/` (the model) and `lane-factors/` (the engine), both local. Per-reader rows and pages stay local. Everything outside "Confirm look" is on tuning readers, graded with the rolling library benchmark (`v20-library-benchmark.md`).

## What it is

`ease-table.db` keeps the top 100 weights of 20,000 titles as targets, so a small shelf reaches few titles and most pairs say nothing. The factor model fills that in. The same lists are fitted by implicit least squares into one 128-number vector a title. At request time the engine solves for the shelf's own vector and scores every title that has one:

- `A = a0 V'V + sum(w v v') + ridge (sum(w) + a0 n) I`, `u = A^-1 sum(w v)`, factor score `gain (u . v)`. `a0`, ridge, `n` and the scale of `w` come from the file (`factorUnobserved`, `factorRidge`, `factorTrainItems`, `factorSeedScale`). `w` is the seed weight the other half uses.
- The mix is `(1 - share) weights / unit + share factors / unit`. A half's unit is the mean of its 40 best titles that may be shown.
- 40,000 titles have a vector. One that is in no weight row has no first half, so 0.75 of its factor score stands in for it (`factorstandin`).
- The mixed order then takes the spread of the weight scores (`factorfit`, next section).

The best shown title is 1 and the floor is -1, as before. Card reasons still come from the weights, which can name a seed.

How the vectors are made (`build-ease-table.py --factors 128`, iALS after Rendle et al. 2021, on the readers the table is fitted on):

| setting | value | |
|---|---|---|
| titles | 40,000 | the weights cover 20,000 |
| dimensions | 128 | float16, 256 bytes a title |
| rows | COMPLETED and CURRENT, weight 1 each | readers from 300 entries, as the table |
| unobserved weight, ridge | 0.1, 0.003 | |
| epochs, seed | 8, 0 | |
| gain | (readers / median)^-0.3 x ((reading + 1) / (finished + 1))^0.03 | |
| title without a table score | 0.75 of its factor score stands in | app rule, `factorstandin` |

## Which pages use it

- **Whole-shelf pages weigh the reader table 16 when its factors took part and 8 when it has none** (`EmbeddingMath.Weights.PersonalShelf`, `EaseWithFactors` and `Ease`). At 16 without factors, overlap breaks its limit.
- **Those pages use the blend and not the installed ranker.** Four rankers refitted on the mixed score (offline replay, `lane-ranker/FACTOR-RANKER.md`) gained nothing on live reading, the best by +0.0018 [-0.0035, +0.0069]. Two of them, with extra inputs, gained on yearly reading (up to +0.0075 [+0.0035, +0.0114]), where the crowd files have seen some of the answers. `SemanticRecommender.RankerBeatsBlend` is the one place that decides, before the ranker file is read, and a request that does not need the ranker drops a loaded one. `RecommenderTuning.RankerWithFactors` (harness key `rankerwithfactors`) lets a later ranker run.
- **The page with only original English-language comics (OEL) changes almost completely**, because the ranker no longer orders it: on the demo library 1 of the first 20 is shared with `dev`, and 17 with `dev` when its ranker is off. The median popularity rank goes from 37,000 to 71,000. Nobody judged which page is better.
- The ranker stays where the factors had no part: a table without them, damaged factors, a shelf the table knows less than a quarter of. (With `recommendations.ease` off or no table installed no ranker orders the page either, on `dev` as here, because the model needs the table. The ranker file is still read then, and not used.) Those pages are byte for byte what they were, side-taste lanes included, which read the weights alone.
- **The factors take part once the table knows a quarter of the shelf**, by seed weight (`EaseTuning.FullCoverage`, harness key `fullcoverage`). A seed counts when it has weights or a vector, and at least two have to count (`EaseTuning.MinSeeds`, harness key `easeminseeds`), or one known title of four would do. The best score is always 1, so one known title used to decide the page of a thousand unknown ones. Below the limit the weights score alone and an installed ranker orders the page. The limit holds for rows made from chosen seeds too (Recent activity, Side interests, custom rails), which no ranker orders. Seeds picked by hand lose only the factors. The app's own rows also go back to weight 1 and page-share weight 4 (`v24-blend-weights.md`).
- **An install without a ranker** still has the weight of 8 there. Below a quarter it falls in a straight line to 0, and only seeds with weights count.
- A side taste's lane is measured the same way on its own seeds.
- On the benchmark's live rows, against the frozen arm of the confirm look, 2 of 314 `full` shelves and 2 of 314 `small` ones are under the limit. Their pages are byte for byte the shipped ranker's pages. Starts found on those four go from 2 to 1. On 3 more `small` shelves a lane is under the limit, which changes 5 titles and no start. All other pages are byte for byte the same. The confirm look was taken without this rule.
- **A whole-shelf page the ranker does not order goes from weight 1 to 8 on upgrade**, before the install gets a new table: no ranker file, the ranker switched off, or a request without feel or taste vectors. v24 measured that step on the old reader table with the old page-share table: a gain on live `full` (+0.0101 [+0.0029, +0.0180]) and 2026 (+0.0140), level on 2024 (+0.0032 [-0.0016, +0.0082]). The other shelves were not measured on that pair, and neither were the published files themselves, only builds of the same recipe without the graded readers.

## Confirm look

Taken once, on readers nothing was tuned on (1,582 readers and 4,504 rows yearly, 655 readers live). The rule was written before any of their pages was scored (`research/recommender/2026-12-23-nine-hours/CONFIRM-2.md`): startN@40 on `full` up by at least 0.004 with the interval above 0 on both sets, the other shelves not below 0 yearly and not below -0.002 live, more starts found in 40, `passed` up by at most 0.5 points and overlap by at most 0.3 on `full` (upper ends), and limits on the first ten and on titles without a shared franchise or creator. **Every point passed.**

The arm is the whole-shelf blend at EASE weight 16 with a page-share table built from its own pages, against the same reader table without factors under the shipped ranker (`v21-reader-table-momentum.md`). First ten, `passed` and overlap in points.

| shelf | set | startN@40 | first ten | starts found in 40 | new40 | old40 | passed | overlap |
|---|---|---|---|---|---|---|---|---|
| `full` | live | 0.0563 +0.0112 [+0.0068, +0.0157] | +1.1 [-1.4, +3.7] | 0.73 +0.191 [+0.128, +0.255] | +0.0150 | +0.0086 | -2.0 [-2.5, -1.5] | +0.07 [+0.02, +0.12] |
| `full` | yearly | +0.0096 [+0.0079, +0.0113] | +2.8 [+1.6, +4.1] | +0.191 [+0.144, +0.238] | +0.0134 | +0.0085 | -1.3 [-1.5, -1.0] | -0.01 [-0.03, +0.01] |
| `small` | live | 0.0472 +0.0110 [+0.0067, +0.0150] | +3.4 | +0.144 | +0.0137 | +0.0078 | -0.8 | +0.26 [+0.21, +0.32] |
| `small` | yearly | 0.0746 +0.0132 [+0.0117, +0.0149] | +4.8 | +0.362 | +0.0158 | +0.0095 | +0.45 [+0.18, +0.74] | +0.20 |
| `reads` | live | 0.0563 +0.0125 [+0.0078, +0.0169] | +1.8 | +0.192 | +0.0155 | +0.0093 | -1.3 | +0.12 |
| `reads` | yearly | 0.0834 +0.0115 [+0.0097, +0.0132] | +3.4 | +0.254 | +0.0148 | +0.0094 | -0.7 | +0.05 |
| `nodates` | live | +0.0037 [-0.0002, +0.0078] | +2.0 | +0.076 | +0.0068 | +0.0043 | -2.3 | -0.06 |
| `nodates` | yearly | +0.0059 [+0.0044, +0.0075] | +2.1 | +0.120 | +0.0091 | +0.0056 | -1.1 | -0.03 |

Not part of the rule: against the engine on `dev` before this stack, which is the old reader table with the tree ranker ("before" in the rest of this file). v0.41.0 is older and was not measured.

| shelf | set | startN@40 | first ten | starts found in 40 | passed | overlap |
|---|---|---|---|---|---|---|
| `full` | live | 0.0503 +0.0172 [+0.0118, +0.0226] | 19.4% +5.0 | 0.66 +0.255 | -2.7 | +0.23 [+0.17, +0.29] |
| `full` | yearly | 0.0710 +0.0199 [+0.0177, +0.0221] | 39.9% +6.8 | 2.23 +0.458 | -1.5 | -0.01 |
| `small` | live | 0.0436 +0.0146 [+0.0096, +0.0195] | 14.8% +6.0 | 0.53 +0.211 | -1.8 | +0.41 |
| `small` | yearly | 0.0673 +0.0205 [+0.0185, +0.0226] | 38.8% +7.9 | 2.06 +0.536 | +0.4 | +0.23 |
| `reads` | live | +0.0166 [+0.0111, +0.0219] | +5.7 | +0.253 | -1.7 | +0.26 |
| `reads` | yearly | 0.0739 +0.0209 [+0.0188, +0.0230] | +6.9 | +0.521 | -0.7 | +0.07 |
| `nodates` | live | 0.0296 +0.0141 [+0.0088, +0.0195] | 12.8% +5.3 | 0.39 +0.221 | -3.8 | -0.01 |
| `nodates` | yearly | 0.0505 +0.0154 [+0.0135, +0.0173] | 31.2% +6.5 | 1.69 +0.392 | -1.4 | -0.07 |

`nodates` gains least, and live its interval touches 0. On `small` overlap rises by more than on `full`.

## What the pages hold

Tuning readers, live `full`, first 20:

| | page | what readers start |
|---|---|---|
| still running | 57% (before 27%, table without factors and the ranker 47%) | 55% |
| manhwa | 36% | 33% |
| romance | 60% | 56% |

`EaseTuning.Weight` used to be held at 1 because weight 4 filled a romance-heavy page with long webtoons (v8). That does not hold for this table: on romance-heavy shelves manhwa is 36% of the page and 34% of the starts, and the median length is 50 chapters for both.

## Does the gain hold

Tuning readers, the confirm look's arm on live `full` pages (`lane-lead/robust.txt`), against the engine before and the momentum table under the same ranker.

It does not fade in the 12 weeks after the crowd lists were fetched. Starts found in 40 per 100 starts of the window:

| weeks | 1 to 2 | 3 to 4 | 5 to 6 | 7 to 8 | 9 to 12 |
|---|---|---|---|---|---|
| before | 5.7 | 6.3 | 5.5 | 6.6 | 5.4 |
| momentum table | 6.1 | 8.1 | 6.5 | 8.5 | 6.8 |
| with factors | 8.6 | 8.2 | 9.1 | 9.5 | 8.7 |

startN@40 against before, by the median age of what the reader starts:

| age | shelves | gain |
|---|---|---|
| under 1.5 years | 68 | +0.031 [+0.015, +0.048] |
| 1.5 to 3 | 69 | +0.045 [+0.025, +0.073] |
| 3 to 6 | 94 | +0.034 [+0.018, +0.051] |
| over 6 | 83 | +0.007 [-0.005, +0.020] |

Readers of old titles gain least, and for them the gain is not certain. Every group by the shelf's age, share of manhwa, share of undated reads and size gains against before (+0.017 to +0.036, all intervals above 0). Against the momentum table, shelves of mostly new titles are level (-0.0005 [-0.0222, +0.0174]).

The older next-read test, 1,000 tuning shelves each:

| | before | momentum table | with factors |
|---|---|---|---|
| in progress, readN@40 | 0.169 | 0.175 | 0.190 |
| finished, readN@40 | 0.229 | 0.224 | 0.224 |
| in progress, unfamiliar titles only | 0.135 | 0.142 | 0.163 |
| finished, unfamiliar titles only | 0.089 | 0.091 | 0.105 |

On finished shelves the whole score stays 0.005 lower than before.

Side tastes (`eval-breadth.py`, before against factors): recall of next reads from a second taste rises 12.5% on shelves in progress and 2.9% on finished ones. Turning the side-taste lanes off gains 0.001 to 0.002, but second tastes missing from the page go from 5.7% to 9.7%, so the lanes stay on.

## Result in the engine, tuning readers

`m2.db` (40,000 vectors, fold 0 and the reserve held out), share 0.65, against the same table without factors under the shipped ranker. Yearly is 2024 and 2026. The blend is `easeweight=16` without the ranker. First ten, `passed` and overlap in points.

| shelf | arm | startN@40 | no shared franchise or creator | first ten | `passed` | overlap |
|---|---|---|---|---|---|---|
| `full`, live | blend | 0.0555, +0.0133 [+0.0073, +0.0197] | +0.0126 | +2.6 | -2.4 | +0.08 [-0.01, +0.16] |
| | shipped ranker | +0.0092 [+0.0037, +0.0149] | +0.0064 | +2.6 | -1.5 | -0.14 |
| `full`, yearly | blend | 0.0878, +0.0153 [+0.0115, +0.0194] | +0.0184 | +2.2 | -1.9 | +0.03 [-0.02, +0.09] |
| | shipped ranker | +0.0035 [+0.0005, +0.0063] | +0.0051 | +1.1 | -1.4 | -0.13 |
| `small`, yearly | blend | 0.0782, +0.0171 [+0.0132, +0.0208] | +0.0179 | +4.9 | +0.3 | +0.29 [+0.22, +0.37] |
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

On `nodates` most of the gain is the missing ranker. The shipped ranker was trained without factors and passes on less than the blend does, so it holds the channel back.

## Result in the stand-in

Every title is ranked, with no candidate pool. Corrected rows, live cutoff 2026-09-25 (314 rows), yearly 2022, 2024 and 2026 (1,242 rows). Scored from the built file, against the momentum table alone. Overlap in points.

| shelf | live startN@40 | overlap | yearly startN@40 | overlap |
|---|---|---|---|---|
| `full` | 0.0586, +0.0130 [+0.0067, +0.0196] | 1.57 to 1.19 | 0.0927, +0.0108 [+0.0080, +0.0136] | 1.31 to 1.09 |
| `small` | 0.0507, +0.0140 [+0.0075, +0.0207] | 1.26 to 1.33 | 0.0807, +0.0195 [+0.0166, +0.0227] | 1.07 to 1.25 |
| `reads` | 0.0565, +0.0130 [+0.0068, +0.0195] | 1.50 to 1.16 | 0.0923, +0.0104 [+0.0077, +0.0133] | 1.23 to 1.10 |
| newest 3 reads | 0.0233, +0.0057 [+0.0017, +0.0098] | 0.79 to 0.64 | 0.0535, +0.0132 [+0.0109, +0.0157] | 0.65 to 0.74 |
| newest 10 reads | 0.0388, +0.0110 [+0.0059, +0.0165] | 0.91 to 0.91 | 0.0721, +0.0176 [+0.0147, +0.0204] | 0.83 to 0.91 |

On `full` a start in the first ten goes from 19.4% to 24.5% of pages live and from 47.6% to 48.9% yearly. `passed` goes from 10.7% to 7.7% and from 17.7% to 16.0%, titles under two years old from 38% to 42% and from 35% to 32%. Over all five yearly cutoffs the gain is +0.0095 [+0.0071, +0.0121]. The stand-in cannot score `nodates`.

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

`EaseTuning.FactorShare` is 0.65, from the stand-in, where 0.5 to 0.8 is flat. Two higher shares were tried in the engine on the final file, see `v30-filtered-pages.md`: 0.75 gains a little on small shelves and loses a little without dates.

Overlap rises with the share (at weight 16 by 0.43, 0.61 and 0.79 points in that row) and with the momentum in the factor gain. `m1.db` (momentum 0.05) raised it by 0.45 points at share 0.65, `m2.db` (0.03, 40,000 vectors) by 0.06.

## Does the engine match the stand-in

Close to it with the final file. In the blend, against the blend on the table alone, factors add +0.0108 live and +0.0098 yearly (2024 and 2026), where the stand-in said +0.0130 and +0.0108. The first file without the spread fix gave +0.0039 [-0.0002, +0.0078] live, less than half. Letting the channel inject 200 titles instead of 50 changed nothing, so the candidate pool is not the limit.

Checks on the code: share 0 gives pages byte for byte those of the table alone (live `full`, `small`, `nodates`, and 2024 and 2026), and so does a file without factors. The C# scores match a numpy re-computation from the file to 1e-7 for 3 and for 300 seeds.

## What drives overlap

The first factor file raised live overlap from 1.57 to 2.19 points. That was its momentum of 0.1, which it had taken over from the table. The table needs it because a half-read list counts as half a target there (`v21-reader-table-momentum.md`). Here the status weight says how sure a 1 is, not how large it is, so running series do not sit too low.

20,000 titles, CURRENT 0.5, damping 0.35, share 0.7:

| momentum | live | overlap | yearly | overlap |
|---|---|---|---|---|
| 0 | +0.0039 [-0.0026, +0.0105] | 1.30 | +0.0061 [+0.0031, +0.0092] | 0.89 |
| 0.05 | +0.0091 [+0.0020, +0.0164] | 1.74 | +0.0119 [+0.0088, +0.0149] | 1.32 |
| 0.1 | +0.0106 [+0.0033, +0.0184] | 2.19 | +0.0119 [+0.0086, +0.0152] | 1.89 |

In the final model 0.05 gives +0.0125 at 1.32 live and +0.0122 at 1.26 yearly, 0.07 gives +0.0142 at 1.45 and +0.0130 at 1.44. 0.03 is the choice because the steps above it stay inside the intervals and each costs 0.13 to 0.18 points.

More damping lowers overlap and `passed`, and costs accuracy from 0.4 on (yearly +0.0070). At 0.2 the pages hold 2.6 to 4 points more famous titles the reader had passed over.

## More titles than the table

47% of live starts (1,696 of 3,587) are outside the table's 20,000 titles. The table below counts only starts of titles that the weights or the factors know, which leaves 851 of 2,742 outside. Wider factors alone change nothing, because such a title competes with half a score. With the factor score standing in for the missing one, those titles take slots from titles inside, and the trade pays. It is also what makes pages differ more between readers.

| first 40, table alone to final mix | live slots | live starts found | yearly slots | yearly starts found |
|---|---|---|---|---|
| outside the table | 0% to 24% | 0 to 82 of 851 | 0% to 10% | 0 to 318 of 6,916 |
| inside, more readers in the middle than half its finishers | 82% to 65% | 267 to 227 of 1,369 | 71% to 64% | 3,085 to 2,891 of 24,152 |
| inside, the rest | 18% to 11% | 14 to 12 of 522 | 29% to 25% | 550 to 557 of 11,641 |

Same model (20,000 against 40,000 titles, CURRENT 1, momentum 0.03, share 0.65):

| | live | overlap | yearly | overlap |
|---|---|---|---|---|
| 20,000 | +0.0127 [+0.0068, +0.0193] | 1.68 | +0.0110 [+0.0082, +0.0138] | 1.33 |
| 40,000, stand-in 0.6 | +0.0139 [+0.0072, +0.0203] | 1.47 | +0.0125 [+0.0097, +0.0153] | 1.38 |
| 40,000, stand-in 0.75 | +0.0134 [+0.0064, +0.0200] | 1.33 | +0.0119 [+0.0090, +0.0147] | 1.35 |
| 40,000, stand-in 0.9 | +0.0128 [+0.0050, +0.0199] | 1.21 | +0.0112 [+0.0082, +0.0141] | 1.31 |

These rows count a CURRENT list half in the popularity damping. The builder counts it whole, which costs 0.0004 live and 0.0011 yearly and lowers overlap to 1.19 and 1.09. 60,000 titles gain nothing over 40,000 (tried with CURRENT 0.5).

A higher gain for those titles in the file, with no app rule, does nearly the same. It was dropped because the right value depends on the share.

## Flat, or no gain

Share 0.65, momentum 0.05, damping 0.35, 20,000 titles, CURRENT 0.5 unless the row says otherwise. Two seeds of one model differ by up to 0.0016.

| tried | live | yearly | |
|---|---|---|---|
| 64, 128, 192, 256 dimensions | +0.0085, +0.0074, +0.0087, +0.0093 | +0.0115, +0.0108, +0.0113, +0.0105 | overlap 1.77 to 1.71 live, 1.50 to 1.24 yearly |
| unobserved 0.03, 0.3 | +0.0053, +0.0066 | +0.0061, +0.0123 | 0.3 has more famous titles |
| ridge 0.001, 0.01 | +0.0068, +0.0074 | +0.0109, +0.0123 | 0.01 has more overlap |
| ridge by count^0.5 or without the count, title side | +0.0074, +0.0070 | +0.0109, +0.0108 | |
| 3 to 16 epochs (share 0.7, momentum 0.1) | +0.0089 to +0.0106 | +0.0119 to +0.0138 | |
| CURRENT 1 (damping 0.3, momentum 0.03) | +0.0127 against +0.0079 | +0.0110 against +0.0103 | taken; a second seed gives +0.0115 and +0.0105 |
| CURRENT 1.5 | +0.0110 | +0.0094 | |
| PAUSED 0.5 as well | +0.0088 | +0.0107 | |
| PLANNING 0.1 as well (damping 0.3) | +0.0090 against +0.0084 | +0.0120 against +0.0118 | |
| DROPPED as a zero of weight 1 (damping 0.3) | +0.0066 against +0.0084 | +0.0118 against +0.0118 | |
| readers from 100 entries | +0.0084 | +0.0111 | |
| shelf weights at fold-in times 0.5, 2, 4 (final model) | +0.0122, +0.0111, +0.0096 against +0.0130 | +0.0110, +0.0087, +0.0025 against +0.0108 | level on `small`; heavier weights lower overlap |
| fold-in ridge 0.001, 0.01 (final model) | +0.0129, +0.0126 against +0.0130 | +0.0102, +0.0111 against +0.0108 | |
| title scores divided by their spread over readers^0.3 (final model) | +0.0052 | +0.0022 | overlap 0.74 and 0.69 |
| subtracting the average reader from the shelf's vector | no better live, up to +0.0026 better yearly | | fewer famous titles, needs another app rule |

Shares from 0.5 to 0.8 are level on `full`. Shelves of 3 and 10 reads and `small` gain more at 0.8, on `full` its interval is wider. 0.65 is one value for all.

Not tried: 512 dimensions, because 256 does not beat 128.

## A third member

None adds 0.002 on live and yearly. Added to the final mix:

| | live | yearly | |
|---|---|---|---|
| a second factor model (another seed, 64, 192 or 256 dimensions, unobserved 0.03 or 0.3, 60,000 titles) | -0.0016 to -0.0001 | -0.0011 to +0.0007 | |
| EASE on finished lists only, 15% | -0.0042 | -0.0060 | |
| a denoising autoencoder (MultiDAE, 128 hidden, 25 epochs), 15% | -0.0010 | +0.0021 | overlap +0.3 points, `passed` +3 to +4 |

The autoencoder was still improving slowly when it stopped. Alone it is worse than the table on live, with 28% passed titles.

## Tried on the final mix and dropped

Stand-in, startN@40 live and yearly. Details in `research/recommender/2026-12-23-nine-hours/PLAN-3.md`.

- A learned map from the shelf's vector to later starts: nothing certain live (+0.0006 to +0.002), +0.010 yearly. The yearly gain is hindsight, because the factors know the later reading.
- Several interests per shelf (3 or 6 clusters, best match): -0.001 to -0.011 and -0.0004 to -0.007.
- Title priors: plan and pause ratio are worse. A low drop ratio (+0.002, +0.006) and the mean score (+0.004, +0.002) cost 0.85 and 0.4 points of overlap.
- Vectors from text, tags and creators for titles or seeds without a factor: -0.005 on pages for titles, -0.001 to 0 for seeds.
- The same creator or franchise: a bonus is worse, a penalty is flat.

## Cost

The channel alone, one thread, medians, `c1.db` (no factors) against `m2.db`. The three request times are `m2.db` with share 0 against 0.65, after the last speed-ups:

| | without | with |
|---|---|---|
| a request, 20 seeds | 0.02 ms | 2.5 ms |
| a request, 500 seeds | 0.6 ms | 4.8 ms |
| a request, 2,000 seeds | 2.1 ms | 8.9 ms |
| memory allocated a request, 500 seeds | 13 KB | 24 KB |
| `ease-table.db` | 39.8 MB | 51.5 MB |
| snapshot on disk, mapped | 12.4 MB | 23.3 MB |
| first load, building the snapshot | 0.56 s | 0.83 s |
| load from the snapshot | 2.5 ms | 8 ms |
| working set after a request | +17 MB | +30 MB |
| private memory | +6.0 MB | +6.7 MB |

The extra working set is file pages the system can drop. No large-object allocations. The vectors are float16 in this snapshot and widened as they are scanned (int8 since `v29-factor-int8.md`). `V'V` is computed once, when the snapshot is written.

The whole-shelf page in the app on a desktop, one random library a size. Before is the table without factors and the installed ranker, after is the table with factors and no ranker. The warm columns are the last 15 of 30 to 60 rebuilds, old and new in turn, wall time as median and CPU as mean. The other columns are medians of three runs: cold is the first page after a start, with the snapshots already on disk, and memory is after the warm pages.

| shelf | warm page | CPU a warm page | cold page | CPU of the cold page | private memory | working set |
|---|---|---|---|---|---|---|
| 100 titles | 86 to 104 ms | 259 to 258 ms | 0.78 to 0.90 s | 1.4 to 1.8 s | 113 to 108 MB | 304 to 311 MB |
| 500 titles | 171 to 139 ms | 433 to 225 ms | 1.01 to 0.96 s | 2.3 to 1.1 s | 120 to 123 MB | 314 to 328 MB |
| 2,000 titles | 338 to 360 ms | 800 to 638 ms | 1.80 to 1.95 s | 4.2 to 4.7 s | 149 to 153 MB | 350 to 366 MB |

An earlier version of this table said a warm page costs 6 to 34% less CPU at every size. Those were 16 requests after 7 to warm up, with the startup jobs still running. After a longer warm-up the saving is gone at 100 titles, holds at 500, and is small and noisy at 2,000 (none on a page with a year filter). With one library a size, this does not show that size is the cause.

On the 126-title demo library, the 2026-12-23 release files against the published ones, 40 rebuilds after 12: 127 to 139 ms, CPU level (346 to 334 ms, noisy). The working set grows by 13 MB after the first page and 10 MB after all pages. The time goes to `EaseScorer.MixFactors`, which runs on one thread: 12.5 ms of a 104 ms page in a sampling profile, of which 4.4 scoring the 40,000 vectors, 3.7 asking which titles may be shown, 2.5 its own loops and 1.1 the spread. Leaving the ranker out saves 4.6 ms of thread time, but in a scan that already runs in parallel.

The sampling profile overstated that. By stopwatch in the running app `MixFactors` took 7 ms: 3.0 asking which titles may be shown, 2.4 scoring the vectors, 1.6 the rest. The first two run in parallel blocks since, which leaves 2.7 ms, with the same scores to the bit. The tables above are from before that. A page before and after it, in two runs with the processes swapped, on a machine doing other work:

| shelf | wall time saved (paired median) | CPU a page |
|---|---|---|
| 100 titles | 14 and 11 ms | 357 to 327 and 363 to 337 ms |
| 100 titles, limited to 2 cores | 7 and 3 ms | 256 to 258 and 243 to 249 ms |
| 500 titles | 6 and 2 ms | 291 to 315 and 321 to 285 ms |
| 2,000 titles | 8 and 18 ms | 709 to 775 and 741 to 741 ms |

Savings above 4.4 ms are more than the two steps account for, so take those as noise. Tried and left out: looking the ids up in one upward pass instead of a binary search each (1.3 ms, the filter itself is the larger part), and widening the vectors several rows at a time (nothing).

For the libraries in the table: private memory is level, within 6 MB either way: the ranker bundle is only 0.27 MB on disk, so not loading it gives back almost nothing. The working set grows by 7 to 16 MB of mapped file pages. The cold page is level within the spread of the runs at 500 titles and 0.1 to 0.15 s slower at 100 and 2,000. Cold CPU varied by up to half between runs.

## The file

- Table `factor(item_id, gain, vec)`, ids ascending, vectors as little-endian float16, and the `factor*` meta keys. A file without the table loads as before.
- `EaseInstaller` and `graph-artifact.cs ease` refuse a wrong length, a value that is not finite, a gain that is not above 0, ids out of order, fewer rows than `factorTrainItems` and settings that make no sense. In a file placed by hand, damaged factors are skipped with a warning and the weights still work.
- The snapshot magic is `MKCEASE4` (`MKCEASE5` since `v29-factor-int8.md`, which keeps the vectors as int8). An installed `MKCEASE3` file is read as a table without factors and kept until a newer table is published. A file in any other layout, or one cut short, counts as missing (`EaseCache.HasArtifact`), so the next run of the job fetches it. Damage in the middle of the file shows only when a page reads it, so when the job has already run that day, the channel is gone until the next run or a restart. Only bad content is deleted: a file that could not be read for a moment, or that has an unknown layout, stays, and a failed read is tried again after five minutes. Before this, the first page after an update from `dev` deleted the file, and when the job had already run and called it current, the channel was gone until the next day or a restart. v0.41.0 has no such file, only `ease-table.db`.
- Going back costs a download. v0.41.0 does not know the file and finds no `ease-table.db`, so its job fetches its own table after the start. A `dev` build from before the factors deletes the file at the first page. If its job ran before that page, the table comes back at the next daily run or restart. The compact download is version 2 when it has factors and 1 when it has none. A build that knows only version 1 takes the SQLite archive instead and ignores the factor table, so `formatVersion` and the release tag stay.

## Publishing

The steps of `v21-reader-table-momentum.md` ("Building it"), with the same `$out`, `$cfg` and `$model`. The table now carries factors, and the ranker's pages are made without them, because only builds and shelves without factors use the bundle.

```powershell
New-Item -ItemType Directory -Force "$out\publish", "$out\COMPLETED", "$out\CURRENT"
$work = "$PWD\.artifacts\coread-graph.db"; $ease = "$out\publish\ease-table.db"

# 1. The table with factors
python distribution/build-ease-table.py --work $work --dump .simulated/mangabaka.db `
  --statuses COMPLETED,CURRENT=0.5 --momentum 0.1 --factors 128 --out $ease

# 2. Pages for each engine, without a page-share penalty
$env:MAKI_CONFIG_DIR = $cfg; $env:MAKI_SHARED_DUMP_DIR = "$PWD\.simulated"
foreach ($st in 'COMPLETED', 'CURRENT') {
  $env:MAKI_ARTIFACTS_DIR = "$out\$st"
  dotnet run -c Release distribution/eval-reco-labels.cs -- library --work $work --ease $ease `
    --split all --shelf-status $st --requests 3000 --limit 40 --app-parity --next --build-pages --dump-picks "$out\$st\eval" `
    'feel:commonweight=0' 'text:feelvectors=false,commonweight=0' "ranker:ranker=$model,rankerlanes=false,commonweight=0,factorshare=0"
}

# 3. One page-share table for each engine
python distribution/build-page-share.py --picks "$out\COMPLETED\eval\picks-feel-library.tsv" --picks "$out\CURRENT\eval\picks-feel-library.tsv" `
  --combine max --out "$out\publish\page-share-feel.db"
python distribution/build-page-share.py --picks "$out\COMPLETED\eval\picks-text-library.tsv" --picks "$out\CURRENT\eval\picks-text-library.tsv" `
  --combine max --out "$out\publish\page-share.db"
python distribution/build-page-share.py --picks "$out\COMPLETED\eval\picks-ranker-library.tsv" --picks "$out\CURRENT\eval\picks-ranker-library.tsv" `
  --combine max --allow-reserved-ranker --out "$out\page-share-ranker.db"

# 4. The ranker bundle, for builds and shelves without factors
dotnet run -c Release distribution/pack-ranker.cs -- build --model $model --page-share "$out\page-share-ranker.db" `
  --out "$out\publish\ranker.db" --requires-mixed-ease true

# 5. Pack and check. Add -Publish to upload.
./distribution/publish-graph.ps1 -Graph ease -SkipExport -ArtifactsDir "$out\publish"
./distribution/publish-graph.ps1 -Graph pagesharefeel -ArtifactsDir "$out\publish"
./distribution/publish-graph.ps1 -Graph pageshare -ArtifactsDir "$out\publish"
./distribution/publish-graph.ps1 -Graph ranker -ArtifactsDir "$out\publish"
```

Check that the `ease` run prints `factors    : 40000 titles` and `momentum   : 0.1`. `factors    : none` means the table was built without them, and every install would keep the ranker. Publish all four together. Run the script from code that has the factor model: the packer from before it writes a compact download without factors, and an app that takes that file has none.

The build takes about 135 seconds and 2.1 GB in the main process on 14 threads; the file grows from 39.8 to 51.5 MB. The weights are byte for byte those of the build without `--factors`, two builds give the same vectors, and the thread count does not change them. A benchmark build adds `--fold-out 0/4 --exclude-reserve default`, which holds the factors to the same readers.

## Not checked

- 2022, 2023 and 2025, and yearly `small`, `reads` and `nodates`, were not run with the final code.
- Rows made from two or more chosen series (Recent activity, Side interests, custom rails) read the mix too. They are graded in `v24-blend-weights.md`.
- `passed` rises on shelves of 3 reads. The rows are the `small` ones cut to their newest 3 reads.
- The page-share tables were rebuilt for the benchmark's fold only (`twins/m2e16.tsv`), not from every reader. The publishing steps were not run.
- Nothing was timed on a NAS.

# v25: a factor model beside the reader table (2026-12-23)

Scripts and outputs are in `.artifacts/reco-nine/lane-model/` (local). Per-reader rows and pages stay local. Everything here is on tuning readers; no confirm look was taken by this lane.

## The model

`build-ease-table.py --factors 128` trains implicit least squares (iALS, Rendle et al. 2021) on the same readers as the table and writes one vector a title into the table's file. The app folds a shelf in at request time and mixes the score with the table's: 0.35 table, 0.65 factors, each divided by the mean of its 40 best titles.

| setting | value | |
|---|---|---|
| titles | 40,000 | the weights cover 20,000 |
| dimensions | 128 | float16, 256 bytes a title |
| rows | COMPLETED and CURRENT, weight 1 each | readers from 300 entries, as the table |
| unobserved weight, ridge | 0.1, 0.003 | |
| epochs, seed | 8, 0 | |
| gain | (readers / median)^-0.3 x ((reading + 1) / (finished + 1))^0.03 | |
| title without a table score | 0.75 of its factor score stands in | app rule, `factorstandin` |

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

## Result in the engine

Blend without the ranker (`easeweight=16,factorshare=0.65`), against the shipped ranker with the momentum table and its page-share table. Yearly is 2024 and 2026. `fit` gives the mixed order the values the table alone would have had at each rank (`factorfit`). First ten, `passed` and overlap in points.

| shelf | arm | startN@40 | no shared franchise or creator | out a year or more | first ten | `passed` | overlap |
|---|---|---|---|---|---|---|---|
| `full`, live | plain | 0.0555, +0.0097 [+0.0039, +0.0160] | +0.0087 | +0.0084 | +2.6 | -2.0 | +0.06 [-0.03, +0.14] |
| | fit | +0.0133 [+0.0073, +0.0197] | +0.0126 | +0.0100 | +2.6 | -2.4 | +0.08 [-0.01, +0.16] |
| `full`, yearly | plain | 0.0878, +0.0154 [+0.0117, +0.0194] | +0.0175 | +0.0123 | +2.4 | -1.7 | +0.04 [-0.00, +0.10] |
| | fit | +0.0153 [+0.0115, +0.0194] | +0.0184 | +0.0103 | +2.2 | -1.9 | +0.03 [-0.02, +0.09] |
| `small`, live | plain | 0.0428, +0.0132 [+0.0071, +0.0201] | +0.0128 | +0.0116 | +3.5 | -0.4 | +0.28 [+0.19, +0.37] |
| | fit | +0.0133 [+0.0071, +0.0204] | +0.0138 | +0.0100 | +2.9 | -0.5 | +0.30 [+0.22, +0.40] |
| `small`, yearly | plain | 0.0782, +0.0165 [+0.0129, +0.0202] | +0.0175 | +0.0116 | +5.6 | +0.4 | +0.28 [+0.22, +0.36] |
| | fit | +0.0171 [+0.0132, +0.0208] | +0.0179 | +0.0104 | +4.9 | +0.3 | +0.29 [+0.22, +0.37] |
| `nodates`, live | fit | 0.0308, +0.0108 [+0.0059, +0.0166] | +0.0126 | +0.0088 | -0.3 | -3.8 | -0.05 [-0.11, +0.03] |

On `small`, leaving the ranker out already raises overlap by 0.20 points live and 0.17 yearly, at a gain of +0.0008 and +0.0032 that is inside its interval. The factors add the rest of both.

A momentum of 0.05 against 0.03, same runs: +0.0025 [+0.0005, +0.0048] on `full` live for 0.09 points of overlap in the plain mix. With `fit` it reaches +0.0141 against +0.0133 on `full` and +0.0148 against +0.0133 on `small`, with overlap 0.18 against 0.08 and 0.37 against 0.30. The file keeps 0.03.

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

47% of live starts are outside the table's 20,000 titles. Wider factors alone change nothing, because such a title competes with half a score. With the factor score standing in for the missing one, those titles take slots from titles inside, and the trade pays. It is also what makes pages differ more between readers.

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

## Building it

    python distribution/build-ease-table.py --work <lists> --dump <mangabaka.db> --statuses COMPLETED,CURRENT=0.5 --momentum 0.1 --factors 128 --out <ease-table.db>

About 135 seconds and 2.1 GB in the main process on 14 threads; the file grows from 37.9 to 49.1 MB. The weights are byte for byte those of the build without `--factors`, two builds give the same vectors, and the thread count does not change them. A benchmark build adds `--fold-out 0/4 --exclude-reserve default`, which holds the factors to the same readers.

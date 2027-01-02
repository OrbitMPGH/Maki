# v19: which scorer for a library of 1 to 10 titles (2026-12-23)

The rule as written, the scripts and the grades are in `research/recommender/2026-12-23-tiny-libraries/` (local). Per-reader rows and pages stay local. No training, no reserve readers, no page judge, no confirm look.

## Result

**Measured on `dev` before the factor model.** "Shipped" in this file is the tree ranker on the reader table without factors. Since `v25-factor-model.md` a library with two or more titles the table knows is ranked by the blend with factors. Against that ranker, on other rows and a newer reader table, it gained +0.0092 [+0.0039, +0.0147] startN@40 on shelves cut to 3 reads (live cutoff). Shelves of 10 reads were only scored in v25's stand-in, where the factors gained too. The arms below were not run again on the new engine. What still holds there is the result for 1 title, where neither the ranker nor the factors run, and the ranker's lead over the old blends where the factors have no part.

Nothing changed because of this test. The page shipped at the time was the best of the five for small libraries too.

- **From 3 titles up the learned ranker beats every other scorer.** At 3 titles the Wave 2 blend is behind by 0.0035 [0.0017, 0.0053] on startN@40, at 10 by 0.0053 [0.0032, 0.0076].
- **With 1 title nothing beats the page either.** The ranker does not run there: it needs the EASE table, which needs two titles (`EaseTuning.MinSeeds`), so the app falls back to the Wave 2 blend. The "More like this" settings are neither better nor worse on startN@40 (+0.0001 [-0.0008, +0.0009]) and pass over more famous titles. The older default blend is slightly worse (-0.0007 [-0.0012, -0.0003]).
- **The first few titles matter most.** With earlier reading left out, three titles give two thirds of the score of the full shelf (capped at 300 titles) and ten give 85%.

## Readers

The standard dated cohorts, tuning side (402 and 852 lists, 863 readers), with the same cutoffs and later starts. Each library is cut to the reader's latest 1, 3, 5 or 10 titles (same day: highest series id), for someone who installs Maki and adds what they are reading. The engine knows only those titles, so a page can show what the reader finished long ago. That counts as a miss in every arm.

## Rule

Written before any page was scored. The arm with the largest startN@40 gain over sizes 1, 3 and 5 gets one confirm look if the gain is at least +0.0020 with no cohort and no size down, starts without a shared franchise or creator and older releases are not down, famous titles passed over rise by at most 0.5 points and overlap by at most 0.05 points (upper bounds). It was amended before the grading script ran, though the scoring logs already printed other metrics: at size 1 the shipped page is the blend, because the harness refused the ranker there. An arm that passed would also have applied at 10 titles if it was up there.

## Numbers

Difference against the shipped page, mean of sizes 1, 3 and 5 and of both cohorts. `passed` and overlap in points. Every arm fails.

| check | shipped | Wave 2 blend | older default blend | "More like this" settings | most popular |
|---|---|---|---|---|---|
| startN@40 | 0.0400 | -0.0024 [-0.0036, -0.0013] | -0.0036 [-0.0049, -0.0024] | -0.0057 [-0.0074, -0.0041] | -0.0302 [-0.0343, -0.0262] |
| at 1 title | 0.0268 | same page | -0.0007 [-0.0012, -0.0003] | +0.0001 [-0.0008, +0.0009] | -0.0171 [-0.0209, -0.0136] |
| at 3 titles | 0.0437 | -0.0035 [-0.0053, -0.0017] | -0.0046 [-0.0066, -0.0027] | -0.0072 [-0.0097, -0.0045] | -0.0340 [-0.0387, -0.0294] |
| at 5 titles | 0.0493 | -0.0038 [-0.0057, -0.0019] | -0.0055 [-0.0076, -0.0034] | -0.0100 [-0.0128, -0.0074] | -0.0396 [-0.0445, -0.0348] |
| at 10 titles | 0.0553 | -0.0053 [-0.0076, -0.0032] | -0.0074 [-0.0099, -0.0051] | -0.0122 [-0.0155, -0.0091] | -0.0454 [-0.0510, -0.0401] |
| no shared franchise or creator | 0.0309 | -0.0019 [-0.0030, -0.0009] | -0.0029 [-0.0041, -0.0018] | -0.0043 [-0.0059, -0.0027] | -0.0203 [-0.0240, -0.0168] |
| older releases | 0.0389 | -0.0012 [-0.0024, +0.0002] | -0.0022 [-0.0035, -0.0009] | -0.0041 [-0.0057, -0.0024] | -0.0275 [-0.0318, -0.0233] |
| `passed` | 9.34 | +0.34 [+0.15, +0.53] | +0.73 [+0.51, +0.94] | +2.37 [+2.04, +2.71] | +44.56 [+42.30, +46.81] |
| overlap | 0.55 | +0.04 [+0.03, +0.06] | +0.08 [+0.06, +0.10] | +0.30 [+0.25, +0.36] | +97.92 [+97.42, +98.05] |

"No shared franchise or creator" is judged against everything the reader had listed, not only the few titles kept. The first grade used the few titles; it was corrected in review and no verdict moved.

**Released titles only.** 15 to 22% of these starts were not out at the cutoff, which a real page could not have recommended. Added in review: scored again with only released titles as picks and as starts (841 readers), the order is the same and every arm still fails.

| startN@40, released only | shipped | Wave 2 blend | older default blend | "More like this" settings |
|---|---|---|---|---|
| 1, 3 and 5 titles | 0.0406 | -0.0015 [-0.0026, -0.0005] | -0.0025 [-0.0037, -0.0013] | -0.0046 [-0.0063, -0.0029] |
| at 1 title | 0.0272 | same page | -0.0007 [-0.0012, -0.0002] | +0.0004 [-0.0005, +0.0013] |
| at 3 titles | 0.0449 | -0.0024 [-0.0041, -0.0007] | -0.0032 [-0.0050, -0.0013] | -0.0062 [-0.0089, -0.0035] |
| at 5 titles | 0.0499 | -0.0022 [-0.0040, -0.0003] | -0.0036 [-0.0056, -0.0015] | -0.0081 [-0.0109, -0.0054] |
| at 10 titles | 0.0559 | -0.0037 [-0.0058, -0.0015] | -0.0055 [-0.0080, -0.0031] | -0.0102 [-0.0135, -0.0069] |

The shipped page by library size. "Earlier reading left out" removes everything the reader had listed before the cutoff or without a date, as a linked tracker list would, but still seeds from the few titles only.

| titles | startN@40, library only | startN@40, earlier reading left out | a start in the first ten, left out |
|---|---|---|---|
| most popular, the 1 title left out | 0.0097 | not scored | not scored |
| 1 | 0.0268 | 0.0325 | 22% |
| 3 | 0.0437 | 0.0560 | 34% |
| 5 | 0.0493 | 0.0638 | 38% |
| 10 | 0.0553 | 0.0723 | 41% |
| full shelf | not scored | 0.0851 | 49% |

- 17% of the page on 1, 3 and 5 titles is on the reader's earlier list. For 12.5% that is a dated finished or current title; the rest are drops and entries without a date, some of which may be from after the cutoff. A linked tracker list takes those off (`v14-tracker-lists.md`).
- The step from 1 title to 3 is the largest one. It says what asking a new reader for three titles could be worth, but these are titles they were reading, not favourites picked from a list.

## Limits

- A reader's status is today's, so a title they were reading at the cutoff and dropped later is missing from the small library.
- Many lists log several titles on one day. In `reader80` the cut to 1 title falls inside such a day for 43% of readers, and to 3 for 34%, so "latest" is partly arbitrary there. Every arm gets the same titles, so the comparison is fair; the size table depends on it.
- The readers have long lists. Someone who has read three titles in their life may differ.
- The titles carry read dates. A library just added has none and gets equal weights, which was not scored.
- Two titles were not scored. The ranker runs from two on.

## Commands

In the research folder: `subset.py` cuts the cohorts, `run.sh` holds the full harness calls with every arm's settings and page-share table, and `one.sh` runs 1 title, where it copies the blend's pages to the shipped page's name. `fullseeds.py` puts the whole earlier list back for the franchise check, `released.py` cuts to released titles, `grade.py` and `curve.py` make the tables. `grade.py` does not check the two extra conditions of a confirm look (no such run was made).

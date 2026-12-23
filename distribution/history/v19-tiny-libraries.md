# v19: which scorer for a library of 1 to 10 titles (2026-12-23)

The rule as written, the scripts and the grades are in `research/recommender/2026-12-23-tiny-libraries/` (local). Per-reader rows and pages stay local. No training, no reserve readers, no page judge, no confirm look.

## Result

Nothing changes. The shipped page is the best one Maki has for small libraries too.

- **From 3 titles up the learned ranker beats every other scorer**, although it was trained on shelves of 10 or more. At 3 titles the Wave 2 blend is behind by 0.0035 [0.0017, 0.0053] on startN@40, at 10 by 0.0053 [0.0032, 0.0076].
- **With 1 title the scorers tie.** The ranker does not run there: it needs the EASE table, which needs two titles (`EaseTuning.MinSeeds`), so the app falls back to the Wave 2 blend. The "More like this" settings score the same (+0.0001 [-0.0008, +0.0009]) and show more famous titles.
- **The first few titles matter most.** Three titles give two thirds of the score of the full shelf, ten give 85%.

## Readers

The standard dated cohorts, tuning side (402 and 852 lists, 863 readers), with the same cutoffs and later starts. Each library is cut to the reader's latest 1, 3, 5 or 10 titles, for someone who installs Maki and adds what they are reading. The engine knows only those titles, so a page can show what the reader finished long ago. That counts as a miss in every arm.

## Rule

Written before any page was scored. The arm with the largest startN@40 gain over sizes 1, 3 and 5 gets one confirm look if the gain is at least +0.0020 with no cohort and no size down, starts without a shared franchise or creator and older releases are not down, famous titles passed over rise by at most 0.5 points and overlap by at most 0.05 points (upper bounds). It was amended before grading: at size 1 the shipped page is the blend, because the harness refused the ranker there.

## Numbers

Difference against the shipped page, mean of sizes 1, 3 and 5 and of both cohorts. `passed` and overlap in points. Every arm fails.

| check | shipped | Wave 2 blend | older default blend | "More like this" settings | most popular |
|---|---|---|---|---|---|
| startN@40 | 0.0400 | -0.0024 [-0.0036, -0.0013] | -0.0036 [-0.0049, -0.0024] | -0.0057 [-0.0074, -0.0041] | -0.0302 [-0.0343, -0.0262] |
| at 1 title | 0.0268 | same page | -0.0007 [-0.0012, -0.0003] | +0.0001 [-0.0008, +0.0009] | -0.0171 [-0.0209, -0.0136] |
| at 3 titles | 0.0437 | -0.0035 [-0.0053, -0.0017] | -0.0046 [-0.0066, -0.0027] | -0.0072 [-0.0097, -0.0045] | -0.0340 [-0.0387, -0.0294] |
| at 5 titles | 0.0493 | -0.0038 [-0.0057, -0.0019] | -0.0055 [-0.0076, -0.0034] | -0.0100 [-0.0128, -0.0074] | -0.0396 [-0.0445, -0.0348] |
| at 10 titles | 0.0553 | -0.0053 [-0.0076, -0.0032] | -0.0074 [-0.0099, -0.0051] | -0.0122 [-0.0155, -0.0091] | -0.0454 [-0.0510, -0.0401] |
| no shared franchise or creator | 0.0339 | -0.0027 [-0.0038, -0.0016] | -0.0037 [-0.0049, -0.0026] | -0.0052 [-0.0069, -0.0036] | -0.0241 [-0.0279, -0.0206] |
| `passed` | 9.34 | +0.34 [+0.15, +0.53] | +0.73 [+0.51, +0.94] | +2.37 [+2.04, +2.71] | +44.56 [+42.30, +46.81] |
| overlap | 0.55 | +0.04 [+0.03, +0.06] | +0.08 [+0.06, +0.10] | +0.30 [+0.25, +0.36] | +97.92 [+97.42, +98.05] |

The shipped page by library size. "Earlier reading left out" removes everything the reader had listed before the cutoff, as a linked tracker list would, but still seeds from the few titles only.

| titles | startN@40, library only | startN@40, earlier reading left out | a start in the first ten, left out |
|---|---|---|---|
| none (most popular) | 0.0097 | not scored | not scored |
| 1 | 0.0268 | 0.0325 | 22% |
| 3 | 0.0437 | 0.0560 | 34% |
| 5 | 0.0493 | 0.0638 | 38% |
| 10 | 0.0553 | 0.0723 | 41% |
| full shelf | not scored | 0.0851 | 49% |

- 17% of the page on 1, 3 and 5 titles is something the reader had already listed. A linked tracker list takes those off (`v14-tracker-lists.md`).
- The step from 1 title to 3 is the largest one. It says what asking a new reader for three titles could be worth, but these are titles they were reading, not favourites picked from a list.

## Limits

- The readers have long lists. Someone who has read three titles in their life may differ.
- The titles carry read dates. A library just added has none and gets equal weights, which was not scored.
- Two titles were not scored. The ranker runs from two on.

## Commands

`subset.py` in the research folder cuts the cohorts. The harness calls are those of `v13-recency-seeds.md` with the shorthands `personalshelf`, `legacyblend`, `rail` and `popular`.

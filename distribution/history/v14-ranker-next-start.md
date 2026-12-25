# v14: a ranker trained on what readers start next (2026-12-22)

Working files: `.artifacts/reco-ranker-next/` (`PROTOCOL.md` holds the rules with their amendments in order, `FROZEN.md` the withdrawn candidate). Per-reader rows and pages stay local. No reserve readers, no page judge, no confirm look.

## Result

Nothing ships. The shipped ranker (`p50_gbdt_d3_wvar`) stays, next to the recency weights of `v13`.

A ranker trained on dated starts clearly beats it on the next title and clearly loses on hidden titles from the whole shelf:

| `head` against the shipped ranker, C# harness, tuning readers | |
|---|---|
| startN@40, dated shelves, cross-fitted | +0.0084 [+0.0057, +0.0113] |
| the same, only titles released by the cutoff | +0.0054 [+0.0024, +0.0084] |
| readN@40, equal-weight shelves, trained-on readers left out | -0.0307 [-0.0338, -0.0278], limit -0.0010 |

The candidate was frozen, passed every dated gate and failed the readN guard on dev, so it was withdrawn before a confirm look. Mixing in random-holdout rows moves a model along a line between the two tests. No point on it gains +0.003 on starts and holds readN.

## Readers and folds

- Every dated reader is in fold 0. EASE, co-read, taste and feel are the fold-0 files, trained on folds 1 to 3 without the reserve, so they saw no reader trained or graded on here.
- Training rows are dated readers on the `dev` side of `dated_split` only. `train-ranker.py` refuses anyone else.
- They are cut into five parts by reader (`part_of`, the same part in both cohorts). Part k is graded by a model trained on the other four.

| part | graded readers | rows (global + reader80) | starts |
|---|---|---|---|
| 0 | 166 | 80 + 164 | 9,987 |
| 1 | 180 | 92 + 176 | 14,451 |
| 2 | 170 | 76 + 167 | 8,938 |
| 3 | 165 | 71 + 165 | 10,386 |
| 4 | 182 | 83 + 180 | 10,063 |
| all | 863 | 402 + 852 | 53,825 |

- Training also uses rows with one or two starts. The model fitted on every part has 1,317 requests from 901 readers.
- Random-holdout rows come from folds 1 to 3, scored with channels that also leave out the reader's own fold: 500 readers per fold and shelf kind, 3,000 requests from 2,927 readers.
- Page-share twins come from 2,300 undated fold-0 readers (1,316 COMPLETED and 1,291 CURRENT pages), each arm from its own pages. None is a dated reader.
- 110 to 158 of every 1,000 `library --next` readers are tuning readers. `eval-decision.py --drop-readers` leaves them out.

## Arms

Offline replay, cross-fitted, each arm with its own page-share table, against the shipped model through the same path. The replay has no fame cap and no side-taste lanes. It put `head` at +0.0094 where C# says +0.0084. The readN column is a replay on the 2,300 undated readers (COMPLETED / CURRENT); for `head` C# says -0.039 / -0.022.

| arm | startN@40 | released by the cutoff | overlap, pp | readN, offline |
|---|---|---|---|---|
| `fresh`: shipped recipe on dated starts | +0.0093 [+0.0062, +0.0125] | +0.0066 [+0.0034, +0.0099] | +0.021 [-0.016, +0.056] fails | -0.046 / -0.022 |
| `head`: `fresh`, then 40 small trees on the top 40 | +0.0094 [+0.0064, +0.0124] | +0.0069 [+0.0037, +0.0100] | +0.007 [-0.031, +0.044] | -0.044 / -0.023 |
| `fresh+y`: signed year difference | +0.0164 [+0.0126, +0.0201] | +0.0112 [+0.0076, +0.0148] | +0.099 [+0.050, +0.143] fails | not run |
| `head+y` | +0.0174 [+0.0138, +0.0210] | +0.0127 [+0.0093, +0.0161] | +0.100 [+0.054, +0.143] fails | not run |
| `fresh+y,mix=0.3` | +0.0092 [+0.0074, +0.0110] | +0.0071 [+0.0054, +0.0088] | +0.028 [+0.005, +0.051] fails | not run |
| `fresh+mix=0.3`: holdout rows at weight 0.3 | +0.0062 [+0.0046, +0.0076] | +0.0052 [+0.0037, +0.0066] | +0.005 [-0.015, +0.026] | -0.009 / -0.002 fails |
| `head+mix=1` | +0.0040 [+0.0026, +0.0054] | +0.0031 [+0.0013, +0.0047] | -0.015 [-0.035, +0.004] | -0.006 / -0.005 fails |
| `fresh+mix=1` | +0.0024 [+0.0015, +0.0035] | +0.0022 [+0.0011, +0.0031] | -0.009 [-0.022, +0.005] | -0.002 / +0.000 |
| `fresh+y,mix=1` | +0.0022 [+0.0012, +0.0033] | +0.0023 [+0.0013, +0.0033] | -0.008 [-0.021, +0.004] | -0.002 / +0.001 |
| `fresh+mix=3` | +0.0008 [+0.0001, +0.0015] | +0.0008 [+0.0001, +0.0017] | -0.001 [-0.011, +0.009] | +0.000 / +0.001 |
| `fresh+hold`: holdout rows only | +0.0001 [-0.0005, +0.0006] | +0.0002 [-0.0004, +0.0008] | -0.001 [-0.010, +0.008] | -0.000 / +0.000 |

- `fresh+hold` lands on the shipped ranker, so the trainer reproduces it and all of the gain comes from the dated rows.
- Picking the arm on four parts and grading it on the fifth gives +0.0081 [+0.0061, +0.0103], so the dated gain is not a choice effect. That was before readN was looked at, over the eight arms that existed then.
- The last four mixes (`mix=1`, `mix=3`) were added after `head` failed readN, with the rule written first: at least +0.003 on starts, +0.002 on released titles, overlap and `passed` held, mean offline readN at least -0.0010. None meets it.
- Smaller gains for dropped and low-rated starts changed nothing (released only +0.0078 against +0.0075 without). Ratings only shaped the gains.
- Equal-weight copies of the channels as extra inputs ("seed age"): +0.0096 against +0.0075, but `passed` rose 2.3 points and every request would need two scans.
- Ongoing status gained most (+0.0215 with the year, +0.0257 with release age too), and overlap rose 0.4 to 0.95 points against a limit of 0.05.
- These three bullets were graded against the C# baseline pages with the shipped page-share table, so they compare with each other and not with the table.

## Why the two tests disagree

It is the target, not the seed weights. Given equal-weight inputs, `fresh` still beats the shipped ranker on next starts by +0.0117 [+0.0084, +0.0150]. startN asks for the next title, readN for titles hidden at random from the whole shelf. The refit leans more on text similarity, less on taste and EASE, and no longer counts a distance in years against a title in its linear part. On those shelves `head` also raised `passed` by 1.9 points and page overlap by 0.116 points on COMPLETED, and `lost_next` by 0.55 points on CURRENT.

The guard describes real pages: a library with no dated reads keeps its plain weights, and unread, liked and anime seeds always do.

## The dated ruler counts titles that were not out yet

A dated request allows titles released up to the end of the graded window, and 15% (global) and 22% (reader80) of the starts are titles released after the reader's cutoff. The app never has those to recommend. A model can gain by learning what a not yet released title looks like: the first arm here gained +0.027 on them and +0.0025 on the rest. On the baseline's first page 3.5% of titles were unreleased, on `head`'s 6.3%.

So every arm was also graded with candidates and starts limited to titles released by the cutoff, and unreleased titles were dropped from training. `eval-dated-decision.py` now asks for that reading unless only the seed weights change: the candidate must meet the primary rule there too, and without it the verdict is DIAGNOSTIC. `eval-temporal.py released` derives the cohorts. They keep each reader's seeds and drop readers left with under three starts, and they leave out titles dated on the cutoff day itself, which for the global cutoff of 1 January is every title known only by its year. The numbers here kept both, so they differ a little. A seed-weight change cannot learn what an unreleased title looks like, and the older-releases guard covers it.

The file `write_model` writes also names the cohort files of its dated readers. `eval-dated-decision.py` calls a verdict DIAGNOSTIC when the readN report did not drop those files, and always on dev, where every trainable dated reader is. The models here predate that and name nothing.

Checked on the tuning readers with the linear control as baseline and the shipped ranker as candidate, both under the `v13` seed weights: startN@40 -0.0013 [-0.0028, +0.0003] on all titles, -0.0010 [-0.0027, +0.0007] on released ones. That is a dev reading, so it settles nothing between those two.

## `head` on dated shelves in full

C# harness, 863 readers, five part models each with its own twin. The 1,328 baseline pages are identical to the accepted `v13` pages.

| | all titles | released by the cutoff |
|---|---|---|
| startN@40 | +0.0084 [+0.0057, +0.0113] | +0.0054 [+0.0024, +0.0084] |
| startN@10 | +0.0083 [+0.0044, +0.0122] | +0.0053 [+0.0013, +0.0093] |
| a start in the first ten, points | +4.5 | +3.6 |
| older releases | +0.0019 [-0.0011, +0.0048] | same as startN@40 |
| niche shelves | +0.0154 [+0.0106, +0.0203] | +0.0100 [+0.0058, +0.0143] |
| middle shelves | +0.0054 [+0.0005, +0.0103] | +0.0019 [-0.0048, +0.0077] |
| mainstream shelves | +0.0044 [-0.0002, +0.0091] | +0.0044 [-0.0005, +0.0095] |
| `passed`, points | -0.08 | -0.05 |
| overlap, points | -0.004 [-0.039, +0.027] | +0.020 [-0.007, +0.046] |
| one seed over a fifth of the read weight (72 rows) | +0.0049 [-0.0064, +0.0159] | not run |

Offline, `fresh` on those 72 rows gives +0.0118 [-0.0022, +0.0255]. Neither says anything firm.

## What is left to try

- Two models: the dated one where most seed weight sits on dated reads, the shipped one elsewhere. The readN guard then sees only the shipped model, so it needs its own test on shelves near the switch. The app does not have a switch or a second bundle.
- Signed year is the strongest single input, and it costs page overlap. Schema v1 has only the absolute difference, so it needs a schema v2.

## Not checked

- Nothing here was graded on confirm readers.
- C#/Python scoring parity was checked on the shipped model only (median difference 3e-6, largest 0.12 on a few rows, not explained; likely context values rounded in the pool file). The withdrawn model never needed it.
- The page judge and a real library.

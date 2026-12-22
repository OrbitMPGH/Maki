# v15: new releases ranked by taste (2026-12-22)

Working files: `.artifacts/reco-new-releases/` (`PROTOCOL.md` holds the rule as written before scoring, with two dated notes). Per-reader rows and pages stay local. Tuning readers only: no confirm look, no reserve, no page judge, nothing trained.

## Result

No row was built. The best window (180 days) beats popularity only while the new titles keep their feel vectors, and those were trained on reading that includes the same titles. Without them it loses clearly. How much of the gain is real cannot be read from these files.

`rank_cold` is the shipped ranker with every crowd signal blanked for the candidates. nDCG@20, mean of the two cohorts, 180 days, 263 `global` and 513 `reader80` readers with 4,801 starts:

| `rank_cold` (0.1817) against | gain |
|---|---|
| popularity matched on age | +0.0265 [+0.0063, +0.0477] |
| the same, titles sharing a franchise or creator with the shelf taken out of both orders and the starts (252 + 488 readers) | +0.0352 [+0.0120, +0.0573] |
| the same, feel vectors removed for new titles too (`global`) | -0.0767 [-0.1020, -0.0506] |

## Question and setup

With candidates limited to titles released in the last N days before a reader's cutoff, does the engine find what the reader started next better than an order that is the same for everyone?

- Readers: the dated cohorts of `v12`, `dated_split` == dev, without readers who logged half their dated reads on one day. Seed weights `dateshelf=180`. A reader needs one start inside the window.
- Candidates: indexed titles with an exact release date d, cutoff - N <= d < cutoff, rated up to Erotica (the app's default ceiling), not on the reader's list. Year-only dates (stored as 1 January with `published_start_date_is_estimated`) are left out: they do not prove a title is out.
- Metric: nDCG@20 with every start worth the same. The usual novelty weight would favour the engine over popularity.
- Intervals: 2,000 resamples of readers.

Arms: `rank_cold`, `lin_cold` (the linear blend, blanked the same way) and `rank_full` (nothing blanked, reported only). Blanked: votes, co-read, EASE, taste vectors, rating, popularity rank, page share and the fame cap. What stays: feel or text similarity, tags, genres, creators, type and year. Seeds keep everything.

## The rule, written before scoring

On dev, per window: (1) cold minus age-matched popularity above 0 with its interval, and neither cohort down; (2) the same against newest first and against popularity known at the cutoff; (3) the same against the engine's page for another reader; (4) mean page overlap (Jaccard@20) at most 0.25; (5) check 1 again with feel vectors removed for the new titles, `global` cohort. Arm: the higher mean over the windows. Window: most starts found in the first 20 per reader of any kind, the shorter window when the difference is not clear. Nothing passes: stop.

Checks 1, 3 and 4 are the minimum the task asked for. Check 5 was added because feel is trained on co-read and vote pairs.

## Numbers

| | 90 days | 180 days | 365 days |
|---|---|---|---|
| graded readers (`global` + `reader80`) | 206 + 394 | 263 + 513 | 297 + 639 |
| starts | 2,503 | 4,801 | 8,505 |
| candidates left per reader, median (`global` / `reader80`) | 1,065 / 1,038 | 2,134 / 2,082 | 4,229 / 4,209 |
| `rank_cold` | 0.2284 | 0.1817 | 0.1348 |
| `lin_cold` | 0.2092 | 0.1536 | 0.1170 |
| `rank_full` | 0.3673 | 0.2942 | 0.2175 |
| popularity, December 2026 | 0.1975 | 0.1565 | 0.1250 |
| popularity matched on age | 0.1983 | 0.1552 | 0.1211 |
| popularity known at the cutoff | 0.1283 | 0.1231 | 0.1032 |
| newest first | 0.0354 | 0.0193 | 0.0134 |

"Matched on age" is a title's rank among titles released within 45 days of it. "Known at the cutoff" counts starts by the other 4,655 dated readers before the cutoff.

| `rank_cold` against | 90 days | 180 days | 365 days |
|---|---|---|---|
| 1. popularity matched on age | +0.0301 [-0.0010, +0.0610] fails | +0.0265 [+0.0063, +0.0477] | +0.0137 [-0.0037, +0.0296] fails |
| 2. known at the cutoff | +0.1001 [+0.0760, +0.1239] | +0.0586 [+0.0395, +0.0780] | +0.0316 [+0.0164, +0.0463] |
| 2. newest first | +0.1930 [+0.1710, +0.2154] | +0.1624 [+0.1444, +0.1798] | +0.1214 [+0.1080, +0.1347] |
| 3. another reader's page | +0.1588 [+0.1318, +0.1882] | +0.1377 [+0.1153, +0.1608] | +0.1025 [+0.0839, +0.1221] |
| 4. page overlap | 0.046 | 0.033 | 0.024 |
| 5. matched on age, no feel for new titles | -0.0887 [-0.1301, -0.0481] fails | -0.0767 [-0.1020, -0.0506] fails | -0.0601 [-0.0827, -0.0388] fails |
| starts in the first 20, per reader of any kind | 0.584 | 0.747 | 0.787 |

- 180 days passes 1 to 4 and fails 5. No window passes, so there is no candidate and no confirm look.
- `lin_cold` does not beat age-matched popularity in any window.
- Pages are personal: two readers share about 1.3 of 20 titles at 180 days, and another reader's page finds a fifth as much. The widest title is on 25% of pages.

## Which way each comparison leans

- **Popularity, plain and age-matched:** for popularity. The ranks are from December 2026 and partly count the very starts being graded. For `reader80` readers with a cutoff after 2025-12-16 the dump's own rank history gives a rank from before the cutoff. Against that `rank_cold` gains +0.0790 [+0.0397, +0.1175] at 180 days (67 readers). That order leans the other way, since the snapshot can be six months old and then misses the newest titles.
- **Known at the cutoff:** no hindsight, but thin. It counts a few thousand readers, so most new titles have no count.
- **`rank_full`:** for the engine, strongly. Its crowd files hold reading after the cutoff. The distance to `rank_cold` (0.11) is mostly that.
- **`rank_cold`:** for the engine, through feel. See below.
- **All arms:** the candidate list, tags and descriptions are December 2026 versions. A title enters the index only once it has a rating, and many of these had none at the time.

## How much of the cold result is feel's hindsight

Run after the verdict to explain it. None of it can change it.

- The feel build used here learned from 397,519 co-read and vote pairs, and 2,076 of the 4,230 titles released in 2024 have a pair.
- **Titles without any pair** (their feel comes from content alone): `rank_cold` beats age-matched popularity by +0.0522 [+0.0078, +0.0988] at 180 days (72 + 106 readers, 493 starts), +0.0336 [+0.0066, +0.0638] at 365 days and +0.0249 [-0.0351, +0.0832] at 90. Feel beats text there too (`lin_cold` 0.1341, text 0.1088). So part of feel's value is real. This group is chosen by hindsight, titles that never got a crowd, which takes popularity's best titles away.
- **Text only, all seeds kept, no feel anywhere** (linear blend): 0.1186 at 180 days, -0.0366 [-0.0563, -0.0173] against age-matched popularity and -0.0045 [-0.0229, +0.0149] against popularity known at the cutoff. This is the reading with no crowd data in it. It undersells the app, which does have feel vectors for new titles.
- **The strict arm in check 5** also loses its 2024 seeds. Without those seeds and with feel kept, `rank_cold` falls from 0.1716 to 0.1617 in `global`, so that explains about a tenth of the drop.

The truth is between the text reading and `rank_cold`. These files cannot say where.

**The loss is not only a popularity-hindsight loss.** At 180 days text alone only ties the popularity order that knows nothing about the future.

## Sequels and known creators

At 180 days 643 of the 4,801 starts (13%) share a franchise or creator with the shelf, and such titles fill 6.4 of the 20 places on a `rank_cold` page. The gain does not depend on them. With those titles taken out of both orders it is +0.0319 [-0.0019, +0.0656] at 90 days, +0.0352 [+0.0120, +0.0573] at 180 and +0.0113 [-0.0060, +0.0283] at 365. Pages were 40 deep, so 40 of the 740 pages at 180 days (153 of 890 at 365) end up shorter than 20, which can only cost the engine. Taking those starts out of the targets but leaving the titles on the pages gives -0.0209, because every such pick then counts as a miss. That number means nothing.

A row would still need a cap on them: a third of the page would repeat what the followed creators section and recent activity show.

## What an install has for new titles

Installed artifacts and dump on 2026-12-17, titles with an exact release date:

| released, days ago | 0 to 90 | 90 to 180 | 180 to 365 | last year | 1 to 10 years |
|---|---|---|---|---|---|
| indexed titles | 258 | 793 | 1,859 | 2,910 | 51,556 |
| feel | 100% | 100% | 100% | 100% | 100% |
| tags | 100% | 100% | 99.9% | 100% | 100% |
| popularity rank | 100% | 100% | 100% | 100% | 100% |
| taste vector | 0% | 6.6% | 13.1% | 10.1% | 54.4% |
| co-read | 0% | 5.4% | 13.1% | 9.9% | 44.6% |
| votes | 0.8% | 22.8% | 33.4% | 27.6% | 44.1% |
| EASE | 0% | 0.5% | 1.1% | 0.9% | 16.6% |
| page share | 0% | 1.3% | 1.5% | 1.3% | 13.0% |

- Real supply is far below the test's. Up to Erotica, an install has 238 titles from the last 90 days, 887 from the last 180 and 2,391 from the last year, against 1,065, 2,134 and 4,229 at the 2025 cutoff. Safe only: 139, 574 and 1,626.
- 451 of the 1,113 titles in the dump from the last 90 days have no rating, so the index skips them.

## What would settle it

One feel build for fold 0 with every pair of a title released since 2024 left out of training, then the same rule on the same readers. That is the missing reading: feel as it is for a new title. A popularity term in the score is the other open arm. The app knows a rank for every new title, but its history in the dump covers one year only.

The index already carries release days, and `FilterPlan.MinStartDay` limits a scan by them, so a row would need an upper bound and a year-only check, not a new column.

## Checks

- With the new switch off, the 422 released-only `global` pages of the shipped ranker are byte-identical to the ones made before the change.
- `RankerModelTests.Cold_candidates_are_ranked_without_their_crowd_signals`.

## Commands

`coldcandidates=true` on a variant blanks the candidates (`RecommenderTuning.ColdCandidates`, evaluation only). A `candidates` list on a `--requests-jsonl` line limits that page to those ids.

```
python prep.py dev; bash run.sh 1 dev full global-180 -- "rank_cold:ranker=<model>,rankerlanes=false,commonpath=<twin>,dateshelf=180,coldcandidates=true"
python grade.py dev full strict
```

# v15: new releases ranked by taste (2026-12-22)

Working files: `.artifacts/reco-new-releases/` (`PROTOCOL.md` holds the rule as written before scoring, with two dated notes). Per-reader rows and pages stay local. Tuning readers only: no confirm look, no reserve, no page judge. The second round trained one feel build and its control, for evaluation only.

## Result

No row was built. The best window (180 days) beat popularity over all readers (+0.0265), with feel vectors trained on reading that includes the same new titles. With a feel build that never saw a pair with a title from 2024 or later, no gain over age-matched popularity can be shown. On the 263 + 220 readers whose window lies wholly in 2024 or later it goes from +0.0154 [-0.0078, +0.0377] to +0.0026 [-0.0198, +0.0248], on all 263 + 513 from +0.0265 to +0.0166 [-0.0037, +0.0362]. See "The clean feel build". No loss was found on older titles.

The review of PR #381 found that the side-taste lanes still read a new title's taste vector. With that fixed, the 180-day runs (old and clean feel, both arms) were scored again: 1 to 5 pages per run changed and no number here moved. The other windows and groups were not scored again.

The first round, with the old feel file:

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
- `lin_cold` does not pass check 1 in any window.
- Pages are personal: two readers share about 1.3 of 20 titles at 180 days, and another reader's page finds a fifth as much (`global` readers). The widest title is on 25% of pages.

## Which way each comparison leans

- **Popularity, plain and age-matched:** for popularity. The ranks are from December 2026 and partly count the very starts being graded. For `reader80` readers with a cutoff after 2025-12-16 the dump's own rank history gives a rank from before the cutoff. Against that `rank_cold` gains +0.0790 [+0.0397, +0.1175] at 180 days (67 readers). That order leans the other way, since the snapshot can be six months old and then misses the newest titles.
- **Known at the cutoff:** no hindsight, but thin. It counts a few thousand readers, so most new titles have no count.
- **`rank_full`:** for the engine, strongly. Its crowd files hold reading after the cutoff. The distance to `rank_cold` (0.11) is mostly that.
- **`rank_cold`:** for the engine, through feel. See below.
- **All arms:** the candidate list, tags and descriptions are December 2026 versions. A title enters the index only once it has a rating, and many of these had none at the time.

## How much of the cold result is feel's hindsight

Run after the verdict to explain it. None of it can change it.

- The feel build used here learned from 397,519 co-read and vote pairs, and 2,076 of the 4,230 titles released in 2024 have a pair.
- **Titles without any pair** (their feel comes from content alone): `rank_cold` beats age-matched popularity by +0.0522 [+0.0078, +0.0988] at 180 days (72 + 106 readers, 493 starts), +0.0336 [+0.0066, +0.0638] at 365 days and +0.0249 [-0.0351, +0.0832] at 90. Feel beats text there too (`lin_cold` 0.1341, text 0.1088). So feel is worth something there. The clean build later took half of that gain away, so "content alone" was too kind: the net had also learned from the pairs of similar new titles. This group is chosen by hindsight, titles that never got a crowd, which takes popularity's best titles away.
- **Text only, all seeds kept, no feel anywhere** (linear blend): 0.1186 at 180 days, -0.0366 [-0.0563, -0.0173] against age-matched popularity and -0.0045 [-0.0229, +0.0149] against popularity known at the cutoff. This is the reading with no crowd data in it. It undersells the app, which does have feel vectors for new titles.
- **The strict arm in check 5** also loses its 2024 seeds. Without those seeds and with feel kept, `rank_cold` falls from 0.1716 to 0.1617 in `global`, so that explains about a tenth of the drop.

The truth is between the text reading and `rank_cold`. The clean build below says where.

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

## The clean feel build

Rule and sanity checks were written in `PROTOCOL.md` before the build. Same dump, embeddings, content caches, pair files, seed and settings as the old file, with `--pairs-released-before 2024-01-01`.

**What was left out.** Every co-read and vote pair with a title that may have been released in 2024 or later at either end, before the cap of 25 pairs per title. A year or an estimated date counts as the last day of its year, the later of date and year decides, and a title with neither counts as new. That is 16,928 of 128,403 titles: 13,822 by exact date, 2,671 estimated, 1 by year only and 434 with no date.

| | pairs | with a new title at an end | new titles with a pair |
|---|---|---|---|
| old file, and a control rebuilt with all pairs | 397,519 | 40,573 | 5,324 |
| clean | 363,259 | 0 | 0 |

The new titles' places under the cap went to 7,300 other pairs. Both builds train on 350,000 pairs per epoch, so they get the same number of updates. All 128,403 titles have a vector. The control gives the old file's results to within 0.0003, so the differences below come from the left-out pairs. The other inputs carry no reads, votes, ratings or popularity. They do carry descriptions, tags and publishing status as of late 2026.

**Who decides.** In `reader80` each reader has their own cutoff, and 293 of the 513 readers have a 180-day window that starts before 2024. Their older candidates kept their pairs, so the clean file is not clean for them. The checks decide on the readers whose whole window lies in 2024 or later: 263 `global` and 220 `reader80`, 3,388 starts. All readers are shown beside them.

| `rank_cold`, 180 days, clean feel | deciding readers (0.1490) | all 263 + 513 (0.1718) |
|---|---|---|
| 1. popularity matched on age | +0.0026 [-0.0198, +0.0248] **fails** | +0.0166 [-0.0037, +0.0362] fails |
| 2. newest first | +0.1273 [+0.1099, +0.1451] | +0.1525 [+0.1354, +0.1694] |
| 2. known at the cutoff | +0.0326 [+0.0094, +0.0560] | +0.0488 [+0.0276, +0.0685] |
| 3. another reader's page (`global`) | +0.1226 [+0.1032, +0.1447] | the same |
| 4. page overlap (`global`) | 0.033 | the same |

Check 5 is what this build replaces. Neither cohort is down in check 1 (+0.0040 and +0.0011). At 90 and 365 days check 1 gives +0.0066 [-0.0286, +0.0411] and -0.0037 [-0.0228, +0.0173].

**Is the clean build simply worse?** No sign of it. On titles from before 2024, clean minus control:

| | clean - control |
|---|---|
| the same arm and measure, `reader80` windows that end by 2024 (234 readers) | +0.0021 [-0.0171, +0.0199] |
| feel alone on `mu-human`, 5,571 dev seeds, recall@40 | +0.0032 [+0.0002, +0.0060] on 0.1300 |
| the shipped page, all signals, nDCG@40 (426 readers) | +0.0001 [-0.0021, +0.0022] |

**Where the gain went** (deciding readers, against age-matched popularity):

| | old feel | clean feel | clean - old |
|---|---|---|---|
| all titles | +0.0154 [-0.0078, +0.0377] | +0.0026 [-0.0198, +0.0248] | -0.0128 [-0.0264, +0.0000] |
| only titles that had a pair (257 + 210 readers) | +0.0429 [+0.0158, +0.0673] | +0.0212 [-0.0032, +0.0454] | -0.0217 [-0.0351, -0.0083] |
| only titles that never had one (72 + 83) | +0.0542 [+0.0082, +0.1004] | +0.0283 [-0.0110, +0.0698] | -0.0258 [-0.0497, -0.0033] |
| without titles sharing a franchise or creator with the shelf (252 + 214) | +0.0352 [+0.0085, +0.0627] | +0.0125 [-0.0143, +0.0394] | -0.0227 [-0.0378, -0.0075] |

- Each group has its own candidate list, so the groups do not average to the first line. Popularity's strength on the full list is partly that it knows which new titles will find a crowd at all.
- For the titles that had a pair, the old column of `reader80` was run with the control file.
- The clean build is a floor. A live build would know the pairs of early 2024 titles made before the cutoff, and the net would have seen recent material. The old file is the ceiling. On the deciding readers even the ceiling is not clearly above popularity over all titles.
- The interval is about 0.022 wide on each side. A gain smaller than that can be neither shown nor ruled out.
- One comparison still favours the engine: popularity as the dump listed it at or before the cutoff, +0.0736 [+0.0376, +0.1106] (67 `reader80` readers with a cutoff after 2025-12-16). It is small and leans towards the engine, because that rank can be six months old. It is not part of the rule.

**What is left.** The engine and age-matched popularity find about as much with different pages, so a mix may beat both. It cannot be tuned fairly on these files, because the popularity rank is from after the starts. It needs ranks saved from now on and starts logged later.

The index already carries release days, and `FilterPlan.MinStartDay` limits a scan by them, so a row would need an upper bound and a year-only check, not a new column.

## Checks

- With the new switch off, the 422 released-only `global` pages of the shipped ranker are byte-identical to the ones made before the change.
- `RankerModelTests.Cold_candidates_are_ranked_without_their_crowd_signals`.
- `test-build-feel-vectors.py`: the new option gives the same vectors as deleting those pairs from the input files.

## Commands

`coldcandidates=true` on a variant blanks the candidates (`RecommenderTuning.ColdCandidates`, evaluation only). A `candidates` list on a `--requests-jsonl` line limits that page to those ids.

```
python prep.py dev; bash run.sh 1 dev full global-180 -- "rank_cold:ranker=<model>,rankerlanes=false,commonpath=<twin>,dateshelf=180,coldcandidates=true"
python grade.py dev full strict
bash clean-feel/build.sh clean --pairs-released-before 2024-01-01; python clean-feel/verify.py
bash clean-feel/score1.sh; python clean-feel/gradeclean.py; python clean-feel/sanity13.py; python clean-feel/sanity2.py; python clean-feel/groups.py
```

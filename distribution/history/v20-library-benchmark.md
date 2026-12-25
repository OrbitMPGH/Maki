# v20: a benchmark on whole libraries, with one cutoff no crowd file has seen (2026-12-23)

`distribution/eval-library-dated.py`. It adds to `eval-dated-decision.py` (`v12-dated-ruler.md`) and does not replace it. The plan and the scripts of the day are in `research/recommender/2026-12-23-nine-hours/` (local). Per-reader rows and pages stay local.

## Why another one

The two cohorts of `eval-temporal.py` have one row a reader and a shelf of dated reads only. A real library also holds titles nobody has opened yet and reads without a date. Two more things were hidden:

- **The crowd files know the answers.** The lists behind the co-read, EASE, taste and feel files were fetched from 2026-08-26 to 2026-09-21, the votes until 2026-09-24. At a cutoff in 2025 those files already hold much of what is being graded, from other readers of the same months. The dated lists were fetched on 2026-12-17, so the starts from 2026-09-25 to that day are the only ones no crowd file has seen. The catalogue itself (tags, status, release dates) is the dump of 2026-12-17 in every arm.
- **What counts as a title that was out.** Titles released after the cutoff are now neither candidates nor targets.

## Rows

One row per reader and cutoff, from the list as it stood that day:

- **Read:** started or finished before the cutoff, weighted by date as in the app. A title that is dropped now, but was last read in the year before the cutoff and changed after it, is taken to have been open that day. The list does not say when it was dropped, so some of these are wrong.
- **No date:** read at an unknown time, and the entry was last changed before the cutoff. Read titles whose time cannot be told at all are left out of the page. So are titles finished in the window without a start date: they are neither a hit nor a miss.
- **Unread:** on the list before the cutoff and not opened by then, with the day it was added.
- **Target:** started within a year after the cutoff, not on the shelf before, and out by then.

A reader needs 5 dated reads on 3 days, less than half of them on one day, and 3 starts (1 at the live cutoff). Readers behind the shipped page-share table are left out. The fixed tuning and confirm split of `user_partition.dated_split` applies.

| cutoffs | tuning readers | tuning rows | confirm rows |
|---|---|---|---|
| **yearly**, 1 January 2022 to 2026 | 728 | 2,088 | 4,504 of 1,582 readers |
| **live**, 2026-09-25 (`--min-starts 1`) | 314 | 314 | 655 |

Shapes of the same rows: `full`; `reads` (dated reads only); `small` (the 20 newest reads and at most 60 unread titles); `nodates` (every read date hidden, as after an import that brings none).

Grading averages a reader's rows first, then compares two arms by reader. Overlap has its own resampling, because a redraw also changes whose pages a page is compared with. Pages go through the checks of `eval-temporal.py` (same rows, index, dump and awareness list, no file built from graded readers) and must have run as the app does: its seed weights, and no fallback from the ranker to the blend. A look at the confirm readers is logged before its result is shown.

## Rule

- A change to a crowd file or a trained model must win on **live** as well as on the yearly cutoffs. A yearly win alone can be hindsight.
- `startn_old40` counts only titles that were surely out by the cutoff. A release date with only a year is stored as 1 January, so a title of the last year may not have been.
- Compare a rebuilt table with a table rebuilt the same way without the change, not only with the published file.
- `eval-dated-decision.py` and its `readN@40` report stay as they are.

## The shipped engine

Tuning readers, startN@40 (higher is better), the share of pages with a start in the first ten, famous titles never listed in the first 20 (`passed`) and the share of the first 20 another reader also gets (`overlap`).

| | startN@40 | first ten | `passed` | `overlap` |
|---|---|---|---|---|
| yearly, `full` | 0.0724 | 39.3% | 20.7% | 0.90% |
| yearly, `reads` | 0.0747 | 39.8% | 19.6% | 0.86% |
| yearly, `small` | 0.0677 | 38.0% | 20.6% | 0.84% |
| yearly, `nodates` | 0.0518 | 30.7% | 24.6% | 1.01% |
| live, `full` | 0.0402 | 15.0% | 11.2% | 0.81% |
| live, `reads` | 0.0403 | 15.0% | 10.0% | 0.82% |
| live, `small` | 0.0359 | 13.7% | 11.9% | 0.69% |
| live, `nodates` | 0.0203 | 10.2% | 17.2% | 0.72% |

- A small library loses a little, a library without read dates about a third of the score or more.
- The live numbers are lower because the window is 12 weeks instead of a year, and because nothing in the crowd files gives those starts away. The two sets are not comparable with each other, only arms within one set.
- **The EASE table's 20,000 titles hold 53% of the live starts**, or 67% for the average reader. At the yearly cutoffs it is 80% and 87%.
- **Pages show too few series that are still running.** On live, 55% of what readers start is still running, against 27% of the first 20 titles on the page. Titles out for less than a year: 21% against 7%. The split between manga and manhwa matches (33% manhwa started, 35% shown).

## All of 2026-12-23 together

v21, v23, v24 and v25 against the engine on `dev` before them (old reader table, tree ranker). Confirm readers, from the pages of their looks. Nothing was chosen from this table. First ten and overlap in points. `v29-factor-int8.md` came later and leaves the pages as they are.

| shelf | before | startN@40 | a start in the first ten | overlap |
|---|---|---|---|---|
| `full`, live | 0.0503 | +0.0183 [+0.0127, +0.0237] | +6.1 | 0.79 +0.29 [+0.22, +0.36] |
| `small`, live | 0.0436 | +0.0203 [+0.0150, +0.0254] | +7.3 | 0.67 +0.49 [+0.41, +0.60] |
| `nodates`, live | 0.0296 | +0.0212 [+0.0154, +0.0271] | +8.2 | 0.68 +0.12 [+0.07, +0.18] |
| `reads`, live | 0.0522 | +0.0174 [+0.0117, +0.0230] | +5.8 | 0.83 +0.30 [+0.23, +0.36] |
| `full`, yearly | 0.0710 | +0.0239 [+0.0217, +0.0263] | +8.5 | 0.90 +0.05 |
| `small`, yearly | 0.0673 | +0.0249 [+0.0227, +0.0271] | +9.7 | 0.85 +0.28 [+0.24, +0.32] |
| `nodates`, yearly | 0.0505 | +0.0253 [+0.0231, +0.0275] | +10.1 | 0.97 -0.02 |
| `reads`, yearly | 0.0739 | +0.0228 [+0.0206, +0.0249] | +7.7 | 0.86 +0.10 |

Every step was accepted on these same confirm readers, so the sums are not an independent estimate.

Two groups on `full` live show no gain: readers with more unread than read titles (-0.0025 [-0.0140, +0.0090], 93 readers) and with under 40 reads (-0.0042 [-0.0299, +0.0184], 36). At the yearly cutoffs both gain (+0.0244 [+0.0189, +0.0301], 703 rows, and +0.0167 [+0.0123, +0.0211], 658), so the live groups may only be small.

Every step stayed under its limit of 0.3 points more overlap. On `small` live they add up to +0.49, which no single record shows. A heavier page-share penalty does not take it back: on live, at weight 6, 8 and 12 instead of 4, overlap falls by 0.04 points at most and `nodates` loses 0.0008 at 12 (tuning readers).

**Finished series lose places to the others.** The same comparison counting only starts of one kind, tuning readers, status as in the catalogue today (so a series that ended after the cutoff counts as finished):

| shelf | starts of | rows | before | startN@40 |
|---|---|---|---|---|
| `full`, live | finished series | 213 | 0.0247 | -0.0049 [-0.0104, +0.0004] |
| | other series | 247 | 0.0409 | +0.0487 [+0.0363, +0.0617] |
| `small`, live | finished series | 213 | 0.0239 | -0.0050 [-0.0123, +0.0015] |
| | other series | 247 | 0.0347 | +0.0396 [+0.0281, +0.0523] |
| `full`, 2024 and 2026 | finished series | 764 | 0.0605 | **-0.0092 [-0.0143, -0.0042]** |
| | other series | 743 | 0.0482 | +0.0669 [+0.0590, +0.0754] |

Among themselves finished series are ranked better: behind a genre and the completed filter the page gains 0.0171 [0.0073, 0.0274] (`v30-filtered-pages.md`). They lose places on the mixed page: on `full`, 2024 and 2026, finished series go from 75% of the 40 to 50%. At the unseen cutoff both losses hold 0. "Other" is every series not marked finished, so paused, cancelled and unknown ones too.

The loss is largest for shelves with few finished series (thirds by their share of the shelf, `finished_who.py`): -0.0183 [-0.0270, -0.0103] in the lowest third, -0.0083 [-0.0193, +0.0023] in the middle and -0.0025 [-0.0102, +0.0050] in the highest.

The new mix is closer to what these readers went on to start. Finished series, in percent, by the same thirds:

| | all | lowest | middle | highest |
|---|---|---|---|---|
| of what they started | 52 | 38 | 49 | 68 |
| of the page, before | 75 | 53 | 79 | 94 |
| of the page, after | 50 | 29 | 48 | 72 |

### What it costs

`dev` at 0fbf4900c with its published files against v29 with the release files of 2026-12-23, in the running app on a desktop, on a copy of the 126-title demo library. Four starts of each, the start order swapped in turn. Medians.

| | `dev` | all of it |
|---|---|---|
| a whole-shelf page | 89 ms | 93 ms (paired difference +1.9, 120 pages) |
| the same behind the manhwa filter | 71 ms | 76 ms (+3.6, 48 pages) |
| Recent activity | 43 ms | 46 ms (-0.1, 48) |
| Side interests | 53 ms | 56 ms (-1.6, 48) |
| CPU of a whole-shelf page, mean | 310 ms | 323 ms, within the noise of the runs |
| working set after the first page | 272 MB | 277 MB |
| working set at the end | 298 MB | 304.5 MB |
| private memory | 103 MB | 103 MB |

The larger costs in `v25-factor-model.md` are from before its last speed-up and v29. Other library sizes were not measured again.

### Pages behind a filter

The same comparison with a type, status or year filter on the page, tuning readers, held-out twin tables, engine of v23 to v25 (`filt.sh` and `fg.py` in `.artifacts/reco-nine/lane-seeds/`, local). Only starts that pass the filter count, and a reader without one is left out. Overlap in points.

| filter | rows | n | before | startN@40 | a start in the first ten | `passed` | overlap |
|---|---|---|---|---|---|---|---|
| manhwa | `full`, live | 163 | 0.0835 | +0.0298 [+0.0153, +0.0433] | +9.2 | -1.7 | 2.42 +0.62 [+0.29, +0.99] |
| | `small`, live | 163 | 0.0766 | +0.0369 [+0.0199, +0.0551] | +10.4 | -1.3 | 1.95 +1.15 [+0.82, +1.56] |
| | `full`, yearly | 1,419 | 0.1221 | +0.0432 [+0.0355, +0.0510] | +7.5 | -0.1 | 2.81 -0.03 |
| | `small`, yearly | 1,419 | 0.1154 | +0.0469 [+0.0392, +0.0548] | +9.3 | +0.5 | 2.57 +0.39 [+0.28, +0.50] |
| manhua | `full`, live | 43 | 0.0714 | +0.0807 [+0.0344, +0.1319] | +18.6 | 0.0 | 8.01 -0.68 |
| | `full`, yearly | 583 | 0.1712 | +0.0659 [+0.0477, +0.0845] | +11.5 | +0.6 | 7.76 -1.13 |
| | `small`, yearly | 583 | 0.1561 | +0.0578 [+0.0409, +0.0751] | +13.4 | +0.6 | 6.53 -0.09 |
| completed | `full`, live | 213 | 0.0341 | +0.0150 [+0.0062, +0.0240] | +1.4 | -4.1 | 0.99 +0.24 [+0.12, +0.39] |
| | `small`, live | 213 | 0.0295 | +0.0144 [+0.0052, +0.0247] | +2.3 | -2.9 | 0.72 +0.44 [+0.28, +0.63] |
| | `full`, 2024 and 2026 | 764 | 0.0778 | +0.0175 [+0.0110, +0.0238] | +5.1 | -3.0 | 1.03 +0.02 |
| since 2024 | `full`, live | 215 | 0.0774 | +0.0293 [+0.0183, +0.0403] | +10.2 | 0.0 | 3.35 -0.35 |
| | `small`, live | 215 | 0.0787 | +0.0211 [+0.0095, +0.0324] | +10.7 | 0.0 | 3.23 -0.01 |
| | `full`, 2025 and 2026 | 635 | 0.1825 | +0.0495 [+0.0383, +0.0611] | +7.7 | +0.1 | 4.99 -0.67 |
| since 2026 | `full`, live | 140 | 0.1178 | +0.0314 [+0.0165, +0.0481] | +1.4 | 0.0 | 16.31 -4.52 |
| manga | `full`, live | 257 | 0.0421 | +0.0274 [+0.0157, +0.0398] | +5.8 | -3.8 | 1.07 +0.50 [+0.32, +0.68] |

- No filter with 100 rows or more loses starts. Type `other` is level with 77 rows, too few to judge.
- **Pages behind manhwa, manga and completed are more alike on live**: what two readers share rises by 0.24 to 1.15 points. No limit was set for filtered pages beforehand; whole shelves had 0.3.
- **OEL cannot be judged and changed most.** No benchmark reader started one. What two readers share there rises from 17.8 to 30.5 points on `full` and from 13.7 to 24.2 on `small`. The table knows 5 of the 708 OEL titles, only from the factors, and those five take 2.3 of the first five places where they took 0.9.
- **A rule for that case was measured and left out:** no factors when no title behind the filter has weights. It brings OEL back (17.0 and 12.9). Unfiltered pages do not change. On 67 rows behind narrow filters nine pages change, and the 67 move by -0.0088 [-0.0224, +0.0001]. The one place where the rule can be judged leans against it. The patch is `.artifacts/reco-nine/lane-seeds/oel-fix.patch` (local); its 40-title limit is not supported either.
- Novel pages come from the genre and tag scan, because the index holds no novels. Nothing here touches them.
- Genre and tag filters are in `v30-filtered-pages.md`. Not measured: a filter together with chosen seeds.

### Without one of the crowd files

What a page loses when a downloaded file is gone. Tuning readers, the unseen cutoff, 314 rows a shape, held-out twin tables, engine with int8 factors, the same configuration with `coread-edges.*` or `reco-edges.*` left out (`filt.sh` and `grade.sh` in `.artifacts/reco-nine/`, outputs in `lane-lead/missing/`, local).

| rows | missing | with every file | startN@40 | cards named after a finished title |
|---|---|---|---|---|
| `full` | co-read | 0.0685 | -0.0001 [-0.0006, +0.0003] | 26 to 0% |
| `full` | votes | 0.0685 | -0.0002 [-0.0006, +0.0003] | 26 to 26% |
| `small` | co-read | 0.0597 | -0.0001 [-0.0004, +0.0001] | 36 to 0% |
| `small` | votes | 0.0597 | +0.0004 [-0.0006, +0.0014] | 36 to 36% |
| `nodates` | co-read | 0.0507 | -0.0001 [-0.0005, +0.0001] | 9 to 0% |
| `nodates` | votes | 0.0507 | -0.0006 [-0.0021, +0.0004] | 9 to 9% |

With the factors in place, neither file moves a whole-shelf page. The co-read file still writes the "Fans of" captions, and page time is the same without it, so removing the channel would save nothing. "More like this" uses the votes and was not part of this.

## Limits

- `small` still leaves every title that was cut from the shelf off the page. A real small library cannot do that.
- `unread_added` and `ratings` in the rows count only in arms with `apprule=true` (`v23-unread-seeds.md`). Tables made without it weigh every unread title the same.
- Readers who date their reading on AniList are not the average Maki user, and their planning lists are longer than what people add to a library.
- A list keeps only the latest state of an entry. Scores given after the cutoff are unknown, and reads without a date that were added later are left out of every arm.
- With 316 tuning readers at the live cutoff, the 95% interval on startN@40 is about 0.007 to either side for a change that moves many titles, and 0.001 for one that moves few.
- Controls, measured before the last corrections to the rows: a table rebuilt from the same lists with a second program landed between -0.0010 and +0.0006 of the published one over the eight sets, every interval including 0, and one popular list for everybody scored 0.02, against 0.07 (`full`, yearly).

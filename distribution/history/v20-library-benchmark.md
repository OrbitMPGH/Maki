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

v21, v23, v24 and v25 against the engine on `dev` before them (old reader table, tree ranker). Confirm readers, from the pages of their looks. Nothing was chosen from this table. First ten and overlap in points.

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

Each step kept its overlap near 0.3 points over the step before. On `small` live the sum is +0.49, which no single record shows. A heavier page-share penalty does not take it back: at weight 6, 8 and 12 instead of 4, overlap falls by 0.04 points at most and `nodates` loses 0.0008 at 12 (tuning readers).

## Limits

- `small` still leaves every title that was cut from the shelf off the page. A real small library cannot do that.
- The harness does not read `unread_added` and `ratings` from the rows yet, so unread titles all weigh the same in it.
- Readers who date their reading on AniList are not the average Maki user, and their planning lists are longer than what people add to a library.
- A list keeps only the latest state of an entry. Scores given after the cutoff are unknown, and reads without a date that were added later are left out of every arm.
- With 316 tuning readers at the live cutoff, the 95% interval on startN@40 is about 0.007 to either side for a change that moves many titles, and 0.001 for one that moves few.
- Controls, measured before the last corrections to the rows: a table rebuilt from the same lists with a second program landed between -0.0010 and +0.0006 of the published one over the eight sets, every interval including 0, and one popular list for everybody scored 0.02, against 0.07 (`full`, yearly).

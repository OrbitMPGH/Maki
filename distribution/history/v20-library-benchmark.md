# v20: a benchmark on whole libraries, with one cutoff no crowd file has seen (2026-12-23)

`distribution/eval-library-dated.py`. It adds to `eval-dated-decision.py` (`v12-dated-ruler.md`) and does not replace it. The plan and the scripts of the day are in `research/recommender/2026-12-23-nine-hours/` (local). Per-reader rows and pages stay local.

## Why another one

The two cohorts of `eval-temporal.py` have one row a reader and a shelf of dated reads only. A real library also holds titles nobody has opened yet and reads without a date. Two more things were hidden:

- **The crowd files know the answers.** The lists behind the vote, co-read, EASE, taste and feel files were fetched from 2026-08-26 to 2026-09-21. At a cutoff in 2025 those lists already hold much of what is being graded, from other readers of the same months. The dated lists were fetched on 2026-12-17, so the starts from 2026-09-22 to that day are the only ones no crowd file has seen.
- **What counts as a title that was out.** Titles released after the cutoff are now neither candidates nor targets.

## Rows

One row per reader and cutoff, from the list as it stood that day:

- **Read:** started or finished before the cutoff, weighted by date as in the app. A title dropped later was still being read, so it counts.
- **No date:** read at an unknown time, and the entry was last changed before the cutoff. Read titles whose time cannot be told at all are left out of the page.
- **Unread:** on the list before the cutoff and not opened by then, with the day it was added.
- **Target:** started within a year after the cutoff, not on the shelf before, and out by then.

A reader needs 5 dated reads on 3 days, less than half of them on one day, and 3 starts (1 at the live cutoff). Readers behind the shipped page-share table are left out. The fixed tuning and confirm split of `user_partition.dated_split` applies.

| cutoffs | tuning readers | tuning rows | confirm rows |
|---|---|---|---|
| **yearly**, 1 January 2022 to 2026 | 729 | 2,094 | 4,507 |
| **live**, 2026-09-22 (`--min-starts 1`) | 316 | 316 | 663 |

Shapes of the same rows: `full`; `reads` (dated reads only); `small` (the 20 newest reads and at most 60 unread titles); `nodates` (every read date hidden, as after an import that brings none).

Grading averages a reader's rows first, then compares two arms by reader. Overlap has its own resampling, because a redraw also changes whose pages a page is compared with. Pages are refused when they were scored on other rows, did not run as the app does, fell back from the ranker to the blend, or used a file built from graded readers.

## Rule

- A change to a crowd file or a trained model must win on **live** as well as on the yearly cutoffs. A yearly win alone can be hindsight.
- `startn_old40` counts only titles out for a year or more. A release date with only a year is read as 1 January, so a newer title may not have been out yet.
- Compare a rebuilt table with a table rebuilt the same way without the change, not only with the published file.
- `eval-dated-decision.py` and its `readN@40` report stay as they are.

## The shipped engine

Tuning readers, startN@40 (higher is better), the share of pages with a start in the first ten, famous titles never listed in the first 20 (`passed`) and the share of the first 20 another reader also gets (`overlap`).

| | startN@40 | first ten | `passed` | `overlap` |
|---|---|---|---|---|
| yearly, `full` | 0.0709 | 38.7% | 20.3% | 0.91% |
| yearly, `reads` | 0.0730 | 39.4% | 19.3% | 0.88% |
| yearly, `small` | 0.0664 | 37.5% | 20.3% | 0.85% |
| yearly, `nodates` | 0.0505 | 29.7% | 24.2% | 1.02% |
| live, `full` | 0.0381 | 16.1% | 11.1% | 0.82% |
| live, `reads` | 0.0386 | 14.6% | 9.8% | 0.81% |
| live, `small` | 0.0328 | 14.2% | 11.7% | 0.70% |
| live, `nodates` | 0.0207 | 10.8% | 17.4% | 0.72% |

- A small library loses a little, a library without read dates about a third of the score or more.
- The live numbers are lower because the window is 12 weeks instead of a year, and because nothing in the crowd files gives those starts away. The two sets are not comparable with each other, only arms within one set.
- **Two thirds of the live starts (67%) are among the 20,000 titles of the EASE table**, 86% at the yearly cutoffs.
- **Pages show too few series that are still running.** On live, 55% of what readers start is still running, against 27% of the first 20 titles on the page. Titles out for less than a year: 21% against 7%. The split between manga and manhwa matches (33% manhwa started, 35% shown).

## Limits

- Readers who date their reading on AniList are not the average Maki user, and their planning lists are longer than what people add to a library.
- A list keeps only the latest state of an entry. Scores given after the cutoff are unknown, and reads without a date that were added later are left out of every arm.
- With 316 tuning readers at the live cutoff, the 95% interval on startN@40 is about 0.007 to either side for a change that moves many titles, and 0.001 for one that moves few.
- Controls: a table rebuilt from the same lists with a second program lands between -0.0010 and +0.0006 of the published one over the eight sets, every interval including 0, and one popular list for everybody scores 0.02, against 0.07 (`full`, yearly).

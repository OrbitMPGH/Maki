# v23: what unread and undated titles weigh (2026-12-23)

Two steps: unread titles fade by the day they were added, and the release year stands in where a date says nothing ("Release years" below).

Scripts and grades are in `.artifacts/reco-nine/lane-seeds/` (local). Per-reader rows and pages stay local. Nothing was trained. The tables are from tuning readers, except under "Confirm look". The benchmark is `eval-library-dated.py` (`v20-library-benchmark.md`).

## Confirm look

Taken once on the factor model (`v25-factor-model.md`), with the rule written before any page was scored. Both steps together against the app's rule until now, in the same binary: 655 readers live, 4,504 rows of 1,582 readers at the five yearly cutoffs. **It passed every point.** `passed` and overlap in points.

| rows | before | startN@40 | first ten | `passed` | overlap |
|---|---|---|---|---|---|
| `nodates`, live | 0.0436 | +0.0073 [+0.0039, +0.0106] | +4.0 [+2.0, +6.1] | -1.4 | +0.12 [+0.09, +0.16] |
| `nodates`, yearly | 0.0655 | +0.0104 [+0.0090, +0.0118] | +3.7 [+2.6, +4.8] | -1.1 | +0.07 [+0.05, +0.09] |
| import, live | 0.0427 | +0.0070 [+0.0037, +0.0103] | +0.6 [-1.1, +2.1] | -1.9 | +0.19 [+0.16, +0.23] |
| import, yearly | 0.0656 | +0.0079 [+0.0067, +0.0090] | +3.3 [+2.2, +4.3] | -1.4 | +0.11 [+0.09, +0.13] |
| `small`, live | 0.0588 | +0.0051 [+0.0023, +0.0079] | +1.7 [+0.0, +3.4] | -1.1 | +0.05 [-0.00, +0.10] |
| `small`, yearly | 0.0882 | +0.0039 [+0.0027, +0.0051] | +1.9 [+1.0, +2.8] | -0.6 | +0.02 [-0.00, +0.04] |
| `full`, live | 0.0677 | +0.0009 [-0.0013, +0.0028] | +0.6 [-0.5, +1.7] | -0.1 | +0.03 [+0.01, +0.05] |
| `full`, yearly | 0.0917 | +0.0032 [+0.0023, +0.0041] | +0.8 [+0.1, +1.6] | -0.1 | +0.02 [+0.01, +0.03] |

- `reads` (no unread titles) is unchanged. The import rows are the whole shelf as unread titles added on one day.
- The release year alone gains +0.0071 and +0.0076 on `nodates` and is level on `small` and `full`. The rest comes from the fade.
- The loss of the fade on live `full` below, on 314 tuning readers, did not repeat on these 655.
- On `nodates`, live, the 36 readers with under 40 reads show -0.0046 [-0.0132, +0.0024].
- The look was scored before the factors got their coverage limit (`v25-factor-model.md`). With that limit 2 of the 314 live `full` pages and 2 of the 314 live `small` ones of the tuning readers are different.
- Which day counts, titles opened without a finished chapter and dates in the future were settled after the look ("The rule"). The benchmark rows have none of these, and their pages are the same to the byte.

## Result

On whole-shelf pages a title nobody has opened now loses half of what it can lose every 180 days since it was added, down to a tenth of its weight (`TasteWeights.FadeUnread`, `TasteTuning.ShelfUnreadHalfLifeDays` = 180, `ShelfUnreadFloor` = 0.1). Before, it weighed 1.0 to 1.5 however long it had been waiting, so on a small library sixty old adds outweighed twenty fresh reads.

startN@40 against the app's rule until now, tuning readers. `passed` and overlap in points, lower is better.

| rows | today | startN@40 | first ten | no shared franchise or creator | out for a year | `passed` | overlap |
|---|---|---|---|---|---|---|---|
| `small` yearly | 0.0677 | +0.0046 [+0.0030, +0.0063] | +0.6 [-0.7, +1.8] | +0.0046 [+0.0032, +0.0060] | +0.0027 [+0.0011, +0.0043] | -1.0 [-1.3, -0.6] | -0.03 [-0.06, -0.01] |
| `small` live | 0.0363 | +0.0021 [-0.0013, +0.0055] | +1.6 [-0.3, +3.5] | +0.0032 [+0.0001, +0.0065] | +0.0020 [-0.0007, +0.0045] | -1.0 [-1.9, -0.1] | +0.02 [-0.03, +0.06] |
| `full` yearly | 0.0732 | +0.0019 [+0.0007, +0.0031] | +0.3 [-0.7, +1.4] | +0.0017 [+0.0006, +0.0029] | +0.0012 [-0.0001, +0.0026] | -0.6 [-0.8, -0.3] | -0.03 [-0.04, -0.01] |
| `full` live | 0.0404 | +0.0010 [-0.0008, +0.0028] | +1.0 [-0.6, +2.6] | +0.0027 [+0.0004, +0.0060] | +0.0010 [-0.0009, +0.0030] | -0.2 [-0.6, +0.2] | -0.03 [-0.06, +0.00] |
| `nodates` yearly | 0.0524 | +0.0013 [+0.0000, +0.0025] | -0.2 [-1.3, +0.9] | +0.0010 [-0.0000, +0.0020] | +0.0012 [-0.0001, +0.0025] | -0.2 [-0.5, +0.0] | -0.04 [-0.05, -0.02] |
| `nodates` live | 0.0185 | +0.0016 [-0.0006, +0.0047] | +0.0 [-1.6, +1.6] | +0.0004 [-0.0005, +0.0015] | +0.0023 [-0.0005, +0.0058] | -0.1 [-0.6, +0.4] | -0.03 [-0.07, -0.00] |
| `small` 2024, 2026, table `c1` | 0.0786 | +0.0062 [+0.0037, +0.0088] | +0.2 [-1.8, +2.1] | +0.0062 [+0.0040, +0.0086] | +0.0033 [+0.0009, +0.0057] | -1.2 [-1.8, -0.6] | -0.01 [-0.05, +0.03] |
| `small` live, table `c1` | 0.0428 | +0.0041 [+0.0003, +0.0081] | +1.0 [-1.6, +3.5] | +0.0044 [+0.0006, +0.0081] | +0.0045 [+0.0007, +0.0084] | -0.9 [-1.8, -0.0] | +0.01 [-0.05, +0.07] |
| `full` 2024, 2026, table `c1` | 0.0894 | +0.0013 [-0.0001, +0.0028] | -0.4 [-1.8, +1.1] | +0.0013 [-0.0000, +0.0026] | +0.0003 [-0.0011, +0.0018] | -0.6 [-0.9, -0.3] | -0.02 [-0.04, +0.00] |
| `full` live, table `c1` | 0.0561 | +0.0006 [-0.0021, +0.0035] | +0.0 [-1.6, +1.9] | +0.0002 [-0.0032, +0.0037] | +0.0015 [-0.0013, +0.0044] | -0.5 [-0.9, -0.1] | -0.02 [-0.06, +0.01] |
| `nodates` 2024, 2026, table `c1` | 0.0543 | +0.0020 [+0.0001, +0.0040] | -0.4 [-2.0, +1.3] | +0.0020 [+0.0005, +0.0037] | +0.0020 [-0.0001, +0.0042] | -0.3 [-0.7, +0.1] | -0.05 [-0.07, -0.03] |
| `nodates` live, table `c1` | 0.0295 | +0.0018 [+0.0001, +0.0038] | +1.0 [+0.0, +2.2] | +0.0010 [-0.0008, +0.0031] | +0.0020 [-0.0004, +0.0050] | +0.1 [-0.4, +0.6] | -0.04 [-0.07, -0.01] |

- **It wins on small libraries at the yearly cutoffs. At the live cutoff the interval still includes 0** with the shipped reader table. 314 readers cannot show a gain of this size there. With the momentum table under test (`c1`) it does show.
- No shape loses. A shelf without unread titles gets the same page to the byte (`reads`).

With the momentum table and the page-share table built from its pages (`v21-reader-table-momentum.md`), against the app's rule on the same two tables:

| rows | today | startN@40 | `passed` | overlap |
|---|---|---|---|---|
| `small` yearly | 0.0768 | +0.0036 [+0.0022, +0.0052] | -0.95 [-1.28, -0.61] | -0.02 [-0.05, +0.00] |
| `small` live | 0.0420 | +0.0058 [+0.0018, +0.0104] | -0.78 [-1.58, +0.02] | +0.01 [-0.04, +0.07] |
| `full` yearly | 0.0860 | +0.0009 [-0.0003, +0.0020] | -0.46 [-0.69, -0.23] | -0.02 [-0.03, -0.00] |
| `full` live | 0.0563 | +0.0008 [-0.0021, +0.0040] | -0.43 [-0.88, +0.02] | -0.03 [-0.07, +0.01] |

`hit10` does not move beyond its interval. Against the shipped engine, the fade and both tables together raise overlap by 0.02 points (`small`) and lower it by 0.01 (`full`) yearly, and raise it by 0.20 [+0.13, +0.28] and 0.17 [+0.10, +0.24] live. All of that comes from the momentum table.

## The rule

- Applies to a title in the library with no chapter read, no rating and no thumbs up. A status alone does not stop the fade, except Completed, which counts as read.
- The date is the latest of three: the reader's own add (`AddedToLibraryAtUtc`, else the day the series came into the library, `Series.Added`), a status they set by hand (`StatusChangedAt` without `StatusAuto`), and the last time they were in a chapter without finishing it, or marked one read that has no file. Such progress is no reading signal, so without its date a title halfway through a long first volume would fade like one never opened. Watched chapters, chapters marked unread and read marks made in bulk (an import) do not count, nor does the Reading status such an import sets. Two limits: opening a chapter sets Reading, and marking the chapter unread again leaves that status and its date; and an automatic On hold overwrites the date of a status set by hand. None of this was measured: the lists have no such dates.
- The weight of a recent add (1.5 falling to 1) stays and is what fades.
- A date in the future counts as today when ages are taken.
- Ages count from the newest read or add, not from today. Once something newer is read or added, a one-day import steps back together. How its titles share what they weigh is the second step. A pause changes nothing.
- Reads with a date keep the weight they had. Undated ones keep it as a group and share it by release year, see below.
- With a tracker list, `ReadTotal` holds the list to what the *faded* unread titles weigh (at least 20), so the list gains nothing on them. That keeps the owner's choice of v14 and was not measured.
- Recommended, the Home row and the whole-library part of Discover Weekly use it, and so do whole-library custom rails, the side lanes and the steering card on the Taste page. Series rails, Recent activity, Side interests, the weekly focus and the Taste page's groups and charts read the plain weights and are unchanged. The steering card leaves titles that are only light because they wait unread out of its low end, which names damped series. There can be hundreds of them.

## Harness and app

`dateshelf=180` alone is not the app's rule on shelves with unread or rated titles. `apprule=true` adds the rest, through `TasteWeights` and `RecommendationFeedbackPolicy`:

| | app | `dateshelf` | with `apprule` |
|---|---|---|---|
| unread title | 1 + 0.5 halving every 90 days, then the fade | 1 | as the app |
| rated read | rating / 5, ages like the rest | ignored | as the app |
| rating of 4 or less | leaves the seeds, is avoided | a normal seed | as the app |
| chapters and time read | depth, ratio, time | every read is finished | every read is finished |
| title added and read in the last weeks | the higher of add and reading weight | no | no, the rows lack the date |
| thumbs, anime, tracker lists | yes | no | no |

The rule of today and `dateshelf` alone differ little: the app's rule is -0.0000 [-0.0008, +0.0007] startN@40 on `small` and +0.0008 [-0.0001, +0.0017] on `full`, yearly. Unchanged settings give the same pages as the harness from `dev`, to the byte. `eval-dated-decision.py` still uses `dateshelf=180`: its cohorts have no unread titles.

## Choosing the arm

On the rows before their correction (live cutoff 2026-09-22), against the app's rule. `small` yearly is 2024 and 2026.

| arm | `small` live | `small` yearly | `full` live |
|---|---|---|---|
| halve 90, no floor | +0.0051 [+0.0007, +0.0100] | +0.0067 [+0.0040, +0.0097] | +0.0006 [-0.0011, +0.0027] |
| halve 180, no floor | +0.0033 [-0.0004, +0.0075] | +0.0068 [+0.0043, +0.0094] | +0.0015 [-0.0001, +0.0032] |
| **halve 180, floor 0.1** | +0.0024 [-0.0009, +0.0059] | +0.0058 [+0.0035, +0.0084] | +0.0018 [+0.0003, +0.0035] |
| halve 180, floor 0.25 | +0.0026 [-0.0006, +0.0060] | +0.0051 [+0.0030, +0.0073] | +0.0022 [+0.0003, +0.0044] |
| halve 365, no floor | +0.0022 [-0.0009, +0.0056] | +0.0059 [+0.0038, +0.0081] | +0.0024 [+0.0007, +0.0045] |
| all unread x0.5 | +0.0013 [-0.0028, +0.0052] | +0.0039 [+0.0019, +0.0058] | +0.0015 [+0.0001, +0.0032] |
| all unread x0.25 | +0.0021 [-0.0027, +0.0068] | +0.0056 [+0.0030, +0.0082] | not scored |
| unread at most as much as the reads | +0.0014 [-0.0023, +0.0050] | +0.0038 [+0.0023, +0.0054] | +0.0007 [-0.0004, +0.0023] |

Everything from 90 to 365 days is about as good, so the half-life of the reads was taken. The floor costs a little on `small`. It is there for a library whose adds are all years older than one new one: without it they round to 0 after about four years and one title makes the page. In the stand-in that uses the reader table alone, no weight at all for unread titles lost to every fade.

More weight for the newest adds is already in the app (the 1.5) and removing it made no difference in the stand-in (-0.0001 on `small` yearly). It was not raised.

## Small and one-day libraries

Cut from the `small` rows of readers with at least one unread title, 2026-09-25 (297 readers) and 2024-01-01 (365). The first row keeps only readers with 10 or more unread titles (242 and 297): below that the unread titles often have too few feel vectors to rank with, the app uses the plain blend and the harness refuses the page. "One day" gives every unread title the same add date, 400 days back.

| library | today, live | live | today, 2024 | 2024 |
|---|---|---|---|---|
| nothing read, 10 or more unread | 0.0142 | +0.0001 [-0.0033, +0.0036] | 0.0323 | +0.0060 [+0.0025, +0.0096] |
| 1 read | 0.0154 | +0.0027 [-0.0008, +0.0063] | 0.0373 | +0.0105 [+0.0060, +0.0155] |
| 3 read | 0.0187 | +0.0031 [-0.0007, +0.0072] | 0.0423 | +0.0090 [+0.0048, +0.0130] |
| 5 read | 0.0224 | +0.0051 [+0.0006, +0.0101] | 0.0473 | +0.0100 [+0.0062, +0.0141] |
| up to 20 read, unread all added on one day | 0.0368 | +0.0015 [-0.0029, +0.0059] | 0.0638 | +0.0067 [+0.0029, +0.0106] |

None loses. The one-day import gains too, because its unread titles step back together once something newer is read. With no read at all, the newest add sets the ages, and at the live cutoff nothing moves except `passed`, which falls by 3.7 points.

## The `.simulated` library

24 read and 102 unread titles, all added within four months. 2 of the first ten titles change, 2 of 20 and 8 of 40. The large genres stay (Romance 27 to 24, Action 15 to 17, Slice of Life 19 to 15), the split between manga and manhwa moves from 26/14 to 24/16.

## Ratings and undated reads

Neither changes. Against the app's rule, `full`:

| arm | live | two yearly cutoffs, 2024 and 2026 |
|---|---|---|
| ratings squared: 1.8 x (rating / 10)^2 | +0.0014 [-0.0004, +0.0032], `passed` +0.30 [-0.03, +0.64] | +0.0028 [+0.0017, +0.0040], `passed` +0.15 [-0.08, +0.40] |
| ratings on the scale of an unrated read: 1.8 x rating / 10 | +0.0010 [+0.0003, +0.0018] (old rows) | not scored |
| undated reads at 0.05 | +0.0014 [+0.0000, +0.0029] (old rows) | not scored |
| undated reads at 0.2 | -0.0001 [-0.0017, +0.0017], `passed` +0.65 [+0.22, +1.08] (old rows) | not scored |

- The app's rating rule helps. In the stand-in, ignoring ratings loses 0.0010 to 0.0015 on every yearly shape with dates, and comparing a rating with the reader's own mean loses as much.
- Squared ratings looked like a lead with the shipped table and did not hold with the momentum table, see below.
- The stand-in puts undated reads at 0 to 0.1 within 0.0006 of each other, so a tenth stays.

Squared ratings on top of the fade, against the fade alone, with the shipped table:

| rows | startN@40, yearly | startN@40, live | `passed`, yearly | `passed`, live |
|---|---|---|---|---|
| `small` | +0.0002 [-0.0005, +0.0008] | +0.0022 [+0.0004, +0.0044] | +0.25 [+0.08, +0.43] | +0.43 [+0.08, +0.78] |
| `full` | +0.0006 [-0.0003, +0.0013] | +0.0025 [+0.0007, +0.0048] | +0.26 [+0.09, +0.44] | +0.27 [-0.05, +0.61] |
| `nodates` | +0.0010 [-0.0002, +0.0022] | +0.0016 [+0.0001, +0.0033] | +0.40 [+0.20, +0.61] | +0.13 [-0.29, +0.54] |
| `reads` | +0.0017 [+0.0010, +0.0025] | +0.0011 [-0.0010, +0.0032] | +0.18 [+0.01, +0.34] | -0.03 [-0.32, +0.25] |

### Stronger ratings with the momentum table

A rated read weighs 1.8 x (rating / 10)^power, against the fade alone, where it weighs rating / 5. The bar was a mean of at least +0.001 over the four rows.

| rows | power 1.5 | power 2 | power 3 | `passed`, power 2 | overlap, power 2 |
|---|---|---|---|---|---|
| `small` yearly | +0.0002 [-0.0005, +0.0009] | +0.0005 [-0.0003, +0.0013] | +0.0007 [-0.0004, +0.0016] | +0.28 [+0.12, +0.45] | +0.02 [+0.01, +0.03] |
| `small` live | +0.0003 [-0.0013, +0.0021] | +0.0000 [-0.0018, +0.0020] | -0.0004 [-0.0033, +0.0027] | +0.10 [-0.22, +0.43] | +0.03 [+0.01, +0.06] |
| `full` yearly | +0.0011 [+0.0004, +0.0020] | +0.0012 [+0.0003, +0.0021] | +0.0008 [-0.0002, +0.0018] | +0.25 [+0.08, +0.42] | +0.03 [+0.02, +0.04] |
| `full` live | +0.0006 [-0.0006, +0.0020] | +0.0012 [-0.0005, +0.0031] | +0.0005 [-0.0014, +0.0024] | +0.16 [-0.18, +0.49] | +0.05 [+0.03, +0.08] |
| mean of the four | +0.0006 | +0.0007 | +0.0004 | | |

- No power reaches the bar, and overlap rises with every one. **Ratings stay as they are.**
- Two forms that only move weight between the reads were graded on the live rows (rated reads keep their total, or a rating of 8 keeps its weight). Both were about 0.002 under the fade alone on `small`.
- A rating of 5 or 6 already weighs 1.0 or 1.2, against up to 1.8 for a finished read without a rating, so no separate rule was tried for those.

### Readers who rate differently

The `full` live rows with other ratings, same tables. 314 readers.

| ratings on the shelf | fade against today | `passed` | the same with power 2 |
|---|---|---|---|
| one read rated 10, nothing else rated | +0.0002 [-0.0025, +0.0032] | -0.56 [-1.02, -0.11] | +0.0008 [-0.0018, +0.0038] |
| three of the reader's own ratings | +0.0009 [-0.0019, +0.0042] | -0.51 [-0.97, -0.05] | +0.0012 [-0.0019, +0.0045] |
| own ratings, all moved to 9 or 10 | +0.0012 [-0.0015, +0.0042] | -0.25 [-0.68, +0.16] | +0.0042 [+0.0008, +0.0081] |
| own ratings, all of 5 or more moved to 5 to 7 | +0.0008 [-0.0019, +0.0038] | -0.48 [-0.94, -0.02] | +0.0012 [-0.0022, +0.0048] |
| every read rated 10 | -0.0011 [-0.0045, +0.0017] | -0.43 [-0.80, -0.08] | -0.0000 [-0.0022, +0.0023] |

- A single 10 does not take over a shelf. By the formula it holds 0.2% of the seed weight on the median shelf and 23% at most, on a shelf with hardly any other recent read.
- Where every read is a 10, the fade shows no gain and may lose a little. Power 2 only changes 2.0 to 1.8 there, which moves the result by as much, so a difference of this size is noise.

## Release years where a date says nothing

A read marked in bulk has no date, and a folder scanned in one go gives every title the same add date. Until now those titles all steered alike. Now they share what they weigh together by (2 + years since release)^-0.4:

- Undated reads, in `TasteWeights.ForShelf`. Next to dated reads they keep their tenth as a group. In a library without any read date they keep the whole read weight.
- Unread titles of a day with 20 or more unread adds (`ShelfImportSize`), in `TasteWeights.FadeUnread`. The group keeps what the fade leaves it.
- Dated reads, single adds, and rated or liked unread titles keep their weight. So do all requests with chosen seeds and the Taste page's groups and charts, which read the plain weights. The steering card and the side lanes follow the shelf weights.

The year is `Series.Year`, already on the row the snapshot reads. For titles only a tracker list has it comes with the catalogue read that checks their content rating. No query was added. Whole calendar years are used, because the weights are in a cache key and should not change every day. An unknown year counts as 15 years. That hardly matters: 15 of 373,000 seeds lack one.

The first round used the power 1, so 1 / (2 + years). The power became 0.4 on the factor model, see below. This round is against the fade alone, both with the ranker, the momentum table and its page-share table. The import rows are the whole `full` shelf as unread titles added on one day, without ratings (`lane-seeds/derive_folder.py`).

| rows | fade alone | startN@40 | first ten | no shared franchise or creator | out for a year | `passed` | overlap, before and change |
|---|---|---|---|---|---|---|---|
| whole shelf imported in one day, live | 0.0302 | +0.0235 [+0.0157, +0.0327] | +4.5 [+1.0, +8.0] | +0.0196 [+0.0108, +0.0303] | +0.0207 [+0.0116, +0.0307] | -5.57 [-6.59, -4.60] | 0.74, +0.49 [+0.38, +0.61] |
| whole shelf imported in one day, yearly | 0.0627 | +0.0175 [+0.0145, +0.0207] | +6.9 [+4.9, +9.0] | +0.0164 [+0.0137, +0.0192] | +0.0088 [+0.0055, +0.0120] | -3.01 [-3.55, -2.44] | 0.97, +0.28 [+0.23, +0.34] |
| `nodates`, live | 0.0312 | +0.0216 [+0.0138, +0.0308] | +3.8 [+0.6, +7.0] | +0.0160 [+0.0090, +0.0239] | +0.0180 [+0.0093, +0.0279] | -5.00 [-5.97, -4.09] | 0.70, +0.35 [+0.25, +0.45] |
| `nodates`, yearly | 0.0642 | +0.0162 [+0.0133, +0.0191] | +5.7 [+3.7, +7.8] | +0.0147 [+0.0122, +0.0171] | +0.0070 [+0.0042, +0.0099] | -3.00 [-3.52, -2.45] | 0.95, +0.23 [+0.19, +0.28] |
| up to 20 dated reads, the rest imported in one day, live | 0.0464 | +0.0034 [+0.0002, +0.0073] | -0.7 [-2.0, +0.7] | +0.0034 [+0.0002, +0.0074] | +0.0016 [-0.0009, +0.0044] | -0.51 [-0.82, -0.19] | 0.88, +0.07 [+0.04, +0.11] |
| up to 20 dated reads, the rest imported in one day, 2024 | 0.0825 | +0.0011 [-0.0005, +0.0028] | +0.0 [-2.2, +1.9] | +0.0013 [-0.0001, +0.0028] | +0.0001 [-0.0017, +0.0019] | -0.23 [-0.51, +0.04] | 0.71, +0.06 [+0.04, +0.08] |
| `full`, live | 0.0571 | +0.0011 [-0.0004, +0.0031] | -0.6 [-1.6, +0.0] | +0.0005 [-0.0018, +0.0030] | +0.0010 [-0.0007, +0.0030] | -0.11 [-0.40, +0.18] | 1.02, +0.02 [+0.00, +0.05] |
| `full`, 2024, 2026 | 0.0906 | +0.0004 [-0.0006, +0.0014] | +0.2 [-0.9, +1.3] | +0.0007 [-0.0000, +0.0015] | +0.0004 [-0.0005, +0.0015] | -0.15 [-0.30, -0.00] | 0.82, +0.01 [+0.01, +0.02] |
| `small`, live | 0.0478 | +0.0002 [-0.0001, +0.0006] | -0.3 [-1.0, +0.0] | +0.0002 [-0.0000, +0.0005] | +0.0002 [-0.0001, +0.0006] | -0.02 [-0.08, +0.05] | 0.90, +0.01 [-0.00, +0.02] |
| `small`, 2024, 2026 | 0.0841 | +0.0003 [+0.0001, +0.0005] | +0.3 [+0.0, +0.7] | +0.0003 [+0.0001, +0.0006] | +0.0003 [+0.0000, +0.0006] | -0.01 [-0.06, +0.03] | 0.80, +0.00 [-0.00, +0.01] |

Undated reads alone, without the import rule:

| rows | startN@40 | overlap |
|---|---|---|
| `full`, live | +0.0003 [-0.0007, +0.0013] | +0.01 [-0.01, +0.03] |
| `full`, 2024, 2026 | +0.0004 [-0.0005, +0.0015] | +0.01 [+0.00, +0.02] |
| `small`, live | +0.0000 [+0.0000, +0.0000] | +0.00 [+0.00, +0.00] |
| `small`, 2024, 2026 | +0.0000 [+0.0000, +0.0000] | +0.00 [+0.00, +0.00] |

- **A library without useful dates gains on every cutoff**, about 70% live and 25% yearly on the lead figure, and its pages hold fewer famous titles (`passed`).
- **Overlap rises beyond the usual limit of 0.3 points live on both of those shapes.** Live, the undated library ends at 1.05 points, close to the 1.02 of the same readers with dates, and the import at 1.23. Yearly they end at 1.18 and 1.25, above the 0.92 with dates. Pages drawn to newer titles have more in common with each other.
- Libraries with dates stay level. Nothing on them falls clearly.
- The offset of 2 years and the power 1 of this round were chosen in the table stand-in (1 / (2 + a), 1 / (3 + a) and halving every 2 to 12 years, all better than alike weights). The import size of 20 was not swept: 7 to 9% of the unread titles in these lists sit on such a day.
- `.simulated` library: 38 of its 126 titles came in on one day. 4 of the first ten titles change, 6 of 20 and 8 of 40. The large genres stay (Shounen 27 to 30, Romance 25 to 24), manga against manhwa goes from 24/16 to 22/18.

### On the factor model

The same rows with the blend, the factor table and its page-share table (`v25-factor-model.md`): `easepath=m2.db,easeweight=16`, no ranker. Against the app's rule before the fade. The limit was an upper bound of +0.30 points of overlap on every shape.

Live, choosing the form:

| form | import, startN@40 | import, overlap | `nodates`, startN@40 | `nodates`, overlap |
|---|---|---|---|---|
| 1 / (2 + years) | +0.0172 | +0.60 [+0.48, +0.74] | +0.0129 | +0.45 [+0.34, +0.58] |
| 1 / (4 + years) | +0.0126 | +0.43 [+0.34, +0.54] | +0.0123 | +0.31 [+0.23, +0.41] |
| 1 / (8 + years) | +0.0076 | +0.31 [+0.24, +0.38] | +0.0091 | +0.20 [+0.14, +0.27] |
| power 0.75 | +0.0130 | +0.43 [+0.34, +0.54] | +0.0123 | +0.31 [+0.22, +0.40] |
| power 0.5 | +0.0095 | +0.29 [+0.22, +0.36] | +0.0085 | +0.18 [+0.12, +0.26] |
| power 0.45 | +0.0085 | +0.25 [+0.19, +0.31] | +0.0082 | +0.15 [+0.09, +0.22] |
| **power 0.4** | +0.0082 [+0.0041, +0.0125] | +0.22 [+0.17, +0.28] | +0.0082 [+0.0045, +0.0123] | +0.13 [+0.07, +0.19] |
| half spread evenly | +0.0104 | +0.32 [+0.25, +0.41] | +0.0104 | +0.22 [+0.14, +0.30] |
| 65% spread evenly | +0.0083 | +0.22 [+0.17, +0.28] | +0.0072 | +0.14 [+0.08, +0.20] |

"Spread evenly" gave that part of the group's weight to every title alike and shared the rest by 1 / (2 + years). It ran in a local build. The harness has no key for it.

A page-share table built from pages with the release rule, or from both kinds of pages, moved overlap by 0.01 points or less. A page-share weight of 6 instead of 4 took 0.02 off. Neither was kept.

Fade and release year (power 0.4) together:

| rows | before | startN@40 | first ten | `passed` | overlap |
|---|---|---|---|---|---|
| import, live | 0.0427 | +0.0082 [+0.0041, +0.0125] | +3.2 [+1.3, +5.4] | -1.5 | +0.22 [+0.17, +0.28] |
| import, 2024, 2026 | 0.0624 | +0.0101 [+0.0074, +0.0128] | +4.5 [+2.4, +6.8] | -1.2 | +0.11 [+0.07, +0.14] |
| `nodates`, live | 0.0425 | +0.0082 [+0.0045, +0.0123] | +1.9 [-0.3, +4.5] | -1.3 | +0.13 [+0.07, +0.19] |
| `nodates`, 2024, 2026 | 0.0619 | +0.0121 [+0.0091, +0.0153] | +4.1 [+1.9, +6.4] | -0.7 | +0.07 [+0.03, +0.11] |
| `small`, live | 0.0545 | +0.0051 [+0.0010, +0.0093] | +3.8 [+1.3, +6.7] | -0.9 | +0.04 [-0.04, +0.13] |
| `small`, 2024, 2026 | 0.0958 | +0.0077 [+0.0046, +0.0110] | +2.6 [+0.5, +4.8] | -1.1 | -0.00 [-0.05, +0.05] |
| `full`, live | 0.0711 | **-0.0025 [-0.0058, +0.0001]** | -1.9 [-3.8, -0.3] | +0.0 | +0.01 [-0.03, +0.05] |
| `full`, yearly | 0.0967 | +0.0028 [+0.0016, +0.0040] | +0.5 [-0.6, +1.5] | -0.2 | +0.01 [-0.01, +0.03] |

- **The fade loses on live `full` with the blend**: -0.0035 [-0.0069, -0.0006] alone, where it had +0.0008 with the ranker. All five yearly cutoffs together gain +0.0029 [+0.0017, +0.0040]. Three of the 314 readers make up almost two thirds of the live loss. A half-life of 365 days (-0.0023) or a floor of 0.5 (-0.0030) does not remove it.
- **Real undated reads show no gain.** On the `full` rows where at least 30% of the reads have no date, the release year changes startN@40 by -0.0001 [-0.0017, +0.0013] against the fade (361 rows of 148 readers, live and yearly). Next to dated reads the undated ones hold a tenth of their weight, so there is little to move. Only 10 rows have 80% or more undated and none is wholly undated. The gain on `nodates` is therefore only shown on readers whose dates were hidden.

### A shared weight above a rating

In an import a new title can reach a weight of 3 to 4.5, more than the 2.0 of a series rated 10. After the confirm look a limit was tried: no title gets more than `TasteTuning.MaxWeight` (1.8) out of the sharing, or its own weight if that is higher, and the rest goes to the others in the group. Tuning readers, factor model, against the shipped rule. "Import with ratings" is the import with the reader's own ratings kept (on average 18 to 26% of the shelf). Rated titles are not part of the group that shares.

| rows | shipped | startN@40 | first ten | `passed` | overlap |
|---|---|---|---|---|---|
| import, live | 0.0509 | -0.0024 [-0.0048, -0.0003] | -0.3 [-1.6, +1.0] | +0.5 | -0.07 [-0.09, -0.04] |
| import, 2024, 2026 | 0.0725 | -0.0023 [-0.0034, -0.0014] | +0.0 [-0.8, +0.8] | +0.2 | -0.02 [-0.04, -0.01] |
| import with ratings, live | 0.0489 | -0.0025 [-0.0044, -0.0009] | -0.6 [-2.5, +1.0] | +0.6 | -0.04 [-0.06, -0.02] |
| import with ratings, 2024, 2026 | 0.0700 | -0.0011 [-0.0021, +0.0001] | +0.2 [-0.6, +1.1] | +0.3 | -0.02 [-0.03, -0.00] |
| `nodates`, live | 0.0508 | -0.0001 [-0.0010, +0.0011] | -0.3 [-1.9, +1.3] | +0.2 | -0.02 [-0.05, -0.01] |
| `nodates`, 2024, 2026 | 0.0740 | -0.0006 [-0.0013, +0.0002] | -0.3 [-1.3, +0.7] | -0.1 | -0.02 [-0.03, -0.01] |

- **The limit loses on every import row, so it did not ship.** The bar was no row below -0.001.
- `MaxWeight` therefore only orders the plain weights. Whole-shelf weights do not keep a rating above everything inferred: a new unread title of an import can outweigh a 10, and a dated rating has aged with the reads since `v13-recency-seeds.md`.
- With the reader's ratings kept, the whole rule still gains against the app's rule before the fade: +0.0052 [+0.0020, +0.0087] live and +0.0079 [+0.0058, +0.0100] in 2024 and 2026, overlap +0.18 [+0.13, +0.24] and +0.08 [+0.05, +0.12].
- The limit ran in a local build. The harness has no key for it.

Harness: `releaseage=true` next to `apprule=true`, with `releaseoffset`, `releasepower` and `importsize`. Without it the pages are the same to the byte.

## Limits

- The unread titles are AniList planning lists. They are longer than what people add to Maki, and planning a title on a list costs less than adding a series that then downloads. A Maki add may say more than this test gives it.
- Chapters read are unknown here, so every read is a finished one. In the app a series barely started weighs less, which leaves unread titles a larger part than in this test.
- The page-share table comes from pages without the fade and was not rebuilt.
- An import that runs past midnight UTC with under 20 titles on each side does not count as one.
- The page judge was not run.

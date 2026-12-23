# v23: unread titles fade by the day they were added (2026-12-23)

Scripts and grades are in `.artifacts/reco-nine/lane-seeds/` (local). Per-reader rows and pages stay local. Nothing was trained, tuning readers only, no confirm look yet. The benchmark is `eval-library-dated.py` (`v20-library-benchmark.md`).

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
- The date is the reader's own add (`AddedToLibraryAtUtc`), else the day the series came into the library (`Series.Added`). The weight of a recent add (1.5 falling to 1) stays and is what fades.
- Ages count from the newest read or add, not from today. A library imported in one day keeps equal weights. Once something newer is read or added, the whole import steps back together. A pause changes nothing.
- What was read keeps the weight it had.
- With a tracker list, `ReadTotal` holds the list to what the *faded* unread titles weigh (at least 20), so the list gains nothing on them. That keeps the owner's choice of v14 and was not measured.
- Recommended, the Home row and the whole-library part of Discover Weekly use it, and so do whole-library custom rails, the side lanes and the steering card on the Taste page. Series rails, Recent activity, Side interests, the weekly focus and the Taste page's groups and charts read the plain weights and are unchanged. The steering card can now show an old unread title among the ones below neutral, as "Added by you".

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

## Limits

- The unread titles are AniList planning lists. They are longer than what people add to Maki, and planning a title on a list costs less than adding a series that then downloads. A Maki add may say more than this test gives it.
- Chapters read are unknown here, so every read is a finished one. In the app a series barely started weighs less, which leaves unread titles a larger part than in this test.
- The page-share table comes from pages without the fade and was not rebuilt.
- The page judge was not run.

# v30: pages behind a genre or tag filter (2026-12-23)

Scripts and outputs are in `.artifacts/reco-nine/lane-seeds/` (`genre.py`, `gg.py`, `combo.py`, `ggc.py`, `filt.sh`, local), the rule in `research/recommender/2026-12-23-nine-hours/CONFIRM-7.md` (local). Per-reader rows and pages stay local.

## Result

- **The engine of v21 to v29 gains behind every group of genre and tag filters**, startN@40 31 to 61% higher than before it on tuning readers, with the same weights as an unfiltered page. Behind two filters at once it is 31 to 50%. Two readers' pages share more behind most groups: up to 1.5 points on small libraries and 0.7 on full shelves. Behind a genre since 2024 they share 1.1 points less on full shelves.
- **Not shipped: a larger factor share there** (0.85 of the reader model where whole shelves have 0.65). It failed its confirm look on one of its fourteen checks, by 0.0001. The code is on the local branch `feature/reco-filter-share`.

## Confirm look at share 0.85

Taken once, rule written before. 655 confirm readers at the unseen cutoff, 6,509 rows a shape, one row a reader and filter.

| filters | shelf | 0.65 | startN@40 | first ten | `passed` | overlap | rule for startN@40 |
|---|---|---|---|---|---|---|---|
| mid, narrow and tags | `full` | 0.1943 | +0.0045 [-0.0001, +0.0091] | +0.7 | -0.8 | 7.48 -0.38 | above 0: **fails** |
| | `small` | 0.1731 | +0.0102 [+0.0059, +0.0148] | +1.8 | -0.5 | 7.47 +0.26 | lower end at least -0.002 |
| wide | `full` | 0.0948 | +0.0014 [-0.0025, +0.0050] | -0.1 | -1.2 | 1.94 -0.27 | at least -0.002 |
| | `small` | 0.0845 | +0.0048 [+0.0015, +0.0078] | +1.9 | -0.7 | 2.05 +0.04 | the same |
| mid | `full` | 0.1979 | +0.0032 [-0.0022, +0.0091] | -0.8 | -1.2 | 5.49 -0.32 | the same |
| | `small` | 0.1785 | +0.0107 [+0.0047, +0.0167] | +1.1 | -0.7 | 5.53 +0.18 | the same |
| narrow | `full` | 0.2298 | +0.0026 [-0.0053, +0.0109] | +0.1 | -0.3 | 10.77 -0.48 | the same |
| | `small` | 0.2018 | +0.0115 [+0.0035, +0.0198] | +3.1 | -0.2 | 10.54 +0.40 | the same |
| tags | `full` | 0.2037 | +0.0052 [-0.0035, +0.0134] | +0.8 | -0.5 | 5.22 -0.29 | the same |
| | `small` | 0.1734 | +0.0120 [+0.0051, +0.0191] | +1.3 | -0.5 | 5.45 +0.16 | the same |

The limits on `passed` and overlap hold on both shapes. startN@40 goes down in no group, and small libraries gain clearly. The first-ten share is 0.8 and 0.1 points lower on full shelves for mid and wide genres, both intervals holding 0. On full shelves the narrow genres kept 18% of what they showed on tuning readers (+0.0143). Shipping it for small libraries only would be a choice made on these readers, so it needs new ones.

Fourteen settings, this one included, were tried on tuning readers. The grader also missed some Sci-Fi and tag starts (see Limits), and those can move the result by more than 0.0001, so read it as undecided, not as proof that 0.85 does nothing. The rule was missed all the same, and there is no second look.

## How it was measured

No earlier record covers these pages. One row is a reader and one filter: the whole shelf as seeds, the filter on the page, and only the starts it lets through (`filter_genres` and `filter_tag` in `--requests-jsonl`). A reader without such a start is left out. Readers count alike and are resampled with all their filters together, because one start counts behind several genres. Overlap is what two readers' pages share behind the same filter. 29 filters: Romance, Action, Comedy, Fantasy, Drama and Slice of Life (wide), Psychological, Mystery, Shoujo, Horror, Tragedy, Josei, Historical and Sci-Fi (mid), Boys Love, Girls Love, Sports, Martial Arts, Thriller, Gender Bender, Suspense, Gourmet and Music (narrow), and the tags Isekai, Reincarnation, Revenge, Time Travel, Survival and Tsundere.

## The new engine against the old one

Tuning readers, the unseen cutoff, held-out twin tables. "Before" is today's harness set to the engine and files of `dev` at `0fbf4900c`, not a build of that commit. The other side is this work at share 0.65. First ten, `passed` and overlap in points.

| filters | shelf | rows | before | startN@40 | a start in the first ten | `passed` | overlap |
|---|---|---|---|---|---|---|---|
| wide | `full` | 1,351 | 0.0636 | +0.0341 [+0.0260, +0.0426] | +6.6 | -3.0 | 1.57 +0.47 |
| | `small` | 1,351 | 0.0536 | +0.0326 [+0.0234, +0.0425] | +7.9 | -2.2 | 1.33 +0.80 |
| mid | `full` | 741 | 0.1414 | +0.0624 [+0.0442, +0.0812] | +8.4 | -3.2 | 4.95 +0.70 |
| | `small` | 741 | 0.1227 | +0.0583 [+0.0404, +0.0777] | +10.9 | -3.1 | 4.27 +1.30 |
| narrow | `full` | 399 | 0.1713 | +0.0722 [+0.0533, +0.0917] | +11.0 | -2.3 | 10.84 +0.07 |
| | `small` | 399 | 0.1596 | +0.0554 [+0.0321, +0.0799] | +11.8 | -2.3 | 9.14 +1.04 |
| tags | `full` | 636 | 0.1473 | +0.0564 [+0.0366, +0.0758] | +7.8 | -1.9 | 4.94 +0.41 |
| | `small` | 636 | 0.1308 | +0.0411 [+0.0245, +0.0580] | +6.6 | -1.6 | 4.46 +1.20 |
| twelve mid and narrow genres, 2024 and 2026 | `full` | 4,338 | 0.1805 | +0.0563 [+0.0479, +0.0654] | +8.5 | -1.5 | 7.57 -0.16 |

On `full` the estimate of every one of the 29 filters is above 0, though the intervals of Survival (+0.0027) and Music (+0.0563) hold 0. On `small`, Gourmet (31 rows) is the one estimate below 0, and its interval holds 0.

Pages behind a filter get more alike. On `small` that holds for every group. On `full` it holds for wide (+0.47 [+0.32, +0.62]), mid (+0.70 [+0.39, +1.08]) and tags (+0.41 [+0.14, +0.70]), and narrow genres are level.

### Two filters at once

The same comparison with a genre and one more filter. "Genre" is each of Romance, Action, Fantasy, Comedy and Drama in turn; the pairs are Romance with Comedy, Fantasy and Drama, Action with Fantasy, and Drama with Psychological. Case is ignored here, and every pick on both sides passes both filters.

| filters | shelf | rows | before | startN@40 | a start in the first ten | `passed` | overlap |
|---|---|---|---|---|---|---|---|
| genre and manhwa | `full` | 620 | 0.1068 | +0.0415 [+0.0275, +0.0559] | +8.4 | -1.8 | 4.16 +0.73 |
| | `small` | 620 | 0.0944 | +0.0440 [+0.0288, +0.0591] | +11.5 | -1.3 | 3.37 +1.54 |
| genre and since 2024 | `full` | 785 | 0.1015 | +0.0430 [+0.0319, +0.0542] | +9.1 | +0.1 | 5.90 -1.07 |
| | `small` | 785 | 0.1037 | +0.0318 [+0.0190, +0.0447] | +6.8 | -0.1 | 5.34 -0.17 |
| genre and completed | `full` | 695 | 0.0511 | +0.0171 [+0.0073, +0.0274] | +1.7 | -3.7 | 1.73 +0.14 |
| | `small` | 695 | 0.0462 | +0.0178 [+0.0071, +0.0297] | +3.5 | -2.8 | 1.39 +0.50 |
| two genres | `full` | 819 | 0.0928 | +0.0347 [+0.0235, +0.0460] | +7.7 | -3.0 | 2.63 +0.57 |
| | `small` | 819 | 0.0765 | +0.0381 [+0.0277, +0.0490] | +7.2 | -2.6 | 2.22 +1.13 |

The estimate is above 0 for all 20 pairs of filters on both shapes. Three intervals hold 0: Action with manhwa on `full`, and Action with completed on both.

Overlap rises behind manhwa and behind two genres on both shapes, most for Romance with manhwa on `small` (+2.05). Behind completed it rises on `small` only. Since 2024 it falls on `full` (-1.07 [-1.32, -0.80]) and is level on `small`.

## Share 0.85 against 0.65 on tuning readers

| filters | shelf | 0.65 | startN@40 | `passed` | overlap |
|---|---|---|---|---|---|
| wide | `full` | 0.0977 | -0.0004 [-0.0060, +0.0047] | -1.3 | 2.04 -0.28 |
| | `small` | 0.0862 | +0.0039 [-0.0005, +0.0086] | -0.5 | 2.13 +0.11 |
| mid | `full` | 0.2059 | +0.0066 [+0.0006, +0.0131] | -1.1 | 5.55 -0.37 |
| | `small` | 0.1828 | +0.0112 [+0.0023, +0.0214] | -0.9 | 5.52 +0.24 |
| narrow | `full` | 0.2434 | +0.0143 [+0.0041, +0.0255] | -0.4 | 10.91 -0.41 |
| | `small` | 0.2150 | +0.0191 [+0.0070, +0.0307] | +0.1 | 10.18 +0.36 |
| tags | `full` | 0.2009 | +0.0036 [-0.0048, +0.0123] | -0.6 | 5.37 -0.40 |
| | `small` | 0.1703 | +0.0036 [-0.0052, +0.0127] | -0.4 | 5.68 +0.09 |
| twelve genres, 2024 and 2026 | `full` | 0.2368 | +0.0023 [-0.0014, +0.0061] | -0.8 | 7.40 -0.52 |

At the cutoffs the crowd files already know, it is level on starts and takes 0.5 points of overlap.

### Type, status and year filters

| filter | shelf | rows | 0.65 | startN@40 | `passed` | overlap |
|---|---|---|---|---|---|---|
| manga | `full` | 257 | 0.0694 | -0.0053 [-0.0138, +0.0018] | -1.5 | 1.58 -0.21 |
| manhwa | `full` | 163 | 0.1132 | +0.0040 [-0.0046, +0.0129] | -0.6 | 3.06 -0.47 |
| | `small` | 163 | 0.1133 | +0.0017 [-0.0102, +0.0120] | -0.1 | 3.10 +0.09 |
| manhua | `full` | 43 | 0.1519 | +0.0089 [-0.0042, +0.0232] | 0.0 | 7.27 +0.11 |
| completed | `full` | 213 | 0.0489 | +0.0021 [-0.0038, +0.0081] | -1.1 | 1.23 -0.09 |
| | `small` | 213 | 0.0439 | +0.0026 [-0.0028, +0.0082] | -0.5 | 1.16 +0.15 |
| since 2024 | `full` | 215 | 0.1067 | +0.0029 [-0.0046, +0.0111] | +0.1 | 3.00 -0.56 |
| | `small` | 215 | 0.0997 | -0.0006 [-0.0095, +0.0071] | -0.1 | 3.22 -0.25 |

No interval leaves 0 and manga leans down. These filters let through a large part of the catalogue, so the page is close to the unfiltered one. The candidate was cut down to genres and tags after seeing this, before the confirm look.

### Tried and left out

Tuning readers, narrow genres, `full`, 399 rows, against share 0.65 and reader model weight 16:

| setting | startN@40 | overlap |
|---|---|---|
| share 0.45 | -0.0135 [-0.0209, -0.0071] | +0.41 |
| share 0.95 | +0.0070 [-0.0100, +0.0236] | -0.74 |
| reader model weight 8 | -0.0046 [-0.0099, +0.0005] | -0.22 |
| weight 32, 64, 200 | -0.0001, -0.0010, +0.0002 | +0.32 to +0.66 |
| page-share penalty 8, 16 | -0.0002, -0.0003 | -0.07, -0.12 |
| shelf titles that pass the filter count 2 times as much | -0.0061 [-0.0149, +0.0019] | +0.06 |
| 5 times as much | -0.0156 [-0.0292, -0.0022] | -0.18 |
| 20 times as much, and share 0.85 | -0.0209 [-0.0398, -0.0027] | -0.99 |

**No strength gained.** At share 0.65, 5 times loses and the interval at 2 times holds 0. At share 0.85, only 20 times clearly loses: measured against that share without a boost, they give -0.0013 [-0.0087, +0.0064] at 2 times, -0.0083 [-0.0205, +0.0036] at 5 and -0.0352 [-0.0535, -0.0185] at 20. Wide and mid genres, tags and small libraries were not tried.

## Does the shelf decide the share?

Share 0.85 against 0.65, mid and narrow genres and tags together, `full`, tuning readers in thirds (`size.py`, `cover.py`). startN@40:

| cut by | lowest third | middle | highest third | lowest less highest |
|---|---|---|---|---|
| titles on the shelf | +0.0069 | +0.0076 | +0.0053 | +0.0016 [-0.0105, +0.0149] |
| titles the reader table has a row for | +0.0067 | +0.0100 | +0.0032 | +0.0036 [-0.0088, +0.0168] |
| share of the shelf with a row | +0.0111 | +0.0027 | +0.0061 | +0.0050 [-0.0081, +0.0195] |

No cut shows a steady trend on either shape. On `small`, the middle third by share of the shelf with a row gains more than the lowest (+0.0190 against -0.0028), but `full` leans the other way. The intervals are two to four times as wide as the whole effect, so a dependence on the shelf is not shown, not ruled out. Nothing here supports a rule for small shelves only, so the next look should take 0.85 as it is.

With the spread of the look above, an effect of +0.005 needs a cohort of about 1,130 readers for 80% power and 1,520 for 90%, and an effect of +0.0045 about 1,400 and 1,870. That look had 655, of whom 607 had such a start.

## The share without a filter

`EaseTuning.FactorShare` came from the stand-in and had not been tried at other values in the engine on the final file. Two higher shares were. Tuning readers, 0.75 against 0.65:

| shelf | cutoff | rows | 0.65 | startN@40 | `passed` | overlap |
|---|---|---|---|---|---|---|
| `full` | unseen | 314 | 0.0685 | +0.0022 [-0.0007, +0.0055] | -0.4 | -0.10 |
| | 2024 and 2026 | 800 | 0.1075 | +0.0010 [-0.0004, +0.0025] | -0.5 | -0.06 |
| `small` | unseen | 314 | 0.0597 | +0.0037 [+0.0006, +0.0081] | -0.3 | +0.01 |
| | 2024 and 2026 | 800 | 0.1035 | +0.0025 [+0.0008, +0.0042] | -0.2 | +0.01 |
| `reads` | unseen | 314 | 0.0687 | 0.0000 [-0.0028, +0.0027] | -0.3 | -0.08 |
| `nodates` | unseen | 314 | 0.0507 | -0.0021 [-0.0044, -0.0001] | -0.8 | -0.11 |

0.85 at the unseen cutoff: `full` -0.0017 [-0.0086, +0.0045], `small` +0.0037 [-0.0008, +0.0088]. In 2026, `small` +0.0035 [+0.0003, +0.0069]. **0.65 stays.** 0.75 helps small shelves, costs a little where dates are missing, and no confirm readers are left to settle it.

## Limits

- The whole shelf is the seeds. Rules with several terms, three filters together, and custom rails and Discover Weekly with a saved filter were not measured. Share 0.85 was only tried behind one filter at a time.
- **The share 0.85 numbers, tuning and confirm, come from a grader that missed some titles.** It compared genre names exactly where the engine ignores case (the catalogue has 6,298 "Sci-Fi" and 4,224 "Sci-fi" titles; no other genre here has two spellings), and it read tags from the catalogue where the engine reads its own `series_tags`. On tuning readers that left out 51 of 153 Sci-Fi starts and 60 of 1,765 tag starts, and counted 17 tag starts the engine does not. The mid and tag rows of the first table and all pairs are graded with this fixed; the yearly row is not. The fix is small there: mid `full` was +0.0653 before it, tags `full` +0.0548. For share 0.85, the mid genres graded again with case ignored give +0.0064 [+0.0003, +0.0129] on `full` for +0.0066, and +0.0109 [+0.0021, +0.0210] on `small` for +0.0112.
- The genres are those of the catalogue today, not at the cutoff.
- The comparison with the old engine is on tuning readers only.
- No page was judged by a person or a model.

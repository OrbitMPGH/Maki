# v28: Discover Weekly takes its focus picks in the reader's own order (2026-12-23)

Scripts and outputs are in `.artifacts/reco-nine/lane-lead/weekly/` (local), the rule in `research/recommender/2026-12-23-nine-hours/CONFIRM-6.md` (local). Per-reader rows and pages stay local.

## Result

**Shipped** (`DiscoverWeeklySelector` version 2, `InOwnOrder`). Three of the five weekly picks come from the week's focus ranking and from outside the whole-shelf top 200. Until now a slot took the first such title the focus ranked. On tuning readers the reader's own ranking put half of those below place 439, and a quarter of them (25.3%) nowhere in its first 1,000. Now the first 80 of the focus from outside the top 200 are sorted by their place in the whole-shelf ranking. A place that held a title with the week's theme keeps one, because the week names that theme. Slots, first page, the outside set, evidence for the wildcard and the rests are unchanged, and so are weeks already stored.

## Confirm look

Taken once, rule written before. 1,800 confirm readers, four weeks each, 10,612 issues, resampled by reader.

| | today | difference | rule |
|---|---|---|---|
| starts per issue | 0.1699 | +0.0104 [+0.0048, +0.0164] | above 0 |
| starts among the focus picks | 0.0683 | +0.0105 [+0.0048, +0.0165] | above 0 |
| novelty gain per issue | 0.0548 | +0.0044 [+0.0025, +0.0063] | above 0 |
| starts among the shelf picks | 0.1015 | -0.0001 [-0.0006, +0.0005] | lower end at least -0.005 |
| top 1,000 titles, points | 30.8 | -0.43 [-0.83, -0.03] | upper end at most +0.5 |
| what two readers share, points | 0.74 | -0.11 [-0.13, -0.10] | upper end at most +0.1 |
| focus picks with the week's theme, points | 66.0 | -0.19 [-0.47, +0.12] | lower end at least -1.5 |
| picks outside the top 200 | 60% | 60% | down by at most 1 point |
| focus picks from beyond place 80 of the focus | 0.4% | 0.4% | up by at most 1 point |

One more start for about every hundred issues. The mean place of a focus pick goes from 11 to 38 in the focus and from 541 to 276 in the whole shelf, where a title outside its 1,000 counts as 1,001. On tuning readers the median goes from 439 to 234 and the share outside the 1,000 from 25.3% to 1.6%.

## Tuning

841 readers, 4,880 issues, today 0.1677 starts per issue. Difference in starts per issue, points for the rest.

| arm | starts | top 1,000 | theme | outside 200 | overlap |
|---|---|---|---|---|---|
| own order, first 40, theme held | +0.0131 [+0.0040, +0.0221] | +0.42 [-0.09, +0.87] | -0.5 | 60% | -0.06 |
| **first 80, theme held** | +0.0165 [+0.0058, +0.0276] | -0.45 [-1.08, +0.14] | -0.2 | 60% | -0.11 |
| first 120, theme held | +0.0174 [+0.0077, +0.0288] | -0.99 | 0.0 | 60% | -0.14 |
| first 80, theme not held | +0.0177 [+0.0076, +0.0284] | -0.44 | **-9.6** | 60% | -0.12 |
| first 80, titles with the theme only | +0.0098 [+0.0009, +0.0198] | -0.53 | +33.3 | 60% | -0.02 |
| theme first, focus order (control) | -0.0031 [-0.0080, +0.0022] | -0.42 | +33.3 | 60% | +0.07 |
| outside the top 100 instead, focus order | +0.0177 [+0.0113, +0.0239] | **+2.41** | | 38% | +0.06 |
| outside the top 80, own order in the first 40 | +0.0621 [+0.0499, +0.0760] | **+3.71** | | 9% | +0.03 |
| all five from the shelf below the page | +0.0801 [+0.0660, +0.0933] | -2.13 | | 0% | -0.19 |
| all five from the focus | -0.0678 [-0.0797, -0.0568] | +0.51 | 0.0 | 100% | +0.25 |

- **The set of 200 is what the variety costs.** Five picks a week from just below the page would find half as many starts again. That is the next stretch of Recommended, which the week is there to go beyond, so the set stays.
- At 120, 28% of the focus picks come from beyond place 80 of the focus.
- 30 arms were tried, so the tuning gain leans high. On confirm readers 63% of it was left.

## How it was measured

`build-small-row-requests.cs` writes the app's own focus groups for dated readers, four weeks each, and `eval-reco-labels.cs` scores them 160 deep and the whole shelf 1,000 deep on the engine of v23 to v25. The selector was replayed on those lists, weeks in order, with franchises and works of earlier weeks resting. The app's selector gives the same 8,000 picks as the replay on 1,600 issues of 400 tuning rows. That covers the order, the slots, creators and franchises resting, and not how the app finds a title's theme or evidence.

Limits:

- Every issue in the test had a theme. A week without one (no two titles of the group share a story tag) sorts the first 80 freely, which is the "theme not held" row above. It has a test in the app and no measurement of its own.
- The pages were scored with the co-read table, factors and page share of this stack. Until those are published the rows run at lower weights (v24), and the gain there was not measured. Saved seeds and filters were not measured either.
- All four weeks of a reader count the same later starts, so this is what four weeks turn up and not a forecast of the next week.
- The rows are at cutoffs the crowd files already know something about. No row at the unseen cutoff of v20 was graded: 314 tuning readers are too few for five picks.
- Left out in both arms: the closeness test on premises, the evidence a wildcard needs, alternate editions, titles seen on other surfaces and the second focus of a short week.
- These confirm readers had been read once before for this row, for the engine's weight (v24).

## Cost

None. Both rankings were there already, 1,000 and 160 deep.

# v13: whole-shelf pages follow recent reading (2026-12-22)

Working files: `.artifacts/reco-recency/`. Per-reader pages stay local. No reserve look, no paid judge, nothing trained on the dated lists: they only chose one half-life. The ranker and the page-share table are the shipped ones.

## Result

ACCEPT on the one confirm look (1,825 readers). The owner chose to ship it, so the rule is on (`TasteTuning.ShelfHalfLifeDays = 180`); 0 turns it off.

| startN@40 against today's app weights | dev (863 readers) | confirm (1,825 readers) |
|---|---|---|
| mean of the two cohorts | +0.0208 [+0.0167, +0.0251] | **+0.0197 [+0.0170, +0.0226]** |
| `global` | 0.0587 to 0.0845 | 0.0587 to 0.0853, +0.0265 [+0.0221, +0.0313] |
| `reader80` | 0.0700 to 0.0857 | 0.0682 to 0.0812, +0.0130 [+0.0106, +0.0153] |
| no shared franchise or creator | +0.0174 [+0.0142, +0.0211] | +0.0149 [+0.0128, +0.0172] |
| older releases | +0.0195 [+0.0152, +0.0240] | +0.0158 [+0.0131, +0.0185] |
| niche / middle / mainstream shelves | +0.0191 / +0.0254 / +0.0178 | +0.0207 / +0.0240 / +0.0145 |
| `passed` | -3.40 pp [-4.16, -2.66] | -2.83 pp [-3.32, -2.35] |
| `overlap` | -0.068 pp [-0.127, -0.010] | -0.065 pp [-0.098, -0.033] |
| readers with a start in the first ten | 40.3% to 49.1% | 40.6% to 49.0% |

The equal-weight `readN@40` guard was not run. A seed-weight change cannot move it: both arms carry the same engine record and that guard weighs every seed equally.

**Confirm was not untouched for this idea.** The 2026-12-22 probes that suggested recency weights read these readers first. The full-engine probe (+0.0197 for a 365-day half-life) used 450 `global` readers, of whom 287 are among the 1,825 graded on confirm (267 of the 900 in `global`). An offline probe with the EASE table alone read 1,677 `global` readers, so probably nearly all of that cohort. The direction was therefore known on confirm; the 180 days, the undated scale and the final rule were chosen on dev alone. This was one look with the frozen candidate, and it was not repeated without the 287.

## The rule

`TasteWeights.ForShelf`, for requests without chosen seeds (Recommended, the Home row, whole-library Discover Weekly and custom rails):

- A read series halves in weight for every 180 days between its last read and the reader's newest read. There is no floor. The previous rule (240 days, floor 0.5) could not take more than half of a series' reading evidence away.
- Rated series age too. Before, a rating switched age off.
- A series read at an unknown time (bulk marks, a Completed status alone) keeps 0.1. With no dated read at all, every weight stays as it was.
- The read series together keep the weight they had. Unread series, and liked or anime seeds without reading, are untouched. How much those should steer was not measured: the dated lists have no unread seeds.
- Series page rails, the side interest and recent activity rails, and any request with chosen seeds keep the plain weights. The side tastes listed on the Taste page read the new ones, because they show what the recommender tops up.

## Dev sweep

startN@40 against the app rule, page-share table unchanged unless said:

| arm | startN@40 | dev guards |
|---|---|---|
| 730 days | +0.0097 [+0.0078, +0.0117] | `overlap` fails |
| 365 days | +0.0169 [+0.0136, +0.0205] | `overlap` fails |
| 365 days, floor 0.25 | +0.0091 [+0.0074, +0.0110] | `overlap` fails |
| **180 days** | +0.0218 [+0.0177, +0.0264] | pass |
| 90 days | +0.0204 [+0.0158, +0.0255] | pass, weaker on older releases and mainstream shelves |
| by rank, halving every 20 titles | +0.0196 [+0.0161, +0.0233] | pass |
| 180 days, rebuilt page-share table | +0.0209 [+0.0169, +0.0255] | pass, `overlap` -0.166 pp |
| 180 days through the app function (frozen) | +0.0208 | pass |

- The app function shares about 38.5 of 40 titles with the plain 180-day arm. It rounds weights to 0.01, so for about a quarter of readers a few old seeds round to 0, which also moves the shelf's median year in the ranker.
- **Page-share table: not rebuilt.** A table should come from pages like the ones it corrects, but recency-weighted pages can only be made from the dated lists, which are evaluation-only, so that table could never ship. It was built once to check (2,122 pages, readers outside every graded set). It scored -0.0009 [-0.0019, +0.0001] against the shipped table.
- **Ratings have to age.** With 30% of seeds held at one weight, as a rating did, the gain over the same baseline was +0.0073 instead of +0.0238. Real ratings cannot be used here, because the snapshot scores can postdate the cutoff.

## Libraries with few read dates

Dev, dates hidden from both arms:

| undated series keep | half hidden at random | everything older than 100 days hidden |
|---|---|---|
| 0.55 | +0.0060 [+0.0037, +0.0082] | -0.0012 [-0.0019, -0.0006] |
| 0.25 | +0.0121 [+0.0095, +0.0149] | +0.0062 [+0.0045, +0.0081], `passed` fails |
| **0.1** | +0.0147 [+0.0112, +0.0184] | +0.0114 [+0.0083, +0.0147] |

So on dev a few dated titles carrying much of the page still helped, when the dated titles are the recent ones.

The `.simulated` library, run on a private copy through `RecommendationService` with the shipped ranker, first 40 titles:

| | as it is | copy with every unread series marked Completed |
|---|---|---|
| seeds: dated / read without a date / unread | 21 / 0 / 100 | 21 / 95 / 5 |
| weight held by the dated seeds | 17.5% to 17.6% | 16.1% to 51.4% |
| weight held by the five heaviest seeds | 6.0% to 6.0% | 5.5% to 16.0% |
| titles changed, of 40 / 20 / 10 | 1 / 1 / 1 | 16 / 9 / 6 |

- As it is, almost nothing changes: its undated series are unread, not read at an unknown time, so they keep their weight, and its 21 dated seeds were read fairly close together.
- The marked copy is the hard case, a reader who bulk-marks an old library and then starts reading in Maki. Two fifths of the page changes and it narrows toward the recent titles. Genres with at least two titles all stay (Action 14 to 9, Drama 21 to 14, Fantasy 11 to 7, Mystery 5 to 2, Psychological 5 to 2, manhwa 13 to 8); Martial Arts goes from 1 to 0. Romance grows from 27 to 31.
- No library with real long-term dates in Maki was available, so the size of the change for a reader with years of dated reading is only known from the AniList lists.

## A reader who pauses

Ages count from the newest read, not from today, so a pause leaves the read series in the same proportions to each other: the page keeps following what was read last. The read total is still the sum of the plain weights, which fade with today's date, so over a long pause read series lose a little against unread ones. The shift comes with the first series read afterwards. Everything from before the pause is then a year older beside it and drops to about a quarter of its former weight relative to the new series. The read total stays the same, so one new series can hold a large share of it until more is read. No dated test covers that moment on its own.

The tuning side holds some readers whose weight sits on few titles (`concentration.py`, 1,254 rows over both cohorts, shares by the plain decay):

| share of the read weight on the heaviest series | rows | startN@40 gain |
|---|---|---|
| under 10% | 1,045 | +0.0208 [+0.0174, +0.0243] |
| 10% to 20% | 137 | +0.0153 [+0.0017, +0.0282] |
| 20% to 30% | 36 | -0.0065 [-0.0365, +0.0190] |
| 30% to 50% | 29 | -0.0037 [-0.0362, +0.0308] |
| over 50% | 7 | too few |

Above a fifth the gain is unproven either way. There is no cap on one series' share: adding one after the confirm look would ship a rule that look did not grade. A cap near 20% was the candidate to test next, and it would change about 6% of these pages. It was tested on readers back from a pause and gave no gain (`v17-series-cap.md`).

## Not checked

- The page judge was not run, so whether an LLM or a person prefers these pages is unknown.
- startN@40 rewards the next title. It does not see whether readers miss their older tastes over months.
- The dated lists hold no chapter counts or usable ratings from before the cutoff, so every dated read counts as finished and unrated.

## The baseline moved with it

`eval-dated-decision.py` now takes `dateshelf=180` as the app's weights (`APP_WEIGHTS`), so both arms of a later candidate need it. Pages scored with `seedweights=dates` before this are refused as a baseline and have to be scored again.

## Harness keys

`dateshelf=<days>` runs the app function. `datedecay=<days>` (with `datefloor`) and `daterank=<titles>` are plain curves. `undatedshare`, `undatedolder` and `undatedweight` hide dates, `keepshare` and `keepweight` hold some seeds at one weight. All need `--weighting-change` on the candidate.

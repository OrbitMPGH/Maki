# v15: newer weights for the rows built from a few titles (2026-12-22)

Working files: `.artifacts/reco-small-rows/` (`PROTOCOL.md` holds the rule as frozen). Per-reader rows and pages stay local. No training, no reserve readers, no page judge, no confirm look.

The numbers are from the run after the review of PR #380. That run takes relations released after the cutoff out of the front of Recent activity (97 of 2,066 cards on released titles, 48 of 2,382 on all), leaves the shelf's relations out of the Recommended page it is compared with, does not grade a second Side interests row on what the first one already found, and measures the weekly repeats on every week shown. No verdict changed. The rule was not touched.

The grader has changed for Side interests since (`v16-side-interests.md`): both rows keep all of their starts as targets, and the tuning side reads starts outside the top 1,000 by their mean. A rerun of these pages gives slightly different numbers for that row than the ones below.

## Result

Nothing shipped from this round. Side interests was measured again later that day on full shelves and does use `shelf` now (`v16-side-interests.md`). Recent activity and Discover Weekly's focus keep the default weights without eligible normalisation (`weights: null` whenever a request carries `SeedIds`).

| row | best arm | startN, released titles, tuning readers | readers | why it stops |
|---|---|---|---|---|
| Recent activity | `shelf` | +0.0016 [+0.0005, +0.0027] | 841 | under +0.0020, and the row repeats the Recommended page 2.3 points more |
| Side interests | `shelf` | +0.0015 [-0.0028, +0.0057] | 657 | under +0.0020, and too noisy to call either way |
| Weekly focus, whole list | `shelf` | +0.0013 [+0.0008, +0.0017] | 841 | under +0.0020, and the list repeats the Recommended page 1.0 point more |
| Weekly focus, outside the top 200 | `shelf` | +0.0003 [-0.0001, +0.0007] | 831 | the part its picks come from does not move |

- Recent activity: the gain is clear of zero but small, and there is no clear gain outside the first Recommended page. With that page taken out of both the row and the starts, `shelf` is +0.0003 [-0.0009, +0.0016] and `elig` -0.0001 [-0.0006, +0.0004] (840 readers). This split was added after the verdicts and decided nothing.
- Weekly focus: a measured negative. Every interval ends below +0.0020. For Recent activity `elig` does too, but `shelf` reaches +0.0027, so a gain just over the bar is not ruled out there. It fails on repeats either way.
- Side interests: no result. A gain as large as +0.0057 or a loss as large as -0.0028 would look the same. Readers whose whole shelf is known look better (see "Readers with a cut shelf").

## Arms

| name | weights | eligible normalisation |
|---|---|---|
| `legacyblend` | defaults, what the app sends today | off |
| `elig` | defaults | on |
| `shelf` | `Weights.PersonalShelf` | on |

No arm was added later. The ranker is off in all three, as it is in the app for seeded requests. All arms read one page-share table, the fold-clean twin of the blend's. `legacyblend` with every weight written out gives the same pages byte for byte.

## Requests

`build-small-row-requests.cs` calls the app's own code on the dated cohorts of `v12`, at each reader's cutoff. Fold-0 channels, seed weights as the app gives them (`seedweights=dates`). A second set holds only titles released by the cutoff, as candidates and as starts.

| row | seeds | what is graded |
|---|---|---|
| Recent activity | 6 latest reads | 40 cards, up to 6 relations in front (1.6 on average) |
| Side interests | titles sharing a core story tag, up to 2 interests | 20 cards from a pool of 80 filtered to the tag, the second row without the first one's cards |
| Weekly focus | up to 4 titles sharing a tag | the 160 the selector reads, over four weeks with the history fed back |

A fourth set of requests, `whole`, asks for the Recommended page itself with the shelf and its relations left out, as the app does. It is only what the rows are compared with.

| tuning readers | `global` | `reader80` | requests, side / weekly |
|---|---|---|---|
| released titles | 391 | 829 | 781 + 1,658 / 1,564 + 3,316 |
| all titles | 402 | 852 | 803 + 1,704 / 1,608 + 3,408 |

A reader needs three later starts to count. The few readers without a released-titles page are left out of both views, so both are graded on the same 841 different readers. Side interests can only be graded on readers who later started something with the tag: 657 on released titles (248 and 612 per cohort), 671 on all titles.

## What each set can detect

Half-width of the 95% interval on startN, released titles, and the difference found four times out of five:

| row | `elig` | `shelf` |
|---|---|---|
| Recent activity | 0.0006, 0.0008 | 0.0011, 0.0015 |
| Side interests | 0.0032, 0.0045 | 0.0042, 0.0060 |
| Weekly focus, whole list | 0.0002, 0.0003 | 0.0004, 0.0006 |
| Weekly focus, outside the top 200 | 0.0002, 0.0002 | 0.0004, 0.0006 |

## Rule

Frozen before any graded difference was read. Already seen by then: interval widths for Recent activity and Side interests, the harness's summary for a 40-row pilot of each row, and its summary for Recent activity on `global` (nDCG@40 0.083, 0.084, 0.085, without novelty weights or relations).

| check | bound |
|---|---|
| startN at the row's length, released titles | at least +0.0020; on confirm the interval also above 0 |
| the same, all titles | the same |
| both cohorts | not down, in both views |
| startN on starts outside the top 1,000 titles | lower bound at least -0.0020 |
| top-1k share of the row, and of its first ten | upper bound at most +0.5 points |
| page overlap between readers | upper bound at most +0.05 points |
| share of the row on the first Recommended page | upper bound at most +1.0 points |

The weekly focus must meet the first line on the whole list and on the part outside the whole-shelf top 200. Its last check is the share of the list inside that top 200, and its fame and overlap are read off the first ten titles outside it. The better passing arm would get one confirm look per row. The Recommended page is the shipped one: ranker and 180-day seed halving.

## Numbers

Difference against `legacyblend` on tuning readers. Shares and overlap in points. **Bold** fails.

| check | recent `elig` | recent `shelf` | side `elig` | side `shelf` | weekly `elig` | weekly `shelf` |
|---|---|---|---|---|---|---|
| startN today | 0.0595 | 0.0595 | 0.0851 | 0.0851 | 0.0653 | 0.0653 |
| startN, released | **+0.0007 [+0.0002, +0.0013]** | **+0.0016 [+0.0005, +0.0027]** | **+0.0011 [-0.0023, +0.0043]** | **+0.0015 [-0.0028, +0.0057]** | **+0.0003 [+0.0001, +0.0004]** | **+0.0013 [+0.0008, +0.0017]** |
| `global`, `reader80` | +0.0012, +0.0002 | +0.0023, +0.0008 | **-0.0005**, +0.0026 | **-0.0010**, +0.0041 | +0.0003, +0.0002 | +0.0015, +0.0010 |
| startN, all titles | **+0.0006 [+0.0001, +0.0011]** | **+0.0013 [+0.0003, +0.0023]** | **+0.0009 [-0.0023, +0.0039]** | **+0.0014 [-0.0028, +0.0055]** | **+0.0003 [+0.0001, +0.0004]** | **+0.0014 [+0.0010, +0.0018]** |
| outside top 200, released | | | | | **+0.0001 [-0.0001, +0.0002]** | **+0.0003 [-0.0001, +0.0007]** |
| outside top 200, all titles | | | | | **+0.0002 [-0.0000, +0.0004]** | **+0.0008 [+0.0004, +0.0012]** |
| starts outside top 1k | +0.0005 [-0.0000, +0.0011] | +0.0018 [+0.0009, +0.0028] | **-0.0008 [-0.0052, +0.0031]** | **-0.0008 [-0.0061, +0.0040]** | +0.0002 [+0.0000, +0.0003] | +0.0014 [+0.0010, +0.0018] |
| top-1k share | +0.13 [+0.02, +0.24] | -1.16 [-1.39, -0.94] | **+0.41 [+0.30, +0.53]** | -0.15 [-0.34, +0.04] | +0.17 [+0.06, +0.27] | -1.06 [-1.29, -0.83] |
| top-1k share, first ten | +0.12 [-0.13, +0.36] | -0.73 [-1.10, -0.38] | **+0.38 [+0.17, +0.60]** | -0.14 [-0.44, +0.16] | the same | the same |
| overlap | 0.00 | -0.07 [-0.09, -0.05] | +0.01 [+0.00, +0.02] | -0.08 [-0.11, -0.06] | -0.01 [-0.02, -0.01] | -0.17 [-0.19, -0.15] |
| on the Recommended page | **+0.98 [+0.83, +1.15]** | **+2.32 [+2.08, +2.59]** | +0.06 [+0.02, +0.09] | +0.09 [+0.04, +0.15] | +0.15 [+0.13, +0.17] | **+1.01 [+0.95, +1.07]** |

- Today 31.2% of Recent activity, 3.2% of Side interests and 28.8% of the weekly list (against the top 200) is on the Recommended page.
- The first ten cards, beside the rule: the share of readers with a start there does not move on any row (recent `shelf` +0.2 points [-1.1, +1.5], side `shelf` -0.4 [-1.8, +0.9], weekly list `shelf` +0.1 [-0.5, +0.7]). StartN over the first ten rises a little with `shelf` on Recent activity, +0.0012 [+0.0000, +0.0023], and on the weekly list, +0.0010 [+0.0004, +0.0016], and is flat on Side interests, +0.0010 [-0.0038, +0.0060].
- `shelf` does show fewer top-1k titles and less overlap between readers on Recent activity and the weekly list. That was a guard here, not a goal, so it does not carry an arm.

## Readers with a cut shelf

The dated cohorts keep the 300 titles a reader started last. 123 of the 391 `global` readers and 177 of the 829 `reader80` readers have more, so the rows pick their seeds from part of the shelf. Everything they had read is still left out of the page. Taking them out (`--uncapped`) leaves 684 different readers. This was checked after the verdicts and is not the frozen rule.

| row | arm | startN, released | startN, all titles | checks it fails |
|---|---|---|---|---|
| Recent activity | `elig` | +0.0006 [-0.0001, +0.0013] | +0.0005 [-0.0002, +0.0011] | startN, repeats |
| Recent activity | `shelf` | +0.0014 [+0.0001, +0.0028] | +0.0010 [-0.0003, +0.0023] | startN, repeats |
| Side interests | `elig` | +0.0040 [+0.0011, +0.0073] | +0.0036 [+0.0008, +0.0069] | top-1k share, +0.55 points [+0.41, +0.69], and its first ten |
| Side interests | `shelf` | +0.0049 [+0.0003, +0.0097] | +0.0044 [+0.0000, +0.0089] | starts outside the top 1k, +0.0020 [-0.0034, +0.0074] |
| Weekly focus | `elig` | +0.0002 [+0.0000, +0.0004] | +0.0002 [+0.0000, +0.0004] | startN |
| Weekly focus | `shelf` | +0.0010 [+0.0005, +0.0016] | +0.0012 [+0.0007, +0.0017] | startN, repeats |

Recent activity and the weekly focus read the same. Side interests is over the bar in both cohorts (519 readers), though both arms still fail a check and the hit rate in the first ten does not rise (`elig` -0.5 points [-1.8, +0.8], `shelf` -1.2 [-2.7, +0.2]). A group picked after the fact is a lead, not a pass.

## Limits

- The cohorts keep at most 300 titles a reader (see above).
- Only the tuning third was read, so none of these intervals is confirmed.
- AniList gives a current title only a start date, so "latest read" is the latest start or finish. Paused and dropped statuses and ratings at the cutoff are unknown and unused.
- The reader's content-rating filter is not applied. Other editions of a left-out relation are left out too.
- The weekly focus is simulated from a shelf that does not change over the four weeks. The alternate focus and the selector's own exclusions are not simulated, so the 160-title list is graded, not the picks.
- The Recommended page was scored on released titles only. In the all-titles view an unreleased title therefore always counts as outside the top 200, which flatters that line.
- Seeded custom rails, chosen seeds on the Recommended tab and `TasteInsightsService` use the same default weights and were not measured. Nothing here speaks for or against changing them.

## If this is opened again

- Recent activity needs a change that finds titles the Recommended page does not. Moving its weights toward that page's weights cannot do that.
- Side interests was measured again on full shelves with a rule written first, and `shelf` was accepted: `v16-side-interests.md`.

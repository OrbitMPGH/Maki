# v17: a cap on one series' share of the read weight (2026-12-23)

The rule as written, the scripts and the grades are in `research/recommender/2026-12-23-series-cap/` (local). Per-reader rows and pages stay local. No training, no reserve readers, no page judge, no confirm look.

## Result

Nothing ships. Whole-shelf requests stay without a cap, except the 25% one that runs when a tracker list takes part (`TasteTuning.ShelfMaxShare`).

- 20%, the candidate `v13-recency-seeds.md` left open, gives no measurable gain: +0.0006 [-0.0042, +0.0052].
- 25% has the best mean, +0.0023 [-0.0010, +0.0056], but its pages show more famous titles the reader had passed over and are more alike between readers. It fails both guards.
- Tighter caps gain nothing. At 10% starts without a shared franchise or creator drop by 0.0076 [0.0019, 0.0136]. At 15% no loss is certain.

## Readers

On the standard dated cohorts one title holds a fifth of the read weight for only 24 to 78 readers a side, too few to grade. `eval-temporal.py prepare --mode returning` cuts each reader's list on a day when a title does, mostly the first read after a pause, and grades the new starts of the year after. The other conditions are the usual ones (15 titles read, 8 reading days, 3 new starts).

| | tuning | confirm (not scored) |
|---|---|---|
| readers a draw | 223 to 227 | about 490 |
| titles read, median | 31 | 32 |
| top share, median and 90th percentile | 25%, 52% | 25%, 49% |

Three draws of the day per reader are averaged, 227 tuning readers in all. The day is drawn before the last checks on release dates and seeds, so a reader whose drawn day fails them sits that draw out. Shelves are not cut (`--max-seeds 100000`).

## Rule

Written before any page was scored. The arm with the largest startN@40 gain goes to one confirm look if the gain is at least +0.0020, starts without a shared franchise or creator and older releases are not down, famous titles passed over rise by at most 0.5 points and overlap by at most 0.05 points (upper bounds), and the standard tuning cohorts lose no more than 0.0005.

## Numbers

Difference against no cap (0.0767) on tuning readers. `passed` and overlap in points. **Bold** fails.

| check | 10% | 15% | 20% | 25% | 33% |
|---|---|---|---|---|---|
| startN@40 | **-0.0037 [-0.0107, +0.0029]** | **-0.0007 [-0.0062, +0.0047]** | **+0.0006 [-0.0042, +0.0052]** | +0.0023 [-0.0010, +0.0056] | **+0.0013 [-0.0013, +0.0040]** |
| no shared franchise or creator | **-0.0076 [-0.0136, -0.0019]** | **-0.0041 [-0.0088, +0.0003]** | **-0.0006 [-0.0051, +0.0039]** | +0.0018 [-0.0015, +0.0052] | +0.0012 [-0.0016, +0.0043] |
| older releases | **-0.0028 [-0.0101, +0.0042]** | **-0.0000 [-0.0057, +0.0055]** | +0.0013 [-0.0036, +0.0059] | +0.0025 [-0.0009, +0.0059] | +0.0013 [-0.0012, +0.0041] |
| `passed` | **+2.81 [+1.29, +4.42]** | **+2.32 [+1.11, +3.55]** | **+2.13 [+1.19, +3.06]** | **+0.90 [+0.18, +1.58]** | **+0.20 [-0.34, +0.68]** |
| overlap | **+0.37 [+0.21, +0.54]** | **+0.28 [+0.16, +0.42]** | **+0.18 [+0.10, +0.27]** | **+0.09 [+0.03, +0.15]** | **+0.03 [-0.02, +0.07]** |
| standard cohorts, startN@40 | +0.0004 | +0.0004 | -0.0002 | -0.0001 | +0.0000 |
| pages with the same 40 titles, any order | 0% | 0% | 7% | 52% | 72% |

- A start in the first ten cards does not move clearly for any cap (25%: +0.0 points [-1.4, +1.4]).
- A cap was meant to help the reader who goes back to older tastes. Starts later than 90 days after the cutoff show no clear gain for any cap (25%: +0.0021 [-0.0006, +0.0046]).
- A cap spreads the weight over older titles. The likely reason for more fame and overlap is that a mixed shelf matches widely read titles better than one recent series does. That was not tested.

## Limits

- 227 readers. A gain under about 0.003 cannot be told from none here.
- Where one title holds more than half of the weight, the caps from 20% up read best (25%: +0.0175 [-0.0057, +0.0459], 44 readers) and the 10% cap reads below zero. It is a small group read after the fact, so at most a lead. A cap at half the weight was not scored.
- `TasteWeights` never caps below two equal shares, so on a shelf of 15 to 19 titles the 10% arm caps at 10.5% to 13.3%. That is about a quarter of the readers. The other arms are not affected.
- The day a title dominates is found from the titles the list keeps today. A title dropped since is left out, as it is from the seeds, even if the reader was still reading it that day. Counting those titles, about a fifth of the lists have no title at 20% on their day. The result is for shelves rebuilt from today's lists, not for shelves as they were.
- The lists have no unread shelf titles. In a library those hold weight of their own and already soften one series' hold on the page.
- This does not grade the tracker cap: there the total read weight is limited too, and a list's date is less certain than a read in Maki.

## Commands

```
python distribution/eval-temporal.py prepare --mode returning --draw 0|1|2 --max-seeds 100000 ...   (otherwise as in v12)
dotnet run -c Release distribution/eval-reco-labels.cs -- library ... "base:dateshelf=180,..." "c25:dateshelf=180,datemaxshare=0.25,..."
```

A cap changes a page only when a title is over it, so on the standard cohorts only the rows it can touch were scored, plus 40 a cohort that it cannot. Those pages stayed the same.

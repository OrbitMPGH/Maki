# v18: early drops as a weak dislike, rereads as a stronger like (2026-12-23)

The rule as written, the scripts and the grades are in `research/recommender/2026-12-23-drops-rereads/` (local). Per-reader rows and pages stay local. No training, no reserve readers, no page judge, no confirm look.

## Result

Nothing ships. A dropped series without a score still leaves the seeds and does nothing else, and a reread series weighs as much as one read once.

- **Drops do nothing measurable.** Avoiding titles dropped within five chapters at a strength of 0.25 or 0.4 leaves about nine pages in ten exactly as they were. At 0.75 the gain is +0.0005 [-0.0001, +0.0012], under the bar of +0.0020.
- **Rereads do not help and cost at x2:** -0.0016 [-0.0026, -0.0007] on startN@40. Readers with three or more reread titles lose the most, -0.0036 [-0.0054, -0.0020].

Drops move so little because of how the avoid channel is built (`Relative` and `Product`, `v5.md`): a title pays only if it is closer to the avoided series than to the reader's seeds and also carries that series' tags. This tests the shipped channel with weaker dislikes. It does not test another kind of penalty, and earlier kinds removed famous titles (`v5.md`).

## Readers

The two standard dated cohorts, tuning side. A list gives one state per title, the latest, so only entries last changed before the cutoff count: their status, chapters, score and reread count are then what they were that day. Titles changed later are left out, so the real numbers are higher.

| known at the cutoff | `global` | `reader80` |
|---|---|---|
| readers | 402 | 852 |
| dropped, no score, at most 5 chapters | 168 | 320 |
| dropped, no score | 226 | 431 |
| seeds read more than once | 164 | 277 |

Titles dropped with a score of 4 or lower out of 10 are avoided in every arm, as in the app.

## Rule

Written before any page was scored, graded only on readers an arm can touch. For each question the arm with the largest startN@40 gain gets one confirm look if the gain is at least +0.0020 with neither cohort down, starts without a shared franchise or creator and older releases are not down, famous titles passed over rise by at most 0.5 points and overlap by at most 0.05 points (upper bounds).

## Numbers

Difference against today's page, mean of the two cohorts. `passed` and first ten in points.

| arm | startN@40 | no shared franchise or creator | `passed` | a start in the first ten | pages unchanged |
|---|---|---|---|---|---|
| early drops 0.25 | -0.0000 [-0.0000, +0.0000] | +0.0000 [-0.0000, +0.0000] | -0.00 [-0.03, +0.04] | +0.0 [+0.0, +0.0] | 91% |
| early drops 0.4 | -0.0000 [-0.0000, +0.0000] | +0.0000 [-0.0000, +0.0000] | -0.00 [-0.03, +0.04] | +0.0 [+0.0, +0.0] | 88% |
| early drops 0.75 | +0.0005 [-0.0001, +0.0012] | +0.0004 [-0.0001, +0.0012] | +0.04 [-0.02, +0.11] | +0.3 [+0.0, +1.0] | 77% |
| any drop 0.4 | -0.0000 [-0.0001, +0.0001] | -0.0000 [-0.0002, +0.0001] | -0.03 [-0.07, +0.01] | -0.1 [-0.4, +0.0] | 84% |
| rereads x1.25 | +0.0000 [-0.0003, +0.0004] | +0.0000 [-0.0003, +0.0004] | +0.12 [+0.01, +0.24] | +0.5 [+0.0, +1.2] | 18% |
| rereads x1.5 | -0.0004 [-0.0011, +0.0002] | -0.0006 [-0.0012, +0.0000] | +0.16 [-0.01, +0.32] | +0.8 [+0.0, +1.8] | 12% |
| rereads x2 | -0.0016 [-0.0026, -0.0007] | -0.0009 [-0.0018, -0.0001] | +0.29 [+0.00, +0.60] | +1.4 [+0.2, +2.8] | 8% |

- Titles the reader started and later dropped do not move down for any drop arm (n=243 and 304), so the signal does not do the one thing it was meant to do.
- A start in the first ten rises with the reread weight while startN@40 falls. It was reported, not part of the rule, and comes from a few readers. At most a lead.
- Pages of readers an arm cannot touch stayed the same, 40 a cohort for drops and rereads alike.

## Limits

- AniList's reread count says nothing about when. Maki records each finished reread with its date, so a dated version is possible later.
- Whether these readers mark drops the way Maki users do is unknown.

## Commands

```
python distribution/eval-temporal.py states --cohort-dir <prepare dir> --temporal-db ... --dump ... --index-meta ... --out-dir ...
dotnet run -c Release distribution/eval-reco-labels.cs -- library --requests-jsonl <states dir>/requests.jsonl ... "base:dateshelf=180,..." "d40:dateshelf=180,dropavoid=0.4,..." "a40:dateshelf=180,dropavoid=0.4,dropevery=true,..." "r150:dateshelf=180,rereadboost=1.5,..."
```

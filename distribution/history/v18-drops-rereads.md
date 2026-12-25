# v18: early drops as a weak dislike, rereads as a stronger like (2026-12-23)

The rule as written, the scripts and the grades are in `research/recommender/2026-12-23-drops-rereads/` (local). Per-reader rows and pages stay local. No training, no reserve readers, no page judge, no confirm look.

## Result

Nothing ships. A dropped series without a score still leaves the seeds and does nothing else, and a reread series weighs as much as one read once.

- **Drops do nothing measurable.** Avoiding titles dropped within five chapters at a strength of 0.25 or 0.4 leaves about nine pages in ten exactly as they were. At 0.75 the gain is +0.0005 [-0.0001, +0.0012], under the bar of +0.0020.
- **Rereads do not help and cost at x2:** -0.0016 [-0.0026, -0.0007] on startN@40. Readers with three or more reread titles lose the most, -0.0036 [-0.0054, -0.0020].

The avoid channel (`Relative` and `Product`, `v5.md`) leaves little room for a weak dislike, which the review of this record pointed out:

- **One avoided title does nothing.** A tag needs two avoided titles before it counts (`AvoidTagMinSupport`), and the penalty needs a tag. 104 of the 488 readers with an early drop have only that one avoided title, and none of their pages moved.
- **The strength works as a threshold.** It scales a title's closeness to the avoided series before the closeness to the reader's own seeds is taken off. At 0.25 a title must be over four times as close (above the floor), at 0.4 two and a half times, at 0.75 a third closer. So 0.25 and 0.4 mostly switch the penalty off, and say little about a mild one.

This tests the shipped channel with lower strengths. It does not test another kind of penalty, and earlier kinds removed famous titles (`v5.md`). The same applies to the app's own strengths: a rating of 4 avoids at 0.25 and one of 3 at 0.5.

## Readers

The two standard dated cohorts, tuning side. A list gives one state per title, the latest, so for drops and rereads only entries last changed before the cutoff count: their status, chapters, score and reread count are then what they were that day. Titles changed later are left out, so the real numbers are higher. The seeds are those of the standard cohorts, which go by today's status: a title dropped after the cutoff is missing from the shelf in every arm.

| known at the cutoff | `global` | `reader80` |
|---|---|---|
| readers | 402 | 852 |
| dropped, no score, at most 5 chapters | 168 | 320 |
| dropped, no score | 226 | 431 |
| seeds read more than once | 164 | 277 |

Titles dropped with a score of 4 or lower out of 10 are avoided in every arm, as in the app.

## Rule

Written before any page was scored, graded only on readers with at least one such title. For each question the arm with the largest startN@40 gain gets one confirm look if the gain is at least +0.0020 with neither cohort down, starts without a shared franchise or creator and older releases are not down, famous titles passed over rise by at most 0.5 points and overlap by at most 0.05 points (upper bounds).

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

- On the 384 readers with two or more avoided titles, 0.75 gains the same +0.0005 [-0.0001, +0.0014] and leaves 70% of the pages as they were. This split was added after the review and decided nothing.
- No drop arm lowers the top-40 score of titles the reader started and later dropped (n=243 and 304).
- A start in the first ten rises with the reread weight while startN@40 falls. It was reported, not part of the rule, and comes from a few readers. At most a lead.
- Pages of readers without such a title stayed the same, 40 a cohort for drops and rereads alike.

## Limits

- In every arm, 52 titles of 29 graded lists with a score under 10 of 100 were avoided at full strength. The app reads such a score as none. `states` does so now; the pages were not scored again.
- AniList's reread count says nothing about when. Maki records each finished reread with its date, so a dated version is possible later.
- Whether these readers mark drops the way Maki users do is unknown.

## Commands

```
python distribution/eval-temporal.py states --cohort-dir <prepare dir> --temporal-db ... --dump ... --index-meta ... --out-dir ...
dotnet run -c Release distribution/eval-reco-labels.cs -- library --requests-jsonl <states dir>/requests.jsonl ... "base:dateshelf=180,..." "d40:dateshelf=180,dropavoid=0.4,..." "a40:dateshelf=180,dropavoid=0.4,dropevery=true,..." "r150:dateshelf=180,rereadboost=1.5,..."
```

# v12: the dated ruler, and what Wave 3 did not measure (2026-12-22)

Working files: `.artifacts/temporal-ruler/`. Per-reader pages and cohorts stay local. No reserve look, no paid judge, nothing trained on the dated lists.

## 1. Two Wave 3 checks never ran the ranker

`eval-reco-labels.cs --synthetic` and `ScoreShelf` (`--shelf-judged`, `--dump-captions`) built the engine without the ranker path and did not ask for it. Every page and caption labelled as the ranker's came from the linear blend, with only the page-share table differing.

| pages | overlap with Wave 2 (Jaccard@30) before | after the fix |
|---|---:|---:|
| 96 production shelves | 0.906 | 0.481 |
| 24 shelves, fold 0 | 0.917 | 0.512 |

The Wave 2 arm is byte-identical before and after, on the synthetic pages and on both caption dumps.

- **Void:** the 24-shelf judge (net -0.083), the 96-shelf Opus judge (net +0.042, $9.14) and the displayed-caption audit of ranker picks.
- **Not affected:** the reserve look, the dev `readN@40` runs, the temporal grades and the production page dumps. Those paths passed the ranker.
- **Page judge:** not rerun. Whether an LLM judge prefers the ranker's pages is unknown.
- **Caption audit, rerun with the ranker on** (500 COMPLETED and 500 CURRENT shelves, fold 0, top 20 cards): 0 unsupported captions out of 10,000 cards on either shelf kind. The ranker really promotes 3,639 and 4,152 cards; the void audit looked at 599 and 768. Cards with no reason: COMPLETED 0.1% for both, CURRENT 0.7% for Wave 2 and 1.7% for the ranker. Author captions fall (44% to 36%, 30% to 19%) and "readers of your shelf" rise (24% to 31%, 28% to 37%).

What stops it happening again: `SemanticRecommender.RankedRequests` counts passes the ranker ordered, and the harness throws when a variant names a ranker and a page came back without it. A run whose leakage guard would switch off taste or feel refuses a ranker up front. Synthetic pages carry a sidecar (`rankerPayloadSha256`, `rankedPages`, the page hash), and `judge-page.py estimate`, `run` and `report` refuse pages without one, pages built from another shelves file, and two arms with the same pages. `--synthetic` refuses a variant that sets something it cannot use (seed weights, `airedweight`, `priorweight`, `lanes`). `rankerFallbacks` in the sidecar counts side tastes the blend ordered under `rankerlanes=true`: a one-title taste does that by design, because EASE needs two seeds.

## 2. The deciding test is now what readers started next

`readN@40` hides random titles from any year, so it cannot see whether a page suits a reader now. Whole-shelf changes are decided by `eval-dated-decision.py` on startN@40.

- **Readers:** the Wave 0b cohorts, `global` (everything before 2025-01-01, graded on 2025) and `reader80` (each reader's own 80/20 date). Same readers and targets as before; the requests now also carry each seed's last read date before the cutoff.
- **Seed weights:** both arms are scored with the app's own weights. That was `seedweights=dates` (`TasteWeights`, 240-day half-life, floor 0.5) for every number in this file, and is `dateshelf=180` since `v13-recency-seeds.md` shipped. The lists hold no chapter counts from before the cutoff, so every dated read counts as finished and only its age moves the weight. Post-cutoff dates are refused in the harness.
- **Split:** by reader, once, `maki-dated-split-v1:3333`. Dev has 863 graded readers (402 and 852 rows), confirm 1,825 (900 and 1,812). A reader is on the same side in both cohorts. The salt was picked before any split result was read.
- **Confirm is not untouched.** Waves 2 and 3 and the 2026-12-22 probes read all of these readers' pages. It is a fixed side to stop further tuning on. Every look is logged before its result is shown, and a repeat of the same pages is named as one. `eval-temporal.py grade` shows dev readers only unless given `--split all --looks <log>`.
- **readN dev is not a second place to tune.** The two splits are independent: 274 of the 1,000 COMPLETED and 304 of the 1,000 CURRENT readers in the readN dev runs are dated confirm readers, and readN hides titles they started after the cutoff. Choose on dated dev; readN is only a guard.

The rule on confirm:

| check | bound |
|---|---|
| startN@40, mean of the two cohorts | gain at least +0.0020 and the 95% interval above 0 |
| each cohort | not down |
| startN@40 without shared franchise or creator, and on older releases | lower bound at least -0.0020 |
| startN@40 per third of shelves by fame | lower bound at least -0.0040 |
| `passed` / `overlap` | upper bound at most +0.50 pp / +0.05 pp |
| equal-weight `readN@40` report (`eval-decision.py`) | lower bound at least -0.0010, and its `passed`, `overlap` and `lost_next` gates hold |
| unless only the seed weights change (added with `v14-ranker-next-start.md`): startN@40 on titles released before the cutoff | same as the first row |

Dev asks for the gain and the guards, not for the interval, and never accepts. Reported and not gated: readers with a start in the first ten (interval about 1.6 points either way) and startN@10.

**Where the numbers come from.** The paired standard error of startN@40 on confirm is 0.0009 when two engines differ as much as Wave 2 and the ranker, 0.0005 for close variants. Swapping the two arms at random per reader keeps that spread and removes the difference; 90 such runs per row:

| planted gain | accepted |
|---:|---:|
| 0 | 1 of 90 |
| +0.002 | 45 of 90 |
| +0.003 | 68 of 90 |
| +0.004 | 81 of 90 |

`passed` started at the old +0.25 pp and was widened to +0.50 before the regrade below: a neutral change is known to about 0.3 pp here, so +0.25 rejected 57 of 90 (63%). The readN report still holds it to +0.25. That report's per-third readN gates are ignored for the same reason.

Dev and confirm disagree on the first ten picks (ranker against Wave 2: -4.1 points on dev, +0.4 on confirm). Do not tune first-ten reach on dev alone.

**What a verdict is bound to.** The pages' sidecars record the engine: its settings and the content hash of every file it read. A verdict is only given when both cohorts and the readN report name the same two engines, the readN report has equal weights and page limits 40/20, and it was made on the same side of its own split. Both arms need the app's seed weights unless `--weighting-change` is passed. Anything else is DIAGNOSTIC.

## 3. Regrade of the shipped engines

App-shaped weights, confirm side, with the readN@40 guard on 1,000 COMPLETED and 1,000 CURRENT readers of its own confirm split:

| contrast | startN@40 | no shared franchise/creator | first ten | verdict |
|---|---|---|---|---|
| ranker `p50_d3_leg` vs Wave 2 | +0.0041 [+0.0022, +0.0058] | +0.0100 | +0.4 pp [-1.1, +2.0] | ACCEPT |
| linear `p50_lin_cov` vs Wave 2 | +0.0044 [+0.0028, +0.0059] | +0.0098 | +1.5 pp [+0.1, +2.9] | REJECT (`lost_next`) |
| ranker vs linear | -0.0003 [-0.0014, +0.0008] | +0.0002 | -1.1 pp [-2.2, +0.1] | REJECT |

- The first version of this table took its readN guard from the dev split. The rerun on confirm changed no verdict, and the dated pages came out byte-identical. The ranker's lead over the linear control in `readN@40` is +0.0032 [+0.0016, +0.0049] there.
- Shipping the ranker over Wave 2 holds under the new rule.
- The trees do not beat the linear control on what readers start next. Their `readN@40` lead does not carry over, and startN@10 is slightly worse (-0.0016 [-0.0029, -0.0002]). What they still buy is breadth (`lost_next`) and less fame (`passed` -0.35 pp).
- Going from equal to app-shaped weights is worth +0.0043 [+0.0032, +0.0056] to the ranker and +0.0023 [+0.0013, +0.0034] to Wave 2 (dev). Equal-weight dated pages understated the ranker.

## 4. Commands

```
python distribution/eval-temporal.py prepare --mode global|reader80 --temporal-db <coread-temporal-eval.db> --dump <mangabaka.db> --index-meta <tsv> --exclude-readers-from <baseline twin>.provenance.json --out-dir <dated>/<mode>
dotnet run -c Release distribution/eval-reco-labels.cs -- library --fold-users 0/4 --exclude-reserve maki-reserve-v2:1500 --app-parity --limit 40 --requests-jsonl <dated>/<mode>/requests.jsonl --dump-picks <dir> "base:dateshelf=180,..." "cand:dateshelf=180,..."
python distribution/eval-dated-decision.py --split dev --base base --cand cand --global-cohort ... --reader80-cohort ... --readn <eval-decision.py --json report>
```

`datehalflife` and `datefloor` move the weighting itself; a candidate may use them with `--weighting-change`, the baseline may not. `datedecay`, `daterank` and `dateshelf` replace it (`v13-recency-seeds.md`). When only the weighting differs, the readN guard has nothing to compare and passes without a report. Dated runs of one cohort can go in parallel, one process per variant, when each has its own config dir and EASE copy.

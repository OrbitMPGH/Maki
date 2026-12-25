# v13: the series rail refit and Feel v11, confirm run (2026-12-22)

"More like this" keeps its weights and its feel file. Wave 2 left two gains found on dev: the refitted blend `rail_fit2` and the Feel v11 vectors (`v11.md` section 7). Neither passed on confirm, alone or together. The owner kept the current weights on 2026-12-22: a more famous first ten is not worth the `mu-human` gain.

Working files: `.artifacts/reco-rail/` in the main checkout (`PLAN.frozen.md` holds the rule and the artifact hashes, `conf-*.txt` the confirm output, except the 33-seed pack, whose counts are only in the plan, `paired.py`, `leaks.py` and `judged.py` the paired reports). No paid judge, no reader lists.

## What the two candidates are

The history named neither exactly, so both were recovered by matching the per-seed CSVs Wave 2 left behind.

- **`rail_fit2`**: Genre 0.49, Tag 1.86, Author 0.66, Quality 0.5, Taste 1.60, votes 1.84. The shipped rail is 1.0 / 2.0 / 0.75 / 0.5 / 2.5 / 1.2. It is the `rail_base_anc_l20.01` row of `fit_rail_blend.py` with Quality put back to its default. Reproduced on 500 of 500 `mu-human` seeds and 288 of 288 judged seeds.
- **Feel v11** is `feel-v11-msc.db`: true neighbours masked out of the negatives, pairs weighted by support, CURRENT co-read pairs added. It gives the recorded R@40 0.170 to 0.179 and nDCG@40 0.132 to 0.138 on the content blend with votes, co-read, EASE and taste off. `feel-v11-ms.db`, without the CURRENT pairs, reaches 0.178. Wave 2's saved `rail` row for v11 already had `rail_fit2` in it (500 of 500 seeds), so it was not v11 on the shipped rail.
- Feel v11 exists only as a fold-0 build, so it is graded against the fold-0 rebuild of the shipped recipe. `rail_fit2` is graded on the production artifacts.

Harness trap: only the variant named `rail` gets the shipped rail's settings (`railtaste` and `railcontent` are the same with votes and feel off, and taste too for the second). Any other name starts from the engine defaults, so a rail candidate has to spell them out: `name:diversity=0.15,coreadweight=0,easeweight=0,graphweight=1.2,...`. With only the diversity set, the "rail" reads 0.161 instead of 0.174. That run had no co-read or EASE table, so the gap is mostly the vote weight, and it changes with them installed.

## Results

`mu-human`, 500 seeds per split, 95% paired bootstrap, top-1k share in percentage points.

| candidate | split | nDCG@40 | difference | top-1k share of the first ten |
|---|---|---|---|---|
| `rail_fit2` | dev | 0.169 to 0.182 | +0.0133 [+0.0094, +0.0173] | +1.74 [+1.26, +2.24] |
| | confirm | 0.174 to 0.180 | +0.0058 [+0.0023, +0.0092] | +2.18 [+1.62, +2.76] |
| Feel v11 | dev | 0.174 to 0.178 | +0.0045 [+0.0015, +0.0076] | +0.18 [-0.14, +0.50] |
| | confirm | 0.176 to 0.178 | +0.0023 [-0.0004, +0.0049] | +0.14 [-0.16, +0.46] |
| both | dev | 0.174 to 0.187 | +0.0131 [+0.0088, +0.0175] | +1.70 [+1.20, +2.22] |
| | confirm | 0.176 to 0.184 | +0.0082 [+0.0041, +0.0126] | +2.08 [+1.48, +2.70] |

On the fold-0 artifacts Wave 2 used, `rail_fit2` is +0.0093 [+0.0055, +0.0131] on dev and +0.0059 [+0.0022, +0.0097] on confirm. Feel v11 on top of it adds +0.0023 [-0.0006, +0.0053] on confirm.

Judged panel, stored judgements only:

| candidate | panel | judged picks | feel@10 | enjoy@10 |
|---|---|---|---|---|
| `rail_fit2` | dev | 66% to 66% | -0.001 [-0.016, +0.014] | -0.001 [-0.017, +0.014] |
| | holdout | 64% to 57% | +0.022 [+0.004, +0.040] | +0.006 [-0.015, +0.025] |
| Feel v11 | dev | 62% to 62% | -0.009 [-0.024, +0.006] | -0.004 [-0.018, +0.010] |
| | holdout | 59% to 59% | -0.002 [-0.016, +0.012] | -0.002 [-0.022, +0.017] |
| both | dev | 62% to 63% | -0.003 [-0.021, +0.015] | -0.002 [-0.019, +0.015] |
| | holdout | 59% to 54% | +0.008 [-0.014, +0.030] | +0.006 [-0.017, +0.029] |

The panel is weak evidence here. Only 32 of the 169 picks `rail_fit2` brings into the holdout pages are judged, against 102 of the 169 it drops, and the judged new ones score lower (1.53 against 1.73). A gain in the average of judged picks says little when that much of the page is unjudged.

## The rule, and where each one failed

Set in the plan before confirm: nDCG@40 interval above 0; judged lower bounds at least -0.025; title, audience and ancillary leaks up by at most 0.5 pp at the upper bound; no more failures on the 33-seed pack; top-1k and franchise share, in the first 10 and the first 40, up by at most 0.5 pp at the upper bound.

| candidate | failed |
|---|---|
| `rail_fit2` | top-1k share of the first ten; audience leaks +0.28 pp [-0.08, +0.64] |
| Feel v11 | nDCG@40; pack 13 failures against 12 (it adds the spin-off Witch Hat Atelier Kitchen to Witch Hat Atelier); audience leaks +0.20 pp [-0.10, +0.5005], over by a rounding error |
| both | top-1k share of the first ten, and of the first 40 at +0.25 pp [-0.06, +0.54]; audience leaks +0.24 pp [-0.20, +0.70] |

The rule was written before confirm but after dev, where both blends already broke the top-1k bound. The pack has no dev and confirm halves, so its counts, including v11's extra failure, were also known by then. What confirm added against Feel v11 is the nDCG@40 miss. The audience misses are upper bounds on small, uncertain changes. The rejection of `rail_fit2` rests on fame.

## Why the refit is not worth its fame

- **The votes and the other weights share the gain and the fame.** On dev, votes at 1.84 alone give +0.0077 and top-1k +1.12 pp. The other four changes alone (genre, tag, author and taste all lower) give +0.0069 and +0.92 pp, partly because lowering them also raises the votes' share of the score. Neither half is free of the fame cost.
- **More of the page is already voted for.** Picks in the first ten that carry a reader vote for that seed go from 38% to 49% on confirm. On dev the votes account for about two thirds of that rise.
- **Its gain is on pairs the vote graph already holds.** Counting only MangaUpdates pairs absent from our vote graph, nDCG@40 falls 0.0049 on both splits (confirm [-0.0072, -0.0027]). Part of that is voted titles pushing the others down. With voted titles taken out of the list, the order of the rest (nDCG@20) is worse on dev (-0.0046 [-0.0077, -0.0016]) and unclear on confirm (-0.0014 [-0.0040, +0.0013]).
- **v7 had seen this.** Votes at 2.4 gained 0.0085 on `mu-human` with nothing certain on a fully judged panel, and 1.2 was kept.

Feel v11 is the opposite case: its dev gain also held on pairs absent from the vote graph (+0.0031 [+0.0006, +0.0056]), it cost little fame, and it halved on confirm.

## Limits

- Confirm was not untouched: v7 and v10 read this `mu-human` split, and v7 the holdout panel, for other rail changes. Wave 1's parity check also read 300 seeds of the split and the whole panel.
- `rail_fit2` was fitted on the first 250 dev seeds, so its dev numbers flatter it.
- Not run: the judge on the unjudged picks, a full-population Feel v11 build, `RabbitHoleService`, which shares the rail's weights, and a running instance.

Before refitting the rail again, report nDCG on labels the vote graph does not hold. Heavier votes gained on `mu-human` both times they were tried (1.84 here, 2.4 in v7), and here the labels outside the vote graph lost.

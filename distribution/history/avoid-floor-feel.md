# The avoid channel in feel space (2026-11-29, review round)

Fold 0, fold-limited feel/taste/co-read/EASE (`cfg-f0*`), `library --negatives`, 400 readers, holdout 0.2, no page-share table, 95% paired bootstrap. Data in the reco-gemini artifacts folder, `round4\neg-dev` and `round4\neg-confirm`.

| comparison | dev nDCG@40 | confirm nDCG@40 | `pop` |
|---|---|---|---|
| feel, rel-p12 at floor 0.45 vs feel, no avoid | +0.0006 [-0.0000, +0.0014] | +0.0006 [+0.0001, +0.0011] | 1602 / 1690 unchanged |
| feel, `avoidnone12` vs feel, no avoid | -0.0112 [-0.0174, -0.0050] | not run | 1621 |
| feel, floor 0.70 vs floor 0.45 | +0.0011 [+0.0002, +0.0020] | +0.0011 [+0.0003, +0.0019] | unchanged |
| feel, floor 0.70 vs no avoid | +0.0017 [+0.0006, +0.0029] | +0.0017 [+0.0008, +0.0026] | unchanged |
| text, rel-p12 vs text, no avoid | +0.0011 [+0.0004, +0.0020] | +0.0011 [+0.0006, +0.0017] | 1629 / 1688 |

- Floors 0.20 and 0.30 tie 0.45 on dev; 0.60 sits between. 0.80 measured +0.0022 against no avoid on confirm but was added after dev was read, so it is not a candidate. `neg` (reported, not a gate) stays within 0.002 of the baseline in every row.
- So `RecommenderTuning.FeelAvoidFloor` ships at 0.70 and `AvoidFloor` 0.45 stays for text requests. Feel cosines spread wider: over 400 sampled titles the nearest neighbour sits at 0.91 against 0.73 in text, the 100th at 0.81 against 0.64, and 0.45 is passed by 10% of all pairs against 35%. A re-run of `default` after the change reproduces the 0.70 row byte for byte.
- `eval-reco.cs dial` on the `.simulated` library copy (126 seeds, N = 5 most popular carriers): at 0.70 Gyaru goes 20.0% to 10.0% of the top 40 (collateral 0.011, Jaccard 0.82), Ecchi, Tsundere and Cohabitation do not move their tag (Jaccard 0.95 to 1.00); at 0.45 Gyaru reaches 12.5%. N = 1 is a byte-identical no-op on all four tags at every floor. Text space for reference: Gyaru 15.0% to 12.5%, the other three unchanged.
- `AttributionMargin` needed no feel value: `AttributionScale.PoolRelative` reads it against the pool's own distribution.
- `library --next` and the rail checks pass no avoided titles, so this changes none of the gate numbers in the PR.

Partial feel coverage (`FeelBridge`): with the newest 5% of series removed from a fold-0 feel file (`--feel-vectors`), the shipped configuration still passes every gate against the text engine on dev (COMPLETED wantN +0.0036 [+0.0007, +0.0065], CURRENT +0.0063 [+0.0035, +0.0092]); against full coverage it loses a little (COMPLETED wantN niche -0.0018 [-0.0041, -0.0000], `overlap` up by under 0.05 points on both). The old behaviour (exact 0 for those rows) was not graded.

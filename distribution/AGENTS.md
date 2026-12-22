# AGENTS.md: distribution

Operational gotchas for the search/recommendation evaluation harnesses, crowd-graph fetchers, and artifact builders/publishers in `distribution/` (also relevant to `Maki.Metadata` embedding/recommendation code).

Historical experiment write-ups, benchmark tables, and "measured and NOT shipped" records live in `distribution/history/` (indexed at the bottom). Read the relevant history file before revisiting a past tuning decision or proposing a channel/knob change.

## Tool map

- **Search eval**: `eval-search.cs` (fuses dense + lexical + tags; `--engine title` scores FTS5 fallback; writes per-query RR CSVs to `.artifacts/eval/rr-<variant>-search[-<class>].csv`). `eval-embeddings.cs` scores the embedding model in isolation and never runs fusion.
- **Recommendation eval**:
  - `eval-reco.cs`: `spread` (synthetic narrow-and-deep profiles, over-fit/diversity check), `loo` (leave-one-out on `MAKI_CONFIG_DIR` library; tripwire only), `dial` (avoid-channel tag suppression).
  - `eval-reco-labels.cs`: held-out grading against `reco-edges.db` (`--labels reco`), `coread-edges.db` (`--labels coread`), `mu-edges.db` (`--labels mu` / `mu-human`), human-judged single-seed pairs (`--labels judged`), whole-shelf consensus pairs (`--shelf-judged`, RRF consensus across text, feel, taste and story-weighted tags at 1 pair per pick, with `popular` and `random` controls allowed), and real AniList reading lists (`library` mode, `--next` for the next-read grader).
  - `eval-compare.py`: paired bootstrap/McNemar comparison on RR/nDCG CSVs. Pass a fourth arg naming the metric when grading `--csv ndcg|r40`.
  - `eval-next-gates.py`: legacy acceptance gates for `library --next` (`wantN`, `passed`, `runaway`, `overlap`, floor).
  - `eval-decision.py` / `test-eval-decision.py`: Wave 0 two-path cluster-bootstrapped acceptance ruler (Path A superiority `+0.0015` / Path B non-inferiority `-0.0010`, relative non-inferiority guards for `passed`, page-recomputed `overlap`, shelf thirds, `lost_next`; no absolute `floor`; requires both statuses, raw pages, `--dump`, valid clusters, matching digests, and reserve-excluded `--app-parity` runs before issuing `ACCEPT`; `--diagnostic` labels incomplete runs `DIAGNOSTIC-*`).
  - `eval-dated-decision.py` / `test-eval-dated-decision.py`: **the deciding test for whole-shelf changes**, startN@40 on the titles dated readers started next (`history/v12-dated-ruler.md`). Reads pages scored with `seedweights=dates` on both cohorts from `eval-temporal.py prepare`, plus the `eval-decision.py` report as its equal-weight `readN@40` guard. `--split dev` to choose, `--split confirm --looks <log>` once per finished candidate.
  - `user_partition.py` / `test-user-reserve.py`: deterministic 15% outer reserve (`maki-reserve-v2:1500`), supported via `--exclude-reserve` across builders, excluded by default on non-reserve `library` runs in `eval-reco-labels.cs`, and evaluated via `--split reserve` (logged pre/post scoring in `reserve-looks.jsonl`).
  - `replay-pools.py`: fast float32 raw-pool coefficient screening on `--dump-pool` caches with C# `HybridScore` parity verification (`--check-parity`) and optional `--picks` for full held-out IDCG (preserves zero-hit requests; screening only, never replaces `--app-parity` + `eval-decision.py`).
  - `regression-seeds.json` / `regression-shelves.json`: public single-seed and end-to-end `RecommendationService` regression packs (`eval-regression-seeds.py --pack`, `RecommendationServiceRegressionPackTests`).
  - `eval-overlap.py table`: the page-share twin the eval grades against, from a page dump of the readers after the first `--skip`. Pass one dump per shelf kind (`--combine max`, the shipped rule) to build one table from both; a reader graded on either kind leaves every dump. A one-kind table graded on both kinds takes the other kind's dump through `--graded-from`.
  - `eval-regression-seeds.py`: regression check on the fixed set of single-seed failure cases (title-word collisions, audience leaks, genre confusion). Run alongside `single --labels judged` and `--labels mu-human` for rail changes.
  - `build-synthetic-shelves.py` / `synthetic-shelves.tsv`: 24 deterministic 30-seed mixed shelves (half visible to explicit `ShelfLanes`, half in its single-type single-bucket blind spot) generated from the public catalogue only.
  - `judge-page.py` (refuses `--synthetic` pages without the sidecar naming what ranked them): order-swapped pairwise LLM page judge over `synthetic-shelves.tsv` (scores overall preference, fit, coverage, variety, plus objective side-taste share). Run with `eval-next-gates.py` for whole-shelf changes.
  - `run-reco-suite.ps1`: standard regression suite.
- **Fetchers & builders**:
  - `fetch-reco-graph.cs` (AniList + MAL votes -> `.artifacts/reco-graph.db` working state + `reco-edges.db` shipped).
  - `fetch-coread-graph.cs` (AniList reading lists -> `.artifacts/coread-graph.db` working state + `coread-edges.db` shipped).
  - `build-mu-graph.cs` (folds MangaUpdates columns from the **full** dump into `.artifacts/mu-edges.db`; refuses standard dump where those columns are NULL).
  - `build-taste-vectors.cs` (`--fold-out k/n`), `build-feel-vectors.py` (distills 256-dim feel vectors from text + tags + genres + type + year + publishers plus optional public multimodal caches `--qwen-text`/`--cover-siglip`/`--cover-vl`/`--profiles-emb` with cone-matched packing `--content-weight`/`--cone-shift` against co-read/reco pairs; inherits `trainingFold` from `coread-edges.db`; regression in `test-build-feel-vectors.py`), `build-ease-table.py` (`--pop-damp 0.35`), `build-page-share.py` (one `--picks` per shelf kind, CURRENT and COMPLETED, `--combine max`), `build-reader-cohorts.cs`, `build-embeddings.cs`.
- **Packers & publishers**:
  - `graph-artifact.cs <reco|coread|taste|feel|cohorts|ease|pageshare|pagesharefeel>` and `publish-graph.ps1 -Graph reco|coread|taste|feel|cohorts|ease|pageshare|pagesharefeel|both|all` pack and publish artifacts. Tags are hardcoded per graph and must match `ReleaseTag` constants on the installers (`ease` is `EaseInstaller.ReleaseTag`, `ease-table-v2-latest`; `pageshare` is `PageShareInstaller.ReleaseTag`, `page-share-v2-latest`; `pagesharefeel` is `PageShareInstaller.FeelReleaseTag`, `page-share-feel-v2-latest`, packed from `<ArtifactsDir>\page-share-feel.db`).
  - `pack-ranker.cs build` joins a trained ranker (`train_final_xfit.py` export) and the page-share table built from that ranker's own pages into `ranker.db`; `publish-graph.ps1 -Graph ranker` packs it with `pack-ranker.cs ranker` (the app's `RankerInstaller` checks) and publishes `ranker-v1-latest`. The model keeps the reserve held out on purpose (it is the graded model and the baseline later candidates are graded against); its bundled table must come from every reader. Any channel change that moves the ranker's inputs (EASE, co-read, taste, feel, vote graph, new channels) needs a retrained model and a rebuilt bundle before it ships.
  - The packer never compresses its input as it stands: it writes a fresh standalone copy (`VACUUM INTO`, rollback journal) into the out dir, then checks, hashes and compresses that, so a table dropped in an uncheckpointed WAL transaction cannot ride along in the main file's bytes. A feel artifact may hold only `item_vectors` and `meta` (indexes on them allowed), in the packer and in `FeelVectorInstaller`. `python distribution/test-graph-artifact.py` is the regression for both (clean, extra table, WAL-only drop).

## Critical operational gotchas

- **File-based C# app cache (`%TEMP%\dotnet\runfile`)**: editing defaults in `src/` and re-running a `.cs` tool silently scores the **previous** build. Delete `%TEMP%\dotnet\runfile` when comparing `default` against edited defaults.
- **A ranker variant must really rank**: the engine falls back to the linear blend without an error when taste, feel or a mixed EASE table is missing. The harness checks `SemanticRecommender.RankedRequests` after every page and throws. Keep that check on any new scoring path: Wave 3's page judge and caption audit compared the blend with itself because two paths never passed the ranker.
- **Bare variant name trap**: in `eval-reco-labels.cs`, passing `-- library farthest medoid` runs `default` twice; overrides need `name:key=value` (e.g. `medoid:seedselection=medoid`). Variant prefixes: `graph` for `RecoGraphTuning`, `coread` for `CoReadTuning`; shorthands `nograph`, `nocoread`, `nocrowd`.
- **`.artifacts/` vs `{ConfigDir}`**: fetchers and builders write to `.artifacts/`. `eval-reco.cs` reads installed `reco-edges.db`/`coread-edges.db` from `MAKI_CONFIG_DIR` (e.g. `.simulated/`) and silently no-ops if they are absent; copy them in by hand when testing against `.simulated/`.
- **Privacy gates (non-negotiable)**: `coread-graph.db` holds millions of per-user reading rows (`user_entry`, `user_state`, `pending_user`) and must **never** leave the machine. `graph-artifact.cs` and `CoReadInstaller` refuse any file with those tables before shape checks, and `force` never bypasses it. Only `pair` and `meta` ship.
- **SQLite NaN check**: always write `strength IS NULL OR NOT (strength > 0)`, never `strength <= 0` (SQLite stores NaN as NULL, which `<= 0` silently passes).
- **Fold partitioning**: `UserFold.Of` (FNV-1a, not `HashCode.Combine`) is duplicated verbatim in `build-taste-vectors.cs` and `eval-reco-labels.cs` and **must stay byte-identical**. Never grade an artifact whose `meta.trainingFold` includes the evaluated fold.
- **Shared files between parallel runs**: `--ease <path>` writes its `.weights` snapshot beside the table and the config dir gets a fresh `embeddings.vecindex` after every engine build. Give each parallel run its own config dir and its own copy of the EASE table, and never point either at the main `.artifacts/` or `.simulated/`.
- **Locale pinning**: `eval-search.cs` pins `CultureInfo.InvariantCulture` so comma-locale machines do not emit uncomparable tables.
- **Grader integrity & metrics**:
  - `eval-reco-labels.cs` force-disables the graded channel (`reco` kills vote graph, `coread` and `library` kill co-read).
  - Feel vectors are trained on every co-read pair and on vote pairs with 2+ votes, so the harness forces them off (`forbidFeel`) on `--labels reco` and `--labels coread` in `single`/`small`, and in `library` without `--fold-users` (unless `--build-pages`). Those rows grade the text vectors. With `--fold-users` the fold guard refuses a feel build that saw the graded fold; pass a fold-limited one with `--feel-vectors <path>` (`run-reco-suite.ps1 -LibraryFeel`) instead of swapping the config dir's file. `mu`, `mu-human`, the judged panel and `--synthetic` keep them on.
  - In `library` mode a taste or feel layer that does not record holding out the graded fold is left out of the evaluation index unless a ranking variant asks for it (then the fold guard refuses the run). The `--shelf-judged` anchor matcher and blind-spot lanes read loaded layers too, so a full-population file must not sit in the index of a fold-0 run whose variants switch both channels off.
  - Never read recall, nDCG, or diversity without `pop` (median popularity rank) and `--strata` (seed popularity strata). Read `--feel` on `single` and `small` (it saturates in `library` mode except franchise rate).
  - Grade fame/sameness changes on `CURRENT` (or `CURRENT,COMPLETED`) shelves too; `COMPLETED` shelves hide ongoing-hit crowding.
  - `--labels mu` (tag-derived) cannot grade tag changes; use `--labels mu-human`.
  - Acceptance for whole-shelf ranking changes is `eval-dated-decision.py` (`dev` then `confirm`), which takes `library --next` + `eval-decision.py` on both `COMPLETED` and `CURRENT` shelves as its guard, plus `judge-page.py` over `distribution/synthetic-shelves.tsv` (watching both `lanes_visible=1` and blind-spot `lanes_visible=0` slices) and the `.simulated` library check. Plain nDCG@40 is not a gate, and `readN@40` alone no longer accepts anything.
  - Acceptance for series-page ("More like this") rail changes is `single --labels judged`, `single --labels mu-human` (`dev` then `confirm`), and `eval-regression-seeds.py` on the regression seed set.
  - `--shelf-judged` matches each recommended pick to the shelf via RRF consensus across text, feel, taste and story-weighted tag+genre spaces (not raw Arctic text alone, which penalized non-Arctic text spaces). Keep `popular` and `random` controls passing as a sanity check whenever changing the matcher.
- **AniList & MAL fetcher traps**:
  - AniList live ceiling is 30 req/min (`Pacer.Observe` clamps to 0.8 of `X-RateLimit-Limit`). Batching aliases (`--batch 20`, capped 25) is the only throughput lever; latency-bound, not budget-bound.
  - One private AniList user in a batch 404s the whole request and nulls every alias; never trust a null above batch size 1. Recover offenders via GraphQL `locations[].column` on `status: 404` only.
  - `fetch-coread-graph.cs build` uses hash partitions (`PairsPerPass = 12M`) to bound memory; print progress in any multi-minute phase.
  - MAL has no working API; `fetch-reco-graph.cs` scrapes `manga/{id}/_/userrecs` with browser UA + gzip at 30 req/min. AniList and MAL votes are different units and are rescaled by per-provider p90 in `RecoGraphCache.ReadPairs`; `meta.providers` must be derived from actual edges, never hardcoded.
- **Page-share twins and graded readers**: the eval's `--common` table must come from the engine being graded (a table from another engine's pages leaves the new engine's hubs undamped and fails `overlap`) and from readers outside the graded set on BOTH shelf kinds. The same AniList reader often has a CURRENT and a COMPLETED shelf: a CURRENT twin built from readers 501 to 1,500 held 54 of the first 500 COMPLETED readers, which the harness refuses unless `--common-unchecked` is passed. Build twins with `eval-overlap.py table` over both dumps (or `--graded-from`), never with `--common-unchecked`.
- **Staggered artifact jobs**: startup jobs are staggered (prebuilt index, reco graph, co-read graph, taste vectors, feel vectors; taste and feel vectors run last because installing either invalidates `VectorIndexCache`).

## Feel vectors and the avoid channel (2026-11-29, review round)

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

## Experiment history

All measurements, sweeps, and rejected experiments from earlier iterations are preserved verbatim in `distribution/history/`:

| File | Topics |
| --- | --- |
| [history/pre-v4-and-graphs.md](history/pre-v4-and-graphs.md) | Search RRF/popularity/tag tuning, 4-bit vector index, vote & co-read graphs, genre cosine fix, seed weights, `MaxSeedQueries`, `SeedSelection` |
| [history/v4.md](history/v4.md) | MangaUpdates labels (`mu`/`mu-human`), `--feel`, hierarchical tags (not shipped), behavioural taste vectors (shipped), franchise collapse (not shipped), credits, familiarity dial, reco passage (not shipped) |
| [history/v5.md](history/v5.md) | Reader cohorts, negative signals / avoid channel (`v5`, `v5.1`, `v5.2`, `rel-p12` shipped), `v5.3` 52k-reader re-sweep |
| [history/v6-v7.md](history/v6-v7.md) | `v6` 256-dim embeddings, `v7` judged panel, cleaned plot text (not shipped), EASE item-item channel + popularity damping, votes on the series rail, `--shelf-judged` |
| [history/v8.md](history/v8.md) | Shelf-relative fame cap, page-share penalty, `library --next` grader & gates, card captions (not changed), EASE at weight 1, `reco-profile-probe.py`, wider EASE table (not shipped) |
| [history/v9.md](history/v9.md) | MangaUpdates quality priors (not shipped), EASE `--statuses`, calibrated re-rank & side-taste lanes (`lanes2` shipped at 0.5), `tastemissing` (not shipped), co-read per-user cap |
| [history/v10-multimodal-feel.md](history/v10-multimodal-feel.md) | Full-catalogue public multimodal `feel-vectors.db` (`mm-hyb30-all`, shipped 2026-12-07 with matching `page-share-feel.db` after owner sign-off on borderline `CONFIRM CURRENT` `wantN, middle`), cone-shift packing (`c^2 = 0.25`), open-model judge calibration |
| [history/v11.md](history/v11.md) | Wave 0 outer 15% reserve split, two-path cluster-bootstrapped ruler (`eval-decision.py`), `--app-parity` / `--loss-report` / Step 2 label decomposition baseline, public regression packs, depth-30 cross-family judge v2, artifact `formatVersion` / `reserveSpec` lineage, [Wave 0b temporal design](history/v11-wave0b-temporal-design.md), Wave 1 semantics, Wave 2 personal-shelf blend, Wave 3 learned ranker (shipped by owner override after failing the strict reserve rule by one gate) |
| [history/v12-dated-ruler.md](history/v12-dated-ruler.md) | Wave 3 page judge and caption audit void (ranker never ran), caption audit rerun, `eval-dated-decision.py` rule with its measured margins, regrade of Wave 2, linear control and ranker on dated reading |

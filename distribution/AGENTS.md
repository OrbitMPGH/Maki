# AGENTS.md: distribution

Operational gotchas for the search/recommendation evaluation harnesses, crowd-graph fetchers, and artifact builders/publishers in `distribution/` (also relevant to `Maki.Metadata` embedding/recommendation code).

Historical experiment write-ups, benchmark tables, and "measured and NOT shipped" records live in `distribution/history/` (indexed at the bottom). Read the relevant history file before revisiting a past tuning decision or proposing a channel/knob change.

## Tool map

- **Search eval**: `eval-search.cs` (fuses dense + lexical + tags; `--engine title` scores FTS5 fallback; writes per-query RR CSVs to `.artifacts/eval/rr-<variant>-search[-<class>].csv`). `eval-embeddings.cs` scores the embedding model in isolation and never runs fusion.
- **Recommendation eval**:
  - `eval-reco.cs`: `spread` (synthetic narrow-and-deep profiles, over-fit/diversity check), `loo` (leave-one-out on `MAKI_CONFIG_DIR` library; tripwire only), `dial` (avoid-channel tag suppression).
  - `eval-reco-labels.cs`: held-out grading against `reco-edges.db` (`--labels reco`), `coread-edges.db` (`--labels coread`), `mu-edges.db` (`--labels mu` / `mu-human`), human-judged single-seed pairs (`--labels judged`), whole-shelf consensus pairs (`--shelf-judged`, RRF consensus across text, feel, taste and story-weighted tags at 1 pair per pick, with `popular` and `random` controls allowed), and real AniList reading lists (`library` mode, `--next` for the next-read grader).
  - `eval-compare.py`: paired bootstrap/McNemar comparison on RR/nDCG CSVs. Pass a fourth arg naming the metric when grading `--csv ndcg|r40`.
  - `eval-next-gates.py`: acceptance gates for `library --next` (`wantN`, `passed`, `runaway`, `overlap`, floor).
  - `eval-overlap.py table`: the page-share twin the eval grades against, from a page dump of the readers after the first `--skip`. Pass one dump per shelf kind (`--combine max`, the shipped rule) to build one table from both; a reader graded on either kind leaves every dump. A one-kind table graded on both kinds takes the other kind's dump through `--graded-from`.
  - `eval-regression-seeds.py`: regression check on the fixed set of single-seed failure cases (title-word collisions, audience leaks, genre confusion). Run alongside `single --labels judged` and `--labels mu-human` for rail changes.
  - `build-synthetic-shelves.py` / `synthetic-shelves.tsv`: 24 deterministic 30-seed mixed shelves (half visible to explicit `ShelfLanes`, half in its single-type single-bucket blind spot) generated from the public catalogue only.
  - `judge-page.py`: order-swapped pairwise LLM page judge over `synthetic-shelves.tsv` (scores overall preference, fit, coverage, variety, plus objective side-taste share). Run with `eval-next-gates.py` for whole-shelf changes.
  - `run-reco-suite.ps1`: standard regression suite.
- **Fetchers & builders**:
  - `fetch-reco-graph.cs` (AniList + MAL votes -> `.artifacts/reco-graph.db` working state + `reco-edges.db` shipped).
  - `fetch-coread-graph.cs` (AniList reading lists -> `.artifacts/coread-graph.db` working state + `coread-edges.db` shipped).
  - `build-mu-graph.cs` (folds MangaUpdates columns from the **full** dump into `.artifacts/mu-edges.db`; refuses standard dump where those columns are NULL).
  - `build-taste-vectors.cs` (`--fold-out k/n`), `build-feel-vectors.py` (distills 256-dim feel vectors from text + tags + genres + type + year + publishers against co-read/reco pairs; inherits `trainingFold` from `coread-edges.db`), `build-ease-table.py` (`--pop-damp 0.35`), `build-page-share.py` (one `--picks` per shelf kind, CURRENT and COMPLETED, `--combine max`), `build-reader-cohorts.cs`, `build-embeddings.cs`.
- **Packers & publishers**:
  - `graph-artifact.cs <reco|coread|taste|feel|cohorts|ease|pageshare>` and `publish-graph.ps1 -Graph reco|coread|taste|feel|cohorts|ease|pageshare|both|all` pack and publish artifacts. Tags are hardcoded per graph and must match `ReleaseTag` constants on the installers.

## Critical operational gotchas

- **File-based C# app cache (`%TEMP%\dotnet\runfile`)**: editing defaults in `src/` and re-running a `.cs` tool silently scores the **previous** build. Delete `%TEMP%\dotnet\runfile` when comparing `default` against edited defaults.
- **Bare variant name trap**: in `eval-reco-labels.cs`, passing `-- library farthest medoid` runs `default` twice; overrides need `name:key=value` (e.g. `medoid:seedselection=medoid`). Variant prefixes: `graph` for `RecoGraphTuning`, `coread` for `CoReadTuning`; shorthands `nograph`, `nocoread`, `nocrowd`.
- **`.artifacts/` vs `{ConfigDir}`**: fetchers and builders write to `.artifacts/`. `eval-reco.cs` reads installed `reco-edges.db`/`coread-edges.db` from `MAKI_CONFIG_DIR` (e.g. `.simulated/`) and silently no-ops if they are absent; copy them in by hand when testing against `.simulated/`.
- **Privacy gates (non-negotiable)**: `coread-graph.db` holds millions of per-user reading rows (`user_entry`, `user_state`, `pending_user`) and must **never** leave the machine. `graph-artifact.cs` and `CoReadInstaller` refuse any file with those tables before shape checks, and `force` never bypasses it. Only `pair` and `meta` ship.
- **SQLite NaN check**: always write `strength IS NULL OR NOT (strength > 0)`, never `strength <= 0` (SQLite stores NaN as NULL, which `<= 0` silently passes).
- **Fold partitioning**: `UserFold.Of` (FNV-1a, not `HashCode.Combine`) is duplicated verbatim in `build-taste-vectors.cs` and `eval-reco-labels.cs` and **must stay byte-identical**. Never grade an artifact whose `meta.trainingFold` includes the evaluated fold.
- **Locale pinning**: `eval-search.cs` pins `CultureInfo.InvariantCulture` so comma-locale machines do not emit uncomparable tables.
- **Grader integrity & metrics**:
  - `eval-reco-labels.cs` force-disables the graded channel (`reco` kills vote graph, `coread` and `library` kill co-read).
  - Never read recall, nDCG, or diversity without `pop` (median popularity rank) and `--strata` (seed popularity strata). Read `--feel` on `single` and `small` (it saturates in `library` mode except franchise rate).
  - Grade fame/sameness changes on `CURRENT` (or `CURRENT,COMPLETED`) shelves too; `COMPLETED` shelves hide ongoing-hit crowding.
  - `--labels mu` (tag-derived) cannot grade tag changes; use `--labels mu-human`.
  - Acceptance for whole-shelf ranking changes is `library --next` + `eval-next-gates.py` on both `COMPLETED` and `CURRENT` shelves (`dev` then `confirm`), plus `judge-page.py` over `distribution/synthetic-shelves.tsv` (watching both `lanes_visible=1` and blind-spot `lanes_visible=0` slices) and the `.simulated` library check. Plain nDCG@40 is not a gate.
  - Acceptance for series-page ("More like this") rail changes is `single --labels judged`, `single --labels mu-human` (`dev` then `confirm`), and `eval-regression-seeds.py` on the regression seed set.
  - `--shelf-judged` matches each recommended pick to the shelf via RRF consensus across text, feel, taste and story-weighted tag+genre spaces (not raw Arctic text alone, which penalized non-Arctic text spaces). Keep `popular` and `random` controls passing as a sanity check whenever changing the matcher.
- **AniList & MAL fetcher traps**:
  - AniList live ceiling is 30 req/min (`Pacer.Observe` clamps to 0.8 of `X-RateLimit-Limit`). Batching aliases (`--batch 20`, capped 25) is the only throughput lever; latency-bound, not budget-bound.
  - One private AniList user in a batch 404s the whole request and nulls every alias; never trust a null above batch size 1. Recover offenders via GraphQL `locations[].column` on `status: 404` only.
  - `fetch-coread-graph.cs build` uses hash partitions (`PairsPerPass = 12M`) to bound memory; print progress in any multi-minute phase.
  - MAL has no working API; `fetch-reco-graph.cs` scrapes `manga/{id}/_/userrecs` with browser UA + gzip at 30 req/min. AniList and MAL votes are different units and are rescaled by per-provider p90 in `RecoGraphCache.ReadPairs`; `meta.providers` must be derived from actual edges, never hardcoded.
- **Page-share twins and graded readers**: the eval's `--common` table must come from the engine being graded (a table from another engine's pages leaves the new engine's hubs undamped and fails `overlap`) and from readers outside the graded set on BOTH shelf kinds. The same AniList reader often has a CURRENT and a COMPLETED shelf: a CURRENT twin built from readers 501 to 1,500 held 54 of the first 500 COMPLETED readers, which the harness refuses unless `--common-unchecked` is passed. Build twins with `eval-overlap.py table` over both dumps (or `--graded-from`), never with `--common-unchecked`.
- **Staggered artifact jobs**: startup jobs are staggered (prebuilt index, reco graph, co-read graph, taste vectors, feel vectors; taste and feel vectors run last because installing either invalidates `VectorIndexCache`).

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

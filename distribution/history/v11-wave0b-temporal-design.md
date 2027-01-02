# Wave 0b: Time-Ordered Benchmark Design and AniList Terms Review

Date: 2026-12-17. Design, rights check, and owner-approved execution on 6,000 non-reserved Fold 0 readers.

Since 2026-12-22 these cohorts carry seed dates and a fixed dev/confirm split, and decide whole-shelf changes: `v12-dated-ruler.md`.

## 1. Live AniList API v2 Terms Check

Checked against AniList API v2 documentation (`docs.anilist.co`, 2026-12-17):

- **Mass collection / hoarding:** *"Hoarding or mass collection of data from the AniList API is strictly prohibited."*
- **Backup / storage:** *"Using the AniList API as a backup or data storage service is strictly prohibited."*
- **Rate limits:** Nominal 90 req/min, frequently throttled to 30 req/min during degraded periods, with burst limiting and 1-minute IP timeouts on HTTP 429.
- **Commercial / competing services:** Free for non-commercial use (or commercial revenue under $150/month); competing non-complementary list trackers are prohibited without authorization.
- **Educational exception:** AniList notes greater leniency only for isolated educational projects (e.g., school assignments).

### Rights Conclusion

Even a scoped 6,000-reader dated refetch (300 to 400 batched requests) is bulk collection of user reading lists from the AniList API and falls under the *"hoarding or mass collection"* prohibition unless AniList grants explicit written permission (`contact@anilist.co`).

### Owner Decision (2026-12-17)

No written permission from AniList has been obtained. The project owner explicitly assumed responsibility and authorized a scoped, local-only Fold-0 evaluation fetch for Wave 0b and future waves as needed under strict local isolation rules (non-reserved readers only, separate local `.artifacts/coread-temporal-eval.db`, paced below rate limit, never overwriting `.artifacts/coread-graph.db`, never training models on the temporal snapshot, and never redistributing or committing per-user tables). Any redistribution or broader collection still requires explicit written AniList permission.

### Owner Decision (2026-12-26)

The owner was shown the rule above and the terms, and chose a full refresh anyway, without written permission from AniList: the public lists of the 53,060 readers behind the September files, then the recommendation votes of every title. Private accounts are not asked again, a list that has since gone private drops out, and per-reader rows stay on this machine as before. The new data is in `.artifacts/refresh-2026-12-26/`; `.artifacts/coread-graph.db` and `reco-graph.db` keep the September data. The rebuilt files passed a check on 424 readers' new starts (startN@40 0.0388 to 0.0466, +0.0078 [+0.0028, +0.0133], "More like this" level), and the owner had them published on 2027-01-02.

## 2. Benchmark Design

The benchmark addresses every limitation identified in `PLAN.md` section 4 (item 11) and `critics/astra.md` (finding 6).

### 2.1 Scope and Storage Isolation

- **Readers:** Strictly limited to non-reserved dev evaluation readers (or a dedicated temporal evaluation slice outside the 15% outer reserve `maki-reserve-v2:1500`). Never touch training folds or overwrite `.artifacts/coread-graph.db`.
- **Separate snapshot file:** Write to `.artifacts/coread-temporal-eval.db` (strictly local, git-ignored, refused by `graph-artifact.cs` via the `user_*` prefix gate). Never mutate `.artifacts/coread-graph.db`.
- **Fields:** `startedAt`, `completedAt`, `createdAt`, `updatedAt`, `progress`, `repeat`, `score`, `status` (matching `research/recommender/2026-11-20-dated-lists/probe.py`).
- **Withdrawal / reconciliation:** Record `fetch_status` (`ok`, `404_private`, `error`) and snapshot timestamp per user so deleted/private accounts are tracked explicitly rather than silently left stale.

### 2.2 Known Data Limits (from 198-User Probe)

From `research/recommender/2026-11-20-dated-lists/probe-output.txt`:

| Status | Entries | `startedAt` | `completedAt` | `createdAt` | `progress` |
|---|---:|---:|---:|---:|---:|
| `COMPLETED` | 27,719 | 30.4% | 69.3% | 74.5% | 95.7% |
| `CURRENT` | 23,165 | 71.5% | 0.9% | 86.2% | 82.0% |
| `PLANNING` | 25,199 | 4.9% | 0.2% | 77.6% | 0.8% |
| `DROPPED` | 3,638 | 43.4% | 3.4% | 84.6% | 81.1% |

- 74% of readers date at least 50% of `COMPLETED` rows; 57% date at least 80%.
- 22% of readers have at least 50% of their dated completions on a single day (bulk import or catch-up logging).
- A single snapshot cannot reconstruct historical `PLANNING` lists, historical progress, historical ratings, or what titles the reader had been exposed to at an earlier cutoff date. Finishing an already-started series is continuation, not discovery.

### 2.3 Evaluation Protocol (Retrospective Ordering Test)

Label this explicitly as a **retrospective ordering test**, not a causal next-read simulator:

1. **Global cutoff `T_cut`** (e.g., `2025-01-01` for a 12-month follow-up window through `2025-12-31`, with reader-level 80/20 split reported alongside global cutoff):
   - **Snapshot hygiene:** Reject any entry date strictly after the reader's `fetched_at` snapshot date before constructing day blocks, cutoffs, or targets. Exclude contradictory catalog entries whose effective publication date exceeds `T_end` from seeds and targets before cohort qualification and IDCG scoring.
   - **Pre-cutoff visible shelf (seeds) and exclusions:** Positive-shelf entries (`COMPLETED`, `CURRENT`, `REPEATING`, `PAUSED`) with `startedAt < T_cut` or `completedAt < T_cut` form the pre-cutoff seeds (all pre-cutoff seeds retained for discovery-only affinity checks; newest 300 passed to ranking). Every entry with pre-cutoff reading evidence (`startedAt < T_cut` or `completedAt < T_cut`) regardless of current status (including `DROPPED` and pre-cutoff dated `PLANNING`), plus undated `COMPLETED`/`CURRENT`/`REPEATING`/`PAUSED`/`DROPPED` entries, are excluded from candidates and targets. Snapshot ratings are omitted from temporal requests and `seedweights=score` is rejected so post-cutoff ratings cannot leak across `T_cut`.
   - **Outcome A (dated starts, primary discovery signal):** All eligible dated starts (`COMPLETED`, `CURRENT`, `REPEATING`, `PAUSED`, `DROPPED`) with `T_cut <= startedAt <= T_end` (strictly after the last seed date), excluding titles already in the pre-cutoff exclusion set. Including subsequently dropped starts prevents survivorship bias; retained starts (`startN_ret@40`, excluding `DROPPED`) and top-page `dropped` rate are reported alongside primary `startN@40`.
   - **Outcome B (post-cutoff completions with no recorded pre-cutoff start date):** `COMPLETED`/`REPEATING` entries with `T_cut <= completedAt <= T_end` and no recorded pre-cutoff `startedAt`. Because ~67% of `COMPLETED` entries lack `startedAt`, Outcome B mixes newly started in-window completions with undated-start continuations; Outcome A remains the primary discovery metric. Titles with a recorded `startedAt < T_cut` and `completedAt` in `[T_cut, T_end]` stay in the pre-cutoff exclusion set and are tracked separately as `known_continuations`.
   - **Ties:** Same-day entries form a single date block (never split across train/test on the same calendar day).
2. **Bulk-day and attrition filters:**
   - Primary clean cohort: readers with at least 15 dated pre-cutoff seeds across at least 8 distinct calendar days, single-day share under 50%, and at least 3 dated post-cutoff targets.
   - Report attrition table by list size, format (`manga` vs `manhwa` vs `manhua`), and date completeness, plus sensitivity runs relaxing the bulk-day threshold (30% vs 50% vs none).
3. **Catalogue and artifact temporal hygiene:**
   - Censor impossible future releases (`published_start_date > T_end`) from the candidate universe.
   - Report explicitly that models trained on undated lists from other readers carry mild global-future co-occurrence for post-cutoff releases; stratify results into `pre_cutoff_catalog` (`year < T_cut.year`) vs `post_cutoff_releases`.
4. **Metrics reported:**
   - `startN@40` / `startN@20` (rarity-weighted nDCG on Outcome A dated starts)
   - `startN_new@40` (discovery-only: excluding same-franchise and same-creator titles relative to pre-cutoff seeds)
   - `completeN@40` / `completeN_new@40` (Outcome B)
   - `passed` and `passed_exp` (format-exposure-matched household misses)
   - Comparison against popularity-only and recency-only baselines.

### 2.4 Gate for Asymmetric `PLANNING` Training

Per `PLAN.md` item 9, training EASE or any ranker on `PLANNING` targets was blocked until this retrospective temporal benchmark was built and baselined. With section 3 completed below (under owner override on local evaluation data), Wave 2 `PLANNING`-trained arms can be graded directly against dated post-cutoff starts (`Outcome A`) once Wave 2 rebuilds reserve-excluded (`maki-reserve-v2:1500`) training artifacts.

## 3. Executed Fetch, Attrition Tables, and Retrospective Baseline (2026-12-17)

### 3.1 Tooling and Local Fetch

- **Fetcher:** `distribution/fetch-temporal-eval.py` (tested by `distribution/test-temporal-eval.py`, 9 tests). Enforces read-only `--source`, refuses path equality and hard-link aliasing (`os.path.samefile`) with `--out`, validates existing destination metadata read-only before opening WAL, persists and validates the sampling manifest (`reserveSpec`, `evalFold`, `sampleSeed`, `minEntries`, `sampleUsers`, `selectionDigest`, including prefix-hash verification on expansion) on resume, requires an active `--exclude-reserve` (`maki-reserve-v2:1500`), enforces `--max-requests` at the HTTP attempt boundary, preserves non-404 failures as retryable errors (marking `404_private` only on explicit GraphQL 404), and writes `user_state` and `user_entry` tables (`trainingFold=eval-only`, `purpose=wave0b-temporal-eval`), refused by `graph-artifact.cs` and by training builders (`fetch-coread-graph.cs`, `build-ease-table.py`, `build-taste-vectors.cs`, `build-reader-cohorts.cs`).
- **Measured AniList rate limit:** Live probing on 2026-12-17 showed AniList bills **1 rate-limit unit per `MediaListCollection` GraphQL alias** out of a `30/min` sliding budget (`n=1` leaves 29, `n=10` leaves 14, `n=15` returns HTTP 429). Pacing by alias units (`--batch 10 --upm 28`, adaptive step-down to 26 on any 429) sustained 25.2 to 27.6 users/min across 6,000 users with 0 errors.
- **Fetched snapshot (`.artifacts/coread-temporal-eval.db`, strictly local, git-ignored):**
  - `6,000` sampled Fold `0/4` readers: **`5,981` `ok`** (`99.7%`), `19` `404_private`, `0` `error`, **`2,641,708`** total list entries (`1,244,864` carrying at least one full `startedAt` or `completedAt` date; `1,396,844` lacking both).
  - Reserve check (`maki-reserve-v2:1500`): **`0/6,000`** reserved users; **`0/6,000`** outside Fold `0/4`.
  - Date fill rates across the 6,000-user snapshot: `COMPLETED` (`930,659` rows: `33.2%` `startedAt`, `68.5%` `completedAt`, `72.6%` `createdAt`), `CURRENT` (`649,826` rows: `68.5%` `startedAt`, `80.7%` `createdAt`), `PLANNING` (`828,364` rows: `80.9%` `createdAt`), `DROPPED` (`120,040` rows: `44.8%` `startedAt`), `PAUSED` (`110,579` rows: `45.9%` `startedAt`).
- **Temporal harness:** `distribution/eval-temporal.py` (tested by `distribution/test-eval-temporal.py`, 9 tests) paired with `--requests-jsonl`, `--export-index-meta`, mandatory `--fold-users` and `split=all` enforcement, strict `DateOnly` `max_publish_date` censoring, `seedweights=score` refusal on temporal requests, full exclusion/score `RequestDigest` hashing (scoped to temporal requests so non-temporal `library` digests stay unchanged), catalogue/index/picks/awareness provenance digests (`indexIdDigest`, `indexMetaDigest`, `dumpSeriesDigest`, `requestsJsonlSha256`, `picksTsvSha256`, `next-listed.tsv.json`), `artifactFolds` and `commonUnchecked` validation, and the `recency` baseline (`year DESC, popularity ASC, id ASC`) in `distribution/eval-reco-labels.cs`.
- **Page-share isolation and hygiene counts:** Excluding the `815` overlapping `ok` dev readers listed in `mm_hyb30_all_twin.tsv.provenance.json` (`820` across all 6,000 sampled readers) left **`5,166`** clean `ok` readers and passed `CommonTableLeak` without `--common-unchecked`. Hygiene filters rejected `3,056` post-snapshot user dates (`reader80` max `t_end = 2026-12-17`), censored `55,716` (`global`) / `57,539` (`reader80`) pre-cutoff non-positive entries (including `DROPPED`, pre-cutoff dated `PLANNING`, and duplicate-alias pre-cutoff evidence), dropped `27`/`9` contradictory post-`t_end` seeds and `7`/`11` contradictory post-`t_end` targets before IDCG, and tracked `8,929` (`global`) / `22,860` (`reader80`) known continuations separately.

### 3.2 Cohort Attrition

All numbers below start from the `5,166` `ok` readers outside `maki-reserve-v2:1500` and outside the legacy Fold-0 page-share table.

#### Global cutoff (`2025-01-01` to `2025-12-31`, `1,696` scored readers)

| Slice | `ok` | `pre>=15` | `days>=8` | `bulk<50%` | `clean50 A` | `clean50 B` | `clean30 A` | `unfilt A` |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| **Overall** | **5,166** | **3,813** | **3,382** | **3,170** | **1,460** | **1,243** | **1,353** | **1,529** |
| List `<50` | 655 | 304 | 177 | 166 | 5 | 6 | 2 | 5 |
| List `50-149` | 1,422 | 937 | 766 | 704 | 137 | 91 | 119 | 147 |
| List `150-399` | 1,533 | 1,216 | 1,113 | 1,031 | 449 | 365 | 411 | 474 |
| List `400+` | 1,556 | 1,356 | 1,326 | 1,269 | 869 | 781 | 821 | 903 |
| Format `manga` | 4,342 | 3,230 | 2,879 | 2,714 | 1,169 | 1,019 | 1,096 | 1,218 |
| Format `manhwa` | 666 | 455 | 387 | 345 | 224 | 177 | 196 | 241 |
| Format `manhua` | 9 | 6 | 4 | 4 | 2 | 1 | 2 | 2 |
| Format `mixed` | 149 | 122 | 112 | 107 | 65 | 46 | 59 | 68 |
| Dates `<50%` | 1,380 | 554 | 514 | 498 | 123 | 116 | 116 | 125 |
| Dates `50-79%` | 984 | 884 | 846 | 813 | 396 | 334 | 372 | 410 |
| Dates `>=80%` | 2,802 | 2,375 | 2,022 | 1,859 | 941 | 793 | 865 | 994 |

#### Reader 80/20 split (`reader80`, `3,370` scored readers across `1,934` distinct `t_cut` and `1,251` distinct `t_end` dates)

| Slice | `ok` | `pre>=15` | `days>=8` | `bulk<50%` | `clean50 A` | `clean50 B` | `clean30 A` | `unfilt A` |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| **Overall** | **5,166** | **4,005** | **3,442** | **3,261** | **2,969** | **2,685** | **2,651** | **3,115** |
| List `<50` | 655 | 256 | 140 | 136 | 96 | 61 | 77 | 99 |
| List `50-149` | 1,422 | 1,009 | 768 | 712 | 598 | 485 | 518 | 642 |
| List `150-399` | 1,533 | 1,294 | 1,148 | 1,073 | 994 | 888 | 872 | 1,050 |
| List `400+` | 1,556 | 1,446 | 1,386 | 1,340 | 1,281 | 1,251 | 1,184 | 1,324 |
| Format `manga` | 4,341 | 3,271 | 2,856 | 2,711 | 2,461 | 2,269 | 2,220 | 2,575 |
| Format `manhwa` | 667 | 589 | 463 | 434 | 400 | 329 | 337 | 426 |
| Format `manhua` | 9 | 6 | 5 | 5 | 5 | 5 | 5 | 5 |
| Format `mixed` | 149 | 139 | 118 | 111 | 103 | 82 | 89 | 109 |
| Dates `<50%` | 1,380 | 549 | 507 | 488 | 381 | 355 | 339 | 389 |
| Dates `50-79%` | 984 | 904 | 852 | 820 | 768 | 675 | 711 | 794 |
| Dates `>=80%` | 2,802 | 2,552 | 2,083 | 1,953 | 1,820 | 1,655 | 1,601 | 1,932 |

Selection bias note: the global 2025 window heavily favors active heavy readers (`400+` lists account for `869/1,460 = 59.5%` of `clean50 A`, while `<50` lists survive at `0.8%`). Reporting `reader80` alongside `global` retains small and mid-size shelves (`96` `<50` and `598` `50-149` readers).

### 3.3 Retrospective Baseline Results (Legacy Fold-0 Artifacts, `--app-parity`, Diagnostic Only)

Scored with `cfg-f0`, `feel-mm-hyb30-all.db`, `ease-f0.db`, and `mm_hyb30_all_twin.tsv` (`--allow-legacy-unreserved-artifacts`). Because these pre-Wave-0 artifacts predate reserve exclusion (the legacy page-share provenance contains 278 reserved readers and sidecars declare `legacyUnreservedArtifacts=true`), these results are diagnostic only and cannot establish reserve-clean acceptance; Wave 2 will rebuild reserve-excluded artifacts before running acceptance decisions. Verified **`0` post-`T_end` release leaks** (`0` undated catalog picks in `global` and `1` across 128,000 `shipped` top-40 slots in `reader80`), **`0` owned-title leaks**, **`0` impossible targets**, and **`0` shortages** across every variant and bulk-day cohort, with exact C#/Python provenance binding (`requestsJsonlSha256`, `indexIdDigest`, `indexMetaDigest`, `dumpSeriesDigest`, `picksTsvSha256`, `next-listed.tsv.json`, `foldUsers`, `artifactFolds`, `commonUnchecked=false`, `readerIds`, `seeds`, `positives`, `requestDigest`).

Hindsight caveat: `max_publish_date` censors titles published after `T_end` (window close), not `T_cut`, so "0 post-`T_end` leaks" guarantees no post-window titles appear rather than that every candidate existed on `T_cut`. Furthermore, `recency` (`year DESC, popularity ASC`) and `popular` rank by snapshot `PopularityAt` (Dec 2026), which uses hindsight over which releases became popular; their `post_cutoff_releases` scores are hindsight-assisted upper-bound references, not realizable causal baselines.

#### Global `2025-01-01..2025-12-31` (`primary_lt50`: Outcome A `n = 1,460`, retained `n = 1,449`, Outcome B `n = 1,243`)

| Variant | `startN@40` | `startRet@40` | `startN@20` | `startN_new@40` | `compN@40` | `compNew@40` | `passed` | `passExp` | `house` | `overlap` | `affHitA` |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `shipped` | 0.051 | 0.052 | 0.045 | 0.021 | 0.054 | 0.023 | 17.4% | 17.1% | 25.5% | 1.1% | 55.5% |
| `popular` | 0.013 | 0.013 | 0.009 | 0.013 | 0.010 | 0.010 | 84.7% | 73.2% | 99.8% | 54.4% | 15.4% |
| `recency` | 0.022 | 0.022 | 0.021 | 0.015 | 0.000 | 0.000 | 0.0% | 0.0% | 0.0% | 99.3% | 38.2% |

- **Paired bootstrap 95% CIs vs `shipped` (2,000 resamples):**
  - `popular - shipped`: `startN@40 = -0.0383 [-0.0419, -0.0347]`, `startN_ret@40 = -0.0385 [-0.0423, -0.0349]`, `startN_new@40 = -0.0084 [-0.0109, -0.0060]`, `completeN@40 = -0.0437 [-0.0478, -0.0395]`, `passed_exp = +56.1 pp`.
  - `recency - shipped`: `startN@40 = -0.0291 [-0.0330, -0.0256]`, `startN_ret@40 = -0.0294 [-0.0334, -0.0255]`, `startN_new@40 = -0.0063 [-0.0092, -0.0036]`, `completeN@40 = -0.0537 [-0.0580, -0.0495]`.
- **Catalog era stratification (`pre_cutoff_catalog` `n = 1,457` vs `post_cutoff_releases` `n = 930` on Outcome A):**
  - `shipped`: `pre = 0.050`, `post = 0.016` (`compN@40`: `pre = 0.055`, `post = 0.005`).
  - `popular`: `pre = 0.015`, `post = 0.000`.
  - `recency`: `pre = 0.000`, `post = 0.080`.
- **Bulk-day sensitivity (`shipped` `startN@40` / `startN_ret@40` / `startN_new@40` / `compN@40`):**
  - `strict_lt30` (`n = 1,353` A / `1,142` B): `0.052` / `0.052` / `0.021` / `0.054`
  - `primary_lt50` (`n = 1,460` A / `1,243` B): `0.051` / `0.052` / `0.021` / `0.054`
  - `unfiltered` (`n = 1,529` A / `1,311` B): `0.050` / `0.051` / `0.021` / `0.055`
- **Loss funnel (`shipped`, 87,099 Outcome A + B union targets across all 1,696 scored readers, including `bulk >= 50%`):** `shown@40` 5.2% (`@20` 3.0%, `@10` 1.7%); lost: `not_retrieved` 12.4%, `floored` 0.0%, `collapsed` 0.0%, `window` 55.4%, `score` 26.4%, `cap` 0.5%, `lanes` 0.2%, `edition` 0.0%, `spread` 0.0%.

#### Reader 80/20 split (`primary_lt50`: Outcome A `n = 2,969`, retained `n = 2,956`, Outcome B `n = 2,685`)

| Variant | `startN@40` | `startRet@40` | `startN@20` | `startN_new@40` | `compN@40` | `compNew@40` | `passed` | `passExp` | `house` | `overlap` | `affHitA` |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `shipped` | 0.059 | 0.059 | 0.049 | 0.026 | 0.064 | 0.027 | 21.8% | 21.4% | 30.2% | 1.3% | 54.0% |
| `popular` | 0.019 | 0.019 | 0.014 | 0.020 | 0.015 | 0.014 | 85.6% | 73.9% | 99.8% | 57.3% | 12.7% |
| `recency` | 0.014 | 0.014 | 0.014 | 0.011 | 0.001 | 0.001 | 7.3% | 5.1% | 7.5% | 31.4% | 27.8% |

- **Paired bootstrap 95% CIs vs `shipped` (2,000 resamples):**
  - `popular - shipped`: `startN@40 = -0.0399 [-0.0428, -0.0371]`, `startN_ret@40 = -0.0399 [-0.0429, -0.0371]`, `startN_new@40 = -0.0063 [-0.0083, -0.0043]`, `completeN@40 = -0.0491 [-0.0520, -0.0460]`, `passed_exp = +52.5 pp`.
  - `recency - shipped`: `startN@40 = -0.0451 [-0.0484, -0.0420]`, `startN_ret@40 = -0.0450 [-0.0483, -0.0419]`, `startN_new@40 = -0.0156 [-0.0178, -0.0135]`, `completeN@40 = -0.0629 [-0.0659, -0.0599]`.
- **Catalog era stratification (`pre_cutoff_catalog` `n = 2,968` vs `post_cutoff_releases` `n = 1,963` on Outcome A; year-only and month-only ambiguous cutoffs excluded):**
  - `shipped`: `pre = 0.059`, `post = 0.020` (`compN@40`: `pre = 0.064`, `post = 0.022`).
  - `popular`: `pre = 0.022`, `post = 0.004`.
  - `recency` (hindsight popularity): `pre = 0.002`, `post = 0.035`.
- **Bulk-day sensitivity (`shipped` `startN@40` / `startN_ret@40` / `startN_new@40` / `compN@40`):**
  - `strict_lt30` (`n = 2,651` A / `2,387` B): `0.060` / `0.060` / `0.026` / `0.064`
  - `primary_lt50` (`n = 2,969` A / `2,685` B): `0.059` / `0.059` / `0.026` / `0.064`
  - `unfiltered` (`n = 3,115` A / `2,832` B): `0.058` / `0.058` / `0.026` / `0.063`
- **Loss funnel (`shipped`, 166,971 Outcome A + B union targets across all 3,370 scored readers, including `bulk >= 50%`):** `shown@40` 5.7% (`@20` 3.3%, `@10` 1.9%); lost: `not_retrieved` 11.4%, `floored` 0.0%, `collapsed` 0.0%, `window` 56.2%, `score` 26.0%, `cap` 0.5%, `lanes` 0.2%, `edition` 0.0%, `spread` 0.0%.

### 3.4 Key Takeaways for Wave 2

1. **Strong overall signal and tight CIs:** `shipped` beats both `popular` and `recency` by 2.3x to 4.2x on `startN@40` and beats `popular` by 4.3x (`reader80`) to 5.4x (`global`) on `completeN@40` (while `recency` scores `0.000` to `0.001` on completions), with paired 95% CI half-widths of `0.003` to `0.004` across `1,460` (`global`) and `2,969` (`reader80`) readers, and virtually zero sensitivity to bulk-day thresholds (`30%` vs `50%` vs unfiltered) or to retained-vs-all starts (`0.051` vs `0.052` on `global`, `0.059` vs `0.059` on `reader80`).
2. **Post-cutoff release diagnostic (with hindsight caveat):** `63.7%` (`930/1,460`) of active `global` readers started at least one 2025 release during 2025, where `shipped` scores `0.016` on `post_cutoff_releases` versus `0.050` on `pre_cutoff_catalog` (`0.020` vs `0.059` on `reader80`). `recency` reaches `0.080` (`global`) and `0.035` (`reader80`) on `post_cutoff_releases`, but because `recency` uses Dec 2026 snapshot popularity and candidates are censored to `T_end` rather than `T_cut`, treat `recency` as a hindsight-assisted ceiling reference rather than a realizable causal cold-start baseline; compare Wave 2 candidates against `shipped` on `pre_cutoff_catalog` and `post_cutoff_releases` separately rather than gating against `recency`.
3. **Scoring dominates temporal loss too:** Even on future-ordered targets (Outcome A + B union across all scored readers), `81.8%` (`global`) to `82.2%` (`reader80`) of lost targets enter the retrieved pool and are dropped in `window + score`, while `not_retrieved` roughly doubles versus static splits (`11.4%` to `12.4%` vs `5.4%` to `6.9%`).

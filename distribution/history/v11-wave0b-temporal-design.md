# Wave 0b: Time-Ordered Benchmark Design and AniList Terms Review

Date: 2026-12-17. Design and rights check only. No network fetch was executed.

## 1. Live AniList API v2 Terms Check

Checked against AniList API v2 documentation (`docs.anilist.co`, 2026-12-17):

- **Mass collection / hoarding:** *"Hoarding or mass collection of data from the AniList API is strictly prohibited."*
- **Backup / storage:** *"Using the AniList API as a backup or data storage service is strictly prohibited."*
- **Rate limits:** Nominal 90 req/min, frequently throttled to 30 req/min during degraded periods, with burst limiting and 1-minute IP timeouts on HTTP 429.
- **Commercial / competing services:** Free for non-commercial use (or commercial revenue under $150/month); competing non-complementary list trackers are prohibited without authorization.
- **Educational exception:** AniList notes greater leniency only for isolated educational projects (e.g., school assignments).

### Rights Conclusion

Even a scoped 6,000-reader dated refetch (300 to 400 batched requests) is bulk collection of user reading lists from the AniList API and falls under the *"hoarding or mass collection"* prohibition unless AniList grants explicit written permission (`contact@anilist.co`).

**Recommendation:** Keep Wave 0 through Wave 3 on the existing local snapshot (strictly no-fetch). Before running any dated refetch (Wave 0b eval-only or Wave 4 wider fetch), either:

1. Request written permission from `contact@anilist.co` describing the exact non-commercial, local-only evaluation scope (read-only aggregate metrics, zero redistribution of raw user lists, paced below rate limit), OR
2. Stay permanently on the no-fetch path and use Maki's own opt-in local exposure/outcome log (Wave 2 item 14) plus retrospective public benchmarks instead of any new AniList collection.

## 2. Benchmark Design (If Cleared by Rights Review and Owner)

If permission is granted and the owner approves a scoped eval-only refetch, the benchmark must address every limitation identified in `PLAN.md` section 4 (item 11) and `critics/astra.md` (finding 6).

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

1. **Global cutoff `T_cut`** (e.g., `2025-01-01` for a 12-month follow-up window through `2025-12-31`, or reader-level 80/20 split reported alongside global cutoff):
   - **Pre-cutoff visible shelf (seeds):** All entries with `startedAt < T_cut` or `completedAt < T_cut` (and undated entries marked `COMPLETED`/`PAUSED`/`DROPPED` are excluded from targets and censored from the candidate universe so pre-existing reads never score as false discoveries).
   - **Outcome A (dated starts, primary discovery signal):** Entries with `startedAt >= T_cut` (and `startedAt` strictly after the last seed date), excluding titles already on the pre-cutoff shelf.
   - **Outcome B (dated completions, continuation + discovery):** Entries with `completedAt >= T_cut` (reported separately from starts).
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

Per `PLAN.md` item 9, training EASE or any ranker on `PLANNING` targets remains blocked until either:
- This retrospective temporal benchmark is cleared and built (so `PLANNING`-trained arms are graded against actual post-cutoff dated starts rather than undated `PLANNING` labels), OR
- The owner explicitly waives `PLANNING`-target training on the no-fetch path.

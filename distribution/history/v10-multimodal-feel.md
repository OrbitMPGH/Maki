# Experiment history: v10 multimodal feel vectors (2026-12-06 to 2026-12-07)

**Status: Shipped (2026-12-07).** The `mm-hyb30-all` recipe passed `DEV CURRENT`, `DEV COMPLETED`, `CONFIRM COMPLETED` (lowering fame), `DEV/CONFIRM mu-human`, 100%-judged `eval-panel` dev rail, `synthetic-shelves.tsv` parity, and `--negatives`, with one borderline holdout slice (`CONFIRM CURRENT` `wantN, middle` `-0.0029 [-0.0059, -0.0000]`). After inspecting `.simulated` side-by-side diffs, the owner approved shipping both `feel-vectors-20261207.db.zst` (`feel-vectors-latest`, `sha256: 358e419bca117b9eaa4a528f3479d9c05a9f55ae2180ff0680cac9f64888df5c`) and its rebuilt `page-share-feel-20261207.db.zst` (`page-share-feel-latest`, `12,973` series from `6,000` `CURRENT+COMPLETED` `--combine max` pages, `sha256: 2e8350855b58af618c0719cd96430ea4b5e72cefe04709419bbdc344d6a318a5`).

Built via `distribution/build-feel-vectors.py` with zero C# runtime changes, keeping `/discover` semantic search (`embeddings.db`) and `RecommenderTuning.FeelAvoidFloor` (`0.70`) untouched. All remote Colab G4 precomputation used strictly public MangaBaka catalogue metadata and `cover_x250_x1` thumbnails from `cdn.mangabaka.dev`. All behavioural data (`coread-graph.db`, `coread-edges.db`, `mu-edges.db`, owner libraries, and holdout sets) remained strictly local on CPU. Total Colab G4 spend across Phases 0, 1, and 2 was ~78.4 CU.

---

## 1. Public Multimodal Features

1. **Title-free feel-card text (`Qwen/Qwen3-Embedding-8B`, 128,403 rows, 100% coverage):** PCA-1024 int8 cache; top 256 dims fed to the distiller (unit-normalized at 256d), and the leading 128 dims of that 256d-normalized vector fed to the content subspace.
2. **Full cover vision (`google/siglip2-so400m-patch14-384`, 128,095 rows, 99.8% coverage):** Raw 1152d int8 reduced via exact PCA to 128d. Full covers beat center-70% crops across all slices with no publisher-template leakage (`SamePub@5 = 27.4%` vs shipped `41.8%`). `facebook/dinov2-large` and center-70% crops were dropped after Phase 0.
3. **Vision-language cover + card (`Qwen/Qwen3-VL-Embedding-8B`, 128,095 rows, 99.8% coverage):** PCA-1024 int8 cache; top 128 dims unit-normalized.
4. **Structured LLM feel profiles (`Qwen/Qwen4-35B-A3B-FP8` `max_tokens=450` embedded with `Qwen/Qwen3-Embedding-8B`, 81,185 `safe + suggestive` rows, 63.2% coverage):** 100.0% parsed JSON with zero safety refusals and honest `thin_input: true` flags on sparse entries. Adult rows (`erotica + pornographic`) have no profile and are zero-padded in the distiller and handled by per-row weight renormalization in the content subspace.
5. **Local base inputs:** Shipped Arctic 256d vectors plus Maki's 814 public structured features (512 IDF non-spoiler tags, 40 genres, type, year, 256 publishers).

---

## 2. Recipe (`mm-hyb30-all`) and Cone-Matched Packing

- **Multimodal contrastive distiller (`D_mm_128`):** 6-epoch symmetric InfoNCE (`tau = 0.07`, `768` hidden units for `d_in > 1200`, 256d residual skip on `Q8_256`) trained locally on CPU (`~78s`, `<1.5 GB` RAM) against `coread-edges.db + reco-edges.db` over `[Q8_256 | SigLIP2_128 | Qwen3VL_128 | ProfQ4_128 | Arctic_256 | Meta_814]` (`1,710` dims), compressed to top-128 exact PCA coordinates.
- **Quad-modal content subspace (`C_all_127`):** Exact PCA-127 of `[Q8_128 (0.40) | SigLIP2_128 (0.15) | Qwen3VL_128 (0.20) | ProfQ4_128 (0.25)]` with per-row scaling `sqrt(w_i / sum_present w)` so adult series without profiles renormalize across `Q8 + SigLIP2 + Qwen3VL`. Note: `Q8_128` is sliced from the 256d-normalized `Q8_256` vector rather than re-normalized at 128d, so its per-row L2 norm sits slightly below 1 (preserving its PCA variance decay and reducing its effective weight slightly below 0.40 relative to unit-norm 128d blocks).
- **Order-preserving cone-matched 256d packing (`--content-weight 0.30 --cone-shift 0.25`):**
  `E = [sqrt(0.75 * 0.30) * C_all_127 | sqrt(0.75 * 0.70) * D_mm_128 | sqrt(0.25) * 1.0]`.
  Without cone shift, an orthogonal content/distilled hybrid compressed cosine spread (`top10 ~ 0.67`) and regressed `dev CURRENT` mainstream `wantN` (`-0.0074`). Adding the constant coordinate `c^2 = 0.25` preserves cosine rank order while restoring shipped feel-space geometry (`NN1 = 0.856`, `NN10 = 0.817`, `p99 = 0.696` vs shipped `NN1 = 0.878`, `NN10 = 0.836`, `p99 = 0.742`), keeping `RecommenderTuning.FeelAvoidFloor = 0.70` and `SemanticWeight` intact with zero C# edits.

---

## 3. Open-Model Offline Judge Calibration (Phase 0)

Calibrated against the existing Opus 5.5 pairwise (`3,019` pairs) and whole-page A/B (`190` swapped tasks) sets:

- **Pairwise (`effort="off"`):** `Qwen/Qwen4-35B-A3B-FP8` achieved `feel QWK = 0.7943`, `r = 0.8030`, `bias = +0.0713`, exact 72-seed system order. Ensembled with `google/gemma-4-31B-it` (`floor(avg + 0.4)`): **`feel QWK = 0.8247`, `bias = +0.0169`, `unrec QWK = 0.8157`**. (`Qwen/Qwen3.6-35B-A3B-FP8` failed at `QWK = 0.7137` and was rejected.)
- **Whole-page A/B (`effort="low"`):** `Qwen/Qwen4-35B-A3B-FP8` hit **`95.9%` (`71/74`) order-swap consistency** (ahead of `Gemma-4-31B-it` `85.3%` and `Qwen3.6-27B-FP8` `81.0%`), with `88.9%-100%` Opus agreement. Keep `max_tokens=1500` and attach the JSON schema when running whole-page A/B.

---

## 4. Complete Gate Results (`mm_hyb30_all` vs shipped Arctic feel)

Fold 0 (`cfg-f0`), evaluated with `mm_hyb30_all`'s own fold-safe page-share twin (`eval-overlap.py table --combine max --skip 500` over `1,500` unpenalized `CURRENT` + `1,500` `COMPLETED` fold-0 dev pages, excluding graded readers on both kinds) against `shipped` with `feelmax.tsv`.

### 4.1 Whole-shelf gates (`library --next` + `eval-next-gates.py`, `n = 500` each)

| Split & Shelf | `wantN` [95% CI] | `wantT` [95% CI] | `wantN, niche` | `wantN, middle` | `wantN, mainstream` | `passed` [95% CI] | `overlap` | Gate Verdict |
|---|---|---|---|---|---|---|---|---|
| **DEV `CURRENT`** | `+0.0006 [-0.0014, +0.0027]` | `+0.0017 [-0.0012, +0.0047]` | `+0.0022` | `+0.0015` | `-0.0017 [-0.0050, +0.0014]` | `+0.0 [-0.4, +0.4]` | `-0.0` better | **PASS** |
| **DEV `COMPLETED`** | `+0.0005 [-0.0015, +0.0025]` | `+0.0021 [-0.0007, +0.0049]` | `-0.0000` | `+0.0011` | `+0.0005` | `-0.3 [-0.6, +0.1]` | `-0.0` better | **PASS** |
| **CONFIRM `COMPLETED`** | `-0.0000 [-0.0020, +0.0020]` | `+0.0009 [-0.0019, +0.0036]` | `+0.0008` | `-0.0005` | `-0.0003` | `-0.4 [-0.7, -0.1]` better | `-0.0` better | **PASS, lowers fame** |
| **CONFIRM `CURRENT`** | `-0.0009 [-0.0029, +0.0011]` | `-0.0017 [-0.0045, +0.0012]` | `-0.0008` | `-0.0029 [-0.0059, -0.0000]`* | `+0.0010 [-0.0021, +0.0042]` | `-0.2 [-0.5, +0.2]` (`niche -0.6` better) | `-0.0` better | **FAIL (`wantN, middle`)** |

*Holdout disclosure:* On untouched `CONFIRM CURRENT`, pooled `wantN`, `mainstream`, `niche`, `passed`, and `overlap` all pass, while the `wantN, middle` third (`n = 166`) landed with upper 95% CI at `-0.0000` (`DEV CURRENT middle` was `+0.0015`). Per eval hygiene, no re-tuning was performed after reading `confirm`.

### 4.2 Series-page rail gates (`mu-human`, `eval-regression-seeds.py`, and `single --labels judged` dev rail)

**A. `single --labels mu-human` (`n = 500` each, 10,000-resample paired bootstrap):**

| Split | Slice (`n`) | `shipped` | `mm_hyb30_all` | Diff [95% CI] | `P > 0` |
|---|---|---:|---:|---|---:|
| **DEV** | All (`500`) | `0.1680` | `0.1720` | `+0.0040 [+0.0002, +0.0079]` | `0.981` |
| **DEV** | `20k+` tail (`119`) | `0.0670` | `0.0756` | `+0.0086 [+0.0001, +0.0202]` | `0.977` |
| **DEV** | Cold no-taste (`30`) | `0.0755` | `0.0807` | `+0.0052 [-0.0071, +0.0172]` | `0.800` |
| **DEV** | Manhwa/manhua (`49`) | `0.1632` | `0.1632` | `-0.0000 [-0.0084, +0.0076]` | `0.518` |
| **CONFIRM** | All (`500`) | `0.1680` | `0.1729` | `+0.0049 [+0.0013, +0.0086]` | `0.995` |
| **CONFIRM** | `20k+` tail (`108`) | `0.0690` | `0.0697` | `+0.0006 [-0.0077, +0.0087]` | `0.563` |
| **CONFIRM** | Cold no-taste (`32`) | `0.0627` | `0.0514` | `-0.0113 [-0.0302, +0.0017]` | `0.057` |
| **CONFIRM** | Manhwa/manhua (`56`) | `0.1240` | `0.1247` | `+0.0007 [-0.0126, +0.0130]` | `0.560` |

**B. `distribution/eval-regression-seeds.py` on the `mu-human` top-10 rail picks (`500` seeds, `5,000` picks each):**

| Split & Variant | `title_leak` | `audience_leak` | `ancillary_leak` | `median pop` | `top1k` |
|---|---:|---:|---:|---:|---:|
| **DEV `shipped`** | `178/5000 (3.6%)` | `341/5000 (6.8%)` | `24/5000 (0.5%)` | `11,734` | `8.9%` |
| **DEV `mm_hyb30_all`** | `192/5000 (3.8%)` | `335/5000 (6.7%)` | `19/5000 (0.4%)` | `11,297` | `9.1%` |
| **CONFIRM `mm_hyb30_all`** | `226/5000 (4.5%)` | `297/5000 (5.9%)` | `18/5000 (0.4%)` | `10,390` | `10.9%` |

*(Confirm `shipped` `eval-regression-seeds.py` leaks from the same run were `6.5%` audience and `0.4%` ancillary; confirm `shipped` picks file was not retained separately on disk.)*

**C. `single --labels judged` on `eval-panel` dev rail (`n = 300`, `1,299` previously unjudged picks scored by both `Qwen4-35B-A3B` and `Gemma-4-31B` to reach 100% coverage, `100.0%` within +/-1 agreement):**

- Strict `floor` lower bound (`opus + ens_q4_cal`): `feel@10` `1.7411 -> 1.8108` (`+0.0697 [+0.0547, +0.0851]`, `P>0 = 1.000`), `enjoy@10` `2.0192 -> 2.0619` (`+0.0427 [+0.0285, +0.0573]`, `P>0 = 1.000`), `good` (`feel>=2`) `66% -> 71%`, `poor` `1% -> 0%`, `nDCG` `0.810 -> 0.840`.
- Sensitivity range across `opus+qwen4` (`+0.0731`), `opus+gemma4` (`+0.0935`), and `opus+ens_q4_ceil` (`+0.0969`) all confirm `+0.07` to `+0.10` `feel@10` at `P>0 = 1.000`.
- *Not run:* `single --labels judged` on the `confirm` split (only dev `eval-panel` was judged).

### 4.3 Whole-page A/B, avoid channel, and prerequisites before any future publish

- **`synthetic-shelves.tsv` blind A/B (`Gemma-4-31B-it`, `48/48` valid JSON):** Parity with shipped (`lanes_visible=1`: `2-2-3` tie, `d_fit = +0.000`; `lanes_visible=0`: `1-3-3`, `d_fit = +0.000`, `d_var = +0.000`).
- **Fold-0 `--negatives` (`n = 500`):** `neg = 8%` (unchanged from shipped), `nDCG@40 = 0.240` (vs `0.242`), `overlap = 4.2%` (vs `4.3%`). `RecommenderTuning.FeelAvoidFloor = 0.70` stays unchanged.
- **Published artifacts (2026-12-07):** `feel-vectors-20261207.db.zst` (`feel-vectors-latest`, `128,403` vectors, `256` dims, `52,383` readers, `trainingFold: all`) and `page-share-feel-20261207.db.zst` (`page-share-feel-latest`, `12,973` series from `6,000` `CURRENT+COMPLETED` pages via `distribution/build-page-share.py --combine max`, `trainingFold: all`).

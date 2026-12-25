"""Builds recommendation-only contrastive feel vectors (feel-vectors.db) from public catalogue metadata
aligned against co-read and recommendation-vote pairs.

    # Shipped Arctic-only build (all readers, from .artifacts/):
    python distribution/build-feel-vectors.py --dump .artifacts/mangabaka.full.db --embeddings .artifacts/embeddings-base.db --coread .artifacts/coread-edges.db --reco .artifacts/reco-edges.db --out .artifacts/feel-vectors.db

    # Experimental multimodal build (mm-hyb30-all recipe; see distribution/history/v10-multimodal-feel.md):
    python distribution/build-feel-vectors.py --dump .artifacts/mangabaka.full.db --embeddings .artifacts/embeddings-base.db --coread .artifacts/coread-edges.db --reco .artifacts/reco-edges.db --qwen-text qwen3_8b_feel_pca1024.npz --cover-siglip cover_siglip2_128k_int8.npz --cover-vl cover_qwen3vl_128k_pca1024_int8.npz --profiles-emb emb_profile_qwen4_81k_pca1024_int8.npz --out .artifacts/feel-vectors.db

    # Eval build (fold-0-held-out config dir):
    python distribution/build-feel-vectors.py --config .artifacts/reco-gemini/cfg-f0 --output .artifacts/reco-gemini/cfg-f0/feel-vectors.db

Why this exists:
  embeddings.db carries raw Arctic text vectors shared with /discover semantic search. Raw text
  embeddings suffer from title-token leakage (8.9% on mu-human), synopsis-template noise, and weak
  cold-start feel matching (0.0107 nDCG@40 on zero-taste-vector mu-human seeds). This script trains
  a small 2-layer residual MLP with symmetric InfoNCE loss mapping public content features
  (256d text vector + top-512 IDF-weighted non-spoiler tags + genres + type + year + top-256
  publishers, plus optional public multimodal embedding caches) into a 256d unit-normalized
  recommendation-only vector space. Search stays on embeddings.db untouched.

Multimodal packing:
  When any multimodal embedding cache (--qwen-text, --cover-siglip, --cover-vl, --profiles-emb) is
  provided, the builder concatenates all loaded modalities into the contrastive distiller input
  (with 768 hidden units when d_in > 1200) and packs an orthogonal hybrid of the weighted content
  PCA subspace (with per-row weight renormalization for partial-coverage modalities such as
  safe+suggestive feel profiles) and the distilled subspace, plus an optional order-preserving
  cone-shift coordinate (default c^2 = 0.25) so nearest-neighbor and pair cosines align with
  RecommenderTuning.FeelAvoidFloor (0.70) without runtime changes. Note: --qwen-text is normalized
  at --qwen-text-dim (default 256) before slicing its leading --qwen-text-content-dim (default 128)
  PCA coordinates for content fusion, preserving PCA variance decay as measured in v10.

Output schema matches taste-vectors.db so VectorIndexCache loads both with the same reader:
  item_vectors(id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL)
  meta(key TEXT PRIMARY KEY, value TEXT NOT NULL)  -- schemaVersion, generatedAt, dimensions, trainingFold, trainedReaders

Fold hygiene:
  Reads coread-edges.db and reco-edges.db (never coread-graph.db). Inherits meta.trainingFold and
  meta.userCount from coread-edges.db (defaulting trainingFold to 'all' when coread-edges.db carries
  no trainingFold, which is the full-population export). graph-artifact.cs and FeelVectorInstaller
  refuse any file whose meta.trainingFold is not 'all'.
"""
import argparse
import datetime
import gc
import hashlib
import json
import math
import sqlite3
import time
from collections import Counter
from pathlib import Path

import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F


def log(*args):
    print(time.strftime("%H:%M:%S"), *args, flush=True)


def row_norm(X: np.ndarray) -> np.ndarray:
    norms = np.linalg.norm(X, axis=1, keepdims=True)
    return np.where(norms > 1e-8, X / np.maximum(norms, 1e-8), 0.0).astype(np.float32)


def file_sha256_prefix(path: Path, n_chars: int = 12) -> str:
    h = hashlib.sha256()
    with path.open("rb") as fh:
        while chunk := fh.read(1 << 20):
            h.update(chunk)
    return h.hexdigest()[:n_chars]


def pca_k(X: np.ndarray, k: int, fit_mask: np.ndarray | None = None) -> np.ndarray:
    """Memory-light exact PCA via the (D x D) covariance matrix.

    When fit_mask is provided, mean and covariance are fit strictly on X[fit_mask] and rows
    outside fit_mask are zeroed out so missing-data padding cannot distort principal axes.
    """
    if k <= 0:
        raise ValueError(f"PCA target dimension must be positive, got {k}")
    if X.shape[1] < k:
        raise ValueError(f"Cannot compute {k} PCA components from matrix with width {X.shape[1]}")
    if fit_mask is not None:
        X_fit = X[fit_mask]
        if len(X_fit) < 2:
            raise ValueError(f"Need at least 2 present rows to fit PCA, got {len(X_fit)}")
    else:
        X_fit = X
    mu = X_fit.mean(axis=0, dtype=np.float64).astype(np.float32)
    X_fit_c = X_fit - mu
    cov = (X_fit_c.T @ X_fit_c).astype(np.float64) / max(len(X_fit_c) - 1, 1)
    evals, evecs = np.linalg.eigh(cov)
    idx = np.argsort(evals)[::-1][:k]
    proj = evecs[:, idx].astype(np.float32)
    Y = ((X - mu) @ proj).astype(np.float32)
    Y = row_norm(Y)
    if fit_mask is not None and not np.all(fit_mask):
        Y[~fit_mask] = 0.0
    return Y


def load_aligned_npz(
    path: Path,
    target_ids: np.ndarray,
    dim_cap: int,
    reduce_pca: bool = False,
) -> tuple[np.ndarray, np.ndarray]:
    """Loads an int8+scale .npz matrix aligned to sorted target_ids.

    Expects arrays 'ids' (1D integer), 'q' (2D int8), and 'scales' (1D finite numeric).
    Zero-vector or zero-scale rows are treated as absent in the returned boolean mask.
    When reduce_pca is True and q.shape[1] > dim_cap, applies exact PCA fit on present rows
    down to dim_cap; otherwise slices the leading dim_cap columns.
    """
    if not path.exists():
        raise FileNotFoundError(f"Modality cache not found: {path}")
    if dim_cap <= 0:
        raise ValueError(f"dim_cap must be positive for {path}, got {dim_cap}")
    if len(target_ids) > 1 and np.any(target_ids[1:] <= target_ids[:-1]):
        raise ValueError("target_ids must be strictly ascending")

    with np.load(path) as d:
        missing = [k for k in ("ids", "q", "scales") if k not in d.files]
        if missing:
            raise ValueError(f"{path} is missing required npz keys: {missing}")
        ids_raw = d["ids"]
        q_raw = d["q"]
        sc_raw = d["scales"]
        if not np.issubdtype(ids_raw.dtype, np.integer):
            raise ValueError(f"{path} 'ids' must have integer dtype, got {ids_raw.dtype}")
        if q_raw.dtype != np.int8:
            raise ValueError(f"{path} 'q' must have int8 dtype, got {q_raw.dtype}")
        if not np.issubdtype(sc_raw.dtype, np.number) or np.issubdtype(sc_raw.dtype, np.bool_):
            raise ValueError(f"{path} 'scales' must have numeric dtype, got {sc_raw.dtype}")

        src_ids = ids_raw.astype(np.int64, copy=False)
        sc = sc_raw.astype(np.float32, copy=False)
        if src_ids.ndim != 1 or sc.ndim != 1 or q_raw.ndim != 2:
            raise ValueError(
                f"{path} has unexpected array ranks: ids={src_ids.ndim}D, q={q_raw.ndim}D, scales={sc.ndim}D"
            )
        if len(src_ids) != q_raw.shape[0] or len(src_ids) != len(sc):
            raise ValueError(
                f"{path} has mismatched row counts: ids={len(src_ids)}, q={q_raw.shape[0]}, scales={len(sc)}"
            )
        if len(src_ids) != len(np.unique(src_ids)):
            raise ValueError(f"{path} contains duplicate series IDs")
        if not np.all(np.isfinite(sc)):
            raise ValueError(f"{path} contains non-finite scale values")
        if q_raw.shape[1] < dim_cap:
            raise ValueError(f"{path} width {q_raw.shape[1]} is smaller than requested dim {dim_cap}")

        q = q_raw if (reduce_pca and q_raw.shape[1] > dim_cap) else q_raw[:, :dim_cap]
        n = len(target_ids)
        out = np.zeros((n, q.shape[1]), dtype=np.float32)
        mask = np.zeros(n, dtype=bool)

        if np.array_equal(src_ids, target_ids):
            out[:] = q.astype(np.float32) * sc[:, None]
            mask[:] = True
        else:
            pos = np.searchsorted(target_ids, src_ids)
            valid = (pos < n) & (target_ids[np.minimum(pos, n - 1)] == src_ids)
            pos_v = pos[valid]
            out[pos_v] = q[valid].astype(np.float32) * sc[valid, None]
            mask[pos_v] = True

    out = row_norm(out)
    mask &= np.linalg.norm(out, axis=1) > 1e-8
    if not np.any(mask):
        raise ValueError(f"{path} shares no non-zero series vectors with embeddings.db")

    if reduce_pca and out.shape[1] > dim_cap:
        reduced = pca_k(out, dim_cap, fit_mask=mask)
        del out
        gc.collect()
        return reduced, mask
    return out, mask


def build_weighted_content_pca(
    blocks: list[tuple[np.ndarray, np.ndarray, float]],
    k: int,
) -> np.ndarray:
    """Combines weighted modality blocks with per-row weight renormalization for partial
    coverage, then projects to the top-k exact PCA coordinates fit on covered rows.
    """
    active = [(X, m, float(w)) for X, m, w in blocks if w > 0.0]
    if not active:
        raise ValueError("At least one modality must have a positive content weight")
    n = len(active[0][0])
    tot_w = np.zeros(n, dtype=np.float32)
    for _, m, w in active:
        tot_w += np.where(m, w, 0.0).astype(np.float32)
    has_any = tot_w > 0.0
    if not np.any(has_any):
        raise ValueError("No rows have any active content modality")
    tot_w = np.maximum(tot_w, 1e-8)

    parts = []
    for X, m, w in active:
        scale = np.sqrt(np.where(m, w, 0.0).astype(np.float32) / tot_w)[:, None]
        parts.append(X * scale)
    Z = np.hstack(parts).astype(np.float32)
    del parts
    Y = pca_k(Z, k, fit_mask=has_any)
    del Z
    gc.collect()
    return Y


class FeelEncoder(nn.Module):
    def __init__(self, d_in: int, d_out: int = 256, residual_dim: int = 256, hidden: int | None = None):
        super().__init__()
        self.residual_dim = residual_dim
        h_dim = hidden if hidden is not None else (768 if d_in > 1200 else 512)
        self.net = nn.Sequential(
            nn.Linear(d_in, h_dim),
            nn.LayerNorm(h_dim),
            nn.GELU(),
            nn.Dropout(0.15),
            nn.Linear(h_dim, d_out),
        )
        self.res_proj = nn.Linear(residual_dim, d_out, bias=False) if residual_dim != d_out else None
        self.alpha = nn.Parameter(torch.tensor(0.3))

    def forward(self, x):
        res = x[:, :self.residual_dim]
        if self.res_proj is not None:
            res = self.res_proj(res)
        h = self.net(x) + self.alpha * res
        return F.normalize(h, p=2, dim=-1)


def load_base_features(
    emb_path: Path,
    dump_path: Path,
    top_tags_k: int = 512,
    top_genres_k: int = 40,
    top_pubs_k: int = 256,
) -> tuple[np.ndarray, dict[int, int], np.ndarray, np.ndarray]:
    t = time.time()
    emb = sqlite3.connect(f"file:{emb_path}?mode=ro", uri=True)
    ids = []
    vecs = []
    for sid, scale, blob in emb.execute("SELECT id, scale, vec FROM series_vectors ORDER BY id"):
        arr = np.frombuffer(blob, dtype=np.int8).astype(np.float32) * float(scale)
        ids.append(sid)
        vecs.append(arr)
    emb.close()
    if not ids:
        raise ValueError(f"No rows found in {emb_path} series_vectors")
    ids = np.asarray(ids, dtype=np.int64)
    X_text = row_norm(np.vstack(vecs))
    id_to_row = {int(sid): i for i, sid in enumerate(ids)}
    n = len(ids)
    log(f"Loaded {n:,} base text vectors ({X_text.shape[1]}d) in {time.time()-t:.1f}s")

    dump = sqlite3.connect(f"file:{dump_path}?mode=ro", uri=True)
    genres_list = []
    types_list = []
    years = np.full(n, 2015.0, dtype=np.float32)
    tags_by_row = [[] for _ in range(n)]
    pubs_by_row = [[] for _ in range(n)]
    tag_df = Counter()
    pub_df = Counter()
    genre_df = Counter()
    type_vocab = {}

    cur = dump.execute(
        "SELECT id, type, year, genres, tags_v2, publishers FROM series WHERE state='active'"
    )
    while rows := cur.fetchmany(50_000):
        for sid, kind, year, graw, traw, praw in rows:
            r = id_to_row.get(sid)
            if r is None:
                continue
            years[r] = float(year) if year else 2015.0
            k = kind or "other"
            if k not in type_vocab:
                type_vocab[k] = len(type_vocab)
            types_list.append((r, type_vocab[k]))
            gs = json.loads(graw or "[]")
            for g in gs:
                genre_df[g] += 1
            genres_list.append((r, gs))
            for tg in json.loads(traw or "[]"):
                if tg.get("is_spoiler"):
                    continue
                nm = tg.get("name")
                w = tg.get("weight")
                if nm:
                    wt = 2.0 if w == "core" else 1.5 if w == "defining" else 0.7
                    tags_by_row[r].append((nm, wt))
                    tag_df[nm] += 1
            if top_pubs_k > 0 and praw:
                try:
                    for pb in json.loads(praw):
                        if isinstance(pb, dict) and pb.get("name"):
                            pubs_by_row[r].append(pb["name"])
                            pub_df[pb["name"]] += 1
                except Exception:
                    pass
    dump.close()

    top_genres = [g for g, _ in genre_df.most_common(top_genres_k)]
    g_idx = {g: i for i, g in enumerate(top_genres)}
    top_tags = [tg for tg, _ in tag_df.most_common(top_tags_k)]
    t_idx = {tg: i for i, tg in enumerate(top_tags)}
    top_pubs = [pb for pb, _ in pub_df.most_common(top_pubs_k)] if top_pubs_k > 0 else []
    p_idx = {pb: i for i, pb in enumerate(top_pubs)}

    d_g, d_ty, d_t, d_p = len(top_genres), len(type_vocab), len(top_tags), len(top_pubs)
    F_extra = np.zeros((n, d_g + d_ty + 1 + d_t + d_p), dtype=np.float32)

    for r, gs in genres_list:
        for g in gs:
            if g in g_idx:
                F_extra[r, g_idx[g]] = 1.0
        gn = np.linalg.norm(F_extra[r, :d_g])
        if gn > 0:
            F_extra[r, :d_g] /= gn

    for r, ti in types_list:
        F_extra[r, d_g + ti] = 1.0

    F_extra[:, d_g + d_ty] = np.clip((years - 2015.0) / 15.0, -3.0, 2.0)

    off_t = d_g + d_ty + 1
    for r in range(n):
        for nm, wt in tags_by_row[r]:
            j = t_idx.get(nm)
            if j is not None:
                F_extra[r, off_t + j] = wt * math.log(n / max(tag_df[nm], 1))
        tn = np.linalg.norm(F_extra[r, off_t:off_t + d_t])
        if tn > 0:
            F_extra[r, off_t:off_t + d_t] /= tn

    if d_p > 0:
        off_p = off_t + d_t
        for r in range(n):
            for pb in pubs_by_row[r]:
                j = p_idx.get(pb)
                if j is not None:
                    F_extra[r, off_p + j] = math.log(n / max(pub_df[pb], 1))
            pn = np.linalg.norm(F_extra[r, off_p:off_p + d_p])
            if pn > 0:
                F_extra[r, off_p:off_p + d_p] /= pn

    log(f"Built base feature blocks text={X_text.shape}, meta={F_extra.shape} in {time.time()-t:.1f}s")
    return ids, id_to_row, X_text, F_extra


def load_features(emb_path: Path, dump_path: Path, top_tags_k: int = 512, top_genres_k: int = 40, top_pubs_k: int = 256):
    ids, id_to_row, X_text, F_extra = load_base_features(
        emb_path, dump_path, top_tags_k=top_tags_k, top_genres_k=top_genres_k, top_pubs_k=top_pubs_k
    )
    X = np.hstack([X_text, F_extra]).astype(np.float32)
    return ids, id_to_row, X


def titles_maybe_released_from(dump_path: Path, ids: np.ndarray, day: datetime.date) -> set[int]:
    """Ids that may have been released on or after `day`. A year or an estimated date counts as the last day of
    its year, the later one decides when year and date disagree, and a title with neither counts as new."""
    known: dict[int, list[datetime.date]] = {}
    dump = sqlite3.connect(f"file:{dump_path}?mode=ro", uri=True)
    for sid, year, start, estimated in dump.execute(
        "SELECT id, year, published_start_date, published_start_date_is_estimated FROM series"
    ):
        days = known[sid] = [datetime.date(int(year), 12, 31)] if year else []
        try:
            exact = datetime.date.fromisoformat(start or "")
            if not estimated and year == exact.year:
                days.clear()
            days.append(datetime.date(exact.year, 12, 31) if estimated else exact)
        except ValueError:
            if start and start[:4].isdigit() and int(start[:4]):
                days.append(datetime.date(int(start[:4]), 12, 31))
    dump.close()
    return {int(i) for i in ids if max(known.get(int(i)) or [datetime.date.max]) >= day}


def load_pairs(co_path: Path, rc_path: Path, id_to_row: dict[int, int], max_deg: int = 25, min_votes: int = 2):
    pairs = []
    co_weights = []
    rc_weights = []
    deg = Counter()
    training_fold = "no-coread"
    reserve_spec = "none"
    coread_statuses = "none"
    coread_sha256 = "none"
    trained_readers = 0
    if co_path.exists():
        coread_sha256 = file_sha256_prefix(co_path)
        co = sqlite3.connect(f"file:{co_path}?mode=ro", uri=True)
        meta_rows = dict(co.execute("SELECT key, value FROM meta"))
        raw_fold = (meta_rows.get("trainingFold") or "").strip()
        training_fold = raw_fold if raw_fold else "all"
        raw_reserve = (meta_rows.get("reserveSpec") or "").strip()
        reserve_spec = raw_reserve if raw_reserve else "none"
        raw_statuses = (meta_rows.get("statuses") or "").strip()
        coread_statuses = raw_statuses if raw_statuses else "COMPLETED"
        trained_readers = int(meta_rows.get("userCount") or 0)
        for a, b, st in co.execute("SELECT a_id, b_id, strength FROM pair ORDER BY strength DESC"):
            ra, rb = id_to_row.get(a), id_to_row.get(b)
            if ra is None or rb is None:
                continue
            if deg[ra] < max_deg and deg[rb] < max_deg:
                pairs.append((ra, rb))
                co_weights.append(max(float(st or 0.0), 1e-6))
                deg[ra] += 1
                deg[rb] += 1
        co.close()

    if rc_path.exists():
        rc = sqlite3.connect(f"file:{rc_path}?mode=ro", uri=True)
        for a, b, av, mv in rc.execute("SELECT a_id, b_id, anilist_votes, mal_votes FROM pair"):
            ra, rb = id_to_row.get(a), id_to_row.get(b)
            if ra is not None and rb is not None and (av + mv) >= min_votes:
                pairs.append((ra, rb))
                rc_weights.append(math.log1p(float(av + mv)))
        rc.close()

    arr = np.asarray(pairs, dtype=np.int32)
    # Normalize each edge source to mean 1.0, clamped to [0.5, 2.0] for stability when --weight-by-support is enabled.
    w_parts = []
    if co_weights:
        cw = np.sqrt(np.asarray(co_weights, dtype=np.float32))
        cw = np.clip(cw / max(float(np.median(cw)), 1e-6), 0.5, 2.0)
        cw = cw / max(float(cw.mean()), 1e-6)
        w_parts.append(cw)
    if rc_weights:
        rw = np.asarray(rc_weights, dtype=np.float32)
        rw = np.clip(rw / max(float(np.median(rw)), 1e-6), 0.5, 2.0)
        rw = rw / max(float(rw.mean()), 1e-6)
        w_parts.append(rw)
    pair_weights = np.concatenate(w_parts).astype(np.float32) if w_parts else np.ones(len(arr), dtype=np.float32)
    log(f"Collected {len(arr):,} positive training pairs (max_deg={max_deg}, trainingFold={training_fold}, reserveSpec={reserve_spec}, coreadStatuses={coread_statuses}, readers={trained_readers})")
    return arr, pair_weights, training_fold, reserve_spec, trained_readers, coread_statuses, coread_sha256


def build_neighbor_sets(pairs: np.ndarray) -> dict[int, set[int]]:
    adj: dict[int, set[int]] = {}
    for a, b in pairs.tolist():
        adj.setdefault(a, set()).add(b)
        adj.setdefault(b, set()).add(a)
    return adj


def train(
    X: np.ndarray,
    pairs: np.ndarray,
    epochs: int,
    bs: int,
    temp: float,
    seed: int,
    residual_dim: int = 256,
    hidden: int | None = None,
    pair_weights: np.ndarray | None = None,
    mask_neighbors: bool = False,
) -> np.ndarray:
    if len(pairs) < bs:
        raise ValueError(f"Not enough training pairs ({len(pairs)}) for batch size {bs}")
    rng = np.random.default_rng(seed)
    torch.manual_seed(seed)
    model = FeelEncoder(X.shape[1], 256, residual_dim=residual_dim, hidden=hidden)
    opt = torch.optim.AdamW(model.parameters(), lr=2e-3, weight_decay=1e-4)
    X_t = torch.from_numpy(X)
    pw_t = torch.from_numpy(pair_weights) if pair_weights is not None else None
    adj = build_neighbor_sets(pairs) if mask_neighbors else None
    n_pairs = len(pairs)
    t0 = time.time()
    for ep in range(1, epochs + 1):
        perm = rng.permutation(n_pairs)
        model.train()
        tot = steps = 0
        for s in range(0, min(n_pairs, 350_000), bs):
            idx = perm[s:s + bs]
            if len(idx) < bs:
                break
            a_ids = pairs[idx, 0]
            b_ids = pairs[idx, 1]
            za = model(X_t[a_ids])
            zb = model(X_t[b_ids])
            logits = (za @ zb.T) / temp
            labels = torch.arange(bs)
            if adj is not None:
                mask = np.zeros((bs, bs), dtype=bool)
                a_list = a_ids.tolist()
                b_list = b_ids.tolist()
                b_pos: dict[int, list[int]] = {}
                for j, bj in enumerate(b_list):
                    b_pos.setdefault(bj, []).append(j)
                for i, ai in enumerate(a_list):
                    if ai in b_pos:
                        for j in b_pos[ai]:
                            if j != i:
                                mask[i, j] = True
                    nb = adj.get(ai)
                    if nb is not None:
                        if len(nb) <= len(b_pos):
                            for n_id in nb:
                                if n_id in b_pos:
                                    for j in b_pos[n_id]:
                                        if j != i:
                                            mask[i, j] = True
                        else:
                            for bj, js in b_pos.items():
                                if bj in nb:
                                    for j in js:
                                        if j != i:
                                            mask[i, j] = True
                m_t = torch.from_numpy(mask)
                logits_ab = logits.masked_fill(m_t, -1e4)
                logits_ba = logits.T.masked_fill(m_t.T, -1e4)
            else:
                logits_ab = logits
                logits_ba = logits.T
            if pw_t is not None:
                w = pw_t[idx]
                l_ab = F.cross_entropy(logits_ab, labels, reduction="none")
                l_ba = F.cross_entropy(logits_ba, labels, reduction="none")
                loss = (0.5 * (l_ab + l_ba) * w).mean()
            else:
                loss = 0.5 * (F.cross_entropy(logits_ab, labels) + F.cross_entropy(logits_ba, labels))
            opt.zero_grad()
            loss.backward()
            opt.step()
            tot += float(loss.item())
            steps += 1
        log(f"  epoch {ep}/{epochs}: loss={tot / max(steps, 1):.4f} ({time.time() - t0:.1f}s)")

    model.eval()
    with torch.no_grad():
        E = np.empty((len(X), 256), dtype=np.float32)
        for s in range(0, len(X), 4096):
            E[s:s + 4096] = model(X_t[s:s + 4096]).numpy()
    del model, opt, X_t
    gc.collect()
    return E


def pack_vectors(
    E_dist: np.ndarray | None,
    C_content: np.ndarray | None,
    content_weight: float,
    cone_shift: float,
) -> np.ndarray:
    """Packs orthogonal content and distilled subspaces with optional cone-shift coordinate into 256d.

    For rows with zero content vector in hybrid mode (0 < content_weight < 1), shifts the full
    non-cone norm onto the distilled subspace so every row keeps unit norm and the exact same
    cone-shift coordinate sqrt(cone_shift). In content-only mode (content_weight == 1), requires
    every row to have a non-zero content vector.
    """
    if not math.isfinite(content_weight) or not (0.0 <= content_weight <= 1.0):
        raise ValueError(f"--content-weight must be finite in [0, 1], got {content_weight}")
    if not math.isfinite(cone_shift) or not (0.0 <= cone_shift < 1.0):
        raise ValueError(f"--cone-shift must be finite in [0, 1), got {cone_shift}")

    scale_main = math.sqrt(1.0 - cone_shift)
    parts = []

    if content_weight == 0.0:
        if E_dist is None:
            raise ValueError("Distilled vectors required when content_weight == 0")
        n = len(E_dist)
        d_keep = 255 if cone_shift > 0.0 else 256
        base = pca_k(E_dist, d_keep) if E_dist.shape[1] != d_keep else row_norm(E_dist)
        parts.append(scale_main * base)
    elif content_weight == 1.0:
        if C_content is None:
            raise ValueError("Content subspace required when content_weight == 1")
        has_c = np.linalg.norm(C_content, axis=1) > 1e-8
        if not np.all(has_c):
            missing = int((~has_c).sum())
            raise ValueError(
                f"Content-only mode (--content-weight 1.0) requires 100% modality coverage; "
                f"{missing:,} series have no active content vector"
            )
        n = len(C_content)
        parts.append(scale_main * C_content)
    else:
        if E_dist is None or C_content is None:
            raise ValueError("Both content and distilled subspaces required when 0 < content_weight < 1")
        if len(E_dist) != len(C_content):
            raise ValueError(f"Row count mismatch: E_dist={len(E_dist)}, C_content={len(C_content)}")
        n = len(E_dist)
        dist_dim = 256 - C_content.shape[1] - (1 if cone_shift > 0.0 else 0)
        D_sub = pca_k(E_dist, dist_dim)
        has_c = np.linalg.norm(C_content, axis=1) > 1e-8
        c_scale = np.where(has_c, math.sqrt((1.0 - cone_shift) * content_weight), 0.0).astype(np.float32)[:, None]
        d_scale = np.where(
            has_c,
            math.sqrt((1.0 - cone_shift) * (1.0 - content_weight)),
            scale_main,
        ).astype(np.float32)[:, None]
        parts.append(c_scale * C_content)
        parts.append(d_scale * D_sub)

    if cone_shift > 0.0:
        parts.append(np.full((n, 1), math.sqrt(cone_shift), dtype=np.float32))

    E = np.hstack(parts).astype(np.float32)
    if E.shape[1] != 256:
        raise ValueError(f"Expected 256 output dimensions, got {E.shape[1]}")
    return row_norm(E)


def write_feel_db(out_path: Path, ids: np.ndarray, E: np.ndarray, meta: dict[str, str]):
    out_path.parent.mkdir(parents=True, exist_ok=True)
    if out_path.exists():
        out_path.unlink()
    con = sqlite3.connect(out_path)
    con.execute("PRAGMA synchronous=OFF")
    con.execute("PRAGMA journal_mode=MEMORY")
    con.executescript(
        """
        CREATE TABLE item_vectors (
            id    INTEGER PRIMARY KEY,
            scale REAL NOT NULL,
            vec   BLOB NOT NULL
        );
        CREATE TABLE meta (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        """
    )
    rows = []
    for i, sid in enumerate(ids):
        v = E[i]
        m = float(np.max(np.abs(v)))
        scale = m / 127.0 if m > 1e-8 else 1.0 / 127.0
        q = np.clip(np.round(v / scale), -127, 127).astype(np.int8).tobytes()
        rows.append((int(sid), scale, q))
    con.executemany("INSERT INTO item_vectors (id, scale, vec) VALUES (?, ?, ?)", rows)
    con.executemany("INSERT INTO meta (key, value) VALUES (?, ?)", list(meta.items()))
    con.commit()
    con.execute("VACUUM")
    con.close()
    log(f"Wrote {len(rows):,} feel vectors to {out_path} ({out_path.stat().st_size / 1e6:.1f} MB)")


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--config", help="Config dir holding mangabaka.db, embeddings.db, coread-edges.db, reco-edges.db")
    p.add_argument("--dump", help="MangaBaka dump path (overrides --config/mangabaka.db)")
    p.add_argument("--embeddings", help="Embeddings DB path (overrides --config/embeddings.db)")
    p.add_argument("--coread", help="Co-read edges export path (overrides --config/coread-edges.db)")
    p.add_argument("--reco", help="Reco edges export path (overrides --config/reco-edges.db)")
    p.add_argument("--out", "--output", dest="output", required=True, help="Output feel-vectors.db path")
    p.add_argument("--epochs", type=int, default=6)
    p.add_argument("--batch-size", type=int, default=512)
    p.add_argument("--temp", type=float, default=0.07)
    p.add_argument("--max-deg", type=int, default=25)
    p.add_argument("--publishers", type=int, default=256, help="Top publishers to include (0 to disable)")
    p.add_argument("--seed", type=int, default=20261129)
    p.add_argument("--exclude-reserve", default=None,
                   help="require --coread meta.reserveSpec to match this outer reserve spec ('default' -> maki-reserve-v2:1500)")
    p.add_argument("--mask-inbatch-neighbors", action="store_true",
                   help="mask true positive neighbors out of in-batch InfoNCE negatives (Feel v11 arm)")
    p.add_argument("--weight-by-support", action="store_true",
                   help="weight per-pair InfoNCE loss by normalized edge strength/votes (Feel v11 arm)")
    p.add_argument("--pairs-released-before", type=datetime.date.fromisoformat, default=None, metavar="YYYY-MM-DD",
                   help="Evaluation only: train on no pair with a title that may be released on or after this day, unknown dates included")
    p.add_argument("--bundle-version", default=None,
                   help="optional release bundle identifier recorded in meta.bundleVersion")

    mm = p.add_argument_group("multimodal options (optional; omit all for legacy Arctic-only build)")
    mm.add_argument("--qwen-text", help="PCA-ordered public text embedding .npz (e.g. qwen3_8b_feel_pca1024.npz)")
    mm.add_argument("--cover-siglip", help="Full-cover vision embedding .npz (e.g. cover_siglip2_128k_int8.npz)")
    mm.add_argument("--cover-vl", help="PCA-ordered vision-language cover+card .npz (e.g. cover_qwen3vl_128k_pca1024_int8.npz)")
    mm.add_argument("--profiles-emb", help="PCA-ordered LLM feel-profile .npz (e.g. emb_profile_qwen4_81k_pca1024_int8.npz)")
    mm.add_argument("--qwen-text-dim", type=int, default=256, help="Leading dims from --qwen-text for distiller (default 256)")
    mm.add_argument("--qwen-text-content-dim", type=int, default=128, help="Leading dims from --qwen-text for content PCA (default 128)")
    mm.add_argument("--cover-siglip-dim", type=int, default=128, help="PCA-reduced dims for --cover-siglip (default 128)")
    mm.add_argument("--cover-vl-dim", type=int, default=128, help="Leading dims from --cover-vl (default 128)")
    mm.add_argument("--profiles-emb-dim", type=int, default=128, help="Leading dims from --profiles-emb (default 128)")
    mm.add_argument("--qwen-text-weight", type=float, default=0.40)
    mm.add_argument("--cover-siglip-weight", type=float, default=0.15)
    mm.add_argument("--cover-vl-weight", type=float, default=0.20)
    mm.add_argument("--profiles-emb-weight", type=float, default=0.25)
    mm.add_argument(
        "--content-weight",
        type=float,
        default=None,
        help="Weight of orthogonal multimodal content subspace in [0, 1] (default 0.30 in multimodal mode, 0.0 otherwise)",
    )
    mm.add_argument(
        "--cone-shift",
        type=float,
        default=None,
        help="Constant-coordinate cone shift c^2 in [0, 1) (default 0.25 in multimodal mode, 0.0 otherwise)",
    )
    a = p.parse_args()

    cfg = Path(a.config) if a.config else None
    dump_path = Path(a.dump) if a.dump else (cfg / "mangabaka.db" if cfg else None)
    emb_path = Path(a.embeddings) if a.embeddings else (cfg / "embeddings.db" if cfg else None)
    co_path = Path(a.coread) if a.coread else (cfg / "coread-edges.db" if cfg else None)
    rc_path = Path(a.reco) if a.reco else (cfg / "reco-edges.db" if cfg else None)
    if not dump_path or not emb_path or not co_path or not rc_path:
        p.error("Provide --config or all of --dump, --embeddings, --coread, --reco")

    is_multimodal = any((a.qwen_text, a.cover_siglip, a.cover_vl, a.profiles_emb))
    content_weight = (0.30 if is_multimodal else 0.0) if a.content_weight is None else a.content_weight
    cone_shift = (0.25 if is_multimodal else 0.0) if a.cone_shift is None else a.cone_shift

    if not math.isfinite(content_weight) or not (0.0 <= content_weight <= 1.0):
        p.error(f"--content-weight must be finite in [0, 1], got {content_weight}")
    if not math.isfinite(cone_shift) or not (0.0 <= cone_shift < 1.0):
        p.error(f"--cone-shift must be finite in [0, 1), got {cone_shift}")
    if not is_multimodal and content_weight > 0.0:
        p.error("--content-weight > 0 requires at least one multimodal cache (--qwen-text, --cover-siglip, --cover-vl, --profiles-emb)")
    for nm, wt in (
        ("--qwen-text-weight", a.qwen_text_weight),
        ("--cover-siglip-weight", a.cover_siglip_weight),
        ("--cover-vl-weight", a.cover_vl_weight),
        ("--profiles-emb-weight", a.profiles_emb_weight),
    ):
        if not math.isfinite(wt) or wt < 0.0:
            p.error(f"{nm} must be finite and non-negative, got {wt}")
    for nm, dim in (
        ("--qwen-text-dim", a.qwen_text_dim),
        ("--qwen-text-content-dim", a.qwen_text_content_dim),
        ("--cover-siglip-dim", a.cover_siglip_dim),
        ("--cover-vl-dim", a.cover_vl_dim),
        ("--profiles-emb-dim", a.profiles_emb_dim),
    ):
        if dim <= 0:
            p.error(f"{nm} must be positive, got {dim}")
    if a.batch_size <= 0:
        p.error(f"--batch-size must be positive, got {a.batch_size}")
    if not math.isfinite(a.temp) or a.temp <= 0.0:
        p.error(f"--temp must be finite and positive, got {a.temp}")
    if content_weight < 1.0 and a.epochs <= 0:
        p.error(f"--epochs must be positive when training distiller, got {a.epochs}")
    if a.qwen_text and a.qwen_text_content_dim > a.qwen_text_dim:
        p.error("--qwen-text-content-dim cannot exceed --qwen-text-dim")

    c_dim = 0
    if is_multimodal and content_weight > 0.0:
        c_dim = (255 if cone_shift > 0.0 else 256) if content_weight == 1.0 else (127 if cone_shift > 0.0 else 128)
        active_content_width = 0
        if a.qwen_text and a.qwen_text_weight > 0.0:
            active_content_width += a.qwen_text_content_dim
        if a.cover_siglip and a.cover_siglip_weight > 0.0:
            active_content_width += a.cover_siglip_dim
        if a.cover_vl and a.cover_vl_weight > 0.0:
            active_content_width += a.cover_vl_dim
        if a.profiles_emb and a.profiles_emb_weight > 0.0:
            active_content_width += a.profiles_emb_dim
        if active_content_width == 0:
            p.error("--content-weight > 0 requires at least one provided modality with positive weight")
        if active_content_width < c_dim:
            p.error(
                f"Active multimodal content width ({active_content_width}) is smaller than required "
                f"content PCA dimension ({c_dim}); provide more modalities or increase modality dims"
            )

    ids, id_to_row, X_arctic, F_extra = load_base_features(emb_path, dump_path, top_pubs_k=a.publishers)
    left_out: set[int] = set()
    if a.pairs_released_before:
        left_out = titles_maybe_released_from(dump_path, ids, a.pairs_released_before)
        id_to_row = {i: r for i, r in id_to_row.items() if i not in left_out}
        log(f"Pairs of {len(left_out):,} titles that may be released on or after {a.pairs_released_before} are left out")
    pairs, pair_weights, training_fold, reserve_spec, trained_readers, coread_statuses, coread_sha256 = load_pairs(
        co_path, rc_path, id_to_row, max_deg=a.max_deg
    )
    active_weights = pair_weights if a.weight_by_support else None
    if a.exclude_reserve is not None:
        from user_partition import normalize_reserve_spec
        expected_reserve = normalize_reserve_spec(a.exclude_reserve)
        if reserve_spec != expected_reserve:
            p.error(
                f"--exclude-reserve {expected_reserve} requires --coread meta.reserveSpec == '{expected_reserve}', "
                f"but {co_path} reports '{reserve_spec}'"
            )

    dated_meta = {
        "pairsReleasedBefore": a.pairs_released_before.isoformat(),
        "titlesWithoutPairs": str(len(left_out)),
    } if a.pairs_released_before else {}

    if not is_multimodal:
        X = np.hstack([X_arctic, F_extra]).astype(np.float32)
        del X_arctic, F_extra
        gc.collect()
        E_dist = train(
            X, pairs, epochs=a.epochs, bs=a.batch_size, temp=a.temp, seed=a.seed, hidden=512,
            pair_weights=active_weights, mask_neighbors=a.mask_inbatch_neighbors,
        )
        del X
        gc.collect()
        E = pack_vectors(E_dist, None, content_weight=0.0, cone_shift=cone_shift) if cone_shift > 0.0 else E_dist
        meta = {
            "schemaVersion": "1",
            "formatVersion": "1",
            "generatedAt": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%fZ"),
            "format": "feel-vectors-v1",
            "dimensions": "256",
            "trainingFold": training_fold,
            "reserveSpec": reserve_spec,
            "coreadStatuses": coread_statuses,
            "coreadSha256": coread_sha256,
            "trainedReaders": str(trained_readers),
            "epochs": str(a.epochs),
            "temp": str(a.temp),
            "max_deg": str(a.max_deg),
            "publishers": str(a.publishers),
            "seed": str(a.seed),
            "pairs": str(len(pairs)),
            "maskInbatchNeighbors": "true" if a.mask_inbatch_neighbors else "false",
            "weightBySupport": "true" if a.weight_by_support else "false",
            **dated_meta,
        }
        if a.bundle_version:
            meta["bundleVersion"] = a.bundle_version
        if cone_shift > 0.0:
            meta["coneShift"] = str(cone_shift)
        write_feel_db(Path(a.output), ids, E, meta)
        return

    modality_names = []
    input_digests = []
    dist_blocks = []
    content_blocks = []

    if a.qwen_text:
        p_q8 = Path(a.qwen_text)
        q8, m_q8 = load_aligned_npz(p_q8, ids, a.qwen_text_dim, reduce_pca=False)
        log(f"Loaded qwen_text: {int(m_q8.sum()):,}/{len(ids):,} rows ({q8.shape[1]}d)")
        modality_names.append("qwen_text")
        input_digests.append(f"{p_q8.name}:{file_sha256_prefix(p_q8)}")
        dist_blocks.append(q8)
        # Intentionally slice the 256d-normalized PCA vector without re-normalizing the 128d prefix,
        # matching the evaluated mm-hyb30-all recipe (see distribution/history/v10-multimodal-feel.md).
        content_blocks.append((q8[:, :a.qwen_text_content_dim], m_q8, a.qwen_text_weight))
        residual_dim = q8.shape[1]
    else:
        dist_blocks.append(X_arctic)
        residual_dim = X_arctic.shape[1]

    if a.cover_siglip:
        p_sig = Path(a.cover_siglip)
        sig, m_sig = load_aligned_npz(p_sig, ids, a.cover_siglip_dim, reduce_pca=True)
        log(f"Loaded cover_siglip: {int(m_sig.sum()):,}/{len(ids):,} rows ({sig.shape[1]}d)")
        modality_names.append("cover_siglip")
        input_digests.append(f"{p_sig.name}:{file_sha256_prefix(p_sig)}")
        dist_blocks.append(sig)
        content_blocks.append((sig, m_sig, a.cover_siglip_weight))

    if a.cover_vl:
        p_vl = Path(a.cover_vl)
        qvl, m_qvl = load_aligned_npz(p_vl, ids, a.cover_vl_dim, reduce_pca=False)
        log(f"Loaded cover_vl: {int(m_qvl.sum()):,}/{len(ids):,} rows ({qvl.shape[1]}d)")
        modality_names.append("cover_vl")
        input_digests.append(f"{p_vl.name}:{file_sha256_prefix(p_vl)}")
        dist_blocks.append(qvl)
        content_blocks.append((qvl, m_qvl, a.cover_vl_weight))

    if a.profiles_emb:
        p_prof = Path(a.profiles_emb)
        prof, m_prof = load_aligned_npz(p_prof, ids, a.profiles_emb_dim, reduce_pca=False)
        log(f"Loaded profiles_emb: {int(m_prof.sum()):,}/{len(ids):,} rows ({prof.shape[1]}d)")
        modality_names.append("profiles_emb")
        input_digests.append(f"{p_prof.name}:{file_sha256_prefix(p_prof)}")
        dist_blocks.append(prof)
        content_blocks.append((prof, m_prof, a.profiles_emb_weight))

    C_content = None
    if content_weight > 0.0:
        C_content = build_weighted_content_pca(content_blocks, k=c_dim)
        log(f"Built weighted content PCA subspace {C_content.shape}")

    E_dist = None
    if content_weight < 1.0:
        if a.qwen_text:
            dist_blocks.append(X_arctic)
        dist_blocks.append(F_extra)
        X_mm = np.hstack(dist_blocks).astype(np.float32)
        del dist_blocks, content_blocks, X_arctic, F_extra
        gc.collect()
        log(f"Built multimodal distiller matrix {X_mm.shape} ({X_mm.nbytes / 1e6:.0f} MB)")
        E_dist = train(
            X_mm,
            pairs,
            epochs=a.epochs,
            bs=a.batch_size,
            temp=a.temp,
            seed=a.seed,
            residual_dim=residual_dim,
            pair_weights=active_weights,
            mask_neighbors=a.mask_inbatch_neighbors,
        )
        del X_mm
        gc.collect()
    else:
        del dist_blocks, content_blocks, X_arctic, F_extra
        gc.collect()

    E = pack_vectors(E_dist, C_content, content_weight=content_weight, cone_shift=cone_shift)
    del E_dist, C_content
    gc.collect()

    meta = {
        "schemaVersion": "1",
        "formatVersion": "1",
        "generatedAt": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%fZ"),
        "format": "feel-vectors-v2-mm",
        "dimensions": "256",
        "trainingFold": training_fold,
        "reserveSpec": reserve_spec,
        "coreadStatuses": coread_statuses,
        "coreadSha256": coread_sha256,
        "trainedReaders": str(trained_readers),
        "modalities": ",".join(modality_names),
        "inputs": ",".join(input_digests),
        "contentWeight": str(content_weight),
        "coneShift": str(cone_shift),
    }
    if a.bundle_version:
        meta["bundleVersion"] = a.bundle_version
    if content_weight < 1.0:
        meta.update({
            "epochs": str(a.epochs),
            "temp": str(a.temp),
            "max_deg": str(a.max_deg),
            "publishers": str(a.publishers),
            "seed": str(a.seed),
            "pairs": str(len(pairs)),
            "maskInbatchNeighbors": "true" if a.mask_inbatch_neighbors else "false",
            "weightBySupport": "true" if a.weight_by_support else "false",
            **dated_meta,
        })
    else:
        meta["mode"] = "content-only"
    write_feel_db(Path(a.output), ids, E, meta)


if __name__ == "__main__":
    main()

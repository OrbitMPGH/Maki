"""Builds 256d int8 contrastive feel vectors (feel-vectors.db: item_vectors + meta) from public
catalogue features (plus optional multimodal .npz caches) aligned against co-read and reco pairs."""

import argparse
import datetime
import gc
import math
import sqlite3
import time
from collections import Counter
from contextlib import closing
from pathlib import Path

import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F

from dist_common import connect_ro, log, parse_json_list, read_meta, sha256_file
from user_partition import normalize_reserve_spec


def row_norm(X: np.ndarray) -> np.ndarray:
    norms = np.linalg.norm(X, axis=1, keepdims=True)
    return np.where(norms > 1e-8, X / np.maximum(norms, 1e-8), 0.0).astype(np.float32)


def pca_k(X: np.ndarray, k: int, fit_mask: np.ndarray | None = None) -> np.ndarray:
    """Memory-light exact PCA via (D x D) covariance, fit strictly on X[fit_mask] if provided."""
    if k <= 0 or X.shape[1] < k:
        raise ValueError(f"Invalid PCA target dimension {k} for width {X.shape[1]}")
    X_fit = X[fit_mask] if fit_mask is not None else X
    if fit_mask is not None and len(X_fit) < 2:
        raise ValueError(f"Need at least 2 present rows to fit PCA, got {len(X_fit)}")
    mu = X_fit.mean(axis=0, dtype=np.float64).astype(np.float32)
    X_c = X_fit - mu
    cov = (X_c.T @ X_c).astype(np.float64) / max(len(X_c) - 1, 1)
    evals, evecs = np.linalg.eigh(cov)
    proj = evecs[:, np.argsort(evals)[::-1][:k]].astype(np.float32)
    Y = row_norm(((X - mu) @ proj).astype(np.float32))
    if fit_mask is not None and not np.all(fit_mask):
        Y[~fit_mask] = 0.0
    return Y


def load_aligned_npz(
    path: Path, target_ids: np.ndarray, dim_cap: int, reduce_pca: bool = False,
) -> tuple[np.ndarray, np.ndarray]:
    """Loads an int8+scale .npz matrix aligned to sorted target_ids, optionally PCA-reduced."""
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
        ids_raw, q_raw, sc_raw = d["ids"], d["q"], d["scales"]
        if not np.issubdtype(ids_raw.dtype, np.integer):
            raise ValueError(f"{path} 'ids' must have integer dtype, got {ids_raw.dtype}")
        if q_raw.dtype != np.int8:
            raise ValueError(f"{path} 'q' must have int8 dtype, got {q_raw.dtype}")
        if not np.issubdtype(sc_raw.dtype, np.number) or np.issubdtype(sc_raw.dtype, np.bool_):
            raise ValueError(f"{path} 'scales' must have numeric dtype, got {sc_raw.dtype}")
        src_ids, sc = ids_raw.astype(np.int64, copy=False), sc_raw.astype(np.float32, copy=False)
        if src_ids.ndim != 1 or sc.ndim != 1 or q_raw.ndim != 2:
            raise ValueError(f"{path} has unexpected array ranks: ids={src_ids.ndim}D, q={q_raw.ndim}D, scales={sc.ndim}D")
        if len(src_ids) != q_raw.shape[0] or len(src_ids) != len(sc):
            raise ValueError(f"{path} has mismatched row counts: ids={len(src_ids)}, q={q_raw.shape[0]}, scales={len(sc)}")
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
            out[:], mask[:] = q.astype(np.float32) * sc[:, None], True
        else:
            pos = np.searchsorted(target_ids, src_ids)
            valid = (pos < n) & (target_ids[np.minimum(pos, n - 1)] == src_ids)
            out[pos[valid]] = q[valid].astype(np.float32) * sc[valid, None]
            mask[pos[valid]] = True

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


def build_weighted_content_pca(blocks: list[tuple[np.ndarray, np.ndarray, float]], k: int) -> np.ndarray:
    """Combines weighted modality blocks with per-row weight renormalization, then top-k PCA."""
    active = [(X, m, float(w)) for X, m, w in blocks if w > 0.0]
    if not active:
        raise ValueError("At least one modality must have a positive content weight")
    tot_w = sum((np.where(m, w, 0.0).astype(np.float32) for _, m, w in active), np.zeros(len(active[0][0]), dtype=np.float32))
    has_any = tot_w > 0.0
    if not np.any(has_any):
        raise ValueError("No rows have any active content modality")
    tot_w = np.maximum(tot_w, 1e-8)
    Z = np.hstack([X * np.sqrt(np.where(m, w, 0.0).astype(np.float32) / tot_w)[:, None] for X, m, w in active]).astype(np.float32)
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
            nn.Linear(d_in, h_dim), nn.LayerNorm(h_dim), nn.GELU(), nn.Dropout(0.15), nn.Linear(h_dim, d_out),
        )
        self.res_proj = nn.Linear(residual_dim, d_out, bias=False) if residual_dim != d_out else None
        self.alpha = nn.Parameter(torch.tensor(0.3))

    def forward(self, x):
        res = self.res_proj(x[:, :self.residual_dim]) if self.res_proj is not None else x[:, :self.residual_dim]
        return F.normalize(self.net(x) + self.alpha * res, p=2, dim=-1)


def _fill_normed(mat: np.ndarray, off: int, width: int, rows_items, idx_map: dict[str, int], weight_fn) -> None:
    if width <= 0:
        return
    for r, items in rows_items:
        for item in items:
            key, w = weight_fn(item)
            if (j := idx_map.get(key)) is not None:
                mat[r, off + j] = w
        if (norm := np.linalg.norm(mat[r, off:off + width])) > 0:
            mat[r, off:off + width] /= norm


def load_base_features(
    emb_path: Path, dump_path: Path, top_tags_k: int = 512, top_genres_k: int = 40, top_pubs_k: int = 256,
) -> tuple[np.ndarray, dict[int, int], np.ndarray, np.ndarray]:
    t = time.time()
    ids, vecs = [], []
    with closing(connect_ro(emb_path)) as emb:
        for sid, scale, blob in emb.execute("SELECT id, scale, vec FROM series_vectors ORDER BY id"):
            ids.append(sid)
            vecs.append(np.frombuffer(blob, dtype=np.int8).astype(np.float32) * float(scale))
    if not ids:
        raise ValueError(f"No rows found in {emb_path} series_vectors")
    ids = np.asarray(ids, dtype=np.int64)
    X_text = row_norm(np.vstack(vecs))
    id_to_row = {int(sid): i for i, sid in enumerate(ids)}
    n = len(ids)
    log(f"Loaded {n:,} base text vectors ({X_text.shape[1]}d) in {time.time() - t:.1f}s")

    genres_rows, types_rows = [], []
    years = np.full(n, 2015.0, dtype=np.float32)
    tags_by_row, pubs_by_row = [[] for _ in range(n)], [[] for _ in range(n)]
    tag_df, pub_df, genre_df, type_vocab = Counter(), Counter(), Counter(), {}

    with closing(connect_ro(dump_path)) as dump:
        cur = dump.execute("SELECT id, type, year, genres, tags_v2, publishers FROM series WHERE state='active'")
        while rows := cur.fetchmany(50_000):
            for sid, kind, year, graw, traw, praw in rows:
                if (r := id_to_row.get(sid)) is None:
                    continue
                years[r] = float(year) if year else 2015.0
                types_rows.append((r, type_vocab.setdefault(kind or "other", len(type_vocab))))
                gs = parse_json_list(graw)
                genre_df.update(gs)
                genres_rows.append((r, gs))
                for tg in parse_json_list(traw):
                    if not tg.get("is_spoiler") and (nm := tg.get("name")):
                        w = tg.get("weight")
                        tags_by_row[r].append((nm, 2.0 if w == "core" else 1.5 if w == "defining" else 0.7))
                        tag_df[nm] += 1
                if top_pubs_k > 0 and praw:
                    for pb in parse_json_list(praw):
                        if isinstance(pb, dict) and pb.get("name"):
                            pubs_by_row[r].append(pb["name"])
                            pub_df[pb["name"]] += 1

    g_idx = {g: i for i, (g, _) in enumerate(genre_df.most_common(top_genres_k))}
    t_idx = {tg: i for i, (tg, _) in enumerate(tag_df.most_common(top_tags_k))}
    p_idx = {pb: i for i, (pb, _) in enumerate(pub_df.most_common(top_pubs_k))} if top_pubs_k > 0 else {}
    d_g, d_ty, d_t, d_p = len(g_idx), len(type_vocab), len(t_idx), len(p_idx)
    F_extra = np.zeros((n, d_g + d_ty + 1 + d_t + d_p), dtype=np.float32)

    _fill_normed(F_extra, 0, d_g, genres_rows, g_idx, lambda g: (g, 1.0))
    for r, ti in types_rows:
        F_extra[r, d_g + ti] = 1.0
    F_extra[:, d_g + d_ty] = np.clip((years - 2015.0) / 15.0, -3.0, 2.0)
    off_t = d_g + d_ty + 1
    _fill_normed(F_extra, off_t, d_t, enumerate(tags_by_row), t_idx, lambda x: (x[0], x[1] * math.log(n / max(tag_df[x[0]], 1))))
    _fill_normed(F_extra, off_t + d_t, d_p, enumerate(pubs_by_row), p_idx, lambda pb: (pb, math.log(n / max(pub_df[pb], 1))))

    log(f"Built base feature blocks text={X_text.shape}, meta={F_extra.shape} in {time.time() - t:.1f}s")
    return ids, id_to_row, X_text, F_extra


def load_features(emb_path: Path, dump_path: Path, top_tags_k: int = 512, top_genres_k: int = 40, top_pubs_k: int = 256):
    ids, id_to_row, X_text, F_extra = load_base_features(emb_path, dump_path, top_tags_k, top_genres_k, top_pubs_k)
    return ids, id_to_row, np.hstack([X_text, F_extra]).astype(np.float32)


def load_pairs(co_path: Path, rc_path: Path, id_to_row: dict[int, int], max_deg: int = 25, min_votes: int = 2):
    pairs, deg = [], Counter()
    training_fold, reserve_spec, trained_readers = "no-coread", "none", 0
    if co_path.exists():
        with closing(connect_ro(co_path)) as co:
            meta_rows = read_meta(co)
            training_fold = (meta_rows.get("trainingFold") or "").strip() or "all"
            reserve_spec = (meta_rows.get("reserveSpec") or "").strip() or "none"
            trained_readers = int(meta_rows.get("userCount") or 0)
            for a, b, _ in co.execute("SELECT a_id, b_id, strength FROM pair ORDER BY strength DESC"):
                ra, rb = id_to_row.get(a), id_to_row.get(b)
                if ra is not None and rb is not None and deg[ra] < max_deg and deg[rb] < max_deg:
                    pairs.append((ra, rb))
                    deg[ra] += 1
                    deg[rb] += 1
    if rc_path.exists():
        with closing(connect_ro(rc_path)) as rc:
            for a, b, av, mv in rc.execute("SELECT a_id, b_id, anilist_votes, mal_votes FROM pair"):
                ra, rb = id_to_row.get(a), id_to_row.get(b)
                if ra is not None and rb is not None and (av + mv) >= min_votes:
                    pairs.append((ra, rb))
    arr = np.asarray(pairs, dtype=np.int32)
    log(f"Collected {len(arr):,} positive training pairs (max_deg={max_deg}, trainingFold={training_fold}, reserveSpec={reserve_spec}, readers={trained_readers})")
    return arr, training_fold, reserve_spec, trained_readers


def train(
    X: np.ndarray, pairs: np.ndarray, epochs: int, bs: int, temp: float, seed: int,
    residual_dim: int = 256, hidden: int | None = None,
) -> np.ndarray:
    if len(pairs) < bs:
        raise ValueError(f"Not enough training pairs ({len(pairs)}) for batch size {bs}")
    rng = np.random.default_rng(seed)
    torch.manual_seed(seed)
    model = FeelEncoder(X.shape[1], 256, residual_dim=residual_dim, hidden=hidden)
    opt = torch.optim.AdamW(model.parameters(), lr=2e-3, weight_decay=1e-4)
    X_t, n_pairs, t0, labels = torch.from_numpy(X), len(pairs), time.time(), torch.arange(bs)
    for ep in range(1, epochs + 1):
        perm = rng.permutation(n_pairs)
        model.train()
        tot = steps = 0
        for s in range(0, min(n_pairs, 350_000), bs):
            idx = perm[s:s + bs]
            if len(idx) < bs:
                break
            logits = (model(X_t[pairs[idx, 0]]) @ model(X_t[pairs[idx, 1]]).T) / temp
            loss = 0.5 * (F.cross_entropy(logits, labels) + F.cross_entropy(logits.T, labels))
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
    E_dist: np.ndarray | None, C_content: np.ndarray | None, content_weight: float, cone_shift: float,
) -> np.ndarray:
    """Packs orthogonal content and distilled subspaces with optional cone-shift coordinate into 256d."""
    if not math.isfinite(content_weight) or not (0.0 <= content_weight <= 1.0):
        raise ValueError(f"--content-weight must be finite in [0, 1], got {content_weight}")
    if not math.isfinite(cone_shift) or not (0.0 <= cone_shift < 1.0):
        raise ValueError(f"--cone-shift must be finite in [0, 1), got {cone_shift}")

    scale_main, parts = math.sqrt(1.0 - cone_shift), []
    if content_weight == 0.0:
        if E_dist is None:
            raise ValueError("Distilled vectors required when content_weight == 0")
        n, d_keep = len(E_dist), 255 if cone_shift > 0.0 else 256
        parts.append(scale_main * (pca_k(E_dist, d_keep) if E_dist.shape[1] != d_keep else row_norm(E_dist)))
    elif content_weight == 1.0:
        if C_content is None:
            raise ValueError("Content subspace required when content_weight == 1")
        has_c = np.linalg.norm(C_content, axis=1) > 1e-8
        if not np.all(has_c):
            raise ValueError(f"Content-only mode (--content-weight 1.0) requires 100% modality coverage; {int((~has_c).sum()):,} series have no active content vector")
        n = len(C_content)
        parts.append(scale_main * C_content)
    else:
        if E_dist is None or C_content is None:
            raise ValueError("Both content and distilled subspaces required when 0 < content_weight < 1")
        if len(E_dist) != len(C_content):
            raise ValueError(f"Row count mismatch: E_dist={len(E_dist)}, C_content={len(C_content)}")
        n = len(E_dist)
        D_sub = pca_k(E_dist, 256 - C_content.shape[1] - (1 if cone_shift > 0.0 else 0))
        has_c = np.linalg.norm(C_content, axis=1) > 1e-8
        c_scale = np.where(has_c, math.sqrt((1.0 - cone_shift) * content_weight), 0.0).astype(np.float32)[:, None]
        d_scale = np.where(has_c, math.sqrt((1.0 - cone_shift) * (1.0 - content_weight)), scale_main).astype(np.float32)[:, None]
        parts.extend((c_scale * C_content, d_scale * D_sub))

    if cone_shift > 0.0:
        parts.append(np.full((n, 1), math.sqrt(cone_shift), dtype=np.float32))
    E = np.hstack(parts).astype(np.float32)
    if E.shape[1] != 256:
        raise ValueError(f"Expected 256 output dimensions, got {E.shape[1]}")
    return row_norm(E)


def write_feel_db(out_path: Path, ids: np.ndarray, E: np.ndarray, meta: dict[str, str]):
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.unlink(missing_ok=True)
    with closing(sqlite3.connect(out_path)) as con:
        con.executescript(
            "PRAGMA synchronous=OFF; PRAGMA journal_mode=MEMORY;"
            "CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL);"
            "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);"
        )
        rows = []
        for sid, v in zip(ids, E):
            m = float(np.max(np.abs(v)))
            scale = m / 127.0 if m > 1e-8 else 1.0 / 127.0
            rows.append((int(sid), scale, np.clip(np.round(v / scale), -127, 127).astype(np.int8).tobytes()))
        con.executemany("INSERT INTO item_vectors (id, scale, vec) VALUES (?, ?, ?)", rows)
        con.executemany("INSERT INTO meta (key, value) VALUES (?, ?)", list(meta.items()))
        con.commit()
        con.execute("VACUUM")
    log(f"Wrote {len(rows):,} feel vectors to {out_path} ({out_path.stat().st_size / 1e6:.1f} MB)")


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--config", help="Config dir holding mangabaka.db, embeddings.db, coread-edges.db, reco-edges.db")
    p.add_argument("--dump", help="MangaBaka dump path")
    p.add_argument("--embeddings", help="Embeddings DB path")
    p.add_argument("--coread", help="Co-read edges export path")
    p.add_argument("--reco", help="Reco edges export path")
    p.add_argument("--out", "--output", dest="output", required=True, help="Output feel-vectors.db path")
    p.add_argument("--epochs", type=int, default=6)
    p.add_argument("--batch-size", type=int, default=512)
    p.add_argument("--temp", type=float, default=0.07)
    p.add_argument("--max-deg", type=int, default=25)
    p.add_argument("--publishers", type=int, default=256)
    p.add_argument("--seed", type=int, default=20261129)
    p.add_argument("--exclude-reserve", default=None, help="require --coread meta.reserveSpec to match this reserve spec")
    p.add_argument("--bundle-version", default=None, help="optional release bundle identifier recorded in meta.bundleVersion")

    mm = p.add_argument_group("multimodal options (optional; omit all for legacy Arctic-only build)")
    mm_specs = (
        ("qwen-text", "PCA-ordered public text embedding .npz", 256, 0.40, False),
        ("cover-siglip", "Full-cover vision embedding .npz", 128, 0.15, True),
        ("cover-vl", "PCA-ordered vision-language cover+card .npz", 128, 0.20, False),
        ("profiles-emb", "PCA-ordered LLM feel-profile .npz", 128, 0.25, False),
    )
    for flag, help_s, dim, wt, _ in mm_specs:
        mm.add_argument(f"--{flag}", help=help_s)
        mm.add_argument(f"--{flag}-dim", type=int, default=dim)
        mm.add_argument(f"--{flag}-weight", type=float, default=wt)
    mm.add_argument("--qwen-text-content-dim", type=int, default=128)
    mm.add_argument("--content-weight", type=float, default=None, help="Weight of content subspace in [0, 1]")
    mm.add_argument("--cone-shift", type=float, default=None, help="Constant-coordinate cone shift c^2 in [0, 1)")
    a = p.parse_args()

    cfg = Path(a.config) if a.config else None
    resolve = lambda val, name: Path(val) if val else (cfg / name if cfg else None)
    dump_path, emb_path = resolve(a.dump, "mangabaka.db"), resolve(a.embeddings, "embeddings.db")
    co_path, rc_path = resolve(a.coread, "coread-edges.db"), resolve(a.reco, "reco-edges.db")
    if not all((dump_path, emb_path, co_path, rc_path)):
        p.error("Provide --config or all of --dump, --embeddings, --coread, --reco")

    modalities = [
        (flag.replace("-", "_"), flag, getattr(a, flag.replace("-", "_")),
         getattr(a, f"{flag.replace('-', '_')}_dim"),
         a.qwen_text_content_dim if flag == "qwen-text" else getattr(a, f"{flag.replace('-', '_')}_dim"),
         getattr(a, f"{flag.replace('-', '_')}_weight"), use_pca)
        for flag, _, _, _, use_pca in mm_specs
    ]
    is_mm = any(path for _, _, path, *_ in modalities)
    content_weight = (0.30 if is_mm else 0.0) if a.content_weight is None else a.content_weight
    cone_shift = (0.25 if is_mm else 0.0) if a.cone_shift is None else a.cone_shift

    if not math.isfinite(content_weight) or not (0.0 <= content_weight <= 1.0):
        p.error(f"--content-weight must be finite in [0, 1], got {content_weight}")
    if not math.isfinite(cone_shift) or not (0.0 <= cone_shift < 1.0):
        p.error(f"--cone-shift must be finite in [0, 1), got {cone_shift}")
    if not is_mm and content_weight > 0.0:
        p.error("--content-weight > 0 requires at least one multimodal cache (--qwen-text, --cover-siglip, --cover-vl, --profiles-emb)")
    for _, flag, _, dim, _, wt, _ in modalities:
        if not math.isfinite(wt) or wt < 0.0:
            p.error(f"--{flag}-weight must be finite and non-negative, got {wt}")
        if dim <= 0:
            p.error(f"--{flag}-dim must be positive, got {dim}")
    for nm, val in (("--qwen-text-content-dim", a.qwen_text_content_dim), ("--batch-size", a.batch_size)):
        if val <= 0:
            p.error(f"{nm} must be positive, got {val}")
    if not math.isfinite(a.temp) or a.temp <= 0.0:
        p.error(f"--temp must be finite and positive, got {a.temp}")
    if content_weight < 1.0 and a.epochs <= 0:
        p.error(f"--epochs must be positive when training distiller, got {a.epochs}")
    if a.qwen_text and a.qwen_text_content_dim > a.qwen_text_dim:
        p.error("--qwen-text-content-dim cannot exceed --qwen-text-dim")

    c_dim = 0
    if is_mm and content_weight > 0.0:
        c_dim = (255 if cone_shift > 0.0 else 256) if content_weight == 1.0 else (127 if cone_shift > 0.0 else 128)
        active_w = sum(cdim for _, _, path, _, cdim, wt, _ in modalities if path and wt > 0.0)
        if active_w == 0:
            p.error("--content-weight > 0 requires at least one provided modality with positive weight")
        if active_w < c_dim:
            p.error(f"Active multimodal content width ({active_w}) is smaller than required content PCA dimension ({c_dim}); provide more modalities or increase modality dims")

    ids, id_to_row, X_arctic, F_extra = load_base_features(emb_path, dump_path, top_pubs_k=a.publishers)
    pairs, training_fold, reserve_spec, trained_readers = load_pairs(co_path, rc_path, id_to_row, max_deg=a.max_deg)
    if a.exclude_reserve is not None:
        expected_reserve = normalize_reserve_spec(a.exclude_reserve)
        if reserve_spec != expected_reserve:
            p.error(f"--exclude-reserve {expected_reserve} requires --coread meta.reserveSpec == '{expected_reserve}', but {co_path} reports '{reserve_spec}'")

    modality_names, input_digests, dist_blocks, content_blocks = [], [], [], []
    residual_dim = X_arctic.shape[1]
    if not a.qwen_text:
        dist_blocks.append(X_arctic)
    for name, _, raw_path, dim, cdim, wt, use_pca in modalities:
        if not raw_path:
            continue
        mp = Path(raw_path)
        arr, mask = load_aligned_npz(mp, ids, dim, reduce_pca=use_pca)
        log(f"Loaded {name}: {int(mask.sum()):,}/{len(ids):,} rows ({arr.shape[1]}d)")
        modality_names.append(name)
        input_digests.append(f"{mp.name}:{sha256_file(mp, 12)}")
        dist_blocks.append(arr)
        # Slice qwen_text without re-normalizing its prefix to preserve PCA variance decay (v10 recipe).
        content_blocks.append((arr[:, :cdim] if cdim < arr.shape[1] else arr, mask, wt))
        if name == "qwen_text":
            residual_dim = arr.shape[1]

    C_content = build_weighted_content_pca(content_blocks, k=c_dim) if is_mm and content_weight > 0.0 else None
    if C_content is not None:
        log(f"Built weighted content PCA subspace {C_content.shape}")

    E_dist = None
    if content_weight < 1.0:
        if a.qwen_text:
            dist_blocks.append(X_arctic)
        dist_blocks.append(F_extra)
        X_in = np.hstack(dist_blocks).astype(np.float32)
        del dist_blocks, content_blocks, X_arctic, F_extra
        gc.collect()
        if is_mm:
            log(f"Built multimodal distiller matrix {X_in.shape} ({X_in.nbytes / 1e6:.0f} MB)")
        E_dist = train(X_in, pairs, epochs=a.epochs, bs=a.batch_size, temp=a.temp, seed=a.seed,
                       residual_dim=residual_dim, hidden=None if is_mm else 512)
        del X_in
        gc.collect()
    else:
        del dist_blocks, content_blocks, X_arctic, F_extra
        gc.collect()

    E = pack_vectors(E_dist, C_content, content_weight, cone_shift) if (is_mm or cone_shift > 0.0) else E_dist
    del E_dist, C_content
    gc.collect()

    meta = {
        "schemaVersion": "1",
        "formatVersion": "1",
        "generatedAt": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%fZ"),
        "format": "feel-vectors-v2-mm" if is_mm else "feel-vectors-v1",
        "dimensions": "256",
        "trainingFold": training_fold,
        "reserveSpec": reserve_spec,
        "trainedReaders": str(trained_readers),
    }
    if a.bundle_version:
        meta["bundleVersion"] = a.bundle_version
    if is_mm:
        meta.update({"modalities": ",".join(modality_names), "inputs": ",".join(input_digests),
                     "contentWeight": str(content_weight), "coneShift": str(cone_shift)})
    elif cone_shift > 0.0:
        meta["coneShift"] = str(cone_shift)
    if content_weight < 1.0:
        meta.update({"epochs": str(a.epochs), "temp": str(a.temp), "max_deg": str(a.max_deg),
                     "publishers": str(a.publishers), "seed": str(a.seed), "pairs": str(len(pairs))})
    else:
        meta["mode"] = "content-only"
    write_feel_db(Path(a.output), ids, E, meta)


if __name__ == "__main__":
    main()

"""Builds recommendation-only contrastive feel vectors (feel-vectors.db) from public catalogue metadata
aligned against co-read and recommendation-vote pairs.

    # Shipped build (all readers, from .artifacts/):
    python distribution/build-feel-vectors.py --dump .artifacts/mangabaka.full.db --embeddings .artifacts/embeddings-base.db --coread .artifacts/coread-edges.db --reco .artifacts/reco-edges.db --out .artifacts/feel-vectors.db

    # Eval build (fold-0-held-out config dir):
    python distribution/build-feel-vectors.py --config .artifacts/reco-gemini/cfg-f0 --output .artifacts/reco-gemini/cfg-f0/feel-vectors.db

Why this exists:
  embeddings.db carries raw Arctic text vectors shared with /discover semantic search. Raw text
  embeddings suffer from title-token leakage (8.9% on mu-human), synopsis-template noise, and weak
  cold-start feel matching (0.0107 nDCG@40 on zero-taste-vector mu-human seeds). This script trains
  a small 2-layer residual MLP with symmetric InfoNCE loss mapping public content features
  (256d text vector + top-512 IDF-weighted non-spoiler tags + genres + type + year + top-256
  publishers) into a 256d unit-normalized recommendation-only vector space. Search stays on
  embeddings.db untouched.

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


class FeelEncoder(nn.Module):
    def __init__(self, d_in: int, d_out: int = 256):
        super().__init__()
        self.net = nn.Sequential(
            nn.Linear(d_in, 512),
            nn.LayerNorm(512),
            nn.GELU(),
            nn.Dropout(0.15),
            nn.Linear(512, d_out),
        )
        self.alpha = nn.Parameter(torch.tensor(0.3))

    def forward(self, x):
        h = self.net(x) + self.alpha * x[:, :256]
        return F.normalize(h, p=2, dim=-1)


def load_features(emb_path: Path, dump_path: Path, top_tags_k: int = 512, top_genres_k: int = 40, top_pubs_k: int = 256):
    t = time.time()
    emb = sqlite3.connect(f"file:{emb_path}?mode=ro", uri=True)
    ids = []
    vecs = []
    for sid, scale, blob in emb.execute("SELECT id, scale, vec FROM series_vectors ORDER BY id"):
        arr = np.frombuffer(blob, dtype=np.int8).astype(np.float32) * float(scale)
        ids.append(sid)
        vecs.append(arr)
    emb.close()
    ids = np.asarray(ids, dtype=np.int64)
    X_text = np.vstack(vecs)
    X_text /= np.maximum(np.linalg.norm(X_text, axis=1, keepdims=True), 1e-8)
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

    X = np.hstack([X_text, F_extra]).astype(np.float32)
    log(f"Built content feature matrix {X.shape} in {time.time()-t:.1f}s")
    return ids, id_to_row, X


def load_pairs(co_path: Path, rc_path: Path, id_to_row: dict[int, int], max_deg: int = 25, min_votes: int = 2):
    pairs = []
    deg = Counter()
    training_fold = "no-coread"
    trained_readers = 0
    if co_path.exists():
        co = sqlite3.connect(f"file:{co_path}?mode=ro", uri=True)
        meta_rows = dict(co.execute("SELECT key, value FROM meta"))
        raw_fold = (meta_rows.get("trainingFold") or "").strip()
        training_fold = raw_fold if raw_fold else "all"
        trained_readers = int(meta_rows.get("userCount") or 0)
        for a, b, _ in co.execute("SELECT a_id, b_id, strength FROM pair ORDER BY strength DESC"):
            ra, rb = id_to_row.get(a), id_to_row.get(b)
            if ra is None or rb is None:
                continue
            if deg[ra] < max_deg and deg[rb] < max_deg:
                pairs.append((ra, rb))
                deg[ra] += 1
                deg[rb] += 1
        co.close()

    if rc_path.exists():
        rc = sqlite3.connect(f"file:{rc_path}?mode=ro", uri=True)
        for a, b, av, mv in rc.execute("SELECT a_id, b_id, anilist_votes, mal_votes FROM pair"):
            ra, rb = id_to_row.get(a), id_to_row.get(b)
            if ra is not None and rb is not None and (av + mv) >= min_votes:
                pairs.append((ra, rb))
        rc.close()

    arr = np.asarray(pairs, dtype=np.int32)
    log(f"Collected {len(arr):,} positive training pairs (max_deg={max_deg}, trainingFold={training_fold}, readers={trained_readers})")
    return arr, training_fold, trained_readers


def train(X: np.ndarray, pairs: np.ndarray, epochs: int, bs: int, temp: float, seed: int):
    rng = np.random.default_rng(seed)
    torch.manual_seed(seed)
    model = FeelEncoder(X.shape[1], 256)
    opt = torch.optim.AdamW(model.parameters(), lr=2e-3, weight_decay=1e-4)
    X_t = torch.from_numpy(X)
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
            za = model(X_t[pairs[idx, 0]])
            zb = model(X_t[pairs[idx, 1]])
            logits = (za @ zb.T) / temp
            labels = torch.arange(bs)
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
    return E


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
    a = p.parse_args()

    cfg = Path(a.config) if a.config else None
    dump_path = Path(a.dump) if a.dump else (cfg / "mangabaka.db" if cfg else None)
    emb_path = Path(a.embeddings) if a.embeddings else (cfg / "embeddings.db" if cfg else None)
    co_path = Path(a.coread) if a.coread else (cfg / "coread-edges.db" if cfg else None)
    rc_path = Path(a.reco) if a.reco else (cfg / "reco-edges.db" if cfg else None)
    if not dump_path or not emb_path or not co_path or not rc_path:
        p.error("Provide --config or all of --dump, --embeddings, --coread, --reco")

    ids, id_to_row, X = load_features(emb_path, dump_path, top_pubs_k=a.publishers)
    pairs, training_fold, trained_readers = load_pairs(co_path, rc_path, id_to_row, max_deg=a.max_deg)
    E = train(X, pairs, epochs=a.epochs, bs=a.batch_size, temp=a.temp, seed=a.seed)
    meta = {
        "schemaVersion": "1",
        "generatedAt": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%fZ"),
        "format": "feel-vectors-v1",
        "dimensions": "256",
        "trainingFold": training_fold,
        "trainedReaders": str(trained_readers),
        "epochs": str(a.epochs),
        "temp": str(a.temp),
        "max_deg": str(a.max_deg),
        "publishers": str(a.publishers),
        "seed": str(a.seed),
        "pairs": str(len(pairs)),
    }
    write_feel_db(Path(a.output), ids, E, meta)


if __name__ == "__main__":
    main()

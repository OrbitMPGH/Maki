"""Builds an EASE^R item-item weight table (weight + meta) from coread-graph.db,
with popularity damping, optional fold/reserve exclusion, and direct or Woodbury solve."""

import argparse
import os
import sqlite3
import sys
import time
from contextlib import closing
from pathlib import Path

import numpy as np
import scipy.linalg.blas as blas
import scipy.linalg.lapack as lapack
import scipy.sparse as sp

from dist_common import connect_ro, load_crossref, log, now_utc, parse_fold_spec, read_meta
from user_partition import is_reserved, normalize_reserve_spec, parse_reserve_spec, user_fold

CHUNK = 4096


def _dense(X, s, e):
    return X[:, s:e].toarray()


def _invert_sym_lower(F):
    c, info = lapack.spotrf(F, lower=1, overwrite_a=1, clean=0)
    if info != 0:
        sys.exit(f"error: spotrf info {info}")
    P, info = lapack.spotri(c, lower=1, overwrite_c=1)
    if info != 0:
        sys.exit(f"error: spotri info {info}")
    m = P.shape[0]
    for s in range(0, m, 2048):
        e = min(m, s + 2048)
        P[:s, s:e] = P[s:e, :s].T
        blk = P[s:e, s:e]
        P[s:e, s:e] = np.tril(blk) + np.tril(blk, -1).T
    return P


def direct_rows(X, lam, t):
    _, n = X.shape
    G = np.empty((n, n), np.float32)
    for s in range(0, n, CHUNK):
        Xs = _dense(X, s, min(n, s + CHUNK))
        for u in range(0, s + 1, CHUNK):
            Xu = Xs if u == s else _dense(X, u, min(n, u + CHUNK))
            blk = Xs.T @ Xu
            G[s:s + Xs.shape[1], u:u + Xu.shape[1]] = blk
            if u != s:
                G[u:u + Xu.shape[1], s:s + Xs.shape[1]] = blk.T
    G[np.diag_indices(n)] += lam
    log(f"gram done ({time.time() - t:.0f}s)")
    # Symmetric G.T is a zero-copy Fortran-ordered view for LAPACK in-place Cholesky/inverse.
    P = _invert_sym_lower(G.T).T
    del G
    d = P.diagonal().copy()
    for s in range(0, n, 2048):
        yield s, P[s:s + 2048], d


def woodbury_rows(X, lam, t):
    # (lam I + X^T X)^-1 = (I - X^T K X) / lam with K = (lam I + X X^T)^-1 (readers x readers).
    m, n = X.shape
    K = np.zeros((m, m), np.float32)
    F = K.T
    for s in range(0, n, CHUNK):
        blas.ssyrk(1.0, _dense(X, s, min(n, s + CHUNK)), beta=1.0, c=F, lower=1, overwrite_c=1)
    F[np.diag_indices(m)] += lam
    K = _invert_sym_lower(F).T
    log(f"reader inverse done ({time.time() - t:.0f}s)")
    d = np.empty(n, np.float32)
    for s in range(0, n, CHUNK):
        Xs = _dense(X, s, min(n, s + CHUNK))
        d[s:s + Xs.shape[1]] = (1.0 - np.einsum("ij,ij->j", Xs, K @ Xs)) / lam
    for s in range(0, n, 2048):
        KXs = (K @ _dense(X, s, min(n, s + 2048))).T
        P = np.empty((KXs.shape[0], n), np.float32)
        for u in range(0, n, CHUNK):
            P[:, u:u + CHUNK] = KXs @ _dense(X, u, min(n, u + CHUNK))
        P *= -1.0 / lam
        P[np.arange(len(P)), np.arange(s, s + len(P))] += 1.0 / lam
        yield s, P, d


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--work", required=True, help="co-read fetcher working database")
    p.add_argument("--dump", help="mangabaka.db; defaults to $MAKI_CONFIG_DIR/mangabaka.db")
    p.add_argument("--out", required=True)
    p.add_argument("--fold-out", help="k/n: leave reader fold k of n out of training")
    p.add_argument("--exclude-reserve", default="none", help="outer reserve spec '<salt>:<bps>' or 'default'")
    p.add_argument("--bundle-version", default=None, help="release bundle id for meta.bundleVersion")
    p.add_argument("--items", type=int, default=20000)
    p.add_argument("--lam", type=float, default=300.0)
    p.add_argument("--top", type=int, default=100, help="weights kept per seed by abs value")
    p.add_argument("--pop-damp", type=float, default=0.35)
    p.add_argument("--min-completers", type=int, default=0)
    p.add_argument("--solve", choices=("auto", "direct", "woodbury"), default="auto")
    p.add_argument("--max-gb", type=float, default=10.0)
    p.add_argument("--min-reader-entries", type=int, default=300)
    p.add_argument("--statuses", default="COMPLETED", help="comma-separated STATUS[=weight] list")
    p.add_argument("--drop-below-mean", type=float, default=None)
    a = p.parse_args()

    status_weight = {}
    for part in (x.strip() for x in a.statuses.split(",") if x.strip()):
        name, _, w = part.partition("=")
        status_weight[name.strip().upper()] = float(w) if w else 1.0
    statuses = list(status_weight)

    dump = a.dump or os.path.join(os.environ.get("MAKI_CONFIG_DIR", ""), "mangabaka.db")
    if os.path.realpath(a.out) in (os.path.realpath(a.work), os.path.realpath(dump)):
        sys.exit("error: --out names an input file; it would be deleted")
    if not os.path.exists(dump):
        sys.exit(f"error: no dump at {dump}")
    try:
        fold_k, fold_n = parse_fold_spec(a.fold_out) if a.fold_out else (-1, 0)
        reserve_parsed = parse_reserve_spec(a.exclude_reserve)
    except ValueError as exc:
        sys.exit(f"error: {exc}")
    reserve_spec = normalize_reserve_spec(a.exclude_reserve)

    t = time.time()
    xref = load_crossref(Path(dump))
    log(f"xref {len(xref):,} AniList ids")

    with closing(connect_ro(a.work)) as g:
        work_meta = read_meta(g)
        if work_meta.get("trainingFold") == "eval-only" or work_meta.get("purpose") == "wave0b-temporal-eval":
            sys.exit(f"error: refusing to train EASE from eval-only database {a.work}")
        size = dict(g.execute("SELECT user_id, COUNT(*) FROM user_entry GROUP BY user_id"))
        keep_user = {
            u for u, n in size.items()
            if n >= a.min_reader_entries and (fold_n == 0 or user_fold(u, fold_n) != fold_k)
            and not is_reserved(u, reserve_parsed)
        }
        log(f"readers {len(size):,}, training on {len(keep_user):,} (fold={a.fold_out or 'all'}, reserve={reserve_spec})")

        floor = (
            {u: mean - a.drop_below_mean for u, mean in g.execute("SELECT user_id, AVG(score) FROM user_entry WHERE score > 0 GROUP BY user_id")}
            if a.drop_below_mean is not None else {}
        )
        dropped, uslot, mslot, U, I, V = 0, {}, {}, [], [], []
        marks = ",".join("?" * len(statuses))
        cur = g.execute(f"SELECT user_id, media_id, score, status FROM user_entry WHERE status IN ({marks})", statuses)
        while rows := cur.fetchmany(200_000):
            for u, m, score, status in rows:
                if u not in keep_user:
                    continue
                if score > 0 and u in floor and score < floor[u]:
                    dropped += 1
                    continue
                if (mb := xref.get(m)) is None:
                    continue
                U.append(uslot.setdefault(u, len(uslot)))
                I.append(mslot.setdefault(mb, len(mslot)))
                V.append(status_weight[status])

    U, I, V = np.asarray(U, np.int32), np.asarray(I, np.int32), np.asarray(V, np.float32)
    ids = np.empty(len(mslot), np.int64)
    for mb, s in mslot.items():
        ids[s] = mb
    order = np.lexsort((-V, I, U))
    U, I, V = U[order], I[order], V[order]
    first = np.ones(len(U), bool)
    first[1:] = (U[1:] != U[:-1]) | (I[1:] != I[:-1])
    X = sp.csr_matrix((V[first], (U[first], I[first])), shape=(len(uslot), len(mslot)))
    log(f"{'+'.join(statuses)} rows {X.nnz:,} over {X.shape[1]:,} items ({time.time() - t:.0f}s)"
        + (f"; {dropped:,} scored under the reader's mean - {a.drop_below_mean:g} left out" if floor else ""))

    counts = np.asarray(X.sum(0)).ravel()
    n = min(a.items, X.shape[1], int((counts >= a.min_completers).sum()) if a.min_completers > 0 else X.shape[1])
    top = np.sort(np.argsort(-counts, kind="stable")[:n])
    X = X[:, top].tocsc()
    m = X.shape[0]
    solver = a.solve if a.solve != "auto" else ("woodbury" if m < n else "direct")
    need = 4 * (m * m if solver == "woodbury" else n * n) / 2**30 + 1
    log(f"universe {n:,} items (fewest completers {int(counts[top].min())}) holding {counts[top].sum() / counts.sum():.1%} of completions; "
        f"{solver} solve over {m:,} readers needs about {need:.1f} GB")
    if need > a.max_gb:
        sys.exit(f"error: the {solver} solve needs about {need:.1f} GB, over --max-gb {a.max_gb:g}")

    completers = counts[top].astype(np.float64)
    scale = ((completers / np.median(completers)) ** -a.pop_damp).astype(np.float32) if a.pop_damp > 0 else None
    if scale is not None:
        log(f"pop damp {a.pop_damp:g}: column scale {scale.min():.3f} to {scale.max():.3f}")

    k, tid = min(a.top, n - 1), ids[top]
    seeds = np.repeat(tid, k)
    targets, weights = np.empty(n * k, np.int64), np.empty(n * k, np.float32)
    for s, P, d in (direct_rows(X, a.lam, t) if solver == "direct" else woodbury_rows(X, a.lam, t)):
        for r in range(0, len(P), 512):
            blk = P[r:r + 512]
            blk /= -d[None, :]
            blk[np.arange(len(blk)), np.arange(s + r, s + r + len(blk))] = 0.0
            if scale is not None:
                blk *= scale[None, :]
            idx = np.argpartition(-np.abs(blk), k, axis=1)[:, :k]
            at = (s + r) * k
            targets[at:at + len(blk) * k] = tid[idx].ravel()
            weights[at:at + len(blk) * k] = np.take_along_axis(blk, idx, 1).ravel()
    nz = weights != 0
    seeds, targets, weights = seeds[nz], targets[nz], weights[nz]
    log(f"solve done ({time.time() - t:.0f}s); kept {len(weights):,} weights, {np.mean(weights < 0):.1%} negative")

    out = Path(a.out)
    out.unlink(missing_ok=True)
    out.resolve().parent.mkdir(parents=True, exist_ok=True)
    order = np.lexsort((targets, seeds))
    meta = {
        "schemaVersion": "1", "formatVersion": "1", "generatedAt": now_utc(),
        "itemCount": str(n), "weightCount": str(len(weights)), "trainedReaders": str(len(uslot)),
        "trainingFold": "all" if fold_n == 0 else ",".join(str(f) for f in range(fold_n) if f != fold_k),
        "reserveSpec": reserve_spec,
        "statuses": ",".join(s if status_weight[s] == 1.0 else f"{s}={status_weight[s]:g}" for s in statuses),
        "lambda": f"{a.lam:g}", "popDamp": f"{a.pop_damp:g}", "topPerItem": str(k),
        "minReaderEntries": str(a.min_reader_entries), "source": "anilist-lists-ease",
    }
    if a.bundle_version:
        meta["bundleVersion"] = a.bundle_version
    if a.drop_below_mean is not None:
        meta["dropBelowMean"] = f"{a.drop_below_mean:g}"

    with closing(sqlite3.connect(out)) as o:
        o.executescript(
            "PRAGMA journal_mode = OFF; PRAGMA synchronous = OFF;"
            "CREATE TABLE weight (seed_id INTEGER NOT NULL, item_id INTEGER NOT NULL, weight REAL NOT NULL, "
            "PRIMARY KEY (seed_id, item_id)) WITHOUT ROWID;"
            "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);"
        )
        o.executemany("INSERT INTO weight VALUES (?, ?, ?)",
                      zip(seeds[order].tolist(), targets[order].tolist(), weights[order].astype(float).tolist()))
        o.executemany("INSERT INTO meta VALUES (?, ?)", meta.items())
        o.commit()
        o.execute("VACUUM")
    peak = ""
    try:
        import psutil
        info = psutil.Process().memory_info()
        peak = f", peak memory {getattr(info, 'peak_wset', getattr(info, 'rss', 0)) / 2**30:.1f} GB"
    except ImportError:
        pass
    log(f"wrote {a.out}: {out.stat().st_size / 2**20:.1f} MB ({time.time() - t:.0f}s{peak})")


if __name__ == "__main__":
    main()

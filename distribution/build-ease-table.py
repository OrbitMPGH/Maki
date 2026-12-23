"""Builds an EASE^R item-item weight table from the co-read fetcher's reading lists.

Run (from the repository root, with MAKI_CONFIG_DIR naming a config dir that holds the dump):
  python distribution/build-ease-table.py --work .artifacts/coread-graph.db --out .artifacts/ease-weights.db
  python distribution/build-ease-table.py --work ... --out .artifacts/ease-fold0.db --fold-out 0/4

EASE (Steck 2019) is the closed form B = I - P diag(1/diag(P)), P = (X^T X + lambda I)^-1, over a
binary reader x item matrix of COMPLETED rows. B[i, j] is how much having finished i predicts j,
and it is signed: a negative weight says readers who finished i tend not to finish j. A seed set
scores a candidate j as the sum of B[s, j] over its seeds.

Raw B favours whatever many readers finished, and inside the blend that turned a personal page
into a chart of hits. So each candidate's column is divided by (its completers / the median
completers) ** --pop-damp before anything is kept. 0.35 keeps the held-out gain (nDCG@40 0.277
against 0.283 undamped and 0.199 without the channel) with picks less mainstream than without the
channel; 0 is the raw table, 1 loses the gain (distribution/history, "v7: the EASE table is
popularity-damped").

The solve is an items x items inverse, so memory goes with the square of --items (20,000 items is
1.6 GB of float32). With fewer readers than items, --solve woodbury inverts readers x readers instead
((lam I + X^T X)^-1 = (I - X^T (lam I + X X^T)^-1 X) / lam) and forms B a block of rows at a time;
at 20,000 items it matches the direct table to 7e-7. --max-gb refuses a solve that would not fit.

--statuses picks which list rows are positives, each at an optional weight (COMPLETED,CURRENT=0.5),
and --drop-below-mean leaves out rows scored well under the reader's own mean; both default to the
shipped table (distribution/history, "v9: what EASE learns from").

--momentum g also multiplies each candidate's column by (readers in the middle of it / readers who
finished it) ** g. A half-read list counts 0.5 as a target, so the plain table holds series that are
still running too low, and this lifts them: mostly a running-against-finished correction, less a
trend signal. 0 leaves the table as it was (distribution/history/v21-reader-table-momentum.md).

The dense B is items x items, so the artifact keeps each seed row's top N weights by ABSOLUTE value.
Dropping the negatives instead costs three times as much on held-out readers and makes the picks
much more famous (research/recommender/2026-11-15-v7/exp-behaviour/report.md in the main checkout).

--factors d adds a second crowd model of the same readers, in the table `factor`: implicit least
squares (iALS, Rendle et al. 2021) with d numbers a title. Every reader-title cell counts as a 0 with
weight --factor-unobserved, and a listed title as a 1 with its --factor-statuses weight on top. The app
folds a shelf in with the same least squares and adds the score to the EASE score. `gain` is the
per-title multiplier: popularity damping and a momentum of its own. The factors cover more titles than
the weights, and the app lets the factor score stand in where the weights have none. Without the option
the file is as it was (distribution/history/v25-factor-model.md).

Reading lists are mapped to MangaBaka ids with the same query and collision rule as
build-taste-vectors.cs, and readers are split with the same FNV-1a UserFold, so --fold-out k/n holds
out exactly the readers eval-reco-labels.cs --fold-users k/n grades on. meta.trainingFold records
the folds the table learned from, and the eval refuses a table trained on the graded fold.

coread-graph.db holds real reading lists. The artifact holds only item-item weights.
"""
import argparse
import datetime
import multiprocessing
import os
import sqlite3
import sys
import time
from array import array
from concurrent.futures import ProcessPoolExecutor, ThreadPoolExecutor

import numpy as np
import scipy.linalg.blas as blas
import scipy.linalg.lapack as lapack
import scipy.sparse as sp

from user_partition import is_reserved, normalize_reserve_spec, parse_reserve_spec, user_fold


def log(*a):
    print(time.strftime("%H:%M:%S"), *a, flush=True)


def user_fold(user_id, folds):
    # Byte-identical to UserFold.Of in build-taste-vectors.cs and eval-reco-labels.cs.
    h = 2166136261
    v = int(user_id) & 0xFFFFFFFFFFFFFFFF
    for i in range(8):
        h = ((h ^ ((v >> (i * 8)) & 0xFF)) * 16777619) & 0xFFFFFFFF
    return h % folds


def ro(path):
    return sqlite3.connect(f"file:{path}?mode=ro", uri=True)


def cross_reference(dump):
    xref = {}
    for aid, mid in ro(dump).execute(
        """SELECT source_anilist_id, id FROM series
           WHERE state = 'active' AND type != 'novel' AND source_anilist_id IS NOT NULL
           ORDER BY COALESCE(popularity_global_current, 2147483647)"""
    ):
        xref.setdefault(aid, mid)
    return xref

CHUNK = 4096


def dense(X, s, e):
    return X[:, s:e].toarray()


def direct_rows(X, lam, t):
    m, n = X.shape
    G = np.empty((n, n), np.float32)
    for s in range(0, n, CHUNK):
        Xs = dense(X, s, min(n, s + CHUNK))
        for u in range(0, s + 1, CHUNK):
            Xu = Xs if u == s else dense(X, u, min(n, u + CHUNK))
            G[s:s + Xs.shape[1], u:u + Xu.shape[1]] = Xs.T @ Xu
            if u != s:
                G[u:u + Xu.shape[1], s:s + Xs.shape[1]] = G[s:s + Xs.shape[1], u:u + Xu.shape[1]].T
    G[np.diag_indices(n)] += lam
    log(f"gram done ({time.time() - t:.0f}s)")
    # Cholesky and its inverse in place: one n x n float32 buffer, the lower triangle valid after.
    # G is symmetric, so its transpose is the Fortran-ordered view LAPACK takes without a copy.
    c, info = lapack.spotrf(G.T, lower=1, overwrite_a=1, clean=0)
    if info != 0:
        sys.exit(f"error: spotrf info {info}")
    del G
    P, info = lapack.spotri(c, lower=1, overwrite_c=1)
    if info != 0:
        sys.exit(f"error: spotri info {info}")
    del c
    # Mirror the lower triangle up, a column block at a time: index arrays for the whole upper
    # triangle would cost twice the matrix.
    for s in range(0, n, 2048):
        e = min(n, s + 2048)
        P[:s, s:e] = P[s:e, :s].T
        blk = P[s:e, s:e]
        P[s:e, s:e] = np.tril(blk) + np.tril(blk, -1).T
    P = P.T
    d = P.diagonal().copy()
    for s in range(0, n, 2048):
        yield s, P[s:s + 2048], d


def woodbury_rows(X, lam, t):
    # (lam I + X^T X)^-1 = (I - X^T K X) / lam with K = (lam I + X X^T)^-1, readers x readers, so
    # the memory goes with the square of the readers instead of the items. Same P, row block by row block.
    m, n = X.shape
    K = np.zeros((m, m), np.float32)
    F = K.T
    for s in range(0, n, CHUNK):
        blas.ssyrk(1.0, dense(X, s, min(n, s + CHUNK)), beta=1.0, c=F, lower=1, overwrite_c=1)
    F[np.diag_indices(m)] += lam
    c, info = lapack.spotrf(F, lower=1, overwrite_a=1, clean=0)
    if info != 0:
        sys.exit(f"error: spotrf info {info}")
    c, info = lapack.spotri(c, lower=1, overwrite_c=1)
    if info != 0:
        sys.exit(f"error: spotri info {info}")
    del c
    for s in range(0, m, 2048):
        e = min(m, s + 2048)
        F[:s, s:e] = F[s:e, :s].T
        blk = F[s:e, s:e]
        F[s:e, s:e] = np.tril(blk) + np.tril(blk, -1).T
    log(f"reader inverse done ({time.time() - t:.0f}s)")
    d = np.empty(n, np.float32)
    for s in range(0, n, CHUNK):
        Xs = dense(X, s, min(n, s + CHUNK))
        d[s:s + Xs.shape[1]] = (1.0 - np.einsum("ij,ij->j", Xs, K @ Xs)) / lam
    for s in range(0, n, 2048):
        KXs = (K @ dense(X, s, min(n, s + 2048))).T
        P = np.empty((KXs.shape[0], n), np.float32)
        for u in range(0, n, CHUNK):
            P[:, u:u + CHUNK] = KXs @ dense(X, u, min(n, u + CHUNK))
        P *= -1.0 / lam
        P[np.arange(len(P)), np.arange(s, s + len(P))] += 1.0 / lam
        yield s, P, d


def woodbury_asymmetric_rows(X, Y, lam, t, row_chunk: int = 2048):
    """Exact zero-diagonal asymmetric EASE via Woodbury:
       min ||Y - X B||_F^2 + lam ||B||_F^2 s.t. diag(B) = 0.
       B = P X^T Y - P diag(gamma), where P = (lam I + X^T X)^-1,
       gamma_j = (P X^T Y)_jj / P_jj, and P X^T = X^T K with K = (lam I + X X^T)^-1.
       Reduces identically to Steck (2019) EASE when Y == X.
    """
    m, n = X.shape
    K = np.zeros((m, m), np.float32)
    F = K.T
    for s in range(0, n, CHUNK):
        blas.ssyrk(1.0, dense(X, s, min(n, s + CHUNK)), beta=1.0, c=F, lower=1, overwrite_c=1)
    F[np.diag_indices(m)] += lam
    c, info = lapack.spotrf(F, lower=1, overwrite_a=1, clean=0)
    if info != 0:
        sys.exit(f"error: spotrf info {info}")
    c, info = lapack.spotri(c, lower=1, overwrite_c=1)
    if info != 0:
        sys.exit(f"error: spotri info {info}")
    del c
    for s in range(0, m, 2048):
        e = min(m, s + 2048)
        F[:s, s:e] = F[s:e, :s].T
        blk = F[s:e, s:e]
        F[s:e, s:e] = np.tril(blk) + np.tril(blk, -1).T
    log(f"asymmetric reader inverse done ({time.time() - t:.0f}s)")
    d = np.empty(n, np.float32)
    b_diag = np.empty(n, np.float32)
    for s in range(0, n, CHUNK):
        e = min(n, s + CHUNK)
        Xs = dense(X, s, e)
        Ys = dense(Y, s, e)
        KXs = K @ Xs
        d[s:e] = (1.0 - np.einsum("ij,ij->j", Xs, KXs)) / lam
        b_diag[s:e] = np.einsum("ij,ij->j", KXs, Ys)
    gamma = b_diag / np.maximum(d, 1e-12)
    for s in range(0, n, row_chunk):
        e = min(n, s + row_chunk)
        KXs_T = (K @ dense(X, s, e)).T  # (blk, m)
        B = np.empty((e - s, n), np.float32)
        for u in range(0, n, CHUNK):
            ue = min(n, u + CHUNK)
            # B_raw = X_s^T K Y_u = KXs_T @ Y_u
            # P_su = -(KXs_T @ X_u) / lam (+ 1/lam on diag)
            Xu = dense(X, u, ue)
            Yu = dense(Y, u, ue)
            b_raw = KXs_T @ Yu
            p_blk = -(KXs_T @ Xu) / lam
            B[:, u:ue] = b_raw - p_blk * gamma[None, u:ue]
        B[np.arange(e - s), np.arange(s, e)] = 0.0
        yield s, B


def select_top_k(blk: np.ndarray, k: int, min_neg: int) -> tuple[np.ndarray, np.ndarray]:
    """Select top-k target indices and weights per row.
    When min_neg == 0, keeps top-k by absolute value (existing behavior).
    When min_neg > 0, reserves up to min_neg strongest negative weights and
    k - min_neg strongest positive weights, backfilling unused slots from the other sign.
    """
    if min_neg <= 0:
        idx = np.argpartition(-np.abs(blk), k, axis=1)[:, :k]
        return idx, np.take_along_axis(blk, idx, 1)

    rows, cols = blk.shape
    out_idx = np.empty((rows, k), dtype=np.int64)
    out_val = np.empty((rows, k), dtype=np.float32)
    k_neg_quota = min(min_neg, k)
    k_pos_quota = k - k_neg_quota
    for i in range(rows):
        row = blk[i]
        pos_mask = row > 0
        neg_mask = row < 0
        pos_idx = np.flatnonzero(pos_mask)
        neg_idx = np.flatnonzero(neg_mask)
        if len(pos_idx) > k:
            p_top = np.argpartition(-row[pos_idx], k)[:k]
            pos_idx = pos_idx[p_top]
        pos_idx = pos_idx[np.argsort(-row[pos_idx])]
        if len(neg_idx) > k:
            n_top = np.argpartition(row[neg_idx], k)[:k]
            neg_idx = neg_idx[n_top]
        neg_idx = neg_idx[np.argsort(row[neg_idx])]

        take_pos = min(len(pos_idx), k_pos_quota)
        take_neg = min(len(neg_idx), k_neg_quota)
        rem = k - (take_pos + take_neg)
        if rem > 0:
            extra_pos = min(rem, len(pos_idx) - take_pos)
            take_pos += extra_pos
            rem -= extra_pos
        if rem > 0:
            extra_neg = min(rem, len(neg_idx) - take_neg)
            take_neg += extra_neg
            rem -= extra_neg

        chosen = np.concatenate([pos_idx[:take_pos], neg_idx[:take_neg]])
        if len(chosen) < k:
            # Pad with zero-valued index 0 (filtered out by nonzero != 0 downstream)
            pad = np.zeros(k - len(chosen), dtype=np.int64)
            out_idx[i] = np.concatenate([chosen, pad])
            out_val[i] = np.concatenate([row[chosen], np.zeros(len(pad), dtype=np.float32)])
        else:
            out_idx[i] = chosen
            out_val[i] = row[chosen]
    return out_idx, out_val


def weighted_cells(readers, titles, weights):
    """Reader x title matrix of flat rows and its title ids, ascending. A reader's cell keeps its largest
    weight: two AniList ids can be one title."""
    U = np.unique(np.frombuffer(readers, np.int64), return_inverse=True)[1]
    ids, I = np.unique(np.frombuffer(titles, np.int64), return_inverse=True)
    V = np.frombuffer(weights, np.float32)
    order = np.lexsort((-V, I, U))
    U, I, V = U[order], I[order], V[order]
    first = np.r_[True, (U[1:] != U[:-1]) | (I[1:] != I[:-1])]
    return sp.csr_matrix((V[first], (U[first], I[first])), shape=(U[-1] + 1, len(ids))), ids


def reader_counts(pairs: array, titles: np.ndarray) -> np.ndarray:
    """Distinct readers of each title in flat (reader, title) pairs: two AniList ids can be one title."""
    rows = np.unique(np.frombuffer(pairs, np.int64).reshape(-1, 2), axis=0) if len(pairs) else np.empty((0, 2), np.int64)
    found, counts = np.unique(rows[:, 1], return_counts=True)
    by_title = dict(zip(found.tolist(), counts.tolist()))
    return np.array([by_title.get(i, 0) for i in titles.tolist()], np.float64)


def momentum_scale(reading: np.ndarray, finished: np.ndarray, g: float) -> np.ndarray:
    """Column multiplier ((reading + 1) / (finished + 1)) ** g, with the median title at 1."""
    ratio = (reading + 1.0) / (finished + 1.0)
    return ((ratio / np.median(ratio)) ** g).astype(np.float32)


def ridge_rows(A, F, unobserved, ridge, threads):
    """For every row of A the least squares solution against the factors F. A's values are the weights of
    its ones, and `unobserved` is the weight of the zero that every cell counts as."""
    d = F.shape[1]
    base = unobserved * (F.T @ F)
    size = np.bincount(np.repeat(np.arange(A.shape[0]), np.diff(A.indptr)), A.data, A.shape[0])
    diagonal = np.arange(d)
    out = np.zeros((A.shape[0], d), np.float32)

    def solve(rows):
        for b in range(0, len(rows), 16):
            part = rows[b:b + 16]
            H = np.empty((len(part), d, d), np.float32)
            R = np.empty((len(part), d, 1), np.float32)
            for k, row in enumerate(part):
                s, e = A.indptr[row], A.indptr[row + 1]
                Q, w = F[A.indices[s:e]], A.data[s:e]
                Z = Q * np.sqrt(w)[:, None]
                H[k] = base + Z.T @ Z
                H[k, diagonal, diagonal] += ridge * (size[row] + unobserved * A.shape[1])
                R[k, :, 0] = w @ Q
            out[part] = np.linalg.solve(H, R)[:, :, 0]

    longest_first = np.argsort(-np.diff(A.indptr), kind="stable")
    with ThreadPoolExecutor(threads) as pool:
        list(pool.map(solve, [longest_first[i::threads * 8] for i in range(threads * 8)]))
    return out


def train_factors(X, dims, unobserved, ridge, epochs, seed, threads):
    """iALS title factors of the reader x title matrix X (weights as values)."""
    X = X.tocsr().astype(np.float32)
    X = X[np.flatnonzero(np.diff(X.indptr) > 0)]
    by_title = X.T.tocsr()
    rng = np.random.default_rng(seed)
    V = (rng.standard_normal((X.shape[1], dims)) * 0.1 / np.sqrt(dims)).astype(np.float32)
    for _ in range(epochs):
        U = ridge_rows(X, V, unobserved, ridge, threads)
        V = ridge_rows(by_title, U, unobserved, ridge, threads)
    return V


def train_factors_alone(*args):
    """train_factors in a process whose BLAS has one thread: the small products run many at a time, and
    the result does not depend on the machine's BLAS thread count."""
    names = ("OPENBLAS_NUM_THREADS", "MKL_NUM_THREADS", "OMP_NUM_THREADS")
    before = {n: os.environ.get(n) for n in names}
    os.environ.update({n: "1" for n in names})
    try:
        with ProcessPoolExecutor(1, multiprocessing.get_context("spawn")) as pool:
            return pool.submit(train_factors, *args).result()
    finally:
        for n, v in before.items():
            if v is None:
                del os.environ[n]
            else:
                os.environ[n] = v


def parse_statuses(text, option):
    allowed = {"COMPLETED", "CURRENT", "REPEATING", "PAUSED", "PLANNING", "DROPPED"}
    out = {}
    for part in (x.strip() for x in text.split(",") if x.strip()):
        name, _, w = part.partition("=")
        name = name.strip().upper()
        weight = float(w) if w else 1.0
        if name not in allowed or not np.isfinite(weight) or weight <= 0:
            sys.exit(f"error: {option} does not take '{part}'")
        out[name] = weight
    if not out:
        sys.exit(f"error: {option} must name at least one status")
    return out


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--work", required=True, help="the co-read fetcher's working database")
    p.add_argument("--dump", help="mangabaka.db; defaults to $MAKI_CONFIG_DIR/mangabaka.db")
    p.add_argument("--out", required=True)
    p.add_argument("--fold-out", help="k/n or k1,k2/n: leave reader fold(s) of n out of training")
    p.add_argument("--exclude-reserve", default="none",
                   help="outer test reserve spec '<salt>:<bps>' or 'default' (maki-reserve-v2:1500) to exclude from training")
    p.add_argument("--bundle-version", default=None,
                   help="optional release bundle identifier recorded in meta.bundleVersion")
    p.add_argument("--items", type=int, default=20000, help="most-completed items kept")
    p.add_argument("--lam", type=float, default=300.0)
    p.add_argument("--top", type=int, default=100, help="weights kept per seed, by absolute value")
    p.add_argument("--pop-damp", type=float, default=0.35,
                   help="divide each candidate's column by (completers / median completers) ** this")
    p.add_argument("--pop-ref", type=float, default=None,
                   help="fixed reference count instead of median completers (parity control / width invariance)")
    p.add_argument("--pop-shrink", type=float, default=0.0,
                   help="additive count shrinkage k0 in ((completers + k0) / (ref + k0)) ** -pop_damp")
    p.add_argument("--max-boost", type=float, default=None,
                   help="upper clip on the popularity-damping column multiplier (e.g. 1.35)")
    p.add_argument("--momentum", type=float, default=0.0,
                   help="multiply each candidate's column by (CURRENT readers / COMPLETED readers) ** this")
    p.add_argument("--min-neg", type=int, default=0,
                   help="minimum negative weights reserved per seed row (with backfill from positive side)")
    p.add_argument("--target-items", type=int, default=0,
                   help="if > 0, restrict selectable target columns to the top-N items by count while solving the full --items universe")
    p.add_argument("--target-statuses", default=None,
                   help="optional asymmetric target status weights (e.g. COMPLETED,CURRENT=0.5,PLANNING=0.25); solves exact zero-diag asymmetric ridge via Woodbury")
    p.add_argument("--min-completers", type=int, default=0,
                   help="also drop items with fewer completers than this from the universe")
    p.add_argument("--solve", choices=("auto", "direct", "woodbury"), default="auto",
                   help="direct inverts items x items; woodbury inverts readers x readers, cheaper when readers < items")
    p.add_argument("--max-gb", type=float, default=10.0, help="refuse a solve whose estimated memory exceeds this")
    p.add_argument("--min-reader-entries", type=int, default=300,
                   help="floor on a reader's whole list, every status, as build-taste-vectors.cs")
    p.add_argument("--statuses", default="COMPLETED",
                   help="list statuses that count as a positive, comma-separated, each optionally STATUS=weight "
                        "(COMPLETED,CURRENT=0.5); a reader's cell keeps the largest weight it gets")
    p.add_argument("--drop-below-mean", type=float, default=None,
                   help="leave out scored rows this many points (of 100) under the reader's own mean score")
    p.add_argument("--factors", type=int, default=0,
                   help="also write iALS title factors of this many dimensions (0 leaves them out)")
    p.add_argument("--factor-items", type=int, default=40000, help="most-listed titles that get factors")
    p.add_argument("--factor-statuses", default="COMPLETED,CURRENT", help="--statuses of the factor model")
    p.add_argument("--factor-unobserved", type=float, default=0.1, help="weight of a title a reader has not listed")
    p.add_argument("--factor-ridge", type=float, default=0.003, help="L2 for each unit of weight in a row")
    p.add_argument("--factor-epochs", type=int, default=8)
    p.add_argument("--factor-pop-damp", type=float, default=0.3, help="--pop-damp of the factor scores")
    p.add_argument("--factor-momentum", type=float, default=0.03, help="--momentum of the factor scores")
    p.add_argument("--factor-seed", type=int, default=0, help="seed of the random start")
    p.add_argument("--factor-threads", type=int, default=min(14, os.cpu_count() or 1))
    a = p.parse_args()
    allowed_statuses = {"COMPLETED", "CURRENT", "REPEATING", "PAUSED", "PLANNING", "DROPPED"}
    status_weight = {}
    for part in (x.strip() for x in a.statuses.split(",") if x.strip()):
        name, _, w = part.partition("=")
        sname = name.strip().upper()
        if sname not in allowed_statuses:
            sys.exit(f"error: unknown status '{sname}' in --statuses")
        wt = float(w) if w else 1.0
        if not np.isfinite(wt) or wt <= 0:
            sys.exit(f"error: --statuses weight for '{sname}' must be finite and positive")
        status_weight[sname] = wt
    if not status_weight:
        sys.exit("error: --statuses must name at least one status")
    statuses = list(status_weight)

    target_status_weight = None
    if a.target_statuses:
        target_status_weight = {}
        for part in (x.strip() for x in a.target_statuses.split(",") if x.strip()):
            name, _, w = part.partition("=")
            sname = name.strip().upper()
            if sname not in allowed_statuses:
                sys.exit(f"error: unknown status '{sname}' in --target-statuses")
            wt = float(w) if w else 1.0
            if not np.isfinite(wt) or wt <= 0:
                sys.exit(f"error: --target-statuses weight for '{sname}' must be finite and positive")
            target_status_weight[sname] = wt
        if not target_status_weight:
            sys.exit("error: --target-statuses must name at least one status")
    if target_status_weight is not None and a.solve == "direct":
        sys.exit("error: --solve direct is not supported with --target-statuses; use auto or woodbury")
    if a.pop_ref is not None and (not np.isfinite(a.pop_ref) or a.pop_ref <= 0):
        sys.exit(f"error: --pop-ref must be finite and positive, not {a.pop_ref}")
    if not np.isfinite(a.pop_shrink) or a.pop_shrink < 0:
        sys.exit(f"error: --pop-shrink must be finite and >= 0, not {a.pop_shrink}")
    if a.max_boost is not None and (not np.isfinite(a.max_boost) or a.max_boost <= 0):
        sys.exit(f"error: --max-boost must be finite and positive, not {a.max_boost}")
    if not np.isfinite(a.momentum) or a.momentum < 0:
        sys.exit(f"error: --momentum must be finite and >= 0, not {a.momentum}")
    if a.factors < 0 or min(a.factor_epochs, a.factor_threads, a.factor_items) < 1:
        sys.exit("error: --factors must be >= 0, --factor-epochs, --factor-threads and --factor-items at least 1")
    factor_weight = parse_statuses(a.factor_statuses, "--factor-statuses") if a.factors > 0 else {}
    for name in ("factor_unobserved", "factor_ridge"):
        if not np.isfinite(getattr(a, name)) or getattr(a, name) <= 0:
            sys.exit(f"error: --{name.replace('_', '-')} must be finite and positive")
    for name in ("factor_pop_damp", "factor_momentum"):
        if not np.isfinite(getattr(a, name)) or getattr(a, name) < 0:
            sys.exit(f"error: --{name.replace('_', '-')} must be finite and >= 0")
    if a.min_neg < 0 or a.min_neg > a.top:
        sys.exit(f"error: --min-neg must be in [0, --top ({a.top})], not {a.min_neg}")
    if a.target_items < 0:
        sys.exit(f"error: --target-items must be >= 0, not {a.target_items}")
    wants_momentum = a.momentum > 0 or (a.factors > 0 and a.factor_momentum > 0)
    all_query_statuses = list(dict.fromkeys(statuses + (list(target_status_weight) if target_status_weight else [])
                                            + (["CURRENT", "COMPLETED"] if wants_momentum else [])
                                            + list(factor_weight)))

    dump = a.dump or os.path.join(os.environ.get("MAKI_CONFIG_DIR", ""), "mangabaka.db")
    # --out is deleted before it is written, and the working database is days of fetching.
    inputs = [os.path.realpath(p) for p in (a.work, dump)]
    if os.path.realpath(a.out) in inputs:
        sys.exit("error: --out names an input file; it would be deleted")
    if not os.path.exists(dump):
        sys.exit(f"error: no dump at {dump}")
    fold_outs, fold_n = set(), 0
    if a.fold_out:
        parts = a.fold_out.split("/")
        if len(parts) != 2:
            sys.exit(f"error: --fold-out wants k/n or k1,k2/n with n >= 2, not '{a.fold_out}'")
        try:
            fold_n = int(parts[1])
            ks = [int(x.strip()) for x in parts[0].split(",") if x.strip()]
        except ValueError:
            sys.exit(f"error: --fold-out wants k/n or k1,k2/n with integer folds, not '{a.fold_out}'")
        fold_outs = set(ks)
        if fold_n < 2 or not ks or len(fold_outs) != len(ks) or any(k < 0 or k >= fold_n for k in ks) or len(fold_outs) >= fold_n:
            sys.exit(f"error: --fold-out wants 1..(n-1) distinct folds in [0, n) with n >= 2, not '{a.fold_out}'")
    try:
        reserve_parsed = parse_reserve_spec(a.exclude_reserve)
    except ValueError as exc:
        sys.exit(f"error: {exc}")
    reserve_spec = normalize_reserve_spec(a.exclude_reserve)

    t = time.time()
    xref = cross_reference(dump)
    log(f"xref {len(xref):,} AniList ids")

    g = ro(a.work)
    if g.execute("SELECT 1 FROM sqlite_master WHERE type = 'table' AND LOWER(name) = 'meta'").fetchone():
        work_meta = dict(g.execute("SELECT key, value FROM meta").fetchall())
        if work_meta.get("trainingFold") == "eval-only" or work_meta.get("purpose") == "wave0b-temporal-eval":
            g.close()
            sys.exit(f"error: refusing to train EASE from eval-only database {a.work}")
    size = dict(g.execute("SELECT user_id, COUNT(*) FROM user_entry GROUP BY user_id").fetchall())
    keep_user = {u for u, n in size.items()
                 if n >= a.min_reader_entries
                 and (fold_n == 0 or user_fold(u, fold_n) not in fold_outs)
                 and not is_reserved(u, reserve_parsed)}
    log(f"readers {len(size):,}, training on {len(keep_user):,} (fold={a.fold_out or 'all'}, reserve={reserve_spec})")

    floor = {}
    if a.drop_below_mean is not None:
        for u, mean in g.execute("SELECT user_id, AVG(score) FROM user_entry WHERE score > 0 GROUP BY user_id"):
            floor[u] = mean - a.drop_below_mean
    dropped = 0
    uslot, mslot, U, I, V = {}, {}, [], [], []
    raw_y_rows = []
    # (reader, title) of the rows the momentum options count, flat: 10M rows as tuples would take gigabytes.
    now_done = {"CURRENT": array("q"), "COMPLETED": array("q")} if wants_momentum else {}
    factor_rows = (array("q"), array("q"), array("f"))
    marks = ",".join("?" * len(all_query_statuses))
    cur = g.execute(f"SELECT user_id, media_id, score, status FROM user_entry WHERE status IN ({marks})", all_query_statuses)
    while rows := cur.fetchmany(200_000):
        for u, m, score, status in rows:
            if u not in keep_user:
                continue
            if score > 0 and u in floor and score < floor[u]:
                dropped += 1
                continue
            mb = xref.get(m)
            if mb is None:
                continue
            if status in now_done:
                now_done[status].extend((u, mb))
            if status in factor_weight:
                for column, value in zip(factor_rows, (u, mb, factor_weight[status])):
                    column.append(value)
            in_x = status in status_weight
            in_y = target_status_weight is not None and status in target_status_weight
            if not in_x and not in_y:
                continue
            if in_x:
                us = uslot.setdefault(u, len(uslot))
                ms = mslot.setdefault(mb, len(mslot))
                U.append(us)
                I.append(ms)
                V.append(status_weight[status])
            if in_y:
                # Defer Y-only user filtering until uslot is finalized: users with no X entries have
                # all-zero input rows and contribute nothing to X^T X or X^T Y.
                raw_y_rows.append((u, mb, target_status_weight[status]))
    g.close()
    UY, IY, VY = [], [], []
    if target_status_weight is not None:
        for u, mb, wt in raw_y_rows:
            us = uslot.get(u)
            if us is None:
                continue
            ms = mslot.setdefault(mb, len(mslot))
            UY.append(us)
            IY.append(ms)
            VY.append(wt)
    U = np.asarray(U, np.int32)
    I = np.asarray(I, np.int32)
    ids = np.empty(len(mslot), np.int64)
    for mb, s in mslot.items():
        ids[s] = mb
    # Two AniList ids can map to one MangaBaka id; a reader finishing both counts once, at the
    # larger of the two weights (COO duplicates are kept apart until the max-reduce below).
    V = np.asarray(V, np.float32)
    order = np.lexsort((-V, I, U))
    U, I, V = U[order], I[order], V[order]
    first = np.ones(len(U), bool)
    first[1:] = (U[1:] != U[:-1]) | (I[1:] != I[:-1])
    X = sp.csr_matrix((V[first], (U[first], I[first])), shape=(len(uslot), len(mslot)))
    Y_mat = None
    if target_status_weight is not None:
        UY = np.asarray(UY, np.int32)
        IY = np.asarray(IY, np.int32)
        VY = np.asarray(VY, np.float32)
        if len(UY) > 0:
            oy = np.lexsort((-VY, IY, UY))
            UY, IY, VY = UY[oy], IY[oy], VY[oy]
            fy = np.ones(len(UY), bool)
            fy[1:] = (UY[1:] != UY[:-1]) | (IY[1:] != IY[:-1])
            Y_mat = sp.csr_matrix((VY[fy], (UY[fy], IY[fy])), shape=(len(uslot), len(mslot)))
        else:
            Y_mat = sp.csr_matrix((len(uslot), len(mslot)), dtype=np.float32)
        log(f"asymmetric target {'+'.join(target_status_weight)} rows {Y_mat.nnz:,}")
    log(f"{'+'.join(statuses)} rows {X.nnz:,} over {X.shape[1]:,} items ({time.time() - t:.0f}s)"
        + (f"; {dropped:,} scored under the reader's mean - {a.drop_below_mean:g} left out" if floor else ""))

    is_completion_only = (
        statuses == ["COMPLETED"]
        and abs(status_weight["COMPLETED"] - 1.0) < 1e-9
        and target_status_weight is None
    )
    count_label = "completers" if is_completion_only else "weighted interactions"

    counts = np.asarray(X.sum(0)).ravel()
    y_counts = np.asarray(Y_mat.sum(0)).ravel() if Y_mat is not None else counts
    n = min(a.items, X.shape[1])
    if a.min_completers > 0:
        n = min(n, int((counts >= a.min_completers).sum()))
    if n == 0 or X.shape[0] == 0 or counts.sum() <= 0:
        sys.exit("error: no training items or readers remain after filtering")
    top = np.sort(np.argsort(-counts, kind="stable")[:n])
    share = counts[top].sum() / counts.sum()
    X = X[:, top].tocsc()
    if Y_mat is not None:
        Y_mat = Y_mat[:, top].tocsc()
    m = X.shape[0]
    solver = "woodbury" if Y_mat is not None else (a.solve if a.solve != "auto" else ("woodbury" if m < n else "direct"))
    need = 4 * (m * m if solver == "woodbury" else n * n) / 2**30 + 1
    log(f"universe {n:,} items (fewest {count_label} {counts[top].min():g}) holding {share:.1%} of input mass; "
        f"{solver} solve over {m:,} readers needs about {need:.1f} GB")
    if need > a.max_gb:
        sys.exit(f"error: the {solver} solve needs about {need:.1f} GB, over --max-gb {a.max_gb:g}")

    completers = counts[top].astype(np.float64)
    col_counts = y_counts[top].astype(np.float64)
    target_mask = None
    if a.target_items > 0 and a.target_items < n:
        keep_t = np.argsort(-col_counts, kind="stable")[:a.target_items]
        target_mask = np.zeros(n, dtype=bool)
        target_mask[keep_t] = True
        log(f"target mask: restricted to top {a.target_items:,} of {n:,} items (min count {col_counts[keep_t].min():.1f})")

    scale = None
    if a.pop_damp > 0:
        pos_cols = col_counts[col_counts > 0]
        ref = float(a.pop_ref) if a.pop_ref is not None else (float(np.median(pos_cols)) if len(pos_cols) > 0 else 1.0)
        k0 = max(0.0, float(a.pop_shrink))
        # Target-only items have 0 X-count but positive Y-count; damping by col_counts (Y-count
        # in asymmetric mode, X-count in symmetric mode) keeps them finite. Any zero-target column
        # falls back to scale 1.0 rather than inf/NaN.
        denom = np.where(col_counts + k0 > 0, col_counts + k0, ref + k0)
        scale = ((denom / (ref + k0)) ** -a.pop_damp).astype(np.float32)
        if a.max_boost is not None:
            scale = np.minimum(np.float32(a.max_boost), scale)
        log(f"pop damp {a.pop_damp:g} (ref={ref:g}, shrink={k0:g}, clip={a.max_boost}): column scale {scale.min():.3f} to {scale.max():.3f}")

    k = min(a.top, n - 1)
    tid = ids[top]
    if a.momentum > 0:
        reading, finished = (reader_counts(now_done[s], tid) for s in ("CURRENT", "COMPLETED"))
        boost = momentum_scale(reading, finished, a.momentum)
        scale = boost if scale is None else scale * boost
        log(f"momentum {a.momentum:g}: column scale {boost.min():.3f} to {boost.max():.3f}")
    seeds = np.repeat(tid, k)
    targets = np.empty(n * k, np.int64)
    weights = np.empty(n * k, np.float32)
    if Y_mat is not None:
        for s, B in woodbury_asymmetric_rows(X, Y_mat, a.lam, t):
            for r in range(0, len(B), 512):
                blk = B[r:r + 512]
                if scale is not None:
                    blk *= scale[None, :]
                if target_mask is not None:
                    blk[:, ~target_mask] = 0.0
                idx, vals = select_top_k(blk, k, a.min_neg)
                at = (s + r) * k
                targets[at:at + len(blk) * k] = tid[idx].ravel()
                weights[at:at + len(blk) * k] = vals.ravel()
    else:
        rows = direct_rows(X, a.lam, t) if solver == "direct" else woodbury_rows(X, a.lam, t)
        for s, P, d in rows:
            # B = -P / diag(P) column-wise, zero diagonal. Row i is seed i.
            for r in range(0, len(P), 512):
                blk = P[r:r + 512]
                blk /= -d[None, :]
                blk[np.arange(len(blk)), np.arange(s + r, s + r + len(blk))] = 0.0
                if scale is not None:
                    blk *= scale[None, :]
                if target_mask is not None:
                    blk[:, ~target_mask] = 0.0
                idx, vals = select_top_k(blk, k, a.min_neg)
                at = (s + r) * k
                targets[at:at + len(blk) * k] = tid[idx].ravel()
                weights[at:at + len(blk) * k] = vals.ravel()
    log(f"solve done ({time.time() - t:.0f}s)")
    if not np.all(np.isfinite(weights)):
        bad = int(np.sum(~np.isfinite(weights)))
        sys.exit(f"error: solver produced {bad:,} non-finite weights; refusing to overwrite {a.out}")
    nonzero = np.isfinite(weights) & (weights != 0)
    seeds, targets, weights = seeds[nonzero], targets[nonzero], weights[nonzero]
    log(f"kept {len(weights):,} weights, {np.mean(weights < 0):.1%} negative")

    vectors = gain = factor_ids = None
    if a.factors > 0:
        if not len(factor_rows[0]):
            sys.exit("error: no list rows have a --factor-statuses status")
        F, factor_ids = weighted_cells(*factor_rows)
        listed = np.asarray(F.sum(0), np.float64).ravel()
        kept = np.sort(np.argsort(-listed, kind="stable")[:a.factor_items])
        F, factor_ids, listed = F[:, kept], factor_ids[kept], listed[kept]
        vectors = train_factors_alone(F, a.factors, a.factor_unobserved, a.factor_ridge, a.factor_epochs,
                                      a.factor_seed, a.factor_threads).astype("<f2")
        gain = (listed / np.median(listed)) ** -a.factor_pop_damp
        if a.factor_momentum > 0:
            reading, finished = (reader_counts(now_done[s], factor_ids) for s in ("CURRENT", "COMPLETED"))
            gain = gain * momentum_scale(reading, finished, a.factor_momentum)
        if not np.all(np.isfinite(vectors)) or not np.all(np.isfinite(gain)):
            sys.exit(f"error: the factor model has non-finite values; refusing to overwrite {a.out}")
        log(f"factors done: {len(factor_ids):,} titles ({(~np.isin(factor_ids, tid)).sum():,} outside the EASE table, fewest weighted "
            f"readers {listed.min():g}), {a.factors} dimensions, largest value {np.abs(vectors).max():.2f}, "
            f"gain {gain.min():.3f} to {gain.max():.3f} ({time.time() - t:.0f}s)")

    if os.path.exists(a.out):
        os.remove(a.out)
    os.makedirs(os.path.dirname(os.path.abspath(a.out)), exist_ok=True)
    o = sqlite3.connect(a.out)
    o.execute("PRAGMA journal_mode = OFF")
    o.execute("PRAGMA synchronous = OFF")
    o.execute("""CREATE TABLE weight (
                     seed_id INTEGER NOT NULL,
                     item_id INTEGER NOT NULL,
                     weight  REAL    NOT NULL,
                     PRIMARY KEY (seed_id, item_id)
                 ) WITHOUT ROWID""")
    o.execute("CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)")
    order = np.lexsort((targets, seeds))
    o.executemany("INSERT INTO weight VALUES (?, ?, ?)",
                  zip(seeds[order].tolist(), targets[order].tolist(), weights[order].astype(float).tolist()))
    if vectors is not None:
        # gain holds every per-title multiplier; vec is float16, little endian, not normalised.
        o.execute("CREATE TABLE factor (item_id INTEGER PRIMARY KEY, gain REAL NOT NULL, vec BLOB NOT NULL)")
        o.executemany("INSERT INTO factor VALUES (?, ?, ?)",
                      ((int(i), float(g), v.tobytes()) for i, g, v in zip(factor_ids, gain, vectors)))
    trained_on = "all" if fold_n == 0 else ",".join(str(f) for f in range(fold_n) if f not in fold_outs)
    # Format 1 is completion-only; format 2 covers mixed-status / asymmetric tables that require
    # Wave 2 caption gating (EaseTable.CompletionOnly), so pre-Wave-2 installs refuse them.
    meta = {
        "schemaVersion": "1",
        "formatVersion": "1" if is_completion_only else "2",
        "generatedAt": datetime.datetime.now(datetime.timezone.utc).isoformat(),
        "itemCount": str(n),
        "weightCount": str(len(weights)),
        "trainedReaders": str(len(uslot)),
        "trainingFold": trained_on,
        "reserveSpec": reserve_spec,
        "statuses": ",".join(s if status_weight[s] == 1.0 else f"{s}={status_weight[s]:g}" for s in statuses),
        "lambda": f"{a.lam:g}",
        "popDamp": f"{a.pop_damp:g}",
        "topPerItem": str(k),
        "minReaderEntries": str(a.min_reader_entries),
        "source": "anilist-lists-ease",
    }
    if a.bundle_version:
        meta["bundleVersion"] = a.bundle_version
    if a.drop_below_mean is not None:
        meta["dropBelowMean"] = f"{a.drop_below_mean:g}"
    if a.pop_ref is not None:
        meta["popRef"] = f"{a.pop_ref:g}"
    if a.pop_shrink > 0:
        meta["popShrink"] = f"{a.pop_shrink:g}"
    if a.max_boost is not None:
        meta["maxBoost"] = f"{a.max_boost:g}"
    if a.momentum > 0:
        meta["momentum"] = f"{a.momentum:g}"
    if a.min_neg > 0:
        meta["minNeg"] = str(a.min_neg)
    if a.target_items > 0:
        meta["targetItems"] = str(a.target_items)
    if target_status_weight is not None:
        meta["targetStatuses"] = ",".join(
            s if w == 1.0 else f"{s}={w:g}" for s, w in target_status_weight.items()
        )
    if vectors is not None:
        # The app needs the first five to fold a shelf in; the rest say how the model was made.
        meta |= {
            "factorDims": str(a.factors),
            "factorUnobserved": f"{a.factor_unobserved:g}",
            "factorRidge": f"{a.factor_ridge:g}",
            "factorTrainItems": str(len(factor_ids)),
            "factorSeedScale": "1",
            "factorStatuses": ",".join(s if w == 1.0 else f"{s}={w:g}" for s, w in factor_weight.items()),
            "factorEpochs": str(a.factor_epochs),
            "factorPopDamp": f"{a.factor_pop_damp:g}",
            "factorMomentum": f"{a.factor_momentum:g}",
            "factorSeed": str(a.factor_seed),
        }
    o.executemany("INSERT INTO meta VALUES (?, ?)", meta.items())
    o.commit()
    o.execute("VACUUM")
    o.close()
    peak = ""
    try:
        import psutil
        info = psutil.Process().memory_info()
        peak = f", peak memory {getattr(info, 'peak_wset', getattr(info, 'rss', 0)) / 2**30:.1f} GB"
    except ImportError:
        pass
    log(f"wrote {a.out}: {os.path.getsize(a.out) / 2**20:.1f} MB ({time.time() - t:.0f}s{peak})")


if __name__ == "__main__":
    main()

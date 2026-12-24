"""Train a whole-shelf ranker (MKRNK1, schema v1) and the reader rules its training data must keep.

A library first: experiments import it, and `pack-ranker.cs build` takes the file `write_model` writes.
Needs numpy, scipy and numba, and runs on the CPU. The input is `eval-reco-labels.cs --dump-pool`,
cut down to one `Table` per run by `load_pool`.

Dated reader lists may be trained on for readers on the `dev` side of `user_partition.dated_split`
and nobody else. `require_trainable` holds that and `load_pool` calls it, so there is no way to load
a confirm or reserve reader's rows here. A model trained on them may not be graded on them either:
cross-fit with `part_of`, and pass the cohort files to `eval-decision.py --drop-readers`. The first use
gained on next starts, failed the readN guard and shipped nothing: distribution/history/v14-ranker-next-start.md.
"""

from __future__ import annotations

import csv
import datetime
import hashlib
import json
import math
import sqlite3
import struct
from dataclasses import dataclass
from pathlib import Path

import numpy as np
from numba import njit, prange
from scipy.optimize import minimize

import user_partition as up

FEATURES = [
    "semantic", "genre", "tag", "author", "graph", "coread", "taste", "ease_pos", "ease_neg", "distinct",
    "log_shelf", "seed_taste_cov", "seed_ease_cov", "same_type_share", "year_abs_diff",
    "sem_x_notaste", "sem_x_noease", "tag_x_notaste", "tag_x_noease",
    "taste_x_seedtaste", "easepos_x_seedease", "sem_x_noseedease",
    "easepos_x_logshelf", "taste_x_logshelf", "sem_x_logshelf",
    "easepos_x_sametype", "sem_x_sametype", "taste_x_sametype",
]
"""RankerFeatureSchema v1 in C#, in order."""
BASE_INPUTS = 15
"""The shipped trees and linear term read the first 15; the interactions are for a linear-only model."""

BLEND = {"semantic": 3.0, "genre": 0.45, "tag": 1.45, "author": 0.60, "graph": 0.60, "coread": 0.15,
         "taste": 2.30, "ease": 1.00}
"""The PersonalShelf blend with the reader table at 1, as the shipped ranker was trained: it picks the
hard negatives and sets the scale of a new model."""

PARTS = 5
PARTS_SALT = "maki-ranker-next-v1"
TOP_NEGATIVES, RANDOM_NEGATIVES = 800, 400
GRADED_FOLD = (0, 4)
"""Every dated reader is in this fold, so a random-holdout reader from it may not be trained on."""


class TrainingReaderError(ValueError):
    """A reader who must stay out of training is in the training rows."""


def require_trainable(users, source: str) -> None:
    """Refuse reserve readers, dated confirm readers, and random-holdout readers of the graded fold."""
    if source not in ("dated", "holdout"):
        raise ValueError(f"unknown training source '{source}'")
    users = {int(u) for u in users}
    reserved = [u for u in users if up.is_reserved(u, up.DEFAULT_RESERVE_SPEC)]
    if reserved:
        raise TrainingReaderError(f"{len(reserved)} reserve readers in the {source} training rows")
    if source == "dated":
        confirm = [u for u in users if up.dated_split(u) != "dev"]
        if confirm:
            raise TrainingReaderError(f"{len(confirm)} dated confirm readers in the training rows")
    else:
        graded = [u for u in users if up.user_fold(u, GRADED_FOLD[1]) == GRADED_FOLD[0]]
        if graded:
            raise TrainingReaderError(f"{len(graded)} readers of graded fold {GRADED_FOLD[0]} in the holdout rows")


def require_unseen(meta: dict, fold: int) -> None:
    """Refuse a pool whose channels were built from the readers it holds, or from the reserve.

    Fold numbers only mean the same readers inside one split, so both sides must use the graded one:
    1,2,3,4 of five folds holds readers of fold 0 of four.
    """
    if not str(meta["foldUsers"]).endswith(f"/{GRADED_FOLD[1]}"):
        raise TrainingReaderError(f"the pool's readers are fold {meta['foldUsers']}, not one of {GRADED_FOLD[1]} folds")
    for name in ("taste", "feel", "ease", "coread"):
        folds = str((meta.get("artifactFolds") or {}).get(name, "missing"))
        trained = {f.strip() for f in folds.split(",")}
        if not trained <= {str(f) for f in range(GRADED_FOLD[1])} - {str(fold), str(GRADED_FOLD[0])}:
            raise TrainingReaderError(f"channel '{name}' was built from folds '{folds}'")
        if (meta.get("artifactReserves") or {}).get(name) != up.DEFAULT_RESERVE_SPEC:
            raise TrainingReaderError(f"channel '{name}' does not hold out {up.DEFAULT_RESERVE_SPEC}")


def part_of(user_id: int) -> int:
    """The cross-fitting part of a reader, the same in both dated cohorts."""
    h = 2166136261
    for b in f"{PARTS_SALT}:{int(user_id)}".encode():
        h = ((h ^ b) * 16777619) & 0xFFFFFFFF
    return h % PARTS


@dataclass
class Table:
    """Kept rows of one pool, request after request."""

    users: np.ndarray      # per request
    start: np.ndarray      # per request, len + 1
    ids: np.ndarray        # per row
    x: np.ndarray          # rows x len(FEATURES)
    score: np.ndarray      # what the dumping variant scored, penalties included
    penalty: np.ndarray    # page share, avoid and demote, already taken off `score`
    blend: np.ndarray      # the PersonalShelf blend without penalties
    log_pi: np.ndarray     # log inclusion probability as a training row; NaN when only for grading
    gradable: np.ndarray   # among the best `grade_top`; the other rows were kept because of their label
    row_index: np.ndarray  # row in the pool file, to read more columns
    seed_year: np.ndarray  # per request

    @property
    def request(self) -> np.ndarray:
        return np.repeat(np.arange(len(self.users)), np.diff(self.start))


def blend_score(raw: np.ndarray, col: dict[str, int]) -> np.ndarray:
    return sum(w * raw[:, col[name]].astype(np.float64) for name, w in BLEND.items())


def features(raw: np.ndarray, col: dict[str, int], context: dict[str, str], types: dict[str, int]) -> np.ndarray:
    """RankerRequestContext.FillFeatures for one request's rows."""
    c = {name: raw[:, i] for name, i in col.items()}
    log_shelf = math.log1p(float(context["shelf_size"])) / math.log(301.0)
    taste_cov, ease_cov = float(context["seed_taste_cov"]), float(context["seed_ease_cov"])
    same_type = np.zeros(len(raw), np.float32)
    for name in ("manga", "manhwa", "manhua"):
        same_type[c["type_id"] == types.get(name, -1)] = float(context[f"seed_{name}_share"])
    seed_year = float(context["seed_median_year"])
    year_gap = np.where((c["year"] > 0) & (seed_year > 0), np.abs(np.clip((c["year"] - seed_year) / 20, -1.5, 1.5)), 0)
    pos, neg = np.maximum(c["ease"], 0), np.minimum(c["ease"], 0)
    no_taste, no_ease = 1 - c["has_taste"], 1 - c["has_ease"]
    sem, tag, taste = c["semantic"], c["tag"], c["taste"]
    full = np.ones(len(raw), np.float32)
    return np.column_stack([
        sem, c["genre"], tag, c["author"], c["graph"], c["coread"], taste, pos, neg, c["distinct"],
        log_shelf * full, taste_cov * full, ease_cov * full, same_type, year_gap,
        sem * no_taste, sem * no_ease, tag * no_taste, tag * no_ease,
        taste * taste_cov, pos * ease_cov, sem * (1 - ease_cov),
        pos * log_shelf, taste * log_shelf, sem * log_shelf,
        pos * same_type, sem * same_type, taste * same_type,
    ]).astype(np.float32)


def load_pool(path: Path, source: str, positives: list[set[int]] | None = None, grade_top: int = 0, seed: int = 0) -> Table:
    """Training rows (positives, the hardest negatives, a sample of the rest) and the best `grade_top`.

    `positives` replaces the pool's own labels, which on dated requests also hold titles finished but
    not started after the cutoff.
    """
    meta = json.loads(Path(f"{path}.meta.json").read_text(encoding="utf-8"))
    names = Path(f"{path}.columns").read_text(encoding="utf-8").strip().split(",")
    col = {name: i for i, name in enumerate(names)}
    with Path(f"{path}.context.csv").open(encoding="utf-8") as fh:
        contexts = list(csv.DictReader(fh))
    users = np.array([int(c["user"]) for c in contexts])
    require_trainable(users, source)
    require_unseen(meta, int(meta["foldUsers"].split("/")[0]))
    if positives is not None and len(positives) != len(contexts):
        raise ValueError(f"{len(positives)} label sets for {len(contexts)} requests")
    types = {k.lower(): int(v) for k, v in meta["typeVocabulary"].items()}

    pool = np.memmap(path, np.float32, "r").reshape(-1, len(names))
    request = np.array(pool[:, 0], np.int64)
    bounds = np.searchsorted(request, np.arange(len(contexts) + 1))
    rng = np.random.default_rng(seed)
    out: dict[str, list] = {k: [] for k in ("ids", "x", "score", "penalty", "blend", "log_pi", "gradable", "row_index")}
    sizes = []
    for r, (s, e) in enumerate(zip(bounds[:-1], bounds[1:])):
        raw = np.array(pool[s:e])
        ids = raw[:, col["id"]].astype(np.int64)
        blend = blend_score(raw, col)
        hit = np.isin(ids, list(positives[r])) if positives is not None else raw[:, col["label"]] > 0.5
        log_pi = np.full(len(raw), np.nan)
        log_pi[hit] = 0
        rest = np.flatnonzero(~hit)
        rest = rest[np.argsort(-blend[rest], kind="stable")]
        log_pi[rest[:TOP_NEGATIVES]] = 0
        tail = rest[TOP_NEGATIVES:]
        if len(tail) <= RANDOM_NEGATIVES:
            log_pi[tail] = 0
        else:
            log_pi[rng.choice(tail, RANDOM_NEGATIVES, replace=False)] = math.log(RANDOM_NEGATIVES / len(tail))
        gradable = np.zeros(len(raw), bool)
        if grade_top:
            gradable[np.argsort(-raw[:, col["score"]])[:grade_top]] = True
            gradable[np.argsort(-blend)[:grade_top]] = True
        k = np.flatnonzero(np.isfinite(log_pi) | gradable)
        sizes.append(len(k))
        out["ids"].append(ids[k])
        out["x"].append(features(raw[k], col, contexts[r], types))
        out["score"].append(raw[k, col["score"]].astype(np.float64))
        out["penalty"].append((12.0 * raw[k, col["avoid"]] + raw[k, col["demote_term"]]
                               + raw[k, col["pageshare_term"]]).astype(np.float64))
        out["blend"].append(blend[k])
        out["log_pi"].append(log_pi[k])
        out["gradable"].append(gradable[k])
        out["row_index"].append(s + k)
    return Table(users=users, start=np.concatenate([[0], np.cumsum(sizes)]),
                 seed_year=np.array([float(c["seed_median_year"]) for c in contexts]),
                 **{k: np.concatenate(v) for k, v in out.items()})


@njit(cache=True)
def listnet(score, target, log_pi, start, grad, hess):
    """Softmax cross-entropy per request, the sampled negatives weighted back up.

    `target` sums to the weight of its request, normally 1. Returns the weighted mean loss.
    """
    loss = 0.0
    weights = 0.0
    for q in range(len(start) - 1):
        s, e = start[q], start[q + 1]
        top = -np.inf
        for i in range(s, e):
            top = max(top, score[i] - log_pi[i])
        total = 0.0
        weight = 0.0
        for i in range(s, e):
            total += math.exp(score[i] - log_pi[i] - top)
            weight += target[i]
        weights += weight
        for i in range(s, e):
            logit = score[i] - log_pi[i] - top
            p = math.exp(logit) / total
            loss -= target[i] * (logit - math.log(total))
            grad[i] = weight * p - target[i]
            hess[i] = weight * max(p * (1 - p), 1e-6)
    return loss / weights


@njit(cache=True)
def lambdarank(score, gain, log_pi, start, depth, reach, grad, hess):
    """Pairwise loss weighted by what swapping the pair does to nDCG@`depth`.

    A started title below the page counts from the first `reach` places only: titles far below would
    otherwise outvote the ones a small change can move. One on the page is held against every other
    title, or lifting a whole region of the pool would cost nothing. The curvature is the logistic's
    upper bound: the true one vanishes on badly lost pairs and the steps blow up. Returns the mean nDCG
    at the current scores.
    """
    grad[:] = 0
    hess[:] = 1e-6
    mean = 0.0
    for q in range(len(start) - 1):
        s, e = start[q], start[q + 1]
        order = np.argsort(-score[s:e])
        place = np.empty(e - s, np.int64)
        place[order] = np.arange(e - s)
        liked = np.flatnonzero(gain[s:e] > 0)
        best = np.sort(gain[s:e][liked])[::-1]
        ideal = 0.0
        for k in range(min(depth, len(best))):
            ideal += best[k] / math.log2(k + 2)
        if ideal <= 0:
            continue
        for a in liked:
            da = 1 / math.log2(place[a] + 2) if place[a] < depth else 0.0
            mean += gain[s + a] * da / ideal
            if place[a] >= reach:
                continue
            for k in range(e - s if place[a] < depth else min(depth, e - s)):
                b = order[k]
                if gain[s + b] >= gain[s + a]:
                    continue
                db = 1 / math.log2(k + 2) if k < depth else 0.0
                w = (gain[s + a] - gain[s + b]) * abs(da - db) / ideal * math.exp(-log_pi[s + b])
                if w == 0:
                    continue
                p = 1 / (1 + math.exp(min(50.0, score[s + a] - score[s + b])))
                grad[s + a] -= w * p
                grad[s + b] += w * p
                hess[s + a] += w / 4
                hess[s + b] += w / 4
    return mean / (len(start) - 1)


def fit_linear(x: np.ndarray, offset: np.ndarray, target: np.ndarray, log_pi: np.ndarray, start: np.ndarray, l2: float):
    """ListNet weights on raw inputs, on top of a fixed `offset`. Returns (weights, bias)."""
    mean, std = x.mean(0, dtype=np.float64), x.std(0, dtype=np.float64)
    std[std < 1e-6] = 1
    z = ((x - mean) / std).astype(np.float32)
    grad, hess = np.empty(len(x)), np.empty(len(x))
    total = float(target.sum())

    def loss(w):
        value = listnet(offset + z @ w.astype(np.float32), target, log_pi, start, grad, hess)
        return value + 0.5 * l2 * w @ w, (grad.astype(np.float32) @ z).astype(np.float64) / total + l2 * w

    w = minimize(loss, np.zeros(x.shape[1]), jac=True, method="L-BFGS-B", options={"maxiter": 200}).x / std
    return w, -float(w @ mean)


def bin_edges(x: np.ndarray, bins: int = 64) -> list[np.ndarray]:
    sample = x[np.random.default_rng(20261220).choice(len(x), min(len(x), 200_000), replace=False)]
    edges = []
    for j in range(x.shape[1]):
        values = np.unique(sample[:, j])
        edges.append((values[:-1] + values[1:]) / 2 if len(values) <= bins
                     else np.unique(np.quantile(sample[:, j], np.linspace(0, 1, bins + 1)[1:-1])))
    return [e.astype(np.float32) for e in edges]


@njit(cache=True, parallel=True)
def _histogram(columns, node, wanted, grad, hess, bins, slot):
    inputs = columns.shape[0]
    g = np.zeros((wanted, inputs, bins))
    h = np.zeros((wanted, inputs, bins))
    for j in prange(inputs):
        for i in range(columns.shape[1]):
            k = slot[node[i]]
            if k >= 0:
                g[k, j, columns[j, i]] += grad[i]
                h[k, j, columns[j, i]] += hess[i]
    return g, h


@njit(cache=True)
def _descend(columns, node, feature, cut):
    for i in range(len(node)):
        n = node[i]
        if feature[n] >= 0:
            node[i] = 2 * n + 1 if columns[feature[n], i] <= cut[n] else 2 * n + 2


def fit_trees(x, offset, gradient, trees: int, depth: int, rate: float = 0.1, l2: float = 10.0, min_hess: float = 0.1,
              on_tree=None) -> list[dict]:
    """Boosted trees on top of `offset`. `gradient(score, grad, hess)` fills the two arrays."""
    edges = bin_edges(x)
    columns = np.stack([np.searchsorted(e, x[:, j], side="right").astype(np.uint8) for j, e in enumerate(edges)])
    bins = 65
    score = offset.astype(np.float64).copy()
    grad, hess = np.empty(len(x)), np.empty(len(x))
    size = (1 << (depth + 1)) - 1
    grown = []
    for _ in range(trees):
        gradient(score, grad, hess)
        node = np.zeros(len(x), np.int64)
        tree: dict[int, dict] = {}
        open_nodes = [0]
        for _level in range(depth):
            slot = np.full(size, -1, np.int64)
            slot[open_nodes] = np.arange(len(open_nodes))
            g, h = _histogram(columns, node, len(open_nodes), grad, hess, bins, slot)
            feature, cut = np.full(size, -1, np.int64), np.zeros(size, np.int64)
            following = []
            for k, n in enumerate(open_nodes):
                gt, ht = g[k, 0].sum(), h[k, 0].sum()
                gl, hl = np.cumsum(g[k], 1)[:, :-1], np.cumsum(h[k], 1)[:, :-1]
                gr, hr = gt - gl, ht - hl
                gain = gl * gl / (hl + l2) + gr * gr / (hr + l2) - gt * gt / (ht + l2)
                gain[(hl < min_hess) | (hr < min_hess)] = -1
                for j, e in enumerate(edges):
                    gain[j, len(e):] = -1
                j, b = np.unravel_index(int(np.argmax(gain)), gain.shape)
                if gain[j, b] <= 1e-7:
                    tree[n] = {"leaf": -rate * gt / (ht + l2)}
                    continue
                tree[n] = {"feat": int(j), "thresh": float(edges[j][b]), "left": 2 * n + 1, "right": 2 * n + 2}
                feature[n], cut[n] = j, b
                following += [2 * n + 1, 2 * n + 2]
            _descend(columns, node, feature, cut)
            open_nodes = following
            if not open_nodes:
                break
        if open_nodes:
            gs, hs = np.bincount(node, grad, size), np.bincount(node, hess, size)
            for n in open_nodes:
                tree[n] = {"leaf": -rate * gs[n] / (hs[n] + l2)}
        leaf = np.zeros(size)
        for n, nd in tree.items():
            leaf[n] = nd.get("leaf", 0.0)
        score += leaf[node]
        grown.append(tree)
        if on_tree is not None:
            on_tree(len(grown), score)
    return grown


@njit(cache=True, parallel=True)
def _walk(x, roots, feature, value, left, right):
    out = np.zeros(len(x))
    for i in prange(len(x)):
        for root in roots:
            n = root
            while feature[n] >= 0:
                n = left[n] if x[i, feature[n]] < value[n] else right[n]
            out[i] += value[n]
    return out


def predict_trees(x: np.ndarray, trees: list[dict]) -> np.ndarray:
    """Sum of leaves, with the strict `<` and float32 thresholds of the C# walker."""
    if not trees:
        return np.zeros(len(x))
    roots, feature, value, left, right = [], [], [], [], []
    for tree in trees:
        base = len(feature)
        at = {n: base + i for i, n in enumerate(sorted(tree))}
        roots.append(base)
        for n in sorted(tree):
            nd = tree[n]
            feature.append(nd.get("feat", -1))
            value.append(nd["thresh"] if "feat" in nd else nd["leaf"])
            left.append(at[nd["left"]] if "feat" in nd else -1)
            right.append(at[nd["right"]] if "feat" in nd else -1)
    ints = (np.array(v, np.int64) for v in (left, right))
    return _walk(x, np.array(roots, np.int64), np.array(feature, np.int64), np.array(value, np.float32), *ints)


def match_blend(raw: np.ndarray, t_blend: np.ndarray, log_pi: np.ndarray, start: np.ndarray, kind: np.ndarray):
    """(scale, intercept) giving `raw` the blend's spread inside a request, each kind of shelf weighing the same.

    The penalties are fitted to the blend's scale, so a model on another scale would change them too.
    """
    weight = np.exp(-log_pi)
    q = np.repeat(np.arange(len(start) - 1), np.diff(start))
    total = np.bincount(q, weight)

    def moments(v):
        m = np.bincount(q, weight * v) / total
        return m, np.bincount(q, weight * (v - m[q]) ** 2) / total

    balance = lambda v: float(np.mean([v[kind == k].mean() for k in np.unique(kind)]))
    (mb, vb), (mr, vr) = moments(t_blend), moments(raw)
    scale = math.sqrt(balance(vb) / balance(vr))
    return scale, balance(mb) - scale * balance(mr)


def pack(weights: np.ndarray, bias: float, trees: list[dict], scale: float, intercept: float) -> bytes:
    """MKRNK1. `weights` follows FEATURES; a tree's `feat` indexes FEATURES."""
    terms = [(i, float(w)) for i, w in enumerate(weights) if abs(w) > 1e-12]
    buf = bytearray(b"MKRNK1\0\0") + struct.pack("<iifff", 1, len(FEATURES), bias, scale, intercept)
    buf += struct.pack("<i", len(terms)) + b"".join(struct.pack("<if", i, w) for i, w in terms)
    buf += struct.pack("<i", len(trees))
    for tree in trees:
        at = {n: i for i, n in enumerate(sorted(tree))}
        buf += struct.pack("<i", len(at))
        for n in sorted(tree):
            nd = tree[n]
            buf += (struct.pack("<ifii", nd["feat"], nd["thresh"], at[nd["left"]], at[nd["right"]]) if "feat" in nd
                    else struct.pack("<ifii", -1, nd["leaf"], -1, -1))
    return bytes(buf)


@dataclass
class Model:
    weights: np.ndarray
    bias: float
    trees: list[dict]
    scale: float
    intercept: float

    def raw(self, x: np.ndarray) -> np.ndarray:
        return x[:, :len(self.weights)].astype(np.float64) @ self.weights + self.bias + predict_trees(x, self.trees)

    def predict(self, x: np.ndarray) -> np.ndarray:
        return self.raw(x) * self.scale + self.intercept


def read_model(path: Path) -> Model:
    con = sqlite3.connect(f"file:{Path(path).as_posix()}?mode=ro", uri=True)
    try:
        blob = con.execute("SELECT payload FROM model WHERE id = 1").fetchone()[0]
    finally:
        con.close()
    if blob[:8] != b"MKRNK1\0\0":
        raise ValueError(f"{path} is not an MKRNK1 model")
    at = 8

    def take(fmt):
        nonlocal at
        values = struct.unpack_from(fmt, blob, at)
        at += struct.calcsize(fmt)
        return values

    _, count, bias, scale, intercept = take("<iifff")
    weights = np.zeros(count)
    for _ in range(take("<i")[0]):
        i, w = take("<if")
        weights[i] = w
    trees = []
    for _ in range(take("<i")[0]):
        tree = {}
        for n in range(take("<i")[0]):
            f, v, left, right = take("<ifii")
            tree[n] = {"leaf": v} if f < 0 else {"feat": f, "thresh": v, "left": left, "right": right}
        trees.append(tree)
    return Model(weights, bias, trees, scale, intercept)


def write_model(
    path: Path, model: Model, training_fold: str, gain_mode: str, readers: dict[str, set[int]], cohorts: list[Path],
) -> str:
    """`readers` holds the reader ids per training source; only their counts are stored.

    `training_fold` names the folds of the holdout readers. The dated ones are all in the graded fold,
    so they are named by the cohort.json files they come from, and eval-dated-decision.py asks that the
    readN guard was run without those (`eval-decision.py --drop-readers` with the same files).
    """
    for source, users in readers.items():
        require_trainable(users, source)
    named = {int(r["user_id"]) for p in cohorts for r in json.loads(Path(p).read_text(encoding="utf-8"))["readers"]}
    missing = {int(u) for u in readers.get("dated", ())} - named
    if missing:
        raise TrainingReaderError(f"{len(missing)} dated training readers are in none of the cohort files")
    payload = pack(model.weights, model.bias, model.trees, model.scale, model.intercept)
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.unlink(missing_ok=True)
    used = sorted({i for i, w in enumerate(model.weights) if w} | {nd["feat"] for t in model.trees for nd in t.values() if "feat" in nd})
    meta = {
        "schemaVersion": "1", "formatVersion": "1", "featureSchema": "v1",
        "modelKind": "gbdt" if model.trees else "linear",
        "generatedAt": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%fZ"),
        "trainingFold": training_fold, "reserveSpec": up.DEFAULT_RESERVE_SPEC,
        "treeCount": str(len(model.trees)), "features": ",".join(FEATURES[i] for i in used),
        "outputScale": f"{model.scale:.8f}", "outputIntercept": f"{model.intercept:.8f}",
        "gainMode": gain_mode, "trainingReaders": json.dumps({k: len(set(v)) for k, v in readers.items()}, sort_keys=True),
        "trainingCohorts": ",".join(sorted(hashlib.sha256(Path(p).read_bytes()).hexdigest() for p in cohorts)),
        "payloadSha256": hashlib.sha256(payload).hexdigest(),
    }
    con = sqlite3.connect(path)
    con.execute("CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)")
    con.execute("CREATE TABLE model (id INTEGER PRIMARY KEY, payload BLOB NOT NULL)")
    con.execute("INSERT INTO model VALUES (1, ?)", (payload,))
    con.executemany("INSERT INTO meta VALUES (?, ?)", sorted(meta.items()))
    con.commit()
    con.close()
    return meta["payloadSha256"]

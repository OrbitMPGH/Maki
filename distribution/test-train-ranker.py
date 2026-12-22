"""Tests of train-ranker.py: who may be trained on, and that the model file says what was fitted."""

from __future__ import annotations

import contextlib
import hashlib
import importlib.util
import json
import math
import sqlite3
import sys
import tempfile
import unittest
from pathlib import Path

import numpy as np

DIST = Path(__file__).resolve().parent
sys.path.insert(0, str(DIST))

import user_partition as up  # noqa: E402

spec = importlib.util.spec_from_file_location("train_ranker", DIST / "train-ranker.py")
tr = importlib.util.module_from_spec(spec)
sys.modules["train_ranker"] = tr
spec.loader.exec_module(tr)

COLUMNS = ("request,id,label,route,poprank,score,semantic,genre,tag,author,quality,graph,coread,taste,distinct,avoid,"
           "ease,avoidtag,pct,has_feel,has_taste,has_ease,has_coread,has_graph,year,chapters,type_id,status_id,"
           "pageshare_term,demote_term").split(",")


def readers(want, count=3):
    """The first ids `want` holds for."""
    found = [u for u in range(1, 4000) if want(u)]
    return found[:count]


reserved = lambda u: up.is_reserved(u, up.DEFAULT_RESERVE_SPEC)
DEV = readers(lambda u: not reserved(u) and up.dated_split(u) == "dev")
CONFIRM = readers(lambda u: not reserved(u) and up.dated_split(u) == "confirm")
RESERVE_DEV = readers(lambda u: reserved(u) and up.dated_split(u) == "dev")
HOLDOUT = readers(lambda u: not reserved(u) and up.user_fold(u, 4) != 0)
GRADED = readers(lambda u: not reserved(u) and up.user_fold(u, 4) == 0)


def write_pool(folder: Path, users, meta=None, rows=30, seed=0) -> Path:
    rng = np.random.default_rng(seed)
    raw = rng.random((len(users) * rows, len(COLUMNS))).astype(np.float32)
    at = {c: i for i, c in enumerate(COLUMNS)}
    raw[:, at["request"]] = np.repeat(np.arange(len(users)), rows)
    raw[:, at["id"]] = np.tile(np.arange(1, rows + 1), len(users))
    raw[:, at["label"]] = raw[:, at["id"]] <= 2
    raw[:, at["year"]] = 2015
    raw[:, at["type_id"]] = 1
    path = folder / "pool.bin"
    raw.tofile(path)
    Path(f"{path}.columns").write_text(",".join(COLUMNS), encoding="utf-8")
    head = ("request,user,shelf_size,seed_feel_cov,seed_taste_cov,seed_ease_cov,seed_coread_cov,seed_graph_cov,"
            "seed_manga_share,seed_manhwa_share,seed_manhua_share,seed_median_year,n_positives")
    Path(f"{path}.context.csv").write_text(
        "\n".join([head] + [f"{i},{u},20,1,0.9,0.8,1,1,0.7,0.3,0,2010,2" for i, u in enumerate(users)]), encoding="utf-8")
    channels = ("taste", "feel", "ease", "coread")
    Path(f"{path}.meta.json").write_text(json.dumps({
        "foldUsers": "0/4", "typeVocabulary": {"manhwa": 0, "manga": 1},
        "artifactFolds": dict.fromkeys(channels, "1,2,3"),
        "artifactReserves": dict.fromkeys(channels, up.DEFAULT_RESERVE_SPEC), **(meta or {}),
    }), encoding="utf-8")
    return path


class TrainingReaders(unittest.TestCase):
    def test_dated_training_takes_only_the_tuning_third(self):
        tr.require_trainable(DEV, "dated")
        for bad in (CONFIRM, RESERVE_DEV):
            with self.assertRaises(tr.TrainingReaderError):
                tr.require_trainable(DEV + bad[:1], "dated")

    def test_holdout_training_refuses_the_fold_every_dated_reader_is_in(self):
        tr.require_trainable(HOLDOUT, "holdout")
        for bad in (GRADED, readers(reserved)):
            with self.assertRaises(tr.TrainingReaderError):
                tr.require_trainable(HOLDOUT + bad[:1], "holdout")

    def test_a_pool_with_one_confirm_reader_does_not_load(self):
        with tempfile.TemporaryDirectory() as folder:
            self.assertEqual(len(tr.load_pool(write_pool(Path(folder), DEV), "dated").users), len(DEV))
            with self.assertRaises(tr.TrainingReaderError):
                tr.load_pool(write_pool(Path(folder), DEV + CONFIRM[:1]), "dated")

    def test_folds_of_another_split_are_refused(self):
        folds = dict.fromkeys(("taste", "feel", "ease", "coread"), "1,2,3,4")
        with tempfile.TemporaryDirectory() as folder:
            for meta in ({"artifactFolds": folds}, {"artifactFolds": folds, "foldUsers": "0/5"}, {"foldUsers": "0/5"}):
                with self.assertRaises(tr.TrainingReaderError):
                    tr.load_pool(write_pool(Path(folder), DEV, meta=meta), "dated")

    def test_a_pool_whose_channels_saw_its_readers_does_not_load(self):
        for channel, folds in (("ease", "all"), ("taste", "0,1,2"), ("feel", "off")):
            meta = {"artifactFolds": dict.fromkeys(("taste", "feel", "ease", "coread"), "1,2,3") | {channel: folds}}
            with tempfile.TemporaryDirectory() as folder, self.assertRaises(tr.TrainingReaderError):
                tr.load_pool(write_pool(Path(folder), DEV, meta), "dated")

    def test_parts_are_fixed(self):
        self.assertEqual([tr.part_of(u) for u in (1, 2, 3, 864, 940)], [3, 4, 0, 1, 1])


class Losses(unittest.TestCase):
    def setUp(self):
        rng = np.random.default_rng(3)
        self.start = np.array([0, 60, 140])
        self.score = rng.normal(size=140)
        self.gain = np.where(rng.random(140) < 0.1, rng.random(140) + 0.1, 0.0)
        self.log_pi = np.zeros(140)

    def test_listnet_gradient_matches_a_finite_difference(self):
        target = self.gain / np.repeat(np.add.reduceat(self.gain, self.start[:-1]), np.diff(self.start))
        g, h = np.empty(140), np.empty(140)
        tr.listnet(self.score, target, self.log_pi, self.start, g, h)
        for i in (0, 17, 99):
            up_, down = self.score.copy(), self.score.copy()
            up_[i] += 1e-5
            down[i] -= 1e-5
            spare = np.empty(140), np.empty(140)
            slope = (tr.listnet(up_, target, self.log_pi, self.start, *spare)
                     - tr.listnet(down, target, self.log_pi, self.start, *spare)) / 2e-5
            self.assertAlmostEqual(slope * 2, g[i], places=5)

    def test_stepping_along_the_head_loss_raises_ndcg(self):
        g, h = np.empty(140), np.empty(140)
        before = tr.lambdarank(self.score, self.gain, self.log_pi, self.start, 10, 60, g, h)
        after = tr.lambdarank(self.score - 5 * g, self.gain, self.log_pi, self.start, 10, 60, np.empty(140), np.empty(140))
        self.assertGreater(after, before)


class ModelFile(unittest.TestCase):
    def test_a_fitted_model_reads_back_with_the_same_scores(self):
        rng = np.random.default_rng(5)
        x = rng.random((4000, tr.BASE_INPUTS)).astype(np.float32)
        start = np.arange(0, 4001, 200)
        gain = (rng.random(4000) < 0.02 + 0.2 * (x[:, 3] > 0.7) * (x[:, 6] > 0.5)).astype(float)
        gain[start[:-1]] = 1
        target = gain / np.repeat(np.add.reduceat(gain, start[:-1]), 200)
        log_pi = np.zeros(4000)
        w, b = tr.fit_linear(x, np.zeros(4000), target, log_pi, start, 1e-3)
        fit = lambda s, g, h: tr.listnet(s, target, log_pi, start, g, h)
        seen = []
        trees = tr.fit_trees(x, x.astype(float) @ w + b, fit, 12, 3, on_tree=lambda n, s: seen.append(s.copy()))
        model = tr.Model(np.concatenate([w, np.zeros(len(tr.FEATURES) - tr.BASE_INPUTS)]), b, trees, 0.42, 1.5)
        full = np.column_stack([x, np.zeros((4000, len(tr.FEATURES) - tr.BASE_INPUTS), np.float32)])
        np.testing.assert_allclose(model.raw(full), seen[-1], atol=1e-5)
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "m.db"
            cohort = Path(folder) / "cohort.json"
            cohort.write_text(json.dumps({"readers": [{"user_id": u} for u in DEV]}), encoding="utf-8")
            write = lambda users, files: tr.write_model(path, model, "1,2,3", "test", users, files)  # noqa: E731
            for users, files in (({"dated": DEV}, []), ({"dated": CONFIRM[:1]}, [cohort]), ({"holdout": GRADED[:1]}, [])):
                with self.assertRaises(tr.TrainingReaderError):
                    write(users, files)
            write({"dated": DEV, "holdout": HOLDOUT}, [cohort])
            with contextlib.closing(sqlite3.connect(path)) as con:
                meta = dict(con.execute("SELECT key, value FROM meta"))
            self.assertEqual(meta["trainingCohorts"], hashlib.sha256(cohort.read_bytes()).hexdigest())
            self.assertEqual(json.loads(meta["trainingReaders"]), {"dated": len(DEV), "holdout": len(HOLDOUT)})
            np.testing.assert_allclose(tr.read_model(path).predict(full), model.predict(full), atol=1e-5)

    def test_interactions_follow_the_schema(self):
        col = {c: i for i, c in enumerate(COLUMNS)}
        raw = np.zeros((1, len(COLUMNS)), np.float32)
        for name, v in {"semantic": 0.5, "taste": 0.4, "ease": -0.2, "tag": 0.3, "has_taste": 0, "has_ease": 1, "type_id": 1, "year": 2030}.items():
            raw[0, col[name]] = v
        context = dict(shelf_size="20", seed_taste_cov="0.9", seed_ease_cov="0.8", seed_manga_share="0.7",
                       seed_manhwa_share="0.3", seed_manhua_share="0", seed_median_year="2010")
        got = dict(zip(tr.FEATURES, tr.features(raw, col, context, {"manga": 1, "manhwa": 0})[0]))
        self.assertAlmostEqual(got["log_shelf"], math.log(21) / math.log(301), places=5)
        for name, want in {"ease_pos": 0, "ease_neg": -0.2, "same_type_share": 0.7, "year_abs_diff": 1.0, "sem_x_notaste": 0.5,
                           "sem_x_noease": 0, "tag_x_notaste": 0.3, "sem_x_noseedease": 0.1, "taste_x_seedtaste": 0.36}.items():
            self.assertAlmostEqual(got[name], want, places=5, msg=name)


if __name__ == "__main__":
    unittest.main()

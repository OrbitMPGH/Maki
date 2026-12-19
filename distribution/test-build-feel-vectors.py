"""Regression checks for distribution/build-feel-vectors.py (Arctic-only, multimodal, packing, validation)."""

import json
import math
import os
import shutil
import sqlite3
import subprocess
import sys
import tempfile
from contextlib import closing
from pathlib import Path

import numpy as np

from dist_common import connect_ro, read_meta

REPO = Path(__file__).resolve().parent.parent
BUILDER = REPO / "distribution" / "build-feel-vectors.py"
PACKER = REPO / "distribution" / "graph-artifact.cs"


def _write_db(path: Path, ddl: str, insert_sql: str, rows: list[tuple], extra_sql: tuple[str, list[tuple]] | None = None):
    with closing(sqlite3.connect(path)) as con:
        con.executescript(ddl)
        con.executemany(insert_sql, rows)
        if extra_sql:
            con.executemany(*extra_sql)
        con.commit()


def write_synthetic_fixtures(root: Path, n_series: int = 220, training_fold: str = "all") -> dict[str, Path]:
    root.mkdir(parents=True, exist_ok=True)
    rng = np.random.default_rng(20261207)
    ids = np.arange(1001, 1001 + n_series, dtype=np.int64)

    raw = rng.standard_normal((n_series, 256)).astype(np.float32)
    raw /= np.linalg.norm(raw, axis=1, keepdims=True)
    emb_rows = [
        (int(sid), sc := float(np.max(np.abs(raw[i]))) / 127.0, np.clip(np.round(raw[i] / sc), -127, 127).astype(np.int8).tobytes())
        for i, sid in enumerate(ids)
    ]
    emb_path = root / "embeddings.db"
    _write_db(emb_path, "CREATE TABLE series_vectors (id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL)",
              "INSERT INTO series_vectors VALUES (?, ?, ?)", emb_rows)

    genres = ["Action", "Comedy", "Drama", "Fantasy", "Romance", "Sci-Fi", "Slice of Life"]
    tags = ["Magic", "School", "Time Travel", "Mecha", "Cooking", "Mystery", "Sports"]
    pubs = ["Kodansha", "Shueisha", "Shogakukan", "Kadokawa"]
    srows = [
        (int(sid), "active", "manga" if i % 3 else "manhwa", 2005 + (i % 20),
         json.dumps([genres[i % len(genres)], genres[(i + 2) % len(genres)]]),
         json.dumps([
             {"name": tags[i % len(tags)], "weight": "core", "is_spoiler": False},
             {"name": tags[(i + 1) % len(tags)], "weight": "defining", "is_spoiler": False},
             {"name": "HiddenTwist", "weight": "core", "is_spoiler": True},
         ]),
         json.dumps([{"name": pubs[i % len(pubs)]}]))
        for i, sid in enumerate(ids)
    ]
    dump_path = root / "mangabaka.db"
    _write_db(dump_path,
              "CREATE TABLE series (id INTEGER PRIMARY KEY, state TEXT, type TEXT, year INTEGER, genres TEXT, tags_v2 TEXT, publishers TEXT)",
              "INSERT INTO series VALUES (?, ?, ?, ?, ?, ?, ?)", srows)

    co_path = root / "coread-edges.db"
    pairs = [(int(ids[i]), int(ids[(i + step) % n_series]), float(1.0 / step)) for i in range(n_series) for step in (1, 2, 3)]
    _write_db(co_path, "CREATE TABLE pair (a_id INTEGER, b_id INTEGER, strength REAL); CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);",
              "INSERT INTO pair VALUES (?, ?, ?)", pairs,
              ("INSERT INTO meta VALUES (?, ?)", [("trainingFold", training_fold), ("userCount", "1234")]))

    rc_path = root / "reco-edges.db"
    rrows = [(int(ids[i]), int(ids[(i + 4) % n_series]), 2, 1) for i in range(n_series // 2)]
    _write_db(rc_path, "CREATE TABLE pair (a_id INTEGER, b_id INTEGER, anilist_votes INTEGER, mal_votes INTEGER)",
              "INSERT INTO pair VALUES (?, ?, ?, ?)", rrows)

    def write_npz(name: str, sub_ids: np.ndarray, dim: int, zero_tail: int = 0) -> Path:
        p = root / name
        mat = rng.standard_normal((len(sub_ids), dim)).astype(np.float32)
        mat /= np.linalg.norm(mat, axis=1, keepdims=True)
        scales = np.max(np.abs(mat), axis=1) / 127.0
        q = np.clip(np.round(mat / scales[:, None]), -127, 127).astype(np.int8)
        if zero_tail > 0:
            q[-zero_tail:], scales[-zero_tail:] = 0, 0.0
        np.savez(p, ids=sub_ids, q=q, scales=scales.astype(np.float32))
        return p

    return {
        "dump": dump_path, "embeddings": emb_path, "coread": co_path, "reco": rc_path,
        "qwen_text": write_npz("qwen_text.npz", ids, 256),
        "cover_siglip": write_npz("cover_siglip.npz", ids[:int(n_series * 0.90)], 192, zero_tail=5),
        "cover_vl": write_npz("cover_vl.npz", ids, 128),
        "profiles_emb": write_npz("profiles_emb.npz", rng.permutation(ids[:int(n_series * 0.60)]), 128),
    }


def read_feel_db(path: Path) -> tuple[set[str], dict[str, str], np.ndarray, np.ndarray]:
    with closing(connect_ro(path)) as con:
        tables = {r[0] for r in con.execute("SELECT name FROM sqlite_master WHERE type = 'table'")}
        meta = read_meta(con)
        ids, vecs = [], []
        for sid, scale, blob in con.execute("SELECT id, scale, vec FROM item_vectors ORDER BY id"):
            assert scale is not None and scale > 0 and math.isfinite(scale), f"bad scale for {sid}: {scale}"
            assert len(blob) == 256, f"bad blob width for {sid}: {len(blob)}"
            ids.append(sid)
            vecs.append(np.frombuffer(blob, dtype=np.int8).astype(np.float32) * float(scale))
        return tables, meta, np.asarray(ids, dtype=np.int64), np.vstack(vecs)


def run_builder(fx: dict[str, Path], out: Path, extra: list[str]) -> subprocess.CompletedProcess:
    args = ["--dump", str(fx["dump"]), "--embeddings", str(fx["embeddings"]),
            "--coread", str(fx["coread"]), "--reco", str(fx["reco"]), "--out", str(out), *extra]
    env = dict(os.environ, CUDA_VISIBLE_DEVICES="", PYTHONDONTWRITEBYTECODE="1")
    return subprocess.run([sys.executable, str(BUILDER), *args], capture_output=True, text=True, cwd=REPO, env=env)


def main() -> int:
    failures: list[str] = []
    scratch = Path(tempfile.mkdtemp(prefix="build-feel-test-"))

    def run_ok(label: str, fx: dict[str, Path], out: Path, extra: list[str], cone: float | None = None, check_tables: bool = False):
        res = run_builder(fx, out, extra)
        if res.returncode != 0:
            failures.append(f"{label}: exit {res.returncode}\n{res.stderr}\n{res.stdout}")
            return None
        tables, meta, ids, vecs = read_feel_db(out)
        if check_tables and tables != {"item_vectors", "meta"}:
            failures.append(f"{label}: unexpected tables {sorted(tables)}")
        norms = np.linalg.norm(vecs, axis=1)
        if len(ids) != 220 or not np.all(np.isfinite(vecs)) or np.max(np.abs(norms - 1.0)) > 0.06:
            failures.append(f"{label}: bad vector norms min={norms.min():.3f} max={norms.max():.3f}")
        if cone is not None and np.max(np.abs(vecs[:, -1] - cone)) > 0.02:
            c = vecs[:, -1]
            failures.append(f"{label}: cone-shift coord drifted min={c.min():.4f} max={c.max():.4f}")
        return meta

    def expect_fail(label: str, fx: dict[str, Path], out: Path, extra: list[str], expected_err: str):
        res = run_builder(fx, out, extra)
        if res.returncode == 0 or expected_err not in res.stderr:
            failures.append(f"{label}: expected {expected_err!r}, got rc={res.returncode} stderr={res.stderr!r}")

    try:
        fx = write_synthetic_fixtures(scratch / "fx-all", n_series=220, training_fold="all")
        train_args = ["--epochs", "2", "--batch-size", "32", "--seed", "42"]

        # 1. arctic-default
        if (meta := run_ok("arctic-default", fx, scratch / "feel-arctic.db", train_args, check_tables=True)) is not None:
            if meta.get("format") != "feel-vectors-v1" or meta.get("trainingFold") != "all" or meta.get("trainedReaders") != "1234":
                failures.append(f"arctic-default: unexpected meta {meta}")

        # 2. multimodal-full + 3. pack-clean
        out_mm = scratch / "feel-mm.db"
        if (meta := run_ok("multimodal-full", fx, out_mm, [
            "--qwen-text", str(fx["qwen_text"]), "--cover-siglip", str(fx["cover_siglip"]),
            "--cover-vl", str(fx["cover_vl"]), "--profiles-emb", str(fx["profiles_emb"]), *train_args,
        ], cone=0.5, check_tables=True)) is not None:
            if (meta.get("format") != "feel-vectors-v2-mm" or meta.get("trainingFold") != "all"
                    or meta.get("contentWeight") != "0.3" or meta.get("coneShift") != "0.25"
                    or meta.get("modalities") != "qwen_text,cover_siglip,cover_vl,profiles_emb"
                    or len(meta.get("inputs", "").split(",")) != 4):
                failures.append(f"multimodal-full: unexpected meta {meta}")
            pack_out = scratch / "pack-out"
            pack_res = subprocess.run(["dotnet", "run", str(PACKER), "--", "feel", str(out_mm), str(pack_out), "50"],
                                      capture_output=True, text=True, cwd=REPO)
            if pack_res.returncode != 0 or not list(pack_out.glob("feel-vectors-*.db.zst")):
                failures.append(f"pack-clean: exit {pack_res.returncode}\n{pack_res.stdout}\n{pack_res.stderr}")

        # 4. partial-no-qwen (Arctic residual fallback + uncovered/zero-padded tail rows)
        if (meta := run_ok("partial-no-qwen", fx, scratch / "feel-partial.db", [
            "--cover-siglip", str(fx["cover_siglip"]), "--profiles-emb", str(fx["profiles_emb"]), *train_args,
        ], cone=0.5)) is not None:
            if meta.get("modalities") != "cover_siglip,profiles_emb":
                failures.append(f"partial-no-qwen: unexpected modalities {meta.get('modalities')!r}")

        # 5. content-only (100% coverage passes, omits distiller meta; incomplete coverage fails cleanly)
        if (meta := run_ok("content-only", fx, scratch / "feel-content-only.db", [
            "--qwen-text", str(fx["qwen_text"]), "--qwen-text-content-dim", "256",
            "--cover-vl", str(fx["cover_vl"]), "--content-weight", "1.0", "--cone-shift", "0.25",
        ], cone=0.5)) is not None:
            if meta.get("mode") != "content-only" or "epochs" in meta or "pairs" in meta:
                failures.append(f"content-only: unexpected meta {meta}")

        expect_fail("content-only-incomplete", fx, scratch / "feel-co-incomplete.db", [
            "--cover-siglip", str(fx["cover_siglip"]), "--cover-siglip-dim", "192",
            "--profiles-emb", str(fx["profiles_emb"]), "--content-weight", "1.0", "--cone-shift", "0.25",
        ], "requires 100% modality coverage")

        # 6. fold-inheritance
        fx_fold = write_synthetic_fixtures(scratch / "fx-fold", n_series=220, training_fold="1,2,3")
        if (meta := run_ok("fold-inheritance", fx_fold, scratch / "feel-fold.db", [
            "--qwen-text", str(fx_fold["qwen_text"]), "--content-weight", "0.0", "--cone-shift", "0.15",
            "--epochs", "1", "--batch-size", "32", "--seed", "42",
        ])) is not None and meta.get("trainingFold") != "1,2,3":
            failures.append(f"fold-inheritance: expected trainingFold='1,2,3', got {meta.get('trainingFold')!r}")

        # 7. validation errors
        bad_npz, float_ids_npz = scratch / "bad.npz", scratch / "float_ids.npz"
        np.savez(bad_npz, ids=np.array([1, 2]), q=np.zeros((2, 16), dtype=np.int8))
        np.savez(float_ids_npz, ids=np.array([1001.5, 1002.0], dtype=np.float64),
                 q=np.ones((2, 256), dtype=np.int8), scales=np.array([0.01, 0.01], dtype=np.float32))
        for name, extra, expected_err in (
            ("bad-cone", ["--cone-shift", "1.0", "--qwen-text", str(fx["qwen_text"])], "--cone-shift must be finite in [0, 1)"),
            ("bad-cw", ["--content-weight", "1.5", "--qwen-text", str(fx["qwen_text"])], "--content-weight must be finite in [0, 1]"),
            ("cw-no-mm", ["--content-weight", "0.3"], "--content-weight > 0 requires at least one multimodal cache"),
            ("inf-wt", ["--qwen-text", str(fx["qwen_text"]), "--qwen-text-weight", "inf"], "--qwen-text-weight must be finite"),
            ("zero-dim", ["--qwen-text", str(fx["qwen_text"]), "--qwen-text-content-dim", "0"], "--qwen-text-content-dim must be positive"),
            ("neg-dim", ["--qwen-text", str(fx["qwen_text"]), "--qwen-text-content-dim", "-1"], "--qwen-text-content-dim must be positive"),
            ("narrow-co", ["--cover-siglip", str(fx["cover_siglip"]), "--content-weight", "1.0"], "Active multimodal content width (128) is smaller than required"),
            ("bad-npz", ["--qwen-text", str(bad_npz)], "missing required npz keys"),
            ("float-ids", ["--qwen-text", str(float_ids_npz)], "must have integer dtype"),
        ):
            expect_fail(f"validation ({name})", fx, scratch / f"{name}.db", extra, expected_err)
    finally:
        shutil.rmtree(scratch, ignore_errors=True)

    for failure in failures:
        print(f"FAIL {failure}")
    if not failures:
        print("ok: arctic-default, multimodal-full, partial-no-qwen, content-only, fold-inheritance, pack-clean, validation")
    return 1 if failures else 0


if __name__ == "__main__":
    os.environ.setdefault("PYTHONDONTWRITEBYTECODE", "1")
    sys.exit(main())

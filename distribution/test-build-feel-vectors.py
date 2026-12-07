"""Regression checks for distribution/build-feel-vectors.py (Arctic-only and multimodal modes).

    python distribution/test-build-feel-vectors.py

Builds small synthetic SQLite fixtures and multimodal .npz caches in a temporary folder, runs
build-feel-vectors.py end-to-end, and verifies:

  arctic-default   legacy CLI (no multimodal flags) writes valid 256d int8 feel-vectors-v1.
  multimodal-full  quad-modal build with partial-coverage profiles_emb (adult rows missing)
                   renormalizes cleanly, preserves unit norm, sets cone-shift coordinate, and
                   records multimodal metadata.
  fold-inheritance inherits non-'all' trainingFold from coread-edges.db.
  pack-clean       graph-artifact.cs feel accepts the multimodal output and packs only
                   item_vectors and meta.
  validation       rejects out-of-range --cone-shift, --content-weight, and malformed .npz.

Uses no real data and sends nothing anywhere. Exit code 0 means every check passed.
"""
import json
import math
import os
import shutil
import sqlite3
import subprocess
import sys
import tempfile
from pathlib import Path

import numpy as np

REPO = Path(__file__).resolve().parent.parent
BUILDER = REPO / "distribution" / "build-feel-vectors.py"
PACKER = REPO / "distribution" / "graph-artifact.cs"


def write_synthetic_fixtures(root: Path, n_series: int = 220, training_fold: str = "all") -> dict[str, Path]:
    root.mkdir(parents=True, exist_ok=True)
    rng = np.random.default_rng(20261207)
    ids = np.arange(1001, 1001 + n_series, dtype=np.int64)

    emb_path = root / "embeddings.db"
    con = sqlite3.connect(emb_path)
    con.execute("CREATE TABLE series_vectors (id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL)")
    raw = rng.standard_normal((n_series, 256)).astype(np.float32)
    raw /= np.linalg.norm(raw, axis=1, keepdims=True)
    rows = []
    for i, sid in enumerate(ids):
        m = float(np.max(np.abs(raw[i])))
        sc = m / 127.0
        q = np.clip(np.round(raw[i] / sc), -127, 127).astype(np.int8).tobytes()
        rows.append((int(sid), sc, q))
    con.executemany("INSERT INTO series_vectors VALUES (?, ?, ?)", rows)
    con.commit()
    con.close()

    dump_path = root / "mangabaka.db"
    con = sqlite3.connect(dump_path)
    con.execute(
        """
        CREATE TABLE series (
            id INTEGER PRIMARY KEY,
            state TEXT,
            type TEXT,
            year INTEGER,
            genres TEXT,
            tags_v2 TEXT,
            publishers TEXT
        )
        """
    )
    genres_pool = ["Action", "Comedy", "Drama", "Fantasy", "Romance", "Sci-Fi", "Slice of Life"]
    tags_pool = ["Magic", "School", "Time Travel", "Mecha", "Cooking", "Mystery", "Sports"]
    pubs_pool = ["Kodansha", "Shueisha", "Shogakukan", "Kadokawa"]
    srows = []
    for i, sid in enumerate(ids):
        gs = [genres_pool[i % len(genres_pool)], genres_pool[(i + 2) % len(genres_pool)]]
        tags = [
            {"name": tags_pool[i % len(tags_pool)], "weight": "core", "is_spoiler": False},
            {"name": tags_pool[(i + 1) % len(tags_pool)], "weight": "defining", "is_spoiler": False},
            {"name": "HiddenTwist", "weight": "core", "is_spoiler": True},
        ]
        pubs = [{"name": pubs_pool[i % len(pubs_pool)]}]
        srows.append((int(sid), "active", "manga" if i % 3 else "manhwa", 2005 + (i % 20),
                      json.dumps(gs), json.dumps(tags), json.dumps(pubs)))
    con.executemany("INSERT INTO series VALUES (?, ?, ?, ?, ?, ?, ?)", srows)
    con.commit()
    con.close()

    co_path = root / "coread-edges.db"
    con = sqlite3.connect(co_path)
    con.execute("CREATE TABLE pair (a_id INTEGER, b_id INTEGER, strength REAL)")
    con.execute("CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)")
    pairs = []
    for i in range(n_series):
        for step in (1, 2, 3):
            j = (i + step) % n_series
            pairs.append((int(ids[i]), int(ids[j]), float(1.0 / step)))
    con.executemany("INSERT INTO pair VALUES (?, ?, ?)", pairs)
    con.executemany("INSERT INTO meta VALUES (?, ?)", [
        ("trainingFold", training_fold),
        ("userCount", "1234"),
    ])
    con.commit()
    con.close()

    rc_path = root / "reco-edges.db"
    con = sqlite3.connect(rc_path)
    con.execute("CREATE TABLE pair (a_id INTEGER, b_id INTEGER, anilist_votes INTEGER, mal_votes INTEGER)")
    rrows = [(int(ids[i]), int(ids[(i + 4) % n_series]), 2, 1) for i in range(n_series // 2)]
    con.executemany("INSERT INTO pair VALUES (?, ?, ?, ?)", rrows)
    con.commit()
    con.close()

    def write_npz(name: str, sub_ids: np.ndarray, dim: int) -> Path:
        p = root / name
        mat = rng.standard_normal((len(sub_ids), dim)).astype(np.float32)
        mat /= np.linalg.norm(mat, axis=1, keepdims=True)
        scales = np.max(np.abs(mat), axis=1) / 127.0
        q = np.clip(np.round(mat / scales[:, None]), -127, 127).astype(np.int8)
        np.savez(p, ids=sub_ids, q=q, scales=scales.astype(np.float32))
        return p

    # qwen_text: 100% coverage, 256d
    qwen_p = write_npz("qwen_text.npz", ids, 256)
    # cover_siglip: 95% coverage, 192d raw -> exercises PCA reduction to 128d + missing-cover zeroing
    siglip_p = write_npz("cover_siglip.npz", ids[:int(n_series * 0.95)], 192)
    # cover_vl: 95% coverage, 128d
    vl_p = write_npz("cover_vl.npz", ids[:int(n_series * 0.95)], 128)
    # profiles_emb: 60% coverage (simulating safe+suggestive subset), 128d, shuffled order
    prof_ids = rng.permutation(ids[:int(n_series * 0.60)])
    prof_p = write_npz("profiles_emb.npz", prof_ids, 128)

    return {
        "dump": dump_path,
        "embeddings": emb_path,
        "coread": co_path,
        "reco": rc_path,
        "qwen_text": qwen_p,
        "cover_siglip": siglip_p,
        "cover_vl": vl_p,
        "profiles_emb": prof_p,
    }


def read_feel_db(path: Path) -> tuple[set[str], dict[str, str], np.ndarray, np.ndarray]:
    con = sqlite3.connect(f"file:{path}?mode=ro", uri=True)
    try:
        tables = {r[0] for r in con.execute("SELECT name FROM sqlite_master WHERE type = 'table'")}
        meta = dict(con.execute("SELECT key, value FROM meta"))
        ids, vecs = [], []
        for sid, scale, blob in con.execute("SELECT id, scale, vec FROM item_vectors ORDER BY id"):
            assert scale is not None and scale > 0 and math.isfinite(scale), f"bad scale for {sid}: {scale}"
            assert len(blob) == 256, f"bad blob width for {sid}: {len(blob)}"
            ids.append(sid)
            vecs.append(np.frombuffer(blob, dtype=np.int8).astype(np.float32) * float(scale))
        return tables, meta, np.asarray(ids, dtype=np.int64), np.vstack(vecs)
    finally:
        con.close()


def run_builder(args: list[str]) -> subprocess.CompletedProcess:
    env = dict(os.environ, CUDA_VISIBLE_DEVICES="", PYTHONDONTWRITEBYTECODE="1")
    return subprocess.run(
        [sys.executable, str(BUILDER), *args],
        capture_output=True, text=True, cwd=REPO, env=env,
    )


def main() -> int:
    failures = []
    scratch = Path(tempfile.mkdtemp(prefix="build-feel-test-"))
    try:
        fx = write_synthetic_fixtures(scratch / "fx-all", n_series=220, training_fold="all")

        # 1. arctic-default
        out_arctic = scratch / "feel-arctic.db"
        res = run_builder([
            "--dump", str(fx["dump"]),
            "--embeddings", str(fx["embeddings"]),
            "--coread", str(fx["coread"]),
            "--reco", str(fx["reco"]),
            "--epochs", "2", "--batch-size", "32", "--seed", "42",
            "--out", str(out_arctic),
        ])
        if res.returncode != 0:
            failures.append(f"arctic-default: exit {res.returncode}\n{res.stderr}\n{res.stdout}")
        else:
            tables, meta, ids, vecs = read_feel_db(out_arctic)
            norms = np.linalg.norm(vecs, axis=1)
            if tables != {"item_vectors", "meta"}:
                failures.append(f"arctic-default: unexpected tables {sorted(tables)}")
            if meta.get("format") != "feel-vectors-v1" or meta.get("trainingFold") != "all" or meta.get("trainedReaders") != "1234":
                failures.append(f"arctic-default: unexpected meta {meta}")
            if len(ids) != 220 or not np.all(np.isfinite(vecs)) or np.max(np.abs(norms - 1.0)) > 0.06:
                failures.append(f"arctic-default: bad vector norms min={norms.min():.3f} max={norms.max():.3f}")

        # 2. multimodal-full
        out_mm = scratch / "feel-mm.db"
        res = run_builder([
            "--dump", str(fx["dump"]),
            "--embeddings", str(fx["embeddings"]),
            "--coread", str(fx["coread"]),
            "--reco", str(fx["reco"]),
            "--qwen-text", str(fx["qwen_text"]),
            "--cover-siglip", str(fx["cover_siglip"]),
            "--cover-vl", str(fx["cover_vl"]),
            "--profiles-emb", str(fx["profiles_emb"]),
            "--epochs", "2", "--batch-size", "32", "--seed", "42",
            "--out", str(out_mm),
        ])
        if res.returncode != 0:
            failures.append(f"multimodal-full: exit {res.returncode}\n{res.stderr}\n{res.stdout}")
        else:
            tables, meta, ids, vecs = read_feel_db(out_mm)
            norms = np.linalg.norm(vecs, axis=1)
            cone_col = vecs[:, -1]
            if tables != {"item_vectors", "meta"}:
                failures.append(f"multimodal-full: unexpected tables {sorted(tables)}")
            if (
                meta.get("format") != "feel-vectors-v2-mm"
                or meta.get("trainingFold") != "all"
                or meta.get("contentWeight") != "0.3"
                or meta.get("coneShift") != "0.25"
                or meta.get("modalities") != "qwen_text,cover_siglip,cover_vl,profiles_emb"
            ):
                failures.append(f"multimodal-full: unexpected meta {meta}")
            if len(ids) != 220 or not np.all(np.isfinite(vecs)) or np.max(np.abs(norms - 1.0)) > 0.06:
                failures.append(f"multimodal-full: bad vector norms min={norms.min():.3f} max={norms.max():.3f}")
            # Final coordinate must equal sqrt(0.25) = 0.50 on both profile-covered and uncovered rows
            if np.max(np.abs(cone_col - 0.5)) > 0.02:
                failures.append(f"multimodal-full: cone-shift coord drifted min={cone_col.min():.4f} max={cone_col.max():.4f}")

            # 3. pack-clean via graph-artifact.cs feel
            pack_out = scratch / "pack-out"
            pack_res = subprocess.run(
                ["dotnet", "run", str(PACKER), "--", "feel", str(out_mm), str(pack_out), "50"],
                capture_output=True, text=True, cwd=REPO,
            )
            if pack_res.returncode != 0 or not list(pack_out.glob("feel-vectors-*.db.zst")):
                failures.append(f"pack-clean: exit {pack_res.returncode}\n{pack_res.stdout}\n{pack_res.stderr}")

        # 4. fold-inheritance
        fx_fold = write_synthetic_fixtures(scratch / "fx-fold", n_series=220, training_fold="1,2,3")
        out_fold = scratch / "feel-fold.db"
        res = run_builder([
            "--dump", str(fx_fold["dump"]),
            "--embeddings", str(fx_fold["embeddings"]),
            "--coread", str(fx_fold["coread"]),
            "--reco", str(fx_fold["reco"]),
            "--qwen-text", str(fx_fold["qwen_text"]),
            "--content-weight", "0.0", "--cone-shift", "0.15",
            "--epochs", "1", "--batch-size", "32", "--seed", "42",
            "--out", str(out_fold),
        ])
        if res.returncode != 0:
            failures.append(f"fold-inheritance: exit {res.returncode}\n{res.stderr}")
        else:
            _, meta, _, _ = read_feel_db(out_fold)
            if meta.get("trainingFold") != "1,2,3":
                failures.append(f"fold-inheritance: expected trainingFold='1,2,3', got {meta.get('trainingFold')!r}")

        # 5. validation errors
        bad_cases = [
            ("bad-cone", ["--cone-shift", "1.0", "--qwen-text", str(fx["qwen_text"])]),
            ("bad-cw", ["--content-weight", "1.5", "--qwen-text", str(fx["qwen_text"])]),
            ("cw-no-mm", ["--content-weight", "0.3"]),
        ]
        for name, extra in bad_cases:
            res = run_builder([
                "--dump", str(fx["dump"]),
                "--embeddings", str(fx["embeddings"]),
                "--coread", str(fx["coread"]),
                "--reco", str(fx["reco"]),
                "--out", str(scratch / f"{name}.db"),
                *extra,
            ])
            if res.returncode == 0:
                failures.append(f"validation ({name}): expected non-zero exit")

        bad_npz = scratch / "bad.npz"
        np.savez(bad_npz, ids=np.array([1, 2]), q=np.zeros((2, 16), dtype=np.int8))
        res = run_builder([
            "--dump", str(fx["dump"]),
            "--embeddings", str(fx["embeddings"]),
            "--coread", str(fx["coread"]),
            "--reco", str(fx["reco"]),
            "--qwen-text", str(bad_npz),
            "--out", str(scratch / "bad-npz.db"),
        ])
        if res.returncode == 0:
            failures.append("validation (bad-npz): expected non-zero exit for missing 'scales' key")
    finally:
        shutil.rmtree(scratch, ignore_errors=True)

    for failure in failures:
        print(f"FAIL {failure}")
    if not failures:
        print("ok: arctic-default, multimodal-full, fold-inheritance, pack-clean, validation")
    return 1 if failures else 0


if __name__ == "__main__":
    os.environ.setdefault("PYTHONDONTWRITEBYTECODE", "1")
    sys.exit(main())

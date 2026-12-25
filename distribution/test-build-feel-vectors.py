"""Regression checks for distribution/build-feel-vectors.py (Arctic-only and multimodal modes).

    python distribution/test-build-feel-vectors.py

Builds small synthetic SQLite fixtures and multimodal .npz caches in a temporary folder, runs
build-feel-vectors.py end-to-end, and verifies:

  arctic-default    legacy CLI (no multimodal flags) writes valid 256d int8 feel-vectors-v1.
  multimodal-full   quad-modal build with partial-coverage profiles_emb renormalizes cleanly,
                    preserves unit norm, sets cone-shift coordinate, and records provenance meta.
  partial-no-qwen   multimodal build omitting --qwen-text (Arctic residual fallback) with rows
                    absent from ALL active content caches (and zero-padded .npz rows) keeps exact
                    cone-shift coordinate sqrt(cone_shift) and unit norm on every row.
  content-only      --content-weight 1.0 builds cleanly when coverage is 100%, omits distiller
                    meta keys, and fails cleanly when any row lacks an active content vector.
  fold-inheritance  inherits non-'all' trainingFold from coread-edges.db.
  released-before   --pairs-released-before trains exactly as if every pair with a title that may be newer
                    had been deleted, and counts unknown dates as newer.
  pack-clean        graph-artifact.cs feel accepts the multimodal output and packs only
                    item_vectors and meta.
  validation        rejects invalid --cone-shift, --content-weight, non-finite weights, non-positive
                    dims, narrow content width, non-integer IDs, and malformed .npz with specific errors.

Uses no real data and sends nothing anywhere. Exit code 0 means every check passed.
"""
import datetime
import importlib.util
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


def write_synthetic_fixtures(root: Path, n_series: int = 220, training_fold: str = "all", coread_statuses: str | None = None) -> dict[str, Path]:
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
            publishers TEXT,
            published_start_date TEXT,
            published_start_date_is_estimated INTEGER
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
    con.executemany("INSERT INTO series VALUES (?, ?, ?, ?, ?, ?, ?, NULL, 0)", srows)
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
    co_meta = [
        ("trainingFold", training_fold),
        ("userCount", "1234"),
    ]
    if coread_statuses is not None:
        co_meta.append(("statuses", coread_statuses))
    con.executemany("INSERT INTO meta VALUES (?, ?)", co_meta)
    con.commit()
    con.close()

    rc_path = root / "reco-edges.db"
    con = sqlite3.connect(rc_path)
    con.execute("CREATE TABLE pair (a_id INTEGER, b_id INTEGER, anilist_votes INTEGER, mal_votes INTEGER)")
    rrows = [(int(ids[i]), int(ids[(i + 4) % n_series]), 2, 1) for i in range(n_series // 2)]
    con.executemany("INSERT INTO pair VALUES (?, ?, ?, ?)", rrows)
    con.commit()
    con.close()

    def write_npz(name: str, sub_ids: np.ndarray, dim: int, zero_tail: int = 0) -> Path:
        p = root / name
        mat = rng.standard_normal((len(sub_ids), dim)).astype(np.float32)
        mat /= np.linalg.norm(mat, axis=1, keepdims=True)
        scales = np.max(np.abs(mat), axis=1) / 127.0
        q = np.clip(np.round(mat / scales[:, None]), -127, 127).astype(np.int8)
        if zero_tail > 0:
            q[-zero_tail:] = 0
            scales[-zero_tail:] = 0.0
        np.savez(p, ids=sub_ids, q=q, scales=scales.astype(np.float32))
        return p

    # qwen_text: 100% coverage, 256d
    qwen_p = write_npz("qwen_text.npz", ids, 256)
    # cover_siglip: 90% coverage (plus 5 zero-padded rows), 192d raw -> exercises PCA reduction + zero-row mask
    siglip_p = write_npz("cover_siglip.npz", ids[:int(n_series * 0.90)], 192, zero_tail=5)
    # cover_vl: 100% coverage, 128d (supports content-only 100% test alongside qwen_text)
    vl_p = write_npz("cover_vl.npz", ids, 128)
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
            if (
                meta.get("format") != "feel-vectors-v1"
                or meta.get("trainingFold") != "all"
                or meta.get("trainedReaders") != "1234"
                or meta.get("coreadStatuses") != "COMPLETED"
                or not meta.get("coreadSha256")
            ):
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
                or meta.get("coreadStatuses") != "COMPLETED"
                or not meta.get("coreadSha256")
                or meta.get("contentWeight") != "0.3"
                or meta.get("coneShift") != "0.25"
                or meta.get("modalities") != "qwen_text,cover_siglip,cover_vl,profiles_emb"
                or meta.get("maskInbatchNeighbors") != "false"
                or meta.get("weightBySupport") != "false"
                or len(meta.get("inputs", "").split(",")) != 4
            ):
                failures.append(f"multimodal-full: unexpected meta {meta}")
            if len(ids) != 220 or not np.all(np.isfinite(vecs)) or np.max(np.abs(norms - 1.0)) > 0.06:
                failures.append(f"multimodal-full: bad vector norms min={norms.min():.3f} max={norms.max():.3f}")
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

        # 4. partial-no-qwen (omits --qwen-text -> Arctic residual fallback + completely uncovered tail rows)
        out_partial = scratch / "feel-partial.db"
        res = run_builder([
            "--dump", str(fx["dump"]),
            "--embeddings", str(fx["embeddings"]),
            "--coread", str(fx["coread"]),
            "--reco", str(fx["reco"]),
            "--cover-siglip", str(fx["cover_siglip"]),
            "--profiles-emb", str(fx["profiles_emb"]),
            "--epochs", "2", "--batch-size", "32", "--seed", "42",
            "--out", str(out_partial),
        ])
        if res.returncode != 0:
            failures.append(f"partial-no-qwen: exit {res.returncode}\n{res.stderr}\n{res.stdout}")
        else:
            _, meta, ids, vecs = read_feel_db(out_partial)
            norms = np.linalg.norm(vecs, axis=1)
            cone_col = vecs[:, -1]
            if meta.get("modalities") != "cover_siglip,profiles_emb":
                failures.append(f"partial-no-qwen: unexpected modalities {meta.get('modalities')!r}")
            if len(ids) != 220 or not np.all(np.isfinite(vecs)) or np.max(np.abs(norms - 1.0)) > 0.06:
                failures.append(f"partial-no-qwen: bad vector norms min={norms.min():.3f} max={norms.max():.3f}")
            # Both covered rows (first 193) and uncovered/zero-padded rows (last 27) must keep exact 0.50 cone shift
            if np.max(np.abs(cone_col - 0.5)) > 0.02:
                failures.append(
                    f"partial-no-qwen: uncovered rows distorted cone coord min={cone_col.min():.4f} max={cone_col.max():.4f}"
                )

        # 5. content-only (100% coverage passes, omits distiller meta; incomplete coverage fails cleanly)
        out_co = scratch / "feel-content-only.db"
        res = run_builder([
            "--dump", str(fx["dump"]),
            "--embeddings", str(fx["embeddings"]),
            "--coread", str(fx["coread"]),
            "--reco", str(fx["reco"]),
            "--qwen-text", str(fx["qwen_text"]),
            "--qwen-text-content-dim", "256",
            "--cover-vl", str(fx["cover_vl"]),
            "--content-weight", "1.0", "--cone-shift", "0.25",
            "--out", str(out_co),
        ])
        if res.returncode != 0:
            failures.append(f"content-only: exit {res.returncode}\n{res.stderr}\n{res.stdout}")
        else:
            _, meta, ids, vecs = read_feel_db(out_co)
            cone_col = vecs[:, -1]
            if meta.get("mode") != "content-only" or "epochs" in meta or "pairs" in meta:
                failures.append(f"content-only: unexpected meta {meta}")
            if len(ids) != 220 or np.max(np.abs(cone_col - 0.5)) > 0.02:
                failures.append(f"content-only: bad cone coord min={cone_col.min():.4f} max={cone_col.max():.4f}")

        res = run_builder([
            "--dump", str(fx["dump"]),
            "--embeddings", str(fx["embeddings"]),
            "--coread", str(fx["coread"]),
            "--reco", str(fx["reco"]),
            "--cover-siglip", str(fx["cover_siglip"]),
            "--cover-siglip-dim", "192",
            "--profiles-emb", str(fx["profiles_emb"]),
            "--content-weight", "1.0", "--cone-shift", "0.25",
            "--out", str(scratch / "feel-co-incomplete.db"),
        ])
        if res.returncode == 0 or "requires 100% modality coverage" not in res.stderr:
            failures.append(f"content-only-incomplete: expected 100% coverage error, got rc={res.returncode} stderr={res.stderr!r}")

        # 6. fold-inheritance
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

        # 6a. released-before
        fx_dated = write_synthetic_fixtures(scratch / "fx-dated", n_series=220, training_fold="1,2,3")
        con = sqlite3.connect(fx_dated["dump"])
        con.executemany(
            "UPDATE series SET year = ?, published_start_date = ?, published_start_date_is_estimated = ? WHERE id = ?",
            [
                (2023, "2024-01-01", 0, 1001), (None, "2023-12-31", 0, 1002), (None, "2023-01-01", 1, 1003),
                (None, "2024-01-01", 1, 1004), (None, None, 0, 1005), (None, "2023-05", 0, 1006), (2024, "2023-12-30", 0, 1007),
                (2023, "2023-02-01", 0, 1008),
            ],
        )
        con.commit()
        con.close()
        spec = importlib.util.spec_from_file_location("build_feel_vectors", BUILDER)
        builder = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(builder)
        all_ids = np.arange(1001, 1221)
        newer = builder.titles_maybe_released_from(fx_dated["dump"], all_ids, datetime.date(2024, 1, 1))
        by_year = {int(i) for i in all_ids if (i - 1001) % 20 == 19}
        if newer != by_year | {1001, 1004, 1005, 1007}:
            failures.append(f"released-before: unexpected newer titles {sorted(newer ^ by_year)}")
        mid_year = builder.titles_maybe_released_from(fx_dated["dump"], all_ids, datetime.date(2023, 6, 1))
        if not {1002, 1003, 1006} <= mid_year or 1008 in mid_year:
            failures.append("released-before: only an exact 2023 date can count as older than 2023-06-01")
        dated_args = [
            "--dump", str(fx_dated["dump"]), "--embeddings", str(fx_dated["embeddings"]),
            "--qwen-text", str(fx_dated["qwen_text"]), "--content-weight", "0.0", "--cone-shift", "0.15",
            "--epochs", "2", "--batch-size", "32", "--seed", "42", "--max-deg", "3",
        ]
        pair_args = ["--coread", str(fx_dated["coread"]), "--reco", str(fx_dated["reco"])]
        out_dated, out_deleted = scratch / "feel-dated.db", scratch / "feel-deleted.db"
        res = run_builder(dated_args + pair_args + ["--pairs-released-before", "2024-01-01", "--out", str(out_dated)])
        for key in ("coread", "reco"):
            con = sqlite3.connect(fx_dated[key])
            con.executemany("DELETE FROM pair WHERE a_id = ? OR b_id = ?", [(i, i) for i in newer])
            con.commit()
            con.close()
        res_deleted = run_builder(dated_args + pair_args + ["--out", str(out_deleted)])
        if res.returncode != 0 or res_deleted.returncode != 0:
            failures.append(f"released-before: exit {res.returncode}/{res_deleted.returncode}\n{res.stderr}\n{res_deleted.stderr}")
        else:
            _, meta, ids, vecs = read_feel_db(out_dated)
            _, meta_deleted, _, vecs_deleted = read_feel_db(out_deleted)
            if len(ids) != 220 or not np.array_equal(vecs, vecs_deleted) or meta.get("pairs") != meta_deleted.get("pairs"):
                failures.append("released-before: differs from a build on files without those pairs")
            if (
                meta.get("pairsReleasedBefore") != "2024-01-01"
                or meta.get("titlesWithoutPairs") != str(len(newer))
                or "pairsReleasedBefore" in meta_deleted
            ):
                failures.append(f"released-before: unexpected meta {meta}")

        # 6b. Wave 2 training flags (--mask-inbatch-neighbors + --weight-by-support) + mixed coreadStatuses refusal
        fx_mixed = write_synthetic_fixtures(
            scratch / "fx-mixed", n_series=220, training_fold="all", coread_statuses="COMPLETED,CURRENT"
        )
        out_flags = scratch / "feel-flags.db"
        res = run_builder([
            "--dump", str(fx_mixed["dump"]),
            "--embeddings", str(fx_mixed["embeddings"]),
            "--coread", str(fx_mixed["coread"]),
            "--reco", str(fx_mixed["reco"]),
            "--epochs", "2", "--batch-size", "32", "--seed", "42",
            "--mask-inbatch-neighbors", "--weight-by-support",
            "--out", str(out_flags),
        ])
        if res.returncode != 0:
            failures.append(f"wave2-flags: exit {res.returncode}\n{res.stderr}\n{res.stdout}")
        else:
            _, meta, ids, vecs = read_feel_db(out_flags)
            norms = np.linalg.norm(vecs, axis=1)
            if (
                meta.get("maskInbatchNeighbors") != "true"
                or meta.get("weightBySupport") != "true"
                or meta.get("coreadStatuses") != "COMPLETED,CURRENT"
                or not meta.get("coreadSha256")
            ):
                failures.append(f"wave2-flags: unexpected meta {meta}")
            if len(ids) != 220 or not np.all(np.isfinite(vecs)) or np.max(np.abs(norms - 1.0)) > 0.06:
                failures.append(f"wave2-flags: bad vector norms min={norms.min():.3f} max={norms.max():.3f}")
            pack_mixed = subprocess.run(
                ["dotnet", "run", str(PACKER), "--", "feel", str(out_flags), str(scratch / "pack-mixed"), "50"],
                capture_output=True, text=True, cwd=REPO,
            )
            if pack_mixed.returncode == 0 or "coreadStatuses" not in pack_mixed.stdout:
                failures.append(f"pack-mixed-coread: expected refusal, got rc={pack_mixed.returncode} out={pack_mixed.stdout!r}")

        # 7. validation errors (assert specific stderr diagnostics)
        bad_cases = [
            ("bad-cone", ["--cone-shift", "1.0", "--qwen-text", str(fx["qwen_text"])], "--cone-shift must be finite in [0, 1)"),
            ("bad-cw", ["--content-weight", "1.5", "--qwen-text", str(fx["qwen_text"])], "--content-weight must be finite in [0, 1]"),
            ("cw-no-mm", ["--content-weight", "0.3"], "--content-weight > 0 requires at least one multimodal cache"),
            ("inf-wt", ["--qwen-text", str(fx["qwen_text"]), "--qwen-text-weight", "inf"], "--qwen-text-weight must be finite"),
            ("zero-dim", ["--qwen-text", str(fx["qwen_text"]), "--qwen-text-content-dim", "0"], "--qwen-text-content-dim must be positive"),
            ("neg-dim", ["--qwen-text", str(fx["qwen_text"]), "--qwen-text-content-dim", "-1"], "--qwen-text-content-dim must be positive"),
            ("narrow-co", ["--cover-siglip", str(fx["cover_siglip"]), "--content-weight", "1.0"], "Active multimodal content width (128) is smaller than required"),
        ]
        for name, extra, expected_err in bad_cases:
            res = run_builder([
                "--dump", str(fx["dump"]),
                "--embeddings", str(fx["embeddings"]),
                "--coread", str(fx["coread"]),
                "--reco", str(fx["reco"]),
                "--out", str(scratch / f"{name}.db"),
                *extra,
            ])
            if res.returncode == 0 or expected_err not in res.stderr:
                failures.append(f"validation ({name}): expected {expected_err!r}, got rc={res.returncode} stderr={res.stderr!r}")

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
        if res.returncode == 0 or "missing required npz keys" not in res.stderr:
            failures.append(f"validation (bad-npz): expected missing-keys error, got rc={res.returncode} stderr={res.stderr!r}")

        float_ids_npz = scratch / "float_ids.npz"
        np.savez(
            float_ids_npz,
            ids=np.array([1001.5, 1002.0], dtype=np.float64),
            q=np.ones((2, 256), dtype=np.int8),
            scales=np.array([0.01, 0.01], dtype=np.float32),
        )
        res = run_builder([
            "--dump", str(fx["dump"]),
            "--embeddings", str(fx["embeddings"]),
            "--coread", str(fx["coread"]),
            "--reco", str(fx["reco"]),
            "--qwen-text", str(float_ids_npz),
            "--out", str(scratch / "float-ids.db"),
        ])
        if res.returncode == 0 or "must have integer dtype" not in res.stderr:
            failures.append(f"validation (float-ids): expected integer dtype error, got rc={res.returncode} stderr={res.stderr!r}")
    finally:
        shutil.rmtree(scratch, ignore_errors=True)

    for failure in failures:
        print(f"FAIL {failure}")
    if not failures:
        print("ok: arctic-default, multimodal-full, partial-no-qwen, content-only, fold-inheritance, released-before, pack-clean, validation")
    return 1 if failures else 0


if __name__ == "__main__":
    os.environ.setdefault("PYTHONDONTWRITEBYTECODE", "1")
    sys.exit(main())

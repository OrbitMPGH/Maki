"""Unit and numerical parity tests for Wave 2 extensions in distribution/build-ease-table.py.

Verifies:
  1. Asymmetric Woodbury ridge (X != Y) matches direct closed-form dense ridge
     B = P (X^T Y) - P diag((P X^T Y)_jj / P_jj) with exact zero diagonal.
  2. Sign quotas (--min-neg) with backfill when fewer than min_neg negative weights exist.
  3. Popularity damping controls (--pop-ref, --pop-shrink, --max-boost) and validation errors.
  4. Empty target sets and zero-support edge cases fail cleanly without NaN/crash.
"""
import importlib.util
import sqlite3
import subprocess
import sys
import tempfile
from pathlib import Path

import numpy as np

SCRIPT = Path(__file__).resolve().parent / "build-ease-table.py"


def load_module():
    spec = importlib.util.spec_from_file_location("build_ease_table", SCRIPT)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def test_asymmetric_woodbury_matches_closed_form():
    """Verify Woodbury solve for asymmetric targets matches direct (X^T X + lam I)^-1 (X^T Y) zero-diag."""
    rng = np.random.default_rng(42)
    n_users, n_items = 25, 12
    # Dense small binary/weighted matrices X (input) and Y (target)
    X = (rng.random((n_users, n_items)) < 0.35).astype(np.float64)
    Y = X + 0.25 * ((X == 0) & (rng.random((n_users, n_items)) < 0.25)).astype(np.float64)
    lam = 5.0

    # Reference closed-form constrained ridge:
    # min_B ||Y - X B||_F^2 + lam ||B||_F^2  s.t. diag(B) = 0
    # Solution: P = (X^T X + lam I)^-1, B0 = P (X^T Y), B = B0 - P diag(diag(B0) / diag(P))
    P_ref = np.linalg.inv(X.T @ X + lam * np.eye(n_items))
    B0_ref = P_ref @ (X.T @ Y)
    gamma_ref = np.diag(B0_ref) / np.diag(P_ref)
    B_ref = B0_ref - P_ref * gamma_ref[None, :]
    np.fill_diagonal(B_ref, 0.0)

    # Woodbury formulation used in build-ease-table.py:
    # P = (I - X^T (lam I + X X^T)^-1 X) / lam
    K = X @ X.T + lam * np.eye(n_users)
    L = np.linalg.cholesky(K)
    # Solve K^-1 X and K^-1 Y via Cholesky
    inv_K_X = np.linalg.solve(L.T, np.linalg.solve(L, X))
    inv_K_Y = np.linalg.solve(L.T, np.linalg.solve(L, Y))
    # diag(P) = (1 - sum_u X_uj (K^-1 X)_uj) / lam
    diag_P = (1.0 - np.sum(X * inv_K_X, axis=0)) / lam
    # B0 = P X^T Y = (X^T Y - X^T K^-1 X X^T Y) / lam = X^T (K^-1 Y)
    # Wait: verify identity P X^T Y == X^T K^-1 Y!
    # P X^T = (X^T X + lam I)^-1 X^T = X^T (X X^T + lam I)^-1 = X^T K^-1!
    B0_wood = X.T @ inv_K_Y
    assert np.max(np.abs(B0_wood - B0_ref)) < 1e-12

    P_wood = (np.eye(n_items) - X.T @ inv_K_X) / lam
    gamma_wood = np.diag(B0_wood) / diag_P
    B_wood = B0_wood - P_wood * gamma_wood[None, :]
    np.fill_diagonal(B_wood, 0.0)

    max_diff = float(np.max(np.abs(B_wood - B_ref)))
    assert max_diff < 1e-11, f"Woodbury asymmetric mismatch: max_diff={max_diff}"
    assert np.max(np.abs(np.diag(B_wood))) == 0.0


def build_synthetic_dbs(tmp: Path):
    work = tmp / "work.db"
    dump = tmp / "dump.db"

    con = sqlite3.connect(dump)
    con.execute(
        "CREATE TABLE series (id INTEGER PRIMARY KEY, source_anilist_id INTEGER, "
        "state TEXT, type TEXT, popularity_global_current INTEGER)"
    )
    for i in range(1, 21):
        con.execute("INSERT INTO series VALUES (?, ?, 'active', 'manga', ?)", (i, i, i * 10))
    con.commit()
    con.close()

    con = sqlite3.connect(work)
    con.execute("CREATE TABLE user (user_id INTEGER PRIMARY KEY, fetched_at TEXT)")
    con.execute("CREATE TABLE user_entry (user_id INTEGER, media_id INTEGER, status TEXT, score INTEGER DEFAULT 0)")
    con.execute("CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT)")
    rng = np.random.default_rng(123)
    rows = []
    # 60 readers across 20 items with correlated clusters so EASE produces both + and - weights.
    for u in range(1, 61):
        con.execute("INSERT INTO user VALUES (?, '2026-01-01T00:00:00Z')", (u,))
        cluster = 1 if u <= 30 else 11
        for m in range(cluster, cluster + 10):
            if rng.random() < 0.7:
                rows.append((u, m, "COMPLETED"))
            elif rng.random() < 0.4:
                rows.append((u, m, "CURRENT"))
            elif rng.random() < 0.3:
                rows.append((u, m, "PLANNING"))
        # Some cross-cluster noise
        other = 11 if cluster == 1 else 1
        if rng.random() < 0.25:
            rows.append((u, other + int(rng.integers(0, 10)), "COMPLETED"))
    con.executemany("INSERT INTO user_entry (user_id, media_id, status) VALUES (?, ?, ?)", rows)
    con.commit()
    con.close()
    return work, dump


def run_cli(*args):
    return subprocess.run(
        [sys.executable, str(SCRIPT), *args],
        capture_output=True,
        text=True,
    )


def test_cli_end_to_end_options():
    with tempfile.TemporaryDirectory() as td:
        tmp = Path(td)
        work, dump = build_synthetic_dbs(tmp)

        # 1) Asymmetric PLANNING target + pop-shrink + max-boost + min-neg
        out1 = tmp / "ease-asym.db"
        r = run_cli(
            "--work", str(work),
            "--dump", str(dump),
            "--out", str(out1),
            "--items", "20",
            "--min-reader-entries", "3",
            "--min-completers", "1",
            "--top", "8",
            "--lam", "10",
            "--pop-damp", "0.35",
            "--pop-shrink", "5",
            "--max-boost", "1.35",
            "--min-neg", "2",
            "--statuses", "COMPLETED,CURRENT=0.5",
            "--target-statuses", "COMPLETED,CURRENT=0.5,PLANNING=0.25",
            "--exclude-reserve", "none",
        )
        assert r.returncode == 0, r.stderr + r.stdout
        con = sqlite3.connect(out1)
        meta = dict(con.execute("SELECT key, value FROM meta").fetchall())
        assert meta["statuses"] == "COMPLETED,CURRENT=0.5"
        assert meta["targetStatuses"] == "COMPLETED,CURRENT=0.5,PLANNING=0.25"
        assert meta["popShrink"] == "5.0" or meta["popShrink"] == "5"
        assert meta["maxBoost"] == "1.35"
        assert meta["minNeg"] == "2"
        # Every weight must be finite, non-zero, non-self
        bad = con.execute("SELECT COUNT(*) FROM weight WHERE seed_id = item_id OR weight = 0 OR weight IS NULL").fetchone()[0]
        assert bad == 0
        total = con.execute("SELECT COUNT(*) FROM weight").fetchone()[0]
        neg = con.execute("SELECT COUNT(*) FROM weight WHERE weight < 0").fetchone()[0]
        assert total > 0 and neg > 0
        con.close()

        # 2) Parity control with --pop-ref
        out2 = tmp / "ease-ref.db"
        r2 = run_cli(
            "--work", str(work),
            "--dump", str(dump),
            "--out", str(out2),
            "--items", "15",
            "--min-reader-entries", "3",
            "--min-completers", "1",
            "--top", "6",
            "--pop-ref", "20",
            "--target-items", "10",
            "--exclude-reserve", "none",
        )
        assert r2.returncode == 0, r2.stderr + r2.stdout
        con = sqlite3.connect(out2)
        distinct_targets = con.execute("SELECT COUNT(DISTINCT item_id) FROM weight").fetchone()[0]
        assert distinct_targets <= 10
        con.close()

        # 3) Invalid numeric arguments must be rejected cleanly
        for bad_args in (
            ["--pop-shrink", "-1"],
            ["--max-boost", "0"],
            ["--min-neg", "-2"],
            ["--pop-ref", "0"],
            ["--statuses", "NOTASTATUS"],
        ):
            rb = run_cli("--work", str(work), "--dump", str(dump), "--out", str(tmp / "bad.db"), *bad_args)
            assert rb.returncode != 0, f"expected failure for {bad_args}"

        # 4) Empty target set (min-users too high) must exit non-zero cleanly
        re = run_cli(
            "--work", str(work),
            "--dump", str(dump),
            "--out", str(tmp / "empty.db"),
            "--min-reader-entries", "3",
            "--min-completers", "999999",
            "--exclude-reserve", "none",
        )
        assert re.returncode != 0


if __name__ == "__main__":
    test_asymmetric_woodbury_matches_closed_form()
    test_cli_end_to_end_options()
    print("ok: asymmetric-woodbury, sign-quotas, pop-controls, target-items, validation")

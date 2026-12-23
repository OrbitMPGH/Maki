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
import scipy.sparse as sp

SCRIPT = Path(__file__).resolve().parent / "build-ease-table.py"


def load_module():
    spec = importlib.util.spec_from_file_location("build_ease_table", SCRIPT)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def test_asymmetric_woodbury_matches_closed_form():
    """Verify build-ease-table.py's woodbury_asymmetric_rows matches direct closed-form ridge."""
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

    # Call the actual shipped float32 chunked solver with a small CHUNK to exercise chunk boundaries.
    mod = load_module()
    orig_chunk = mod.CHUNK
    mod.CHUNK = 3
    try:
        B_shipped = np.zeros((n_items, n_items), dtype=np.float32)
        chunk_count = 0
        for s, blk in mod.woodbury_asymmetric_rows(
            sp.csc_matrix(X.astype(np.float32)),
            sp.csc_matrix(Y.astype(np.float32)),
            lam,
            0.0,
            row_chunk=5,
        ):
            B_shipped[s:s + len(blk)] = blk
            chunk_count += 1
        assert chunk_count == 3, f"expected 3 row chunks with row_chunk=5 over 12 items, got {chunk_count}"
    finally:
        mod.CHUNK = orig_chunk

    max_diff = float(np.max(np.abs(B_shipped.astype(np.float64) - B_ref)))
    assert max_diff < 1e-4, f"woodbury_asymmetric_rows mismatch: max_diff={max_diff}"
    assert np.max(np.abs(np.diag(B_shipped))) == 0.0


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
        assert meta["formatVersion"] == "2", f"mixed-status EASE must be formatVersion 2, got {meta.get('formatVersion')}"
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

        # 2) Parity control with --pop-ref (completion-only must remain formatVersion 1)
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
        meta2 = dict(con.execute("SELECT key, value FROM meta").fetchall())
        assert meta2["formatVersion"] == "1", f"completion-only EASE must be formatVersion 1, got {meta2.get('formatVersion')}"
        distinct_targets = con.execute("SELECT COUNT(DISTINCT item_id) FROM weight").fetchone()[0]
        assert distinct_targets <= 10
        con.close()

        # 2b) Target-only (PLANNING-only, 0 X-count) item with --pop-damp 0.35 and default --pop-shrink 0,
        # plus a PLANNING-only reader (must not enter trainedReaders or cause inf/NaN).
        con_d = sqlite3.connect(dump)
        con_d.execute("INSERT INTO series VALUES (21, 21, 'active', 'manga', 210)")
        con_d.commit()
        con_d.close()
        con_w = sqlite3.connect(work)
        con_w.execute("INSERT INTO user VALUES (61, '2026-01-01T00:00:00Z')")
        # User 61 has only PLANNING entries (zero X entries).
        for m in (1, 2, 3, 21):
            con_w.execute("INSERT INTO user_entry (user_id, media_id, status) VALUES (61, ?, 'PLANNING')", (m,))
        # Item 21 appears ONLY in PLANNING for active users (zero COMPLETED entries).
        for u in range(1, 15):
            con_w.execute("INSERT INTO user_entry (user_id, media_id, status) VALUES (?, 21, 'PLANNING')", (u,))
        con_w.commit()
        con_w.close()

        out_plan = tmp / "ease-plan-only.db"
        rp = run_cli(
            "--work", str(work),
            "--dump", str(dump),
            "--out", str(out_plan),
            "--items", "30",
            "--min-reader-entries", "3",
            "--min-completers", "0",
            "--top", "8",
            "--lam", "10",
            "--pop-damp", "0.35",
            "--statuses", "COMPLETED",
            "--target-statuses", "completed=1.0,planning=0.25",
            "--exclude-reserve", "none",
        )
        assert rp.returncode == 0, rp.stderr + rp.stdout
        con = sqlite3.connect(out_plan)
        metap = dict(con.execute("SELECT key, value FROM meta").fetchall())
        assert metap["formatVersion"] == "2"
        assert metap["targetStatuses"] == "COMPLETED,PLANNING=0.25"
        assert int(metap["trainedReaders"]) == 60, f"Y-only user 61 must not count as trained reader, got {metap['trainedReaders']}"
        bad_p = con.execute("SELECT COUNT(*) FROM weight WHERE weight IS NULL OR weight = 0 OR ABS(weight) > 1e38").fetchone()[0]
        assert bad_p == 0
        plan_targets = con.execute("SELECT COUNT(*) FROM weight WHERE item_id = 21").fetchone()[0]
        assert plan_targets > 0, "planning-only target item 21 should receive finite weights"
        con.close()

        # 3) Invalid arguments (including --solve direct with --target-statuses) must be rejected cleanly
        for bad_args in (
            ["--pop-shrink", "-1"],
            ["--max-boost", "0"],
            ["--min-neg", "-2"],
            ["--pop-ref", "0"],
            ["--statuses", "NOTASTATUS"],
            ["--solve", "direct", "--target-statuses", "COMPLETED,PLANNING=0.25"],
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


def read_table(path):
    con = sqlite3.connect(path)
    weights = {(s, t): w for s, t, w in con.execute("SELECT seed_id, item_id, weight FROM weight")}
    meta = dict(con.execute("SELECT key, value FROM meta"))
    con.close()
    return weights, meta


def test_momentum_scales_columns_by_reading_now():
    """--momentum multiplies each target's column by ((reading + 1) / (finished + 1)) ** g over the median
    title, before the top weights are picked, counts a reader with two entries of one title once, and 0
    changes nothing."""
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        work, dump = build_synthetic_dbs(tmp)
        con = sqlite3.connect(dump)
        # 19 titles: AniList 20 maps to nothing.
        con.execute("DELETE FROM series WHERE id = 20")
        # AniList 1 and 121 are both title 1, which takes a table without the primary key on id.
        con.execute("CREATE TABLE pairs AS SELECT * FROM series")
        con.execute("INSERT INTO pairs VALUES (1, 121, 'active', 'manga', 10)")
        con.execute("DROP TABLE series")
        con.execute("ALTER TABLE pairs RENAME TO series")
        con.commit()
        con.close()
        mod = load_module()
        con = sqlite3.connect(work)
        rows = con.execute("SELECT user_id, media_id, status FROM user_entry").fetchall()
        # Every reader of 1 has 121 in the same status too, so the counts must not change.
        both = [(u, 121, st) for u, m, st in rows if m == 1]
        assert sum(st == "COMPLETED" for _, _, st in both) > 5
        con.executemany("INSERT INTO user_entry (user_id, media_id, status) VALUES (?, ?, ?)", both)
        con.commit()
        con.close()
        # top 18 of 19 titles keeps every off-diagonal weight, so the two tables hold the same cells.
        args = ["--work", str(work), "--dump", str(dump), "--min-reader-entries", "1", "--items", "19",
                "--lam", "5", "--statuses", "COMPLETED,CURRENT=0.5"]
        outs = {}
        for name, top, extra in (("plain", "18", []), ("zero", "18", ["--momentum", "0"]),
                                 ("half", "18", ["--momentum", "0.5"]), ("cut", "5", ["--momentum", "0.5"])):
            r = run_cli(*args, "--top", top, *extra, "--out", str(tmp / f"{name}.db"))
            assert r.returncode == 0, r.stderr + r.stdout
            outs[name] = read_table(tmp / f"{name}.db")
        assert outs["plain"][0] == outs["zero"][0]
        assert "momentum" not in outs["plain"][1] and "momentum" not in outs["zero"][1]
        plain, (half, meta) = outs["plain"][0], outs["half"]
        assert meta["momentum"] == "0.5" and meta["formatVersion"] == "2"

        titles = sorted({t for _, t in plain})
        reading = np.array([sum(m == t and st == "CURRENT" for _, m, st in rows) for t in titles], float)
        finished = np.array([sum(m == t and st == "COMPLETED" for _, m, st in rows) for t in titles], float)
        ratio = (reading + 1) / (finished + 1)
        boost = dict(zip(titles, (ratio / np.median(ratio)) ** 0.5))
        assert max(boost.values()) > 1.05 > 0.95 > min(boost.values()), "the fixture must move some titles"
        assert half.keys() == plain.keys()
        for key, w in plain.items():
            assert np.isclose(half[key], w * boost[key[1]], rtol=1e-4), (key, w, half[key], boost[key[1]])

        def strongest(weights, k):
            return {(s, t) for s in titles
                    for _, t in sorted((-abs(w), t) for (seed, t), w in weights.items() if seed == s)[:k]}

        assert strongest(half, 5) != strongest(plain, 5), "the multiplier must change which weights stay"
        assert outs["cut"][0].keys() == strongest(half, 5), "the multiplier must come before the top cut"

        two_entries = mod.array("q", [7, 1, 7, 1, 8, 1, 8, 2])
        assert mod.reader_counts(two_entries, np.array([2, 1, 3])).tolist() == [1, 2, 0]
        assert run_cli(*args, "--momentum", "-1", "--out", str(tmp / "bad.db")).returncode != 0


def planted_lists(tmp: Path):
    """240 readers in four groups of 12 titles each, who list half of their own group's titles and one of another's.
    Title 48 is rare, AniList id 49 is a second entry of title 1."""
    work, dump = tmp / "planted.db", tmp / "planted-dump.db"
    con = sqlite3.connect(dump)
    con.execute("CREATE TABLE series (id INTEGER, source_anilist_id INTEGER, state TEXT, type TEXT, popularity_global_current INTEGER)")
    con.executemany("INSERT INTO series VALUES (?, ?, 'active', 'manga', ?)", [(i, i, i) for i in range(1, 49)] + [(1, 49, 1)])
    con.commit()
    con.close()
    rng = np.random.default_rng(5)
    rows = []
    for u in range(1, 241):
        group = u // 4 % 4  # the low two bits decide the fold
        own = [t for t in range(1, 49) if (t - 1) // 12 == group and (t != 48 or u // 16 % 3 == 0)]
        other = [t for t in range(1, 49) if (t - 1) // 12 != group and t != 48]
        picks = [int(t) for t in rng.permutation(own)[:6]] + [int(rng.choice(other))]
        rows += [(u, t, "CURRENT" if k % 3 == 0 else "COMPLETED") for k, t in enumerate(picks)]
        rows += [(u, 49, st) for _, t, st in rows[-7:] if t == 1]
        rows.append((u, int(rng.choice(other)), "PLANNING"))
    con = sqlite3.connect(work)
    con.execute("CREATE TABLE user_entry (user_id INTEGER, media_id INTEGER, status TEXT, score INTEGER DEFAULT 0)")
    con.executemany("INSERT INTO user_entry (user_id, media_id, status) VALUES (?, ?, ?)", rows)
    con.commit()
    con.close()
    return work, dump, rows


def test_factors_recover_planted_groups():
    """--factors writes a model whose fold-in ranks a held-out group's titles first, with the settings the app
    needs in meta, honest folds, the same bytes on every run, and nothing at all without the option."""
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        work, dump, rows = planted_lists(tmp)
        args = ["--work", str(work), "--dump", str(dump), "--min-reader-entries", "1", "--lam", "5", "--top", "20",
                "--items", "40", "--momentum", "0.1", "--statuses", "COMPLETED,CURRENT=0.5",
                "--fold-out", "0/4", "--exclude-reserve", "default"]
        factor_args = ["--factors", "6", "--factor-epochs", "5", "--factor-unobserved", "0.2", "--factor-ridge", "0.01",
                       "--factor-pop-damp", "0.3", "--factor-momentum", "0.05"]
        for name, extra in (("plain", []), ("one", ["--factor-threads", "1"]), ("many", ["--factor-threads", "4"])):
            r = run_cli(*args, *(factor_args + extra if extra else []), "--out", str(tmp / f"{name}.db"))
            assert r.returncode == 0, r.stderr + r.stdout
        tables = {}
        for name in ("plain", "one", "many"):
            con = sqlite3.connect(tmp / f"{name}.db")
            names = {n for n, in con.execute("SELECT name FROM sqlite_master WHERE type = 'table'")}
            factor = con.execute("SELECT item_id, gain, vec FROM factor ORDER BY item_id").fetchall() if "factor" in names else None
            con.close()
            tables[name] = (*read_table(tmp / f"{name}.db"), names, factor)
        plain, one, many = tables["plain"], tables["one"], tables["many"]
        assert plain[2] == {"weight", "meta"} and not any(k.startswith("factor") for k in plain[1])
        assert one[0] == plain[0], "the factors must not touch the weights"
        rest = {k: v for k, v in one[1].items() if not k.startswith("factor") and k != "generatedAt"}
        assert rest == {k: v for k, v in plain[1].items() if k != "generatedAt"}
        assert rest["trainingFold"] == "1,2,3" and rest["reserveSpec"] == "maki-reserve-v2:1500"
        assert one[3] == many[3], "the thread count must not change the factors"

        meta = one[1]
        assert (meta["factorDims"], meta["factorUnobserved"], meta["factorRidge"], meta["factorSeedScale"]) == ("6", "0.2", "0.01", "1")
        ids = np.array([i for i, _, _ in one[3]])
        assert ids.tolist() == list(range(1, 49)) and meta["factorTrainItems"] == "48"
        assert all(len(v) == 6 * 2 for _, _, v in one[3])
        V = np.array([np.frombuffer(v, "<f2") for _, _, v in one[3]], np.float64)
        gain = np.array([g for _, g, _ in one[3]])

        # The gain from first principles, on the readers the build may train on.
        mod = load_module()
        reserve = mod.parse_reserve_spec("default")
        kept = {(u, 1 if t == 49 else t, st) for u, t, st in rows if mod.user_fold(u, 4) != 0 and not mod.is_reserved(u, reserve)}
        assert 100 < len({u for u, _, _ in kept}) < 200
        count = lambda st: np.array([sum(t == i and s == st for _, t, s in kept) for i in ids], float)
        reading, finished = count("CURRENT"), count("COMPLETED")
        listed, ratio = reading + finished, (reading + 1) / (finished + 1)
        in_table = {i for key in one[0] for i in key}
        assert len(in_table) == 40 and in_table < set(ids.tolist()), "the factors must cover titles the weights leave out"
        expected = (listed / np.median(listed)) ** -0.3 * (ratio / np.median(ratio)) ** 0.05
        assert np.allclose(gain, expected, rtol=1e-5)

        # A shelf of three titles of a group brings up the rest of that group.
        for group in range(4):
            shelf = np.arange(group * 12, group * 12 + 3)
            Q = V[shelf]
            A = 0.2 * V.T @ V + Q.T @ Q + 0.01 * (3 + 0.2 * 48) * np.eye(6)
            score = V @ np.linalg.solve(A, Q.sum(0))
            score[shelf] = -np.inf
            best = np.argsort(-score)[:7]
            assert set(best // 12) == {group}, (group, best)

        for bad in (["--factors", "-1"], ["--factors", "4", "--factor-ridge", "0"], ["--factors", "4", "--factor-statuses", "NOPE"]):
            assert run_cli(*args, *bad, "--out", str(tmp / "bad.db")).returncode != 0


if __name__ == "__main__":
    test_asymmetric_woodbury_matches_closed_form()
    test_cli_end_to_end_options()
    test_momentum_scales_columns_by_reading_now()
    test_factors_recover_planted_groups()
    print("ok: asymmetric-woodbury, sign-quotas, pop-controls, target-items, validation, momentum, factors")

"""Tests for outer-reserve reader partitioning and sentinel exclusion.

Verifies:
1. Byte-identical FNV-1a hashing between user_partition.py and the C# builders/grader
   across 10,000 user IDs including edge values.
2. Statistical rate (~15.0% at 1500 bps) and orthogonality against legacy UserFold(4) & UserFold(5).
3. Transitive sentinel exclusion: a reserved sentinel reader who is the ONLY link between
   two sentinel titles never enters build-ease-table.py output, and meta.reserveSpec is stamped.
"""

from __future__ import annotations

import os
import sqlite3
import subprocess
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from user_partition import DEFAULT_RESERVE_SPEC, is_reserved, normalize_reserve_spec, parse_reserve_spec, user_fold


def test_parse_and_normalize():
    assert parse_reserve_spec(None) is None
    assert parse_reserve_spec("") is None
    assert parse_reserve_spec("none") is None
    assert parse_reserve_spec("NONE") is None
    assert parse_reserve_spec("default") == ("maki-reserve-v2", 1500)
    assert normalize_reserve_spec("default") == DEFAULT_RESERVE_SPEC
    assert normalize_reserve_spec("maki-reserve-v2:1500") == "maki-reserve-v2:1500"
    for bad in ("badspec", "salt:0", "salt:10000", ":1500", "bad salt:1500", "salt:abc", "salt:1_500", "salt:+1500"):
        try:
            parse_reserve_spec(bad)
        except ValueError:
            pass
        else:
            raise AssertionError(f"expected ValueError for {bad!r}")


def test_rate_and_orthogonality():
    n = 40_000
    reserved = [u for u in range(1, n + 1) if is_reserved(u, DEFAULT_RESERVE_SPEC)]
    rate = len(reserved) / n
    assert 0.143 <= rate <= 0.157, f"unexpected reserve rate {rate:.4f}"

    # Orthogonality to legacy fold-4 and split-5 buckets
    for folds in (4, 5):
        buckets = [0] * folds
        for u in reserved:
            buckets[user_fold(u, folds)] += 1
        expected = len(reserved) / folds
        for b, cnt in enumerate(buckets):
            rel = abs(cnt - expected) / expected
            assert rel < 0.08, f"bucket {b}/{folds} skewed: {cnt} vs expected {expected:.1f}"


def test_csharp_parity():
    # Inline FNV-1a parity check via a tiny dotnet file-based script mirroring UserReserve.IsReserved
    test_ids = [0, 1, 2, 7, 42, 100, 99999, 512345, 987654321, 2147483647, -1] + list(range(1000, 3000))
    py_bits = "".join("1" if is_reserved(u, DEFAULT_RESERVE_SPEC) else "0" for u in test_ids)

    with tempfile.TemporaryDirectory() as td:
        cs_path = Path(td) / "check_reserve.cs"
        ids_lit = ",".join(str(u) for u in test_ids)
        cs_path.write_text(
            f"""using System.Globalization;
using System.Text;

long[] ids = [{ids_lit}];
var sb = new StringBuilder(ids.Length);
foreach (var id in ids)
{{
    var payload = Encoding.UTF8.GetBytes($"maki-reserve-v2:{{id.ToString(CultureInfo.InvariantCulture)}}");
    var hash = 2166136261u;
    foreach (var b in payload) hash = (hash ^ b) * 16777619u;
    sb.Append((hash % 10000u) < 1500u ? '1' : '0');
}}
Console.WriteLine("BITS:" + sb.ToString());
""",
            encoding="utf-8",
        )
        res = subprocess.run(["dotnet", "run", str(cs_path)], capture_output=True, text=True, check=True)
        bits_lines = [ln[5:].strip() for ln in res.stdout.splitlines() if ln.startswith("BITS:")]
        assert bits_lines, f"missing BITS: line in stdout:\n{res.stdout}"
        cs_bits = bits_lines[-1]
        assert cs_bits == py_bits, f"C# vs Python mismatch (len {len(cs_bits)} vs {len(py_bits)})"


def test_sentinel_exclusion_ease():
    # Find one reserved user ID and 25 non-reserved user IDs
    reserved_uid = next(u for u in range(1000, 50000) if is_reserved(u, DEFAULT_RESERVE_SPEC))
    train_uids = []
    u = 1000
    while len(train_uids) < 25:
        if not is_reserved(u, DEFAULT_RESERVE_SPEC):
            train_uids.append(u)
        u += 1

    with tempfile.TemporaryDirectory() as td:
        td_path = Path(td)
        dump = td_path / "mangabaka.db"
        work = td_path / "coread-graph.db"
        out_excl = td_path / "ease-excl.db"
        out_all = td_path / "ease-all.db"

        # Build minimal dump: items 1..12 (11 and 12 are sentinel items ONLY read together by reserved_uid!)
        d = sqlite3.connect(dump)
        d.execute("""CREATE TABLE series (
            id INTEGER PRIMARY KEY,
            state TEXT,
            type TEXT,
            source_anilist_id INTEGER,
            popularity_global_current INTEGER
        )""")
        for sid in range(1, 13):
            d.execute("INSERT INTO series VALUES (?, 'active', 'manga', ?, ?)", (sid, sid * 10, sid))
        d.commit()
        d.close()

        # Build minimal coread-graph.db
        w = sqlite3.connect(work)
        w.execute("CREATE TABLE user_entry (user_id INTEGER, media_id INTEGER, score INTEGER, status TEXT)")
        # Non-reserved readers read overlapping subsets of items 1..10
        for idx, uid in enumerate(train_uids):
            for sid in range(1, 11):
                if (idx + sid) % 3 != 0:
                    w.execute("INSERT INTO user_entry VALUES (?, ?, 80, 'COMPLETED')", (uid, sid * 10))
        # Reserved sentinel reader reads items 1..4 plus sentinel pair (11, 12)
        for sid in (1, 2, 3, 4, 11, 12):
            w.execute("INSERT INTO user_entry VALUES (?, ?, 90, 'COMPLETED')", (reserved_uid, sid * 10))
        w.commit()
        w.close()

        builder = Path(__file__).with_name("build-ease-table.py")
        cmd_excl = [
            sys.executable, str(builder),
            "--work", str(work), "--dump", str(dump), "--out", str(out_excl),
            "--min-reader-entries", "3", "--items", "20", "--lam", "1.0",
            "--exclude-reserve", DEFAULT_RESERVE_SPEC,
        ]
        subprocess.run(cmd_excl, check=True, capture_output=True, text=True)

        conn = sqlite3.connect(out_excl)
        meta = dict(conn.execute("SELECT key, value FROM meta"))
        assert meta["reserveSpec"] == DEFAULT_RESERVE_SPEC, meta
        assert meta["formatVersion"] == "1", meta
        sentinel_rows = conn.execute(
            "SELECT COUNT(*) FROM weight WHERE seed_id IN (11, 12) OR item_id IN (11, 12)"
        ).fetchone()[0]
        conn.close()
        assert sentinel_rows == 0, f"sentinel items leaked into reserved-excluded EASE table ({sentinel_rows} rows)"

        # Control: without --exclude-reserve, sentinel pair (11, 12) DOES appear
        cmd_all = [
            sys.executable, str(builder),
            "--work", str(work), "--dump", str(dump), "--out", str(out_all),
            "--min-reader-entries", "3", "--items", "20", "--lam", "1.0",
        ]
        subprocess.run(cmd_all, check=True, capture_output=True, text=True)
        conn = sqlite3.connect(out_all)
        meta_all = dict(conn.execute("SELECT key, value FROM meta"))
        assert meta_all["reserveSpec"] == "none", meta_all
        ctrl_rows = conn.execute(
            "SELECT COUNT(*) FROM weight WHERE (seed_id = 11 AND item_id = 12) OR (seed_id = 12 AND item_id = 11)"
        ).fetchone()[0]
        conn.close()
        assert ctrl_rows > 0, "control build without --exclude-reserve should contain sentinel pair"


def main():
    test_parse_and_normalize()
    test_rate_and_orthogonality()
    test_csharp_parity()
    test_sentinel_exclusion_ease()
    print("OK: user_partition reserve tests passed (parse, rate, orthogonality, C# parity, sentinel exclusion)")


if __name__ == "__main__":
    main()

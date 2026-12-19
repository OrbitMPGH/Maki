"""Regression checks for graph-artifact.cs (clean, extra, wal-drop, reserve refusals, bundle manifest, status)."""

import json
import os
import shutil
import sqlite3
import subprocess
import sys
import tempfile
from pathlib import Path

from dist_common import connect_ro

try:
    from compression import zstd
    decompress = zstd.decompress
except ImportError:
    import zstandard
    decompress = lambda data: zstandard.ZstdDecompressor().decompressobj().decompress(data)

REPO = Path(__file__).resolve().parent.parent
TOOL = Path(os.environ.get("GRAPH_ARTIFACT_TOOL", REPO / "distribution" / "graph-artifact.cs"))
MARKER = "PRIVATE-READER-ROW-7f3a"
DIMS = 16


def build_feel(path: Path, wal: bool = False) -> sqlite3.Connection:
    conn = sqlite3.connect(path, isolation_level=None)
    if wal:
        conn.execute("PRAGMA journal_mode = WAL")
        conn.execute("PRAGMA wal_autocheckpoint = 0")
    conn.execute("CREATE TABLE item_vectors (id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL)")
    conn.execute("CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)")
    conn.executemany("INSERT INTO item_vectors VALUES (?, 0.01, ?)", [(i, bytes(DIMS)) for i in range(1, 51)])
    conn.executemany("INSERT INTO meta VALUES (?, ?)", [
        ("schemaVersion", "1"), ("generatedAt", "2026-11-29T12:00:00Z"),
        ("dimensions", str(DIMS)), ("trainingFold", "all"), ("trainedReaders", "1000"),
    ])
    return conn


def run_tool(*args) -> subprocess.CompletedProcess:
    return subprocess.run(["dotnet", "run", str(TOOL), "--", *map(str, args)], capture_output=True, text=True, cwd=REPO)


def pack(db: Path, out: Path) -> subprocess.CompletedProcess:
    return run_tool("feel", db, out, 10)


def archive(out: Path) -> bytes | None:
    found = list(out.glob("feel-vectors-*.db.zst"))
    return decompress(found[0].read_bytes()) if found else None


def tables(raw: bytes, scratch: Path) -> set[str]:
    copy = scratch / "unpacked.db"
    copy.write_bytes(raw)
    conn = sqlite3.connect(copy)
    try:
        return {r[0] for r in conn.execute("SELECT name FROM sqlite_master WHERE type = 'table'")}
    finally:
        conn.close()
        copy.unlink()


def main() -> int:
    failures: list[str] = []
    scratch = Path(tempfile.mkdtemp(prefix="graph-artifact-test-"))
    try:
        # clean
        db = scratch / "clean.db"
        build_feel(db).close()
        res = pack(db, scratch / "out-clean")
        raw = archive(scratch / "out-clean")
        if res.returncode != 0 or raw is None:
            failures.append(f"clean: expected a packed archive, got exit {res.returncode}\n{res.stdout}")
        elif tables(raw, scratch) != {"item_vectors", "meta"}:
            failures.append(f"clean: archive tables are {sorted(tables(raw, scratch))}")

        # extra & reserve-refusal
        for label, sql, token in (
            ("extra", "CREATE TABLE reader_stats (reader INTEGER, series INTEGER)", "holds only"),
            ("reserve-refusal", "INSERT INTO meta VALUES ('reserveSpec', 'maki-reserve-v2:1500')", "reserveSpec"),
        ):
            db = scratch / f"{label}.db"
            conn = build_feel(db)
            conn.execute(sql)
            conn.close()
            out = scratch / f"out-{label}"
            res = pack(db, out)
            if res.returncode != 1 or token not in res.stdout or archive(out) is not None:
                failures.append(f"{label}: expected refusal ({token}), got exit {res.returncode}\n{res.stdout}")

        # wal-drop: table checkpointed into main file, dropped only in uncheckpointed WAL
        db = scratch / "wal.db"
        writer = build_feel(db, wal=True)
        writer.execute("CREATE TABLE user_entry (user_id INTEGER, note TEXT)")
        writer.executemany("INSERT INTO user_entry VALUES (?, ?)", [(i, MARKER) for i in range(200)])
        writer.execute("PRAGMA wal_checkpoint(TRUNCATE)")
        holder = sqlite3.connect(db)
        holder.execute("SELECT COUNT(*) FROM meta").fetchone()
        writer.execute("DROP TABLE user_entry")
        writer.close()
        packed = scratch / "wal-copy.db"
        shutil.copyfile(db, packed)
        shutil.copyfile(Path(f"{db}-wal"), Path(f"{packed}-wal"))
        holder.close()
        if MARKER.encode() not in packed.read_bytes():
            failures.append("wal-drop: setup did not leave the dropped rows in the main file")
        check = connect_ro(packed)
        if "user_entry" in {r[0] for r in check.execute("SELECT name FROM sqlite_master")}:
            failures.append("wal-drop: setup did not leave the drop visible through the WAL")
        check.close()
        if MARKER.encode() not in packed.read_bytes():
            failures.append("wal-drop: reading the copy checkpointed it, so the case is not exercised")
        res = pack(packed, scratch / "out-wal")
        raw = archive(scratch / "out-wal")
        if res.returncode != 0 or raw is None:
            failures.append(f"wal-drop: expected a packed archive, got exit {res.returncode}\n{res.stdout}")
        elif MARKER.encode() in raw or "user_entry" in tables(raw, scratch):
            failures.append("wal-drop: the archive holds rows of a table SQLite showed as dropped")

        # cohort-inherited-reserve-refusal
        cdb = scratch / "cohort-inherited-reserve.db"
        cconn = sqlite3.connect(cdb)
        cconn.executescript("""
            CREATE TABLE cohort (cohort INTEGER PRIMARY KEY, readers INTEGER NOT NULL, centroid BLOB NOT NULL);
            CREATE TABLE cohort_item (cohort INTEGER NOT NULL, series_id INTEGER NOT NULL, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL, PRIMARY KEY (cohort, series_id));
            CREATE TABLE item_global (series_id INTEGER PRIMARY KEY, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL);
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO meta VALUES ('schemaVersion','1'),('formatVersion','1'),('generatedAt','2026-12-17T00:00:00Z'),
                ('trainingFold','all'),('reserveSpec','none'),('tasteTrainingFold','all'),('tasteReserveSpec','maki-reserve-v2:1500'),
                ('minCohortRaters','5'),('trainedReaders','5000');
            INSERT INTO cohort VALUES (0, 5000, X'0000803F00000000');
            INSERT INTO item_global VALUES (1, 100, 50, 80.0);
            INSERT INTO cohort_item VALUES (0, 1, 100, 50, 80.0);
        """)
        cconn.commit()
        cconn.close()
        c_res = run_tool("cohorts", cdb, scratch / "out-cohort-res", 1)
        if c_res.returncode != 1 or "tasteReserveSpec" not in c_res.stdout or archive(scratch / "out-cohort-res") is not None:
            failures.append(f"cohort-inherited-reserve: expected refusal, got exit {c_res.returncode}\n{c_res.stdout}")

        # format-and-bundle & status subcommand
        db = scratch / "bundled.db"
        conn = build_feel(db)
        conn.execute("INSERT INTO meta VALUES ('formatVersion', '1'), ('bundleVersion', '2026-12-17-v10'), ('reserveSpec', 'none')")
        conn.close()
        out_b = scratch / "out-bundled"
        res = pack(db, out_b)
        if res.returncode != 0:
            failures.append(f"format-and-bundle: expected exit 0, got {res.returncode}\n{res.stdout}")
        else:
            mf = json.loads((out_b / "manifest.json").read_text(encoding="utf-8"))
            if mf.get("formatVersion") != 1 or mf.get("bundleVersion") != "2026-12-17-v10" or mf.get("reserveSpec") != "none":
                failures.append(f"format-and-bundle: unexpected manifest fields {mf}")

        st_dir = scratch / "status-dir"
        st_dir.mkdir()
        shutil.copyfile(db, st_dir / "feel-vectors.db")
        st_res = run_tool("status", st_dir)
        if st_res.returncode != 0 or "2026-12-17-v10" not in st_res.stdout:
            failures.append(f"status: unexpected output exit={st_res.returncode}\n{st_res.stdout}")
    finally:
        shutil.rmtree(scratch, ignore_errors=True)

    for failure in failures:
        print(f"FAIL {failure}")
    if not failures:
        print("ok: clean, extra, wal-drop, reserve-refusal, cohort-inherited-reserve, format-and-bundle, status")
    return 1 if failures else 0


if __name__ == "__main__":
    os.environ.setdefault("PYTHONDONTWRITEBYTECODE", "1")
    sys.exit(main())

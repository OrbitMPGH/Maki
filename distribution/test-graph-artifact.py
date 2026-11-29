"""Regression checks for graph-artifact.cs, the last gate before an artifact is uploaded.

    python distribution/test-graph-artifact.py

Builds small feel-vectors databases in a temporary folder, packs each with graph-artifact.cs and
checks what lands in the archive:

  clean      a valid file packs, and the archive holds only item_vectors and meta.
  extra      a table outside the feel schema (a per-reader table under a new name) is refused and
             nothing is written.
  wal-drop   a per-user table checkpointed into the main file and then dropped in a WAL transaction
             that is not checkpointed yet. SQLite shows the drop; the main file still holds the rows.
             The archive must not contain them.

Uses no real data and sends nothing anywhere. Exit code 0 means every check passed.
"""

import os
import shutil
import sqlite3
import subprocess
import sys
import tempfile
from pathlib import Path

try:
    from compression import zstd

    def decompress(data: bytes) -> bytes:
        return zstd.decompress(data)
except ImportError:  # Python before 3.14
    import zstandard

    def decompress(data: bytes) -> bytes:
        return zstandard.ZstdDecompressor().decompressobj().decompress(data)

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
    conn.executemany(
        "INSERT INTO item_vectors VALUES (?, 0.01, ?)", [(i, bytes(DIMS)) for i in range(1, 51)])
    conn.executemany("INSERT INTO meta VALUES (?, ?)", [
        ("schemaVersion", "1"), ("generatedAt", "2026-11-29T12:00:00Z"), ("dimensions", str(DIMS)),
        ("trainingFold", "all"), ("trainedReaders", "1000")])
    return conn


def pack(db: Path, out: Path) -> subprocess.CompletedProcess:
    return subprocess.run(
        ["dotnet", "run", str(TOOL), "--", "feel", str(db), str(out), "10"],
        capture_output=True, text=True, cwd=REPO)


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
    failures = []
    scratch = Path(tempfile.mkdtemp(prefix="graph-artifact-test-"))
    try:
        # clean
        db = scratch / "clean.db"
        build_feel(db).close()
        result = pack(db, scratch / "out-clean")
        raw = archive(scratch / "out-clean")
        if result.returncode != 0 or raw is None:
            failures.append(f"clean: expected a packed archive, got exit {result.returncode}\n{result.stdout}")
        elif tables(raw, scratch) != {"item_vectors", "meta"}:
            failures.append(f"clean: archive tables are {sorted(tables(raw, scratch))}")

        # extra
        db = scratch / "extra.db"
        conn = build_feel(db)
        conn.execute("CREATE TABLE reader_stats (reader INTEGER, series INTEGER)")
        conn.close()
        result = pack(db, scratch / "out-extra")
        if result.returncode != 1 or "holds only" not in result.stdout or archive(scratch / "out-extra") is not None:
            failures.append("extra: a table outside the feel schema was packed")

        # wal-drop
        db = scratch / "wal.db"
        writer = build_feel(db, wal=True)
        writer.execute("CREATE TABLE user_entry (user_id INTEGER, note TEXT)")
        writer.executemany("INSERT INTO user_entry VALUES (?, ?)", [(i, MARKER) for i in range(200)])
        writer.execute("PRAGMA wal_checkpoint(TRUNCATE)")
        # A second connection stays open, so closing the writer does not checkpoint the drop.
        holder = sqlite3.connect(db)
        holder.execute("SELECT COUNT(*) FROM meta").fetchone()
        writer.execute("DROP TABLE user_entry")
        writer.close()
        # Copied while the drop is still only in the WAL, so the packer gets a file nobody holds
        # open (Windows would refuse a raw read of one) in exactly that state.
        packed = scratch / "wal-copy.db"
        shutil.copyfile(db, packed)
        shutil.copyfile(Path(f"{db}-wal"), Path(f"{packed}-wal"))
        holder.close()
        if MARKER.encode() not in packed.read_bytes():
            failures.append("wal-drop: setup did not leave the dropped rows in the main file")
        check = sqlite3.connect(f"file:{packed}?mode=ro", uri=True)
        if "user_entry" in {r[0] for r in check.execute("SELECT name FROM sqlite_master")}:
            failures.append("wal-drop: setup did not leave the drop visible through the WAL")
        check.close()
        if MARKER.encode() not in packed.read_bytes():
            failures.append("wal-drop: reading the copy checkpointed it, so the case is not exercised")
        result = pack(packed, scratch / "out-wal")
        raw = archive(scratch / "out-wal")
        if result.returncode != 0 or raw is None:
            failures.append(f"wal-drop: expected a packed archive, got exit {result.returncode}\n{result.stdout}")
        elif MARKER.encode() in raw or "user_entry" in tables(raw, scratch):
            failures.append("wal-drop: the archive holds rows of a table SQLite showed as dropped")
    finally:
        shutil.rmtree(scratch, ignore_errors=True)

    for failure in failures:
        print(f"FAIL {failure}")
    if not failures:
        print("ok: clean, extra, wal-drop")
    return 1 if failures else 0


if __name__ == "__main__":
    os.environ.setdefault("PYTHONDONTWRITEBYTECODE", "1")
    sys.exit(main())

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

import json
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

        # reserve-refusal: an eval artifact built with --exclude-reserve must never be packed
        db = scratch / "reserved.db"
        conn = build_feel(db)
        conn.execute("INSERT INTO meta VALUES ('reserveSpec', 'maki-reserve-v2:1500')")
        conn.close()
        result = pack(db, scratch / "out-reserved")
        if result.returncode != 1 or "reserveSpec" not in result.stdout or archive(scratch / "out-reserved") is not None:
            failures.append(f"reserve-refusal: expected refusal, got exit {result.returncode}\n{result.stdout}")

        # released-before-refusal: a feel build made without pairs of recent titles is for evaluation only
        db = scratch / "released-before.db"
        conn = build_feel(db)
        conn.execute("INSERT INTO meta VALUES ('pairsReleasedBefore', '2024-01-01')")
        conn.close()
        result = pack(db, scratch / "out-released-before")
        if result.returncode != 1 or "pairsReleasedBefore" not in result.stdout or archive(scratch / "out-released-before") is not None:
            failures.append(f"released-before-refusal: expected refusal, got exit {result.returncode}\n{result.stdout}")

        # cohort-inherited-reserve-refusal: cohorts built over a reserve-excluded taste space must never be packed
        cdb = scratch / "cohort-inherited-reserve.db"
        cconn = sqlite3.connect(cdb)
        cconn.executescript("""
            CREATE TABLE cohort (cohort INTEGER PRIMARY KEY, readers INTEGER NOT NULL, centroid BLOB NOT NULL);
            CREATE TABLE cohort_item (cohort INTEGER NOT NULL, series_id INTEGER NOT NULL, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL, PRIMARY KEY (cohort, series_id));
            CREATE TABLE item_global (series_id INTEGER PRIMARY KEY, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL);
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO meta VALUES
                ('schemaVersion', '1'), ('formatVersion', '1'), ('generatedAt', '2026-12-17T00:00:00Z'),
                ('trainingFold', 'all'), ('reserveSpec', 'none'),
                ('tasteTrainingFold', 'all'), ('tasteReserveSpec', 'maki-reserve-v2:1500'),
                ('minCohortRaters', '5'), ('trainedReaders', '5000');
            INSERT INTO cohort VALUES (0, 5000, X'0000803F00000000');
            INSERT INTO item_global VALUES (1, 100, 50, 80.0);
            INSERT INTO cohort_item VALUES (0, 1, 100, 50, 80.0);
        """)
        cconn.commit()
        cconn.close()
        c_res = subprocess.run(
            ["dotnet", "run", str(TOOL), "--", "cohorts", str(cdb), str(scratch / "out-cohort-res"), "1"],
            capture_output=True, text=True, cwd=REPO)
        if c_res.returncode != 1 or "tasteReserveSpec" not in c_res.stdout or archive(scratch / "out-cohort-res") is not None or list((scratch / "out-cohort-res").glob("*.mkbin.zst")):
            failures.append(f"cohort-inherited-reserve: expected refusal, got exit {c_res.returncode}\n{c_res.stdout}")

        # compact-wire: cohorts packs both legacy .db.zst and compact .mkbin.zst with matching manifest fields
        cdb_ok = scratch / "cohort-ok.db"
        cconn_ok = sqlite3.connect(cdb_ok)
        cconn_ok.executescript("""
            CREATE TABLE cohort (cohort INTEGER PRIMARY KEY, readers INTEGER NOT NULL);
            CREATE TABLE cohort_item (id INTEGER NOT NULL, cohort INTEGER NOT NULL, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL, PRIMARY KEY (id, cohort));
            CREATE TABLE item_global (id INTEGER PRIMARY KEY, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL);
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO meta VALUES
                ('schemaVersion', '1'), ('formatVersion', '1'), ('generatedAt', '2026-12-17T00:00:00Z'),
                ('trainingFold', 'all'), ('reserveSpec', 'none'),
                ('tasteTrainingFold', 'all'), ('tasteReserveSpec', 'none'),
                ('completionP99', '100'), ('minCohortRaters', '5'), ('trainedReaders', '5000');
            INSERT INTO cohort VALUES (0, 5000);
            INSERT INTO item_global VALUES (1, 100, 50, 80.0);
            INSERT INTO cohort_item VALUES (1, 0, 100, 50, 80.0);
        """)
        cconn_ok.commit()
        cconn_ok.close()
        out_c = scratch / "out-cohort-ok"
        c_ok = subprocess.run(
            ["dotnet", "run", str(TOOL), "--", "cohorts", str(cdb_ok), str(out_c), "1"],
            capture_output=True, text=True, cwd=REPO)
        if c_ok.returncode != 0:
            failures.append(f"compact-wire: expected exit 0, got {c_ok.returncode}\n{c_ok.stdout}\n{c_ok.stderr}")
        else:
            cmf = json.loads((out_c / "manifest.json").read_text(encoding="utf-8"))
            compact = cmf.get("compact") or {}
            compact_file = out_c / compact.get("fileName", "")
            if compact.get("wireVersion") != 1 or not compact_file.is_file():
                failures.append(f"compact-wire: missing compact wire output in manifest {cmf}")
            else:
                raw_wire = decompress(compact_file.read_bytes())
                if not raw_wire.startswith(b"\x00MKWIRE1"):
                    failures.append(f"compact-wire: unexpected wire magic {raw_wire[:8]!r}")

        # format-and-bundle: formatVersion, bundleVersion and compact wire flow into manifest.json for feel
        db = scratch / "bundled.db"
        conn = build_feel(db)
        conn.execute("INSERT INTO meta VALUES ('formatVersion', '1'), ('bundleVersion', '2026-12-17-v10'), ('reserveSpec', 'none')")
        conn.close()
        out_b = scratch / "out-bundled"
        result = pack(db, out_b)
        if result.returncode != 0:
            failures.append(f"format-and-bundle: expected exit 0, got {result.returncode}\n{result.stdout}")
        else:
            mf = json.loads((out_b / "manifest.json").read_text(encoding="utf-8"))
            if mf.get("formatVersion") != 1 or mf.get("bundleVersion") != "2026-12-17-v10" or mf.get("reserveSpec") != "none":
                failures.append(f"format-and-bundle: unexpected manifest fields {mf}")
            fcompact = mf.get("compact") or {}
            fcompact_file = out_b / fcompact.get("fileName", "")
            if fcompact.get("wireVersion") != 1 or not fcompact_file.is_file():
                failures.append(f"format-and-bundle: missing feel compact wire output in manifest {mf}")
            else:
                fraw = decompress(fcompact_file.read_bytes())
                if not fraw.startswith(b"\x00MKWIRE1"):
                    failures.append(f"format-and-bundle: unexpected feel wire magic {fraw[:8]!r}")

        # ease-momentum: the packer says which --momentum a table was built with
        for value in ("0.1", None):
            ease = scratch / f"ease-{value}.db"
            conn = sqlite3.connect(ease)
            conn.executescript("""
                CREATE TABLE weight (seed_id INTEGER NOT NULL, item_id INTEGER NOT NULL, weight REAL NOT NULL, PRIMARY KEY (seed_id, item_id)) WITHOUT ROWID;
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO weight VALUES (1, 2, 0.5), (2, 1, 0.5);
                INSERT INTO meta VALUES
                    ('schemaVersion', '1'), ('formatVersion', '2'), ('generatedAt', '2026-12-17T00:00:00Z'),
                    ('statuses', 'COMPLETED,CURRENT=0.5'), ('trainingFold', 'all'), ('reserveSpec', 'none'), ('trainedReaders', '5000');
            """)
            if value:
                conn.execute("INSERT INTO meta VALUES ('momentum', ?)", (value,))
            conn.commit()
            conn.close()
            result = subprocess.run(
                ["dotnet", "run", str(TOOL), "--", "ease", str(ease), str(scratch / f"out-ease-{value}"), "1"],
                capture_output=True, text=True, cwd=REPO)
            shown = [line.split(":", 1)[1].strip() for line in result.stdout.splitlines() if line.startswith("momentum")]
            if result.returncode != 0 or shown != [value or "none"]:
                failures.append(f"ease-momentum: expected {value or 'none'}, got {shown}, exit {result.returncode}\n{result.stdout}")

        # ease-factors: the packer takes a table with factors, says so, and refuses a damaged one
        for damage in (None, "UPDATE factor SET vec = x'003C' WHERE item_id = 2"):
            ease = scratch / f"ease-factors-{damage is None}.db"
            conn = sqlite3.connect(ease)
            conn.executescript("""
                CREATE TABLE weight (seed_id INTEGER NOT NULL, item_id INTEGER NOT NULL, weight REAL NOT NULL, PRIMARY KEY (seed_id, item_id)) WITHOUT ROWID;
                CREATE TABLE factor (item_id INTEGER PRIMARY KEY, gain REAL NOT NULL, vec BLOB NOT NULL);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO weight VALUES (1, 2, 0.5), (2, 1, 0.5);
                INSERT INTO factor VALUES (1, 1.0, x'003C0000'), (2, 1.0, x'0000003C'), (3, 0.5, x'003C003C');
                INSERT INTO meta VALUES
                    ('schemaVersion', '1'), ('formatVersion', '2'), ('generatedAt', '2026-12-17T00:00:00Z'),
                    ('statuses', 'COMPLETED,CURRENT=0.5'), ('trainingFold', 'all'), ('reserveSpec', 'none'), ('trainedReaders', '5000'),
                    ('factorDims', '2'), ('factorUnobserved', '0.1'), ('factorRidge', '0.003'), ('factorTrainItems', '3'), ('factorSeedScale', '1');
            """)
            if damage:
                conn.execute(damage)
            conn.commit()
            conn.close()
            out_f = scratch / f"out-ease-factors-{damage is None}"
            result = subprocess.run(
                ["dotnet", "run", str(TOOL), "--", "ease", str(ease), str(out_f), "1"],
                capture_output=True, text=True, cwd=REPO)
            if damage:
                if result.returncode != 1 or "factor table is damaged" not in result.stdout or archive(out_f) is not None:
                    failures.append(f"ease-factors: expected refusal, got exit {result.returncode}\n{result.stdout}")
                continue
            wire = json.loads((out_f / "manifest.json").read_text(encoding="utf-8"))["compact"]["wireVersion"] if result.returncode == 0 else None
            if wire != 2 or "3 titles, 2 dims" not in result.stdout:
                failures.append(f"ease-factors: expected wire version 2, got {wire}, exit {result.returncode}\n{result.stdout}")

        # status subcommand
        st_dir = scratch / "status-dir"
        st_dir.mkdir()
        shutil.copyfile(db, st_dir / "feel-vectors.db")
        st_res = subprocess.run(
            ["dotnet", "run", str(TOOL), "--", "status", str(st_dir)],
            capture_output=True, text=True, cwd=REPO)
        if st_res.returncode != 0 or "2026-12-17-v10" not in st_res.stdout:
            failures.append(f"status: unexpected output exit={st_res.returncode}\n{st_res.stdout}")
    finally:
        shutil.rmtree(scratch, ignore_errors=True)

    for failure in failures:
        print(f"FAIL {failure}")
    if not failures:
        print("ok: clean, extra, wal-drop, reserve-refusal, released-before-refusal, cohort-inherited-reserve, compact-wire, format-and-bundle, ease-momentum, ease-factors, status")
    return 1 if failures else 0


if __name__ == "__main__":
    os.environ.setdefault("PYTHONDONTWRITEBYTECODE", "1")
    sys.exit(main())

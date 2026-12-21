"""Builds the publishable descriptive-search profile database (search-profiles.db).

    # Reuse precomputed Arctic-256 vectors (.npz) + v10 Qwen4 profiles (.jsonl.gz):
    python distribution/build-search-profiles.py \
      --profiles research/recommender/2026-12-06-colab-catalogue/phase1_outputs/results_c/profiles_qwen4_81k.jsonl.gz \
      --vectors research/descriptive-search/2026-12-07-v10-benchmark/arctic_profiles_81k.npz \
      --out .artifacts/search-profiles.db

    # Or embed fresh from the local snowflake-arctic-embed-m-v1.5 ONNX model:
    python distribution/build-search-profiles.py \
      --profiles .../profiles_qwen4_81k.jsonl.gz \
      --model-dir .simulated/models/snowflake-arctic-embed-m-v1.5 \
      --out .artifacts/search-profiles.db

Schema:
  profile_vectors(id INTEGER PRIMARY KEY, scale REAL NOT NULL, vec BLOB NOT NULL, thin INTEGER NOT NULL)
  profile_fts     -- FTS5(id UNINDEXED, premise, tone, dynamics, appeal, tokenize='porter unicode61')
  meta(key TEXT PRIMARY KEY, value TEXT NOT NULL)

Notes:
  - Uses strictly public MangaBaka-derived v10 profile text (no per-user rows).
  - Drops pacing_structure boilerplate from the embedded text and FTS fields.
  - Records modelVersion matching Maki's shipped EmbeddingModelProfile.Base.Version so
    SearchProfileCache refuses vectors built for a different query encoder.
"""
import argparse
import datetime
import gzip
import json
import os
import sqlite3
import time
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

import numpy as np

DEFAULT_MODEL_VERSION = "snowflake-arctic-embed-m-v1.5-256-q6"


def build_profile_text(pr: dict) -> str:
    parts = []
    premise = (pr.get("premise_archetype") or "").strip()
    if premise:
        parts.append(premise)
    tone = [t.strip() for t in (pr.get("tone_mood") or []) if t and t.strip()]
    if tone:
        parts.append("Tone: " + ", ".join(tone) + ".")
    dynamics = (pr.get("character_dynamics") or "").strip()
    if dynamics:
        parts.append(dynamics)
    appeal = (pr.get("reader_appeal") or "").strip()
    if appeal:
        parts.append(appeal)
    return " ".join(parts)


def _worker_embed(args):
    worker_id, items, model_path, vocab_path, threads, dims = args
    import onnxruntime as ort
    from tokenizers import BertWordPieceTokenizer

    opts = ort.SessionOptions()
    opts.intra_op_num_threads = threads
    opts.inter_op_num_threads = 1
    opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    sess = ort.InferenceSession(model_path, sess_options=opts, providers=["CPUExecutionProvider"])
    tok = BertWordPieceTokenizer(vocab_path, lowercase=True)

    items.sort(key=lambda x: len(x[1]))
    n = len(items)
    ids_out = np.empty(n, dtype=np.int64)
    q_out = np.empty((n, dims), dtype=np.int8)
    scales_out = np.empty(n, dtype=np.float32)

    bs = 32
    t0 = time.time()
    for start in range(0, n, bs):
        batch = items[start : start + bs]
        encs = tok.encode_batch([t for _, t in batch])
        max_len = min(384, max(len(e.ids) for e in encs))
        input_ids = np.zeros((len(batch), max_len), dtype=np.int64)
        attn_mask = np.zeros((len(batch), max_len), dtype=np.int64)
        for j, e in enumerate(encs):
            m = min(len(e.ids), max_len)
            input_ids[j, :m] = e.ids[:m]
            attn_mask[j, :m] = e.attention_mask[:m]
            if len(e.ids) > max_len:
                input_ids[j, m - 1] = 102
        emb = sess.run(["sentence_embedding"], {"input_ids": input_ids, "attention_mask": attn_mask})[0][:, :dims]
        emb = (emb / np.maximum(np.linalg.norm(emb, axis=1, keepdims=True), 1e-8)).astype(np.float32)

        for j, (sid, _) in enumerate(batch):
            v = emb[j]
            max_abs = float(np.max(np.abs(v)))
            scale = max_abs / 127.0 if max_abs > 1e-8 else 1.0
            q_out[start + j] = np.clip(np.round(v / scale), -127, 127).astype(np.int8)
            scales_out[start + j] = scale
            ids_out[start + j] = sid

        done = min(start + bs, n)
        if worker_id == 0 and (done % 4096 == 0 or done == n):
            rate = done / max(time.time() - t0, 1e-3)
            print(f"[worker 0] {done}/{n} ({rate:.0f} rows/s)", flush=True)

    return ids_out, q_out, scales_out


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--profiles", required=True, help="Path to profiles_qwen4_81k.jsonl.gz")
    ap.add_argument("--vectors", default=None, help="Optional precomputed arctic_profiles_81k.npz")
    ap.add_argument("--model-dir", default=None, help="Arctic ONNX model directory (if --vectors is omitted)")
    ap.add_argument("--model-version", default=DEFAULT_MODEL_VERSION)
    ap.add_argument("--dimensions", type=int, default=256)
    ap.add_argument("--out", required=True, help="Output SQLite path (e.g. .artifacts/search-profiles.db)")
    args = ap.parse_args()

    t0 = time.time()
    fts_rows = []
    embed_items = []
    thin_map = {}

    open_fn = gzip.open if args.profiles.endswith(".gz") else open
    with open_fn(args.profiles, "rt", encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            obj = json.loads(line)
            sid = int(obj["id"])
            pr = obj["profile"]
            thin = 1 if pr.get("thin_input") else 0
            thin_map[sid] = thin
            premise = (pr.get("premise_archetype") or "").strip()
            tone = ", ".join(t.strip() for t in (pr.get("tone_mood") or []) if t and t.strip())
            dynamics = (pr.get("character_dynamics") or "").strip()
            appeal = (pr.get("reader_appeal") or "").strip()
            fts_rows.append((sid, premise, tone, dynamics, appeal))
            if not args.vectors:
                embed_items.append((sid, build_profile_text(pr)))

    print(f"Loaded {len(fts_rows)} profiles in {time.time() - t0:.1f}s", flush=True)

    if args.vectors:
        npz = np.load(args.vectors)
        ids_all = npz["ids"].astype(np.int64)
        q_all = npz["q"].astype(np.int8)
        scales_all = npz["scales"].astype(np.float32)
        dims = int(q_all.shape[1])
        if dims != args.dimensions:
            raise SystemExit(f"error: vectors width {dims} != --dimensions {args.dimensions}")
        print(f"Loaded {len(ids_all)} precomputed vectors ({dims}d)", flush=True)
    else:
        if not args.model_dir:
            raise SystemExit("error: pass either --vectors or --model-dir")
        model_dir = Path(args.model_dir)
        model_path = str(model_dir / "model.onnx")
        vocab_path = str(model_dir / "vocab.txt")
        embed_items.sort(key=lambda x: len(x[1]))
        n_workers = min(4, max(1, (os.cpu_count() or 4) // 4))
        threads = max(1, (os.cpu_count() or 4) // n_workers)
        shards = [embed_items[i::n_workers] for i in range(n_workers)]
        print(f"Embedding {len(embed_items)} profiles ({n_workers} workers x {threads} threads)...", flush=True)
        with ProcessPoolExecutor(max_workers=n_workers) as ex:
            res = list(ex.map(
                _worker_embed,
                [(i, shards[i], model_path, vocab_path, threads, args.dimensions) for i in range(n_workers)],
            ))
        ids_all = np.concatenate([r[0] for r in res])
        q_all = np.vstack([r[1] for r in res])
        scales_all = np.concatenate([r[2] for r in res])
        order = np.argsort(ids_all)
        ids_all, q_all, scales_all = ids_all[order], q_all[order], scales_all[order]

    out_path = Path(args.out)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    for stale in (out_path, Path(str(out_path) + "-wal"), Path(str(out_path) + "-shm"), Path(str(out_path) + "-journal")):
        if stale.exists():
            stale.unlink()

    conn = sqlite3.connect(str(out_path))
    conn.execute("PRAGMA journal_mode = DELETE")
    conn.execute("PRAGMA synchronous = OFF")
    conn.execute(
        "CREATE TABLE profile_vectors ("
        "id INTEGER PRIMARY KEY, "
        "scale REAL NOT NULL, "
        "vec BLOB NOT NULL, "
        "thin INTEGER NOT NULL)"
    )
    conn.execute(
        "CREATE VIRTUAL TABLE profile_fts USING fts5("
        "id UNINDEXED, premise, tone, dynamics, appeal, tokenize='porter unicode61')"
    )
    conn.execute("CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)")

    vec_rows = [
        (int(ids_all[i]), float(scales_all[i]), q_all[i].tobytes(), int(thin_map.get(int(ids_all[i]), 0)))
        for i in range(len(ids_all))
        if int(ids_all[i]) in thin_map
    ]
    conn.executemany("INSERT INTO profile_vectors VALUES (?, ?, ?, ?)", vec_rows)
    conn.executemany("INSERT INTO profile_fts VALUES (?, ?, ?, ?, ?)", fts_rows)

    thin_count = sum(r[3] for r in vec_rows)
    generated_at = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    meta_rows = [
        ("schemaVersion", "1"),
        ("generatedAt", generated_at),
        ("modelVersion", args.model_version),
        ("dimensions", str(args.dimensions)),
        ("itemCount", str(len(vec_rows))),
        ("thinCount", str(thin_count)),
    ]
    conn.executemany("INSERT INTO meta VALUES (?, ?)", meta_rows)
    conn.commit()
    conn.execute("VACUUM")
    conn.close()
    print(
        f"Wrote {out_path} ({out_path.stat().st_size / 1e6:.1f} MB, {len(vec_rows)} vectors, "
        f"{thin_count} thin) in {time.time() - t0:.1f}s",
        flush=True,
    )


if __name__ == "__main__":
    main()

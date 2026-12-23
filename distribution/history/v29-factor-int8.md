# v29: the reader factors held as int8 (2026-12-23)

Scripts and outputs are in `.artifacts/reco-nine/lane-lead/int8/` (local). Per-reader pages stay local.

## Result

**Shipped** (`EaseFactors`). The factor model of `v25-factor-model.md` costs memory: 40,000 vectors of 128 float16 values, mapped with the table's snapshot. They are now int8 with one scale a title. The snapshot goes from 23.3 to 18.3 MB and pages score the same.

The published `ease-table.db` and the compact download keep float16. The app rounds when it writes its snapshot (`EaseFactorRows.Round`), so files published before or after this work with either build.

## Pages

Tuning readers, held-out twin tables, `eval-library-dated.py` rows. The rounding was first tried on the table's file, then scored again with this code. Below is this code against the float16 pages of the harness at `185101cb5` plus the filter fields of `00ff64c72`.

| shelf | rows | float16 | startN@40 | `passed` | overlap | the same in the first 20 |
|---|---|---|---|---|---|---|
| `full`, live | 314 | 0.0685 | -0.0001 [-0.0004, +0.0003] | +0.0 [-0.0, +0.1] | 1.12 -0.00 [-0.01, +0.01] | 19.8 |
| `small`, live | 314 | 0.0595 | +0.0002 [+0.0000, +0.0004] | +0.1 [+0.0, +0.1] | 1.21 +0.00 [-0.00, +0.01] | 19.9 |
| `nodates`, live | 314 | 0.0508 | -0.0001 [-0.0004, +0.0002] | -0.0 [-0.1, +0.0] | 0.79 +0.00 [-0.00, +0.01] | 19.9 |
| `reads`, live | 314 | 0.0687 | +0.0001 [-0.0000, +0.0001] | -0.0 [-0.1, +0.0] | 1.06 -0.00 [-0.01, +0.01] | 19.8 |
| `full`, 2024 and 2026 | 800 | 0.1076 | -0.0001 [-0.0003, +0.0001] | -0.0 [-0.1, +0.1] | 0.90 -0.00 [-0.01, +0.00] | 19.8 |
| `small`, 2024 and 2026 | 800 | 0.1036 | -0.0001 [-0.0004, +0.0002] | -0.0 [-0.1, +0.1] | 1.10 -0.00 [-0.00, +0.00] | 19.9 |

Shares in points.

Nothing was chosen from these rows, so no confirm look was taken.

## Cost

The channel alone, `m2.db`, medians, float16 against int8. Two runs of each on a machine doing other work.

| | float16 | int8 |
|---|---|---|
| snapshot on disk, mapped | 23.3 MB | 18.3 MB |
| working set after loading the snapshot | +27.3 MB | +18.1 MB |
| working set after a request | +31.0 MB | +26.5 MB |
| private memory | +6.2 MB | +6.2 MB |
| load from the snapshot | 8.0 ms | 4.2 ms |
| a request, 500 seeds | 4.0 ms | 3.8 ms |
| a request, 2,000 seeds | 7.8 ms | 7.6 ms |
| memory allocated a request, 500 seeds | 37 KB | 36 KB |

With 20 seeds int8 looks slower in runs this short: a median of 1.7 to 3.2 ms against 1.7 to 1.8, and a 90th percentile of 3.8 to 4.2 against 2.0. That is code not yet compiled at the highest tier. With tiered compilation off (four pairs of runs, measured in review), int8 takes 1.25 ms and float16 1.6. So the first requests after a start cost a millisecond or two more, and later ones less.

In the running app, a copy of the 126-title demo library with the release files of 2026-12-23:

| | float16 | int8 |
|---|---|---|
| working set after 16 pages, five starts | 295 to 297 MB | 290 to 294 MB |
| pages of the table's file in memory | 22.2 MB | 17.4 MB |
| private memory | 103 MB | 104 MB |
| a whole-shelf page, two runs of 60 with the start order swapped | 82 and 81 ms | 83 and 80 ms |
| CPU of that page, median | 289 and 352 ms | 266 and 289 ms |

CPU is noisy: a first run of 40 pages had int8 higher, with means of 441 against 349 ms, and 184 against 136 behind a manhwa filter. The two later runs do not repeat that, and the changed step takes about 2 ms.

39 of the first 40 titles are the same there and 32 of them keep their place. "More like this" is identical. Discover Weekly shares 4 of 5 picks. A file left by a build with `MKCEASE4` shows a page without the channel until the daily job has fetched a new one.

Not measured: an ARM machine.

## How

- One scale a title: its largest value over 127 (`EmbeddingMath.Quantize`). A vector moves by 0.6% of its length in the median and 1.1% at most.
- Scoring rounds the shelf's own vector to 16 bits and sums whole numbers (`QuantizedDotShortSbyte`, as the vector index does). `EaseFactors.Score` keeps the 16-bit values small enough that 1,024 dimensions, the most a file may have, cannot overflow.
- `V'V` is computed from the rounded vectors, so the solve and the scores use the same model.
- The snapshot magic is `MKCEASE5`. No release and no published file has used `MKCEASE4`. A leftover one counts as missing and is fetched again.
- Left alone: int8 in the published file. It would take about 5 MB off `ease-table.db`, but it changes the format for the packer, the installer and the compact download.

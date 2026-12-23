# v21: running series in the reader table (2026-12-23)

Plan, scripts and grades are in `research/recommender/2026-12-23-nine-hours/` and `.artifacts/reco-nine/lane-table/` (local). Per-reader rows and pages stay local. Everything outside "Confirm look" is on tuning readers. Graded with the rolling library benchmark (`v20-library-benchmark.md`).

## Result

`build-ease-table.py --momentum 0.1` multiplies each title's column by ((readers in the middle of it + 1) / (readers who finished it + 1))^0.1. The engine, the ranker and the table's size stay as they are. The page-share table is rebuilt from the new pages.

Tuning readers, difference against the shipped engine, on the corrected benchmark rows. Live is the cutoff no crowd file has seen (2026-09-25, 314 rows), yearly the five from 2022 to 2026 (2,088 rows). First ten, `passed` and overlap in points.

| shelf | shipped startN@40 | startN@40 | no shared franchise or creator | out a year or more | a start in the first ten | `passed` | overlap |
|---|---|---|---|---|---|---|---|
| `full`, live | 0.0402 | +0.0153 [+0.0088, +0.0233] | +0.0141 [+0.0068, +0.0236] | +0.0134 [+0.0070, +0.0213] | +6.4 [+3.2, +9.6] | -0.7 [-1.2, -0.2] | +0.18 [+0.12, +0.25] |
| `full`, yearly | 0.0724 | +0.0130 [+0.0107, +0.0153] | +0.0107 [+0.0088, +0.0126] | +0.0081 [+0.0059, +0.0103] | +4.1 [+2.4, +5.9] | -0.2 [-0.5, +0.1] | +0.01 [-0.01, +0.03] |
| `small`, live | 0.0359 | +0.0069 [+0.0027, +0.0116] | +0.0072 [+0.0032, +0.0121] | +0.0050 [+0.0005, +0.0104] | +3.5 [+1.3, +6.1] | -0.7 [-1.1, -0.2] | +0.18 [+0.13, +0.24] |
| `small`, yearly | 0.0677 | +0.0086 [+0.0067, +0.0107] | +0.0081 [+0.0066, +0.0097] | +0.0054 [+0.0034, +0.0075] | +3.0 [+1.3, +4.7] | +0.1 [-0.2, +0.3] | +0.04 [+0.02, +0.06] |
| `reads`, live | 0.0403 | +0.0141 [+0.0077, +0.0220] | +0.0102 [+0.0040, +0.0175] | +0.0124 [+0.0063, +0.0200] | +3.5 [+1.3, +6.1] | -0.5 [-0.9, -0.2] | +0.14 [+0.09, +0.20] |
| `reads`, yearly | 0.0747 | +0.0128 [+0.0105, +0.0152] | +0.0104 [+0.0087, +0.0123] | +0.0091 [+0.0067, +0.0116] | +4.8 [+3.2, +6.3] | +0.2 [-0.0, +0.5] | +0.02 [+0.00, +0.04] |
| `nodates`, live | 0.0203 | +0.0105 [+0.0051, +0.0167] | +0.0092 [+0.0042, +0.0158] | +0.0093 [+0.0036, +0.0152] | +7.0 [+4.1, +10.2] | -0.7 [-1.3, -0.1] | +0.01 [-0.05, +0.07] |
| `nodates`, yearly | 0.0518 | +0.0116 [+0.0094, +0.0138] | +0.0084 [+0.0066, +0.0102] | +0.0096 [+0.0074, +0.0119] | +6.5 [+4.5, +8.5] | -0.4 [-0.7, -0.0] | -0.04 [-0.07, -0.01] |

Every shape gains on both. Overlap rises by 0.18 points on live `full`, which the gain pays for under the rule. With the old page-share table, as on an install that has only the new reader table, `full` gains +0.0142 [+0.0074, +0.0223] live and +0.0133 [+0.0110, +0.0158] yearly.

The arms below were compared on the rows from before that correction (live cutoff 2026-09-22, 316 rows). On those the same candidate gained +0.0160 live and +0.0131 yearly.

## Confirm look

Taken once, on readers nothing was tuned on: 1,582 readers and 4,504 rows yearly, 655 readers live. The rule was written before any of their pages was scored (`research/recommender/2026-12-23-nine-hours/CONFIRM-1.md`): startN@40 on `full` up by at least 0.002 with the interval above 0 on both sets, no other shelf below -0.002, `passed` up by at most 0.5 points and overlap by at most 0.3 (upper ends), and the same win for the new table beside the old page-share table. **Every point passed.**

| shelf | shipped startN@40 | startN@40 | no shared franchise or creator | surely out by the cutoff | a start in the first ten | `passed` | overlap |
|---|---|---|---|---|---|---|---|
| `full`, live | 0.0503 | +0.0060 [+0.0028, +0.0093] | +0.0051 [+0.0027, +0.0076] | +0.0053 [+0.0018, +0.0090] | +4.0 [+1.8, +6.3] | -0.7 [-1.0, -0.4] | +0.16 [+0.13, +0.20] |
| `full`, yearly | 0.0710 | +0.0102 [+0.0088, +0.0117] | +0.0092 [+0.0081, +0.0104] | +0.0069 [+0.0055, +0.0084] | +4.0 [+2.8, +5.1] | -0.3 [-0.5, -0.1] | +0.00 [-0.01, +0.02] |
| `small`, live | 0.0436 | +0.0036 [+0.0012, +0.0058] | +0.0043 [+0.0021, +0.0064] | +0.0024 [-0.0002, +0.0050] | +2.6 [+0.9, +4.4] | -1.0 [-1.3, -0.6] | +0.15 [+0.12, +0.19] |
| `small`, yearly | 0.0673 | +0.0073 [+0.0062, +0.0085] | +0.0078 [+0.0068, +0.0090] | +0.0043 [+0.0031, +0.0055] | +3.1 [+2.1, +4.1] | -0.0 [-0.2, +0.2] | +0.03 [+0.01, +0.04] |
| `reads`, live | 0.0522 | +0.0041 [+0.0014, +0.0069] | +0.0046 [+0.0023, +0.0070] | +0.0041 [+0.0008, +0.0076] | +3.8 [+1.7, +6.1] | -0.4 [-0.7, -0.2] | +0.14 [+0.10, +0.17] |
| `reads`, yearly | 0.0739 | +0.0095 [+0.0082, +0.0108] | +0.0085 [+0.0074, +0.0095] | +0.0063 [+0.0050, +0.0077] | +3.5 [+2.5, +4.5] | -0.0 [-0.2, +0.1] | +0.02 [+0.00, +0.03] |
| `nodates`, live | 0.0296 | +0.0104 [+0.0069, +0.0141] | +0.0072 [+0.0041, +0.0107] | +0.0104 [+0.0066, +0.0143] | +3.4 [+1.1, +5.6] | -1.5 [-2.0, -1.1] | +0.05 [+0.02, +0.08] |
| `nodates`, yearly | 0.0505 | +0.0094 [+0.0082, +0.0107] | +0.0081 [+0.0071, +0.0092] | +0.0086 [+0.0072, +0.0102] | +4.4 [+3.2, +5.6] | -0.3 [-0.5, -0.0] | -0.04 [-0.06, -0.02] |

With the old page-share table, `full`: +0.0053 [+0.0021, +0.0086] live and +0.0099 [+0.0085, +0.0114] yearly.

The gain is smaller here than on the tuning readers, most of all on live: +12% of the shipped score instead of +38%. Use these numbers. On live the overlap rise of 0.16 points is only just paid for under the rule (0.005 startN@40 for each 0.1 points after the first 0.05).

## It is not momentum

The option is named after the first idea, that people start what many are reading now. Most of the gain has another cause. A half-read list counts 0.5 as a target when the table is fitted, so every weight towards a series that is still running comes out too low. Running titles have a ratio about 150 times that of finished ones, so the power of 0.1 lifts them by 1.64.

EASE-only stand-in, startN@40 against the plain table (0.0380 live, 0.0666 yearly over five cutoffs):

| multiplier | live | yearly |
|---|---|---|
| ratio^0.1 | +0.0197 [+0.0138, +0.0265] | +0.0235 [+0.0204, +0.0267] |
| ratio shuffled within release year, type, status and popularity (two draws) | +0.0163, +0.0151 | +0.0180, +0.0160 |
| the average ratio of the title's status, nothing else | +0.0171 [+0.0105, +0.0244] | +0.0201 [+0.0171, +0.0233] |
| what year, type, status and popularity do not explain | -0.0020 [-0.0067, +0.0034] | -0.0004 [-0.0021, +0.0014] |
| divided by the title's average target value (1 finished, 0.5 half-read) | +0.0167 [+0.0110, +0.0235] | +0.0236 [+0.0204, +0.0268] |

In the engine on live, running titles times 1.5 gives +0.0133 and the target-value form +0.0135, against +0.0150 for the ratio. The ratio stays because it needs no catalogue status and does best.

"Running" in this record means MangaBaka's status today is releasing or on hiatus. `v20-library-benchmark.md` counts releasing only, so its 27% of the page and 55% of starts on live are 32% and 59% here.

The change also puts the pages where readers are. Share of running titles in the first 20, with the share without hiatus in brackets:

| | shipped | 0.1 | 0.1 with its page-share table | 0.15 | readers' starts |
|---|---|---|---|---|---|
| live | 32% (27%) | 56% (48%) | 54% (46%) | 65% (55%) | 59% (55%) |
| 2024 | 17% (14%) | 36% (30%) | 34% (28%) | 47% (39%) | 41% (34%) |

## Who loses

Starts of titles that have finished rank lower. In the engine at 0.1 with the rebuilt page-share table:

| | live | 2024 and 2026 |
|---|---|---|
| starts of running titles | +0.0281 [+0.0182, +0.0401] | +0.0377 [+0.0322, +0.0435] |
| starts of finished titles | -0.0030 [-0.0068, +0.0007] | -0.0074 [-0.0114, -0.0033] |
| all starts, third of shelves with the fewest running titles | +0.0216 [+0.0073, +0.0403] | +0.0144 [+0.0089, +0.0207] |
| all starts, third with the most | +0.0155 [+0.0073, +0.0259] | +0.0190 [+0.0139, +0.0246] |

Every third of the shelves gains overall. A multiplier in the table cannot tell readers of finished series from the others. That is work for the ranker. Setting the strength by seed (running seeds lift running titles more) moved along the same line as the strength itself.

The older equal-weight test (`library --next`, 1,000 tuning shelves a kind, no dates) says the same. readN@40 with the rebuilt page-share table, from `eval-decision.py`:

| shelves | shipped | 0.1 | by third (niche, middle, mainstream) |
|---|---|---|---|
| finished | 0.229 | 0.224 | -0.0063 [-0.0100, -0.0026], -0.0063 [-0.0098, -0.0029], -0.0023 [-0.0064, +0.0016] |
| in progress | 0.169 | 0.175 | +0.0101 [+0.0057, +0.0141], +0.0034 [-0.0009, +0.0077], +0.0051 [-0.0004, +0.0108] |
| both | | +0.0006 [-0.0012, +0.0023] | |

Its strict rule rejects the change: no pooled gain, all three finished thirds down, overlap up 0.20 points on in-progress shelves. Finished shelves with many titles lose most, -0.0113 [-0.0145, -0.0079].

## Accuracy against sameness

Every form trades the two along one line. Engine, live, against the shipped table, overlap in points:

| arm | startN@40 | overlap |
|---|---|---|
| 0.1 | +0.0150 [+0.0086, +0.0225] | +0.19 [+0.12, +0.26] |
| 0.15 | +0.0172 [+0.0103, +0.0250] | +0.37 [+0.28, +0.47] |
| 0.1, which 100 weights stay is decided before the multiplier | +0.0110 [+0.0061, +0.0178] | +0.11 [+0.06, +0.16] |
| 0.2, same | +0.0164 [+0.0100, +0.0243] | +0.31 [+0.22, +0.40] |
| 0.1, page-share table rebuilt | +0.0160 [+0.0099, +0.0234] | +0.18 [+0.11, +0.24] |
| the same, `commonweight` 5 | +0.0151 [+0.0096, +0.0216] | +0.16 [+0.10, +0.22] |
| the same, `commonweight` 6 | +0.0160 [+0.0106, +0.0224] | +0.14 [+0.08, +0.20] |
| 0.15, page-share table of 0.1 | +0.0176 [+0.0107, +0.0255] | +0.34 [+0.25, +0.43] |

0.15 breaks the 0.3 point limit on overlap. The rebuilt page-share table takes back almost none of the rise. Weight 6 takes back 0.04 points more, also at the yearly cutoffs, and costs up to 0.0006 there. That is too little to change an app default for, so it stays at 4. At the 2024 and 2026 cutoffs overlap rises by only 0.05 points at 0.1 and by 0.16 at 0.15.

Also tried in the stand-in, none better: the multiplier on positive weights only, a cap at 1.1, 1.2 or 1.35, smoothing by 5, 20 or 50 readers (less gain, more famous titles), popularity damping of 0.4 to 0.5 beside it, damping by finished lists only (as accurate as 0.15 to 0.2, overlap +2.2 points).

## Other table settings

Stand-in, against 0.1 at the shipped settings. None gains 0.002 on live and yearly.

| setting | live | yearly | note |
|---|---|---|---|
| CURRENT 0.75 | -0.0015 | +0.0010 | |
| CURRENT 1 | -0.0001 | -0.0007 | |
| CURRENT 0.25 | -0.0145 | -0.0116 | |
| PAUSED 0.5 as well | -0.0002 | +0.0004 | |
| rereads as finished | +0.0006 | +0.0002 | |
| readers from 150 entries | -0.0009 | +0.0009 | |
| from 150, long lists damped (0.5) | -0.0018 | +0.0026 | famous titles +2.5 and +4.1 points |
| from 300, long lists damped (0.3) | +0.0013 | +0.0026 | famous titles +2.1 and +2.8 points |
| separate targets with CURRENT 1 (against no multiplier) | +0.0116 | +0.0181 | worse than the multiplier |

L2 of 100 or 1,000, 40,000 titles and catalogue popularity ranks from 3 to 12 months back were tried by the lead in the same stand-in and gain nothing either.

## Age of the table

The lists were fetched by 2026-09-21. Stand-in, 0.1 against the plain table, by the month of the start:

| starts | gain |
|---|---|
| 22 September to 10 October | +0.0199 [+0.0105, +0.0320] |
| 11 to 31 October | +0.0178 [+0.0066, +0.0305] |
| November | +0.0145 [+0.0063, +0.0234] |
| 1 to 17 December | +0.0122 [+0.0020, +0.0221] |

The points fall by about 40% in three months, but the intervals overlap, so a fade is likely and not shown. A gain is left at three months. Later than that is unknown.

## What else reads the table

- `RecommendationService`: whole-shelf pages, also without the ranker, and rows made from two or more chosen series (Recent activity, Side interests, weekly focus, custom rails), which use the blend. Without the ranker the table changes little on live: +0.0009 [-0.0011, +0.0028] on `full`, +0.0026 [+0.0002, +0.0052] on `small`, overlap up 0.03 and 0.06 points. The small rows were not graded on their own.
- `SimilarSeriesService` and `RabbitHoleService` pass `ease: false`. One seed never reads it (`EaseTuning.MinSeeds` 2). MangaUpdates human pairs, 400 tuning requests: one seed identical, three seeds -0.0015 [-0.0090, +0.0059] nDCG@40.
- The taste vectors are a separate file. Nothing in them comes from this table.
- The card line "Readers who finished X also finished this" comes from the co-read graph. `AttributeEase` would write it from this table too, but only for one fitted on finished lists alone (`EaseTable.CompletionOnly`), which this is not.
- The scorer divides by the best candidate, so the size of the multiplier does not matter, only its spread.

## Building it

The same command without `--momentum` rebuilds the shipped fold-0 table exactly: 2,000,000 rows, no difference. A full build took 60 seconds and 2.9 GB. It passes `graph-artifact.cs ease`, and `EaseInstaller` installs and loads both of its downloads (table and compact). Rows, disk (12.4 MB snapshot) and memory stay the same. The format stays 2: v0.41.0 and older poll another tag and never see it.

Run from the repository root in PowerShell, with these set:

- `$out`: an empty folder, absolute path.
- `$cfg`: a config dir with the published crowd artifacts, built from every reader.
- `$model`: the ranker model inside the published `ranker.db`, as `train_final_xfit.py` exported it.

The table build and the packing of `ease` were run on every reader. The page steps for every reader, the bundle and the publish were not.

```powershell
New-Item -ItemType Directory -Force "$out\publish", "$out\COMPLETED", "$out\CURRENT"
$work = "$PWD\.artifacts\coread-graph.db"; $ease = "$out\publish\ease-table.db"

# 1. The table
python distribution/build-ease-table.py --work $work --dump .simulated/mangabaka.db `
  --statuses COMPLETED,CURRENT=0.5 --momentum 0.1 --out $ease

# 2. Pages for each engine, without a page-share penalty
$env:MAKI_CONFIG_DIR = $cfg; $env:MAKI_SHARED_DUMP_DIR = "$PWD\.simulated"
foreach ($st in 'COMPLETED', 'CURRENT') {
  $env:MAKI_ARTIFACTS_DIR = "$out\$st"
  dotnet run -c Release distribution/eval-reco-labels.cs -- library --work $work --ease $ease `
    --split all --shelf-status $st --requests 3000 --limit 40 --app-parity --next --build-pages --dump-picks "$out\$st\eval" `
    'feel:commonweight=0' 'text:feelvectors=false,commonweight=0' "ranker:ranker=$model,rankerlanes=false,commonweight=0"
}

# 3. One page-share table for each engine. The ranker holds the reserve out on purpose, so its pages need the extra switch.
python distribution/build-page-share.py --picks "$out\COMPLETED\eval\picks-feel-library.tsv" --picks "$out\CURRENT\eval\picks-feel-library.tsv" `
  --combine max --out "$out\publish\page-share-feel.db"
python distribution/build-page-share.py --picks "$out\COMPLETED\eval\picks-text-library.tsv" --picks "$out\CURRENT\eval\picks-text-library.tsv" `
  --combine max --out "$out\publish\page-share.db"
python distribution/build-page-share.py --picks "$out\COMPLETED\eval\picks-ranker-library.tsv" --picks "$out\CURRENT\eval\picks-ranker-library.tsv" `
  --combine max --allow-reserved-ranker --out "$out\page-share-ranker.db"

# 4. The ranker bundle: the installed model with its new page-share table
dotnet run -c Release distribution/pack-ranker.cs -- build --model $model --page-share "$out\page-share-ranker.db" `
  --out "$out\publish\ranker.db" --requires-mixed-ease true

# 5. Pack and check. Add -Publish to upload.
./distribution/publish-graph.ps1 -Graph ease -SkipExport -ArtifactsDir "$out\publish"
./distribution/publish-graph.ps1 -Graph pagesharefeel -ArtifactsDir "$out\publish"
./distribution/publish-graph.ps1 -Graph pageshare -ArtifactsDir "$out\publish"
./distribution/publish-graph.ps1 -Graph ranker -ArtifactsDir "$out\publish"
```

`ease` needs `-SkipExport`: without it the script fits a new table, and the pages of step 2 would belong to another one. The other three are always packed as they stand. Check that the `ease` run prints `momentum   : 0.1`. Publish all four together. An install that has the new table and still the old page-share table is fine: that is the "old page-share table" line under "Confirm look".

## The ranker was not retrained

The ranker reads the table's score, and the rule was that a change to anything it reads needs a retrained model. This change ships with the installed ranker, because the confirm look graded that pair: the shipped ranker, unchanged, on the new table, against the same ranker on the old table. startN@40 rose on every shelf, live and yearly, with the old and with the rebuilt page-share table. Both tables in that look were fitted without the readers it graded. The published table is the same recipe fitted on every reader. A retrained ranker would be another candidate with its own confirm look.

The rule is now: a change to a ranker input ships with a retrained ranker, or with the installed one when that exact pair passed a confirm look. The page-share tables and the bundle are rebuilt either way, because they are made from the engine's pages and those change.

## Limits

- Status is today's. At the yearly cutoffs it knows which series went on running, so read the split by status on live first.
- A start counts only with a start date. Finished series marked as read in one go often have none, so the benchmark may see too few starts of finished titles, which favours this change.
- The table's own fit has seen some of the reading at the yearly cutoffs. Live has not been seen by any crowd file.
- The ranker has not seen the new table in training. No page judge was run.

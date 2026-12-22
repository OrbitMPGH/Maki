# v14: linked trackers' manga lists as reading evidence (2026-12-22)

Working files: `.artifacts/reco-tracker-lists/` (scripts, requests, picks). Requests and per-reader pages stay local; only aggregates are here. Dev readers only (`dated_split(...) == 'dev'`). The confirm side and the reserve were not read, there was no paid judge, and nothing was trained. In the app it is off until a reader turns it on for a tracker.

## Result

A tracker list is worth using, in two ways that add up: read titles leave the page, and read titles become seeds. startN@40, engine and weights as shipped after v13:

| 935 readers with 60 or more dated reads | library is a random 20 | library is the newest 20 |
|---|---|---|
| library only | 0.0344 | 0.0615 |
| list only excludes | 0.0504, +0.0160 [+0.0137, +0.0185] | 0.0806 |
| list excludes and seeds | 0.0859, +0.0515 [+0.0453, +0.0582] | 0.0859, +0.0243 [+0.0203, +0.0286] |
| seeding, on top of excluding | +0.0355 [+0.0298, +0.0413] | +0.0052 [+0.0019, +0.0086] |
| a start in the first ten | 29.2% to 53.6% | 43.0% to 53.6% |
| already-read picks in 40 | 10.67 to 0 | 8.80 to 0 |
| already-read picks in 10 | 3.25 to 0 | 2.68 to 0 |

The random 20 is a library that says nothing about recent reading, the newest 20 one that is kept up to date. For the second, almost all of the gain is the exclusion: seeding adds little, and starts on new titles drop slightly (`startn_new40` -0.0037 [-0.0063, -0.0011]).

**How it was made fair.** A reader's dated list is split into a small library and a hidden rest that plays the tracker. Every arm of a reader is graded against the same later starts. Hidden titles were read before the cut, so none is a target in any arm; an arm that shows one wastes a slot, which is the cost being measured.

## Unread titles in the library, and the cap

Tracker reading adds weight to one side of the shelf. `ForShelf` keeps the total weight of the read titles, so 1,000 tracker titles would add the weight of 1,000 reads and leave a library's unread titles with almost none. `TasteWeights.ReadTotal` therefore limits the total to `min(library + tracker, max(library, unread seeds, 20))`.

320 readers with 100 or more dated reads. The library is 20 dated titles and 60 that stand in for unread ones (read, but with the date hidden). Reads are excluded in every arm, so this table is about seeding alone.

| arm | startN@40 | against the library |
|---|---|---|
| library only | 0.0589 | |
| tracker dates on library titles only | 0.0728 | +0.0139 [+0.0085, +0.0199] |
| tracker titles too, no cap | 0.0836 | +0.0246 [+0.0182, +0.0314] |
| tracker titles too, with the cap (built) | 0.0780 | +0.0190 [+0.0130, +0.0253] |

The cap costs 0.0056 [0.0026, 0.0087], about a quarter of the gain. The test is biased against it: the 60 stand-ins are really older reads, so weight on them is worth less than weight on titles someone added and means to read. No dataset we have holds real unread shelves. It is an owner choice.

## One title holding the page

A fresh tracker date can fade a library that was paused for years, and one series then holds most of the read weight. `TasteTuning.ShelfMaxShare` limits a title to a quarter of it (with fewer than eight read titles, twice an even share) when a list takes part. In the capped arm above a title went over a quarter for 2.2% of readers, so it rarely matters on these long lists. It is there for short, old libraries, which unit tests cover. Rerun on the final code, the capped arm scores the same 0.0780.

## Undated entries

MangaUpdates has no read dates and other lists are often filled in on one day. Adding a reader's older reads without dates to their 20 newest:

| | change |
|---|---|
| startN@40 | -0.0007 [-0.0051, +0.0038] |
| starts on new titles | -0.0079 [-0.0111, -0.0048] |
| `passed` (higher is worse) | +2.42 pp [+1.58, +3.21] |

So once there are 20 dated reads, undated titles only exclude (`TrackerListPolicy.EnoughDatedReads`). Below that they seed. A day shared by 10 or more entries counts as undated; that number is a judgement and was not tested.

## Page time

Mean time for one `GetSimilarAsync` over 60 requests, on a machine that was also training: 141 ms with 20 seeds, 204 ms with 300. `TrackerListPolicy.MaxSeeds` stops tracker-only seeds at 300, the ones with the most weight first, then the newest. Reading the stored rows from the database is not in these numbers.

## What the trackers provide

From their public documentation and our clients.

| tracker | score | chapters read | total chapters | start | finish | last progress | last edit |
|---|---|---|---|---|---|---|---|
| AniList | yes | yes | yes | full dates | full dates | no | yes |
| MyAnimeList | yes | yes | yes | yes | full dates | no | yes |
| Kitsu | yes | yes | yes | yes | yes | yes | yes |
| MangaBaka | yes | yes | yes | yes | yes | no | yes |
| MangaUpdates | yes | yes | no | no | no | no | no |

An edit date moves for a score or a note too, so it counts as a read date only for titles still being read or on hold.

## What is stored

`MangaListSignals` in `maki.db`, one row per listed title a reader started, finished, paused or dropped: user, tracker, the tracker's id, the MangaBaka id, status, score, chapters read, total chapters, last read day and when the row was written. No titles, notes or planned entries. **Backups of the config directory contain the table.** Logs carry counts, and the type of an error. Switching the source off or unlinking deletes that tracker's rows.

## Harness

The jsonl requests take three more id lists: `unread` (a seed without reading), `tracker` (a seed that comes from the tracker) and `undated`. `datecap=true` on a variant turns on the total cap and the one-title limit. It applies the limit to every request in the run, including ones without a `tracker` list, where the app would not, so take the library-only arm from a run without it (0.0589, against 0.0582 with it).

## Live check

2026-12-22, one real MangaBaka list of under 100 titles, read into a private copy of a config directory with no background jobs. A request filter let nothing out but `GET /v2/my/library`.

- Every title matched the catalogue and nearly all got a date.
- Already-read titles left the page, no owned title came back, and list titles outside the library joined the seeds.
- A second read changed no rows. Read right after the first it met a 429, waited and finished.
- Switched off, no request went out, the stored rows were gone and the page was the same as before.

## Not checked

- A live sync with AniList, MyAnimeList, Kitsu or MangaUpdates, and a list of more than 100 titles, so paging and matching by another service's ids were not seen live.
- Whether an edit date on a real list stands for reading. The guard against Maki's own edits covers titles still in the library, not ones removed since or pushed by another Maki install.
- The confirm side.
- Real unread titles, scores (the dated lists have none in these arms), dropped titles, the shared-day rule.
- Discover Weekly, which can now pick a tracker title as a focus seed.

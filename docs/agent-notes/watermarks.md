# Watermark removal

Area notes: past decisions, rejected approaches, measured reasons and hazards. Nothing loads this file automatically; grep it before changing the area. Where it disagrees with the code, the code wins: fix the note in the same change.

Covers: `src/Maki.Core/Images/Watermarks/**`, `src/Maki.Core/Entities/Watermarks.cs`, `src/Maki.Api/Services/Watermarks/**`, `src/Maki.Api/WatermarkModels/**`, `tests/Maki.Core.Tests/WatermarkTests.cs`, `tests/Maki.Api.Tests/WatermarkPagesTests.cs`

Admin switch `library.watermarks.remove` (Settings > Library > Watermarks). `WatermarkScanWorker` searches every chapter file once and stores where the marks are (`WatermarkScans.Hits`, `page:x:y:w:h;...`); `WatermarkPages` takes them out as pages are served and before the upscaler reads them (`UpscaleWorker.ReadAsync`). Files on disk are never written. The benchmark, the training code and every measurement: git-ignored `research/watermarks/2026-12-25-eval/` in the main checkout, data in `X:/MakiModel/watermarks/`.

## Method (version 3: three networks)

- **Finding.** `WatermarkNet.FindAsync` shows the page 768 px wide (a two-page spread at twice that) to a detector in 1024 px tiles that share 128 px. It gives two maps at a quarter of that size: is this cell part of a mark, and is it the mark's ink. `WatermarkMap` turns them into boxes with a score and a `Look` (the ink map at 32 x 8).
- **Deciding.** One page says little: art, sound effects and in-story signs look like marks. `WatermarkFilter` decides over the whole file, because a site stamps the same mark on many pages. A find's score gains from finds on other pages with the same look, or in the same place at the same size. Its constants were chosen on the known sites and the clean chapters only.
- **Removing.** The restorer (a blind U-Net) gets the mark's box and 72 px of page round it, brings back art that shows through, and says which pixels are hidden wholly. The filler (Hayai Inpaint Nano, 512 px squares) paints those, and every changed pixel on flat ground (`AddFlat`), from what surrounds them. Neither is enough alone: the restorer leaves grey blotches under solid badges and a faint ghost on flat ground, the filler redraws art that was still visible.
- **Version 2 (learn each series' stamp by repetition, then invert the opacity) was dropped, do not rebuild it.** On the benchmark it found one site of 17. It needed the same see-through stamp alone on flat white in one column; real marks move, rotate, change size and opacity, and are often solid badges.
- The detector and the restorer are trained on synthetic marks over clean pages; the detector also on real marks of sites that are listed as known in the benchmark. Marks of the held-out sites (`score.HELD`) must never enter training, or the benchmark says nothing about sites nobody has seen.
- Rejected for finding: OCR for site names (faint, stylised and picture marks have no text), learning from repetition alone, one score threshold per page. Rejected for removal: LaMa and MI-GAN (3 to 10 times slower than the filler and no better), any inpainter over the whole box (redraws visible art), networks trained for photo watermarks (no licence).
- `wmbench3/` in the research folder runs this code over the benchmark. Python and C# resize differently, so scores differ (standard deviation 0.08); quote the C# figures.

## Serving

- Every page URL version goes through `ReaderController.PageVersion`, which appends `WatermarkPages.Suffix` (empty unless the switch is on and the file has a current scan with hits). Manifest, page cache control, credits, chapter versions and the enhanced ETag must all use it, or browsers keep a marked page for a year and offline copies never look stale.
- A cleaned page is WebP q92 whatever the source format (JPEG q92 past `ImageCodec.MaxWebpEdge`), JPEG XL included. PDF pages and pages with transparency are served as they are (the scan never marks them; none of 1,668 sampled library pages had transparency). A tall strip decodes only the rows round its marks (`Raster.EditBandsEncoded`).
- The page action reads `WatermarkPages.Current` once and takes the version, the ETag, the cache header and the cleaning from that one read; a scan landing mid-request must not pair old bytes with a new version.
- The upscale cache key carries the watermark state (`UpscaleWorkKey.Marks`, the `WatermarkPages.Suffix` read once per request, part of the file name), so the enhanced page's ETag and the bytes found under it always come from the same scan, restarts included. `UpscaleWorker` notes the state it read the page under (a decode ahead carries its own) and drops the page as `Abandoned` when it is not the key's. Flipping the switch, and rescanning a file whose hits changed, still delete that file's upscaled pages (`UpscaleCache.RemoveFilesAsync`), which no key reaches any more.
- The networks load on first use and are unloaded by `ArtifactIdleUnloadJob` once nothing used them for 15 minutes (`WatermarkNet.ReleaseIfIdle`, never with `MAKI_ARTIFACT_IDLE_MINUTES=0`). A missing or broken model stops the scan instead of storing empty answers (`IWatermarkNet.Available`).
- Bump `WatermarkScanWorker.Version` when a model, `WatermarkMap` or `WatermarkFilter` changes what is found; every file is searched again.

## Scan worker

- `Dirty` counts only files a chapter of their own series reads from, the same set `PassAsync` scans; a series still dirty after a pass is kept out of the pick for an hour, so nothing spins (an unlinked file once did).
- Pages are read with `ReaderArchiveCache.OpenPageUnmarkedAsync`, as the credit scan does, or every file scanned holds its page conversion for `ReadingQuiet`. A read failure throws, so the file is not stored as searched.
- Before every page read the pass waits (`QuietAsync`) while a reader was served a page in the last 10 s, an artifact build holds `ArtifactBuildGate`, a headless browser runs (unless `MAKI_BROWSER_IDLE_MINUTES=0`), page conversion works, the upscaler has foreground, background or running work, or the credit scan is on a series: the credit scan's signals plus the credit scan itself. Turning the switch off ends a running pass at its next page (`QuietAsync`), also during such a wait. The switch is stored and applied in `SetEnabledAsync` under one lock, and its upscale purge never takes the request's token.
- A scan is keyed by the file's size, as the credit scan's is: a replacement of exactly the same size keeps the old hits.
- The detector is given a page scaled while it is decoded (`Raster.DecodeScaledNative`), so a JPEG or WebP never exists at full size. The decode takes `ImageWorkGate`; the network runs outside it, on one thread.

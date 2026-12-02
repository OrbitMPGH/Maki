---
paths:
  - "src/Maki.Core/Images/Watermarks/**"
  - "src/Maki.Core/Entities/Watermarks.cs"
  - "src/Maki.Api/Services/Watermarks/**"
  - "tests/Maki.Core.Tests/WatermarkTests.cs"
  - "tests/Maki.Api.Tests/WatermarkPagesTests.cs"
---

# Watermark removal

Admin switch `library.watermarks.remove` (Settings > Library > Watermarks). `WatermarkScanWorker` learns each series' stamps and stores where they sit per chapter file (`WatermarkStamps`, `WatermarkScans`, `WatermarkLearnings`); `WatermarkPages` takes them out as pages are served and before the upscaler reads them (`UpscaleWorker.ReadAsync`). Files on disk are never written. Research, measurements and the Python reference: git-ignored `research/watermarks/` in the main checkout.

## Method (Maki.Core/Images/Watermarks)

- `WatermarkRemover` is a port of the research's "Astra" method: YUV inverse with the chroma solved on the 4:2:0 samples (libwebp matrices, fancy upsampling), a declip step, then a noise-aware non-local means inside the stamp only. Parity with the Python on 15 held-out MANGAREST marks was exact (max 1 grey level). Two steps were added after it: `SettleChroma` (magenta streaks on thin dark lines under red letter edges) and `RestoreGrain` (synthetic grain where the surroundings are grainy and directionless; never copied tiles, which made mosaics of trees and windows, and never on lines or patterns, gated by structure-tensor coherence).
- A crop must start on the codec's 2x2 chroma grid: `Remove` grows the box by a row or column (`WatermarkTemplate.Shifted`) for a stamp at an odd position, and cuts it at the page edge (`Crop`). Most MANGAREST marks sit 6 px from the top of a strip, so the box always runs off the page there.
- `WatermarkLearner.Discover` finds a stamp by repetition: the same small shape alone on white (or black), same column, on at least 6% of pages and on two pages of one chapter. A shape seen once a chapter is a repeated credits or end card (a title word, a QR code corner); on the owner's library those took both fit slots in nearly every series. Page numbers still pass and fail the fit, which is harmless. The seed box is the union of the white and black looks, since parts can show over one background only (a white fill over white).
- `WatermarkLearner.Fit` regresses Y = k B + d per pixel over copies on flat or plane backgrounds. **Alignment is the whole game**: copies over two brightnesses fit any relative offset perfectly, so the misfit cannot pick it. Far-background copies are placed where the opacity they imply against the reference group is smoothest (a 1 px shift turns letter edges into ridges: p95 opacity 0.69 against the true 0.47). Do not go back to aligning by misfit alone. Brightness bins are weighted by 1/sqrt(count), not 1/count: one mid-tone copy with a bad background otherwise dominates.
- `WatermarkFinder`: half-resolution then full gradient NCC in the learned column, then the physics check. The energy drop is unreliable at opacity 0.45 over busy art (the inverse amplifies the art's own edges), so a correlation of 0.45 passes alone; measured 0.51 on the weakest real mark and 0.17 on the strongest of 481 clean pages.
- Stamps more opaque than 0.85 are not kept (`WatermarkScanWorker.MaxOpacity`): nothing under them to recover. LaMa-style inpainting for those is not built.

## Serving

- Every page URL version goes through `ReaderController.PageVersion`, which appends `WatermarkPages.Suffix` (empty unless the switch is on and the file has a current scan with hits). Manifest, page cache control, credits, chapter versions and the enhanced ETag must all use it, or browsers keep a marked page for a year and offline copies never look stale.
- A cleaned page is WebP q92 whatever the source format (JPEG q92 past `ImageCodec.MaxWebpEdge`); JPEG XL and PDF pages, and pages with transparency, are served as they are (the scan never marks a page with alpha).
- The page action reads `WatermarkPages.Current` once and takes the version, the ETag, the cache header and the cleaning from that one read; a scan landing mid-request must not pair old bytes with a new version.
- The upscale cache key does not carry the watermark state. Flipping the switch, and rescanning a file whose hits changed, delete that file's upscaled pages (`UpscaleCache.RemoveFilesAsync`). A page already running then would put the old look back, so `UpscaleWorker` notes the state (`WatermarkPages.Suffix`) it read the page under (a decode ahead carries its own) and checks it before and after the cache write, dropping the page as `Abandoned` when it moved. The state changes before the delete runs, so one of the two always catches it.
- Templates `WatermarkPages` loaded to clean pages (about half a megabyte a stamp) are dropped by `ArtifactIdleUnloadJob` once no page was cleaned for 15 minutes (`ForgetTemplatesIfIdle`, never with `MAKI_ARTIFACT_IDLE_MINUTES=0`); the next cleaned page reads them again.
- Bump `WatermarkScanWorker.Version` when learning or detection changes what they find; every series is searched again.

## Scan worker

- `Dirty` counts only files a chapter of their own series reads from, the same set `PassAsync` scans; a series still dirty after a pass is kept out of the pick for an hour, so nothing spins (an unlinked file once did).
- Pages are read with `ReaderArchiveCache.OpenPageUnmarkedAsync`, as the credit scan does, or every file scanned holds its page conversion for `ReadingQuiet`. A read failure while finding throws, so the file is not stored as searched; learning skips the page instead.
- Before every page read the pass waits (`QuietAsync`) while a reader was served a page in the last 10 s, an artifact build holds `ArtifactBuildGate`, a headless browser runs (unless `MAKI_BROWSER_IDLE_MINUTES=0`), page conversion works, the upscaler has foreground, background or running work, or the credit scan is on a series: the credit scan's signals plus the credit scan itself. Turning the switch off ends a running pass at its next page (`QuietAsync`), also during such a wait. The switch is stored and applied in `SetEnabledAsync` under one lock, and its upscale purge never takes the request's token.
- A learning sample keeps only which pages it took, never their bytes: discovery reads them in turn (at most `MaxSampleBytes` in all; do not lower it, webtoon strips need it), and each fit reads its width's pages again, one at a time, with the quiet check before each read. Each decode takes `ImageWorkGate`. Nothing per page outlives a quiet wait: the enumerators drop the last page's bytes and pixels after handing it over, and discovery's per-pixel arrays (`WatermarkLearner.Scratch`, about 7 bytes a pixel of the largest page) are released before the wait starts, since the wait is for heavier work.
- The search decodes only the columns its finders for the page's width read (`Raster.DecodeColumns`, `WatermarkFinder.ColumnsRead`: the learned column, `Tolerance`, and the physics check's 4 px margin, which is wider than the search strip's). The finder mirrors at the whole page's sides, and the 300 px width check and `ImageWorkGate.Weigh` take the whole page. The hits must stay exactly a whole-page decode's: `WatermarkTests` checks that with stamps flush with either side, and `WatermarkPagesTests` checks it through the worker. Widen `ColumnsRead` whenever `Find` or `Physics` reads further out.
- A scan is keyed by the file's size, as the credit scan's is: a replacement of exactly the same size keeps the old hits.
- Stamps are learned only while a series has none. A series that later changes aggregator or page width does not learn the new stamp until `Version` is bumped.

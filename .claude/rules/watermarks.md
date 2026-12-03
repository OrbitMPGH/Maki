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
- The upscale cache key carries the watermark state (`UpscaleWorkKey.Marks`, the `WatermarkPages.Suffix` read once per request, part of the file name), so the enhanced page's ETag and the bytes found under it always come from the same scan, restarts included. `UpscaleWorker` notes the state it read the page under (a decode ahead carries its own) and drops the page as `Abandoned` when it is not the key's. Flipping the switch, and rescanning a file whose hits changed, still delete that file's upscaled pages (`UpscaleCache.RemoveFilesAsync`), which no key reaches any more.
- Bump `WatermarkScanWorker.Version` when learning or detection changes what they find; every series is searched again.

## Scan worker

- `Dirty` counts only files a chapter of their own series reads from, the same set `PassAsync` scans; a series still dirty after a pass is kept out of the pick for an hour, so nothing spins (an unlinked file once did).
- Pages are read with `ReaderArchiveCache.OpenPageUnmarkedAsync`, as the credit scan does, or every file scanned holds its page conversion for `ReadingQuiet`. A read failure while finding throws, so the file is not stored as searched; learning skips the page instead.
- Turning the switch off ends a running pass at its next page (`QuietAsync`). The switch is stored and applied in `SetEnabledAsync` under one lock, and its upscale purge never takes the request's token.
- A learning sample holds at most `MaxSampleBytes`, and each decode in it takes `ImageWorkGate`.
- A scan is keyed by the file's size, as the credit scan's is: a replacement of exactly the same size keeps the old hits.
- Learning stamps deletes the series' scans so every file is searched again, and drops their hits from `WatermarkPages` (`Forget`) so an interrupted pass serves none of them. Unreadable files get their empty answer after that reset, or it would delete them and keep the series due.
- Stamps are learned only while a series has none. A series that later changes aggregator or page width does not learn the new stamp until `Version` is bumped.

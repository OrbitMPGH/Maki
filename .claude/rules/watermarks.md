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
- `WatermarkLearner.Discover` finds a stamp by repetition: the same small shape alone on white (or black), same column, on at least 6% of pages. The seed box is the union of the white and black looks, since parts can show over one background only (a white fill over white).
- `WatermarkLearner.Fit` regresses Y = k B + d per pixel over copies on flat or plane backgrounds. **Alignment is the whole game**: copies over two brightnesses fit any relative offset perfectly, so the misfit cannot pick it. Far-background copies are placed where the opacity they imply against the reference group is smoothest (a 1 px shift turns letter edges into ridges: p95 opacity 0.69 against the true 0.47). Do not go back to aligning by misfit alone. Brightness bins are weighted by 1/sqrt(count), not 1/count: one mid-tone copy with a bad background otherwise dominates.
- `WatermarkFinder`: half-resolution then full gradient NCC in the learned column, then the physics check. The energy drop is unreliable at opacity 0.45 over busy art (the inverse amplifies the art's own edges), so a correlation of 0.45 passes alone; measured 0.51 on the weakest real mark and 0.17 on the strongest of 481 clean pages.
- Stamps more opaque than 0.85 are not kept (`WatermarkScanWorker.MaxOpacity`): nothing under them to recover. LaMa-style inpainting for those is not built.

## Serving

- Every page URL version goes through `ReaderController.PageVersion`, which appends `WatermarkPages.Suffix` (empty unless the switch is on and the file has a current scan with hits). Manifest, page cache control, credits, chapter versions and the enhanced ETag must all use it, or browsers keep a marked page for a year and offline copies never look stale.
- A cleaned page is WebP q92 whatever the source format; JPEG XL and PDF pages are served as they are.
- The upscale cache key does not carry the watermark state. Flipping the switch, and rescanning a file whose hits changed, delete that file's upscaled pages (`UpscaleCache.RemoveFilesAsync`).
- Bump `WatermarkScanWorker.Version` when learning or detection changes what they find; every series is searched again.

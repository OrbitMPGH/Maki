---
type: improvement
section: Library
---
Remove aggregator watermarks now finds far more of them: solid badges, marks that move or change size from page to page, and marks on JPEG XL pages. It also finds marks of sites it was never shown. When a chapter has the same mark on three pages or more, Maki works out the mark's own colours and how see-through it is, so the art under it comes back almost as drawn. What a solid badge hides is painted from what surrounds it, and that can still look smudged.

If the switch is on, every chapter file is searched again after the update, in the background. Finding marks takes more processor time than before, and a page with a mark opens a little slower the first time.

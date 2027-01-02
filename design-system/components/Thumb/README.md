# Thumb

The small cover for rows, lists and tables: 2:3, one corner radius per size, the cover rim as an inset 1px line, and a brand-tinted tile when there is no cover. Poster-sized covers use `CoverCard`.

| Size | Width | Radius |
| --- | --- | --- |
| `sm` | 24px | `radius-xs` |
| `md` (default) | 32px | `radius-control` |
| `lg` | 48px | `radius-thumb` |

A cover with a title beside it is a `SeriesLine`, which brings the `Thumb` itself. `width` overrides the size's width in px; the ratio and the radius stay. The rim is drawn over the image by a pseudo-element, so a cover with a pale edge still has a boundary on a light theme. A missing or broken cover shows the brand tile (`brand` mixed into `app-bg`), the same tile the cover fallback swaps in.

**The consumer provides:** `src` (or nothing for the tile), `alt` (empty when the title sits beside it), `size`, and optionally `width` and `thumbHash`. A `thumbHash` (the dump's base64 ThumbHash) is drawn blurred behind the cover until the image loads.

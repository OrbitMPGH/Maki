# ProgressBar

The one bar for progress and shares, on every page. Its colour says what it measures and nothing else:

- `read`: what you have read, in the accent, also when everything is read. On a cover the unread chapters on disk follow in a pale accent.
- `disk`: what is on disk, green from the first file. Wanted chapters follow in a pale amber.
- `waiting`: something wanted and not here yet, amber.
- `working`: something running now, blue with moving stripes. Without a count yet (`value` null) it sweeps.
- `share`: a part of something nobody has to act on, neutral.

A `tone` (`danger`, `warn`, `anime`) outranks the kind. The length is always value over max, never scaled to the best row and never padded to a minimum. Charts that compare rows, such as Biggest on disk, are not progress and scale to the longest.

With a colour-blind palette or high contrast on, the amber stretch is solid and a 2px gap splits it from the green one.

**The consumer provides:** `kind`, `value`, and `max` when it is not 100. Leave `label` out when the number is printed beside the bar, or when the bar sits inside a link or button that has its own name: the bar is then hidden from a screen reader.

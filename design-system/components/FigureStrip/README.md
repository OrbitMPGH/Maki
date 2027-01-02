# FigureStrip

Every row of figures in the app: equal cells in one ruled strip, number over label. Library, Health, Activity, the import plan, Stats (Reading and Library) and Discover's Taste tab all use it. There is no separate stat tile.

Numbers use `figure` (1.3125rem, display face, 700) in `ink-hi`; labels are `meta` size, sentence case, in `ink-3`. A figure's `tone` (`ok`, `warn`, `danger`, `info`) colours it only while non-zero: an empty "Failed" is good news and drops to `ink-4`.

A value can be a count (formatted by the strip) or something the caller already formatted ("14h 20m", "62%", "3 / 1"); pass `zero` with a formatted value that stands for nothing (a dash) so it greys out like a zero count. `delta` adds the change against the previous window as a chip beside the number (`ok` tint when up, `danger` tint when down, neutral when flat), left off a zero. `hint` is a `micro` line in `ink-3` under the label, `tip` explains the label in a tooltip, `mark` puts a small graphic beside the number.

Cells are equal width: the grid auto-fits cells of at least 8.5rem. Call sites with a known count fix the columns so a wrapped strip never leaves one cell alone (`stats-figures`: 6, 3, 2; `taste-figures`: 4, 2).

A figure can lead somewhere: `to` makes the cell a link, `onPress` a button, never both, and `action` is the short verb it shows on hover ("Show series"). Give it a target only when the list it opens shows the same number. `active` marks a cell whose filter is on: it stays tinted with "Showing" and a cross, and a second press takes the filter off. A zero stays plain unless its filter is on.

`share` (`{ value, total }`) draws how much of a whole the count is, as a `ProgressBar` of kind `share` at the cell's foot. Pass it while loading too, so the strip keeps its height.

**The consumer provides:** `figures` (`{ label, value, tone?, zero?, delta?, hint?, tip?, mark?, to? | onPress?, action?, active?, share? }[]`), `flush` when it already sits inside a Panel, `loading` to keep labels and blank the numbers so a count never reads as zero before it arrives, and `deltaLabel` for the chips' tooltip.

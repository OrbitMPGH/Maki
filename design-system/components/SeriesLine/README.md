# SeriesLine

A series in a list: its cover, its title and the facts about it. The queue, history, requests, matches, Stats, the search window, notifications and every other list or table that names a series use it, so the same series looks the same everywhere.

| Size | Cover | For |
| --- | --- | --- |
| `sm` | 24px | ranked lists, menus, search; the title takes one line |
| `md` (default) | 32px | tables and lists |
| `lg` | 48px | something to decide: a request, a match, a proposal |

The title is `body` size, weight 600, in `ink-hi`. The facts under it are `meta` size in `ink-3`, separated by the `MetaList` hairline.

**The whole line is one link**, laid over it from the title, so it opens in a new tab like any link, and the cover flies into the series page. Hover fills the line with `surface-hover` and turns the title `brand-fg`. Buttons, links and tips inside lie above it and stay controls of their own.

**The consumer provides:** `title`, `coverUrl` (null draws the brand tile, left out there is no cover) and `seriesId`, which makes the link. `to` leads somewhere else, `onOpen` makes the line a button, `link={false}` makes it neither (while rows are being selected). `meta` is the list of facts and `keep` one more that is never cut. `above` is a line over the title, for where a match comes from; `beside` is one chip after the title, the tracker a match is for. `pills`, `bar`, `lead` (a rank, a tick box), `end` (a time, a number, buttons) and `children` (a note) fill the other places, and `visual` replaces the cover. Alone in a panel, `data-card` stretches the link over the panel's padding.

In a table the cell keeps 8px above and below the cover, so covers stay apart. In `lg`, buttons in `end` sit in the middle of the cover, or by the title once `children` make the text the taller part.

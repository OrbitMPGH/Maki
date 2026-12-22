# ListState

One state grammar for every list fed by a query, checked in this order:

1. **Pending** (no data yet): a skeleton in the loaded geometry. `TableSkeleton` for a `table-panel`, `RailSkeleton` for a rail, `SkeletonRows` (row-height bars) for a plain list, `FigureStrip loading` for figures. Counts beside the list stay blank. The skeleton waits 200ms, then fades in, so a warm cache never flashes it.
2. **Offline** (the service worker has no copy): `EmptyState compact framed`, no mood, "Not available offline".
3. **Failed** (no data, request failed): `ListError`, a `Callout tone="danger" role="alert"` titled with what could not load, the reason from the error, and a `default` xs Retry. It replaces the list only; the section header or modal frame stays. Never an `EmptyState`, and never the empty copy. The global query toast stays quiet for an error a `ListError` shows (`useShownInline` in `lib/inlineErrors.ts`); another inline failure message calls `useShownInline` itself, in the component that renders it.
4. **Empty** (resolved with no rows): `EmptyState compact` with a mood, as the EmptyState rule says. A filter or search that matches nothing uses mood `asking`, a title naming the filter and an action that clears it. In a modal, the footer status line stays blank.
5. **Rows.** A refetch that fails while rows (or a cached empty result) are on screen keeps them and adds one warn `Note` with Retry above them. A hand-rendered list gets the same note from `StaleNote`.

`listState(query, count?)` returns the phase (`'pending' | 'offline' | 'error' | 'empty' | 'ready'`) for code that lays the states out itself; `count` is the number of rows the list will draw when that is not the length of `data`. `ListError` and `SkeletonRows` are exported for the same reason.

`npm run check:conventions` flags a query that handles pending but not failure, and a file that renders a mooded `EmptyState` without reading both. A `list-state: <why>` comment on the line above a query records a deliberate exception for that query; `list-state-file: <why>` anywhere in a file exempts the file-wide check. Both are heuristics over destructures: a query read as `const q = useX()` and a mutation's `.error` are not told apart.

**The consumer provides:** `query` (the TanStack result: `data`, `isError`, `error`, `refetch`), optional `count`, `skeleton`, `errorTitle` ("Couldn't load your rules"), `empty`, optional `offline`, and the rows as children.

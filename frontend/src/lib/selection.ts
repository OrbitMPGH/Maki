/*
 * What a selection may do. A pick stays until the reader takes it away, whatever the search, the filter
 * or the page of the list shows, so a bulk action can act on rows out of sight. The bar and the windows
 * therefore always say how many picks are hidden, and nothing here ever adds one that isn't shown.
 */

/** Adds what is shown now. The picks that are there stay. */
export function addShown<T>(selected: ReadonlySet<T>, shown: Iterable<T>): Set<T> {
  const next = new Set(selected)
  for (const id of shown) next.add(id)
  return next
}

/** Takes away what is shown now: "All" pressed when all of it is picked. Hidden picks stay. */
export function removeShown<T>(selected: ReadonlySet<T>, shown: Iterable<T>): Set<T> {
  const next = new Set(selected)
  for (const id of shown) next.delete(id)
  return next
}

/**
 * Drops picks that no longer exist. Returns `selected` itself when nothing goes, so a state setter can
 * bail out, and while `existing` is not known: a list that is loading or failed says nothing about them.
 * `existing` is the full list, never the filtered one.
 */
export function dropGone<T>(selected: Set<T>, existing: ReadonlySet<T> | undefined): Set<T> {
  if (!existing || selected.size === 0) return selected
  const next = new Set<T>()
  for (const id of selected) if (existing.has(id)) next.add(id)
  return next.size === selected.size ? selected : next
}

/** The picks that `shown` does not hold, in the order they were picked. */
export function hiddenPicks<T>(selected: Iterable<T>, shown: ReadonlySet<T>): T[] {
  return [...selected].filter((id) => !shown.has(id))
}

/** Whether everything shown is picked, so "All" takes it away again. */
export function allShownPicked<T>(selected: ReadonlySet<T>, shown: ReadonlyArray<T>): boolean {
  return shown.length > 0 && shown.every((id) => selected.has(id))
}

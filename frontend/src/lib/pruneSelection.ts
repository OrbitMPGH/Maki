/**
 * Drops selected ids that are no longer shown, so a bulk action only acts on rows the user can see.
 * Returns `selected` itself when nothing was dropped, so a state setter can bail out.
 */
export function pruneSelection<T>(selected: Set<T>, shown: ReadonlySet<T>): Set<T> {
  if (selected.size === 0) return selected
  let changed = false
  const next = new Set<T>()
  for (const id of selected) {
    if (shown.has(id)) next.add(id)
    else changed = true
  }
  return changed ? next : selected
}

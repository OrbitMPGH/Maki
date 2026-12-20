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

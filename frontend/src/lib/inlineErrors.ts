/**
 * Query failures a component shows in place (ListError and the like), so the global query toast stays
 * quiet about them: one message per failure, inline where the list has one.
 */
const shown = new WeakSet<object>()

/** How long a failed query's toast waits for a component to show the error in place. */
const CLAIM_MS = 250

/** Marks `error` as shown in place. Called while rendering, so it is safe to repeat. */
export function markShownInline(error: unknown): void {
  if (error && typeof error === 'object') shown.add(error)
}

/** Runs `report` unless a component has shown `error` in place by then. */
export function reportUnlessShownInline(error: unknown, report: () => void): void {
  window.setTimeout(() => {
    if (!(error && typeof error === 'object' && shown.has(error))) report()
  }, CLAIM_MS)
}

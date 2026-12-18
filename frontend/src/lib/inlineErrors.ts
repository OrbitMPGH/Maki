import { useLayoutEffect } from 'react'

/**
 * Query failures a component shows in place (ListError and the like), so the global query toast stays
 * quiet about them: one message per failure, inline where the list has one.
 */
const shown = new WeakMap<object, number>()

/**
 * How long a failed query's toast waits for a component to show the error in place. The claim is a
 * layout effect, so it lands in the same commit as the render that shows the error.
 */
const CLAIM_MS = 250

/**
 * Marks `error` as shown in place while the calling component has it on screen: claimed after the
 * commit that shows it, released when it goes. A render React throws away claims nothing.
 */
export function useShownInline(error: unknown, showing = true): void {
  useLayoutEffect(() => {
    if (!showing || !error || typeof error !== 'object') return
    shown.set(error, (shown.get(error) ?? 0) + 1)
    return () => {
      const left = (shown.get(error) ?? 1) - 1
      if (left > 0) shown.set(error, left)
      else shown.delete(error)
    }
  }, [error, showing])
}

/** Whether a mounted component shows `error` in place right now. */
export function isShownInline(error: unknown): boolean {
  return !!error && typeof error === 'object' && shown.has(error)
}

/** Runs `report` unless a component shows `error` in place by then. */
export function reportUnlessShownInline(error: unknown, report: () => void): void {
  window.setTimeout(() => {
    if (!isShownInline(error)) report()
  }, CLAIM_MS)
}

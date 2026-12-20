import { useLayoutEffect } from 'react'

const shown = new WeakMap<object, number>()
const CLAIM_MS = 250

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

export function isShownInline(error: unknown): boolean { return !!error && typeof error === 'object' && shown.has(error) }

export function reportUnlessShownInline(error: unknown, report: () => void): void { window.setTimeout(() => { if (!isShownInline(error)) report() }, CLAIM_MS) }

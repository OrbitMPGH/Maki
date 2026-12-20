import { useCallback, useId, useLayoutEffect, useRef } from 'react'
import type { MouseEvent } from 'react'

const HOLD_MS = 10_000

export function useReorderFocus() {
  const scope = useId()
  const pending = useRef<{ key: string; at: number } | null>(null)
  useLayoutEffect(() => {
    const claim = pending.current
    if (!claim) return
    if (Date.now() - claim.at > HOLD_MS) { pending.current = null; return }
    const button = document.querySelector<HTMLElement>(`[data-reorder-key="${CSS.escape(`${scope}:${claim.key}`)}"]`)
    const active = document.activeElement
    if (button && active === button) return
    if (active && active !== document.body) { pending.current = null; return }
    button?.focus()
  })
  return useCallback(
    (key: string, atEdge: boolean, onMove: () => void) => ({
      'data-reorder-key': `${scope}:${key}`,
      'aria-disabled': atEdge || undefined,
      'data-disabled': atEdge || undefined,
      onClick: (event: MouseEvent) => {
        if (atEdge) { event.preventDefault(); return }
        pending.current = { key, at: Date.now() }
        onMove()
      },
    }),
    [scope],
  )
}

import { useCallback, useId, useLayoutEffect, useRef } from 'react'
import type { MouseEvent } from 'react'

/** How long a move keeps its claim on focus while a server-backed reorder settles. */
const HOLD_MS = 10_000

/**
 * Move up and Move down buttons for a reorderable list.
 *
 * A button at the end of the list stays focusable (`aria-disabled` and a no-op instead of
 * `disabled`), because the button someone just pressed is the one that reaches the end, and a
 * disabled button drops focus to the page. React can also lift the moved row out of the DOM to
 * reorder it, which blurs it, so focus goes back to the same button on the same row. A
 * server-backed list moves its rows only when the request settles, so the claim is kept across
 * renders until focus is restored, the person has moved on, or `HOLD_MS` passes. Keys are scoped
 * to the hook, so two open lists that share keys never take each other's focus.
 */
export function useReorderFocus() {
  const scope = useId()
  const pending = useRef<{ key: string; at: number } | null>(null)
  useLayoutEffect(() => {
    const claim = pending.current
    if (!claim) return
    if (Date.now() - claim.at > HOLD_MS) {
      pending.current = null
      return
    }
    const button = document.querySelector<HTMLElement>(`[data-reorder-key="${CSS.escape(`${scope}:${claim.key}`)}"]`)
    const active = document.activeElement
    if (button && active === button) return
    if (active && active !== document.body) {
      pending.current = null
      return
    }
    button?.focus()
  })

  return useCallback(
    (key: string, atEdge: boolean, onMove: () => void) => ({
      'data-reorder-key': `${scope}:${key}`,
      'aria-disabled': atEdge || undefined,
      'data-disabled': atEdge || undefined,
      onClick: (event: MouseEvent) => {
        if (atEdge) {
          event.preventDefault()
          return
        }
        pending.current = { key, at: Date.now() }
        onMove()
      },
    }),
    [scope],
  )
}

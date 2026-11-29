import { useLayoutEffect, useRef } from 'react'
import type { MouseEvent } from 'react'

/**
 * Move up and Move down buttons for a reorderable list.
 *
 * A button at the end of the list stays focusable (`aria-disabled` and a no-op instead of
 * `disabled`), because the button someone just pressed is the one that reaches the end, and a
 * disabled button drops focus to the page. React can also lift the moved row out of the DOM to
 * reorder it, which blurs it, so after each move focus goes back to the same button on the same row.
 */
export function useReorderFocus() {
  const pending = useRef<string | null>(null)
  useLayoutEffect(() => {
    if (!pending.current) return
    const key = pending.current
    pending.current = null
    const button = document.querySelector<HTMLElement>(`[data-reorder-key="${CSS.escape(key)}"]`)
    if (button && document.activeElement !== button) button.focus()
  })

  return (key: string, atEdge: boolean, onMove: () => void) => ({
    'data-reorder-key': key,
    'aria-disabled': atEdge || undefined,
    'data-disabled': atEdge || undefined,
    onClick: (event: MouseEvent) => {
      if (atEdge) {
        event.preventDefault()
        return
      }
      pending.current = key
      onMove()
    },
  })
}

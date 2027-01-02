import { createContext, startTransition, useCallback, useContext, useOptimistic, useState } from 'react'

/** Where a tab's body stands: drawn but not shown yet, on show, or on its way out. */
export type TabState = 'coming' | 'here' | 'gone'

export const TabStateContext = createContext<TabState>('here')

/** For what a tab's body puts outside itself: keys on the window, a bar in a portal, buttons in the page's header. */
export const useTabState = () => useContext(TabStateContext)

/** Bubbles from a TabStage once a body is on show and before that is painted. `detail` is its tab. */
export const TAB_SHOWN = 'maki:tab-shown'

/** Sent to a page's frame when script has put the page at its place and it is painted there next. */
export const PAGE_PLACED = 'maki:page-placed'

/** The placeholders a tab draws until its data is there, which are often shorter than what replaces them. */
export const LOADING = '.mantine-Skeleton-root, [aria-busy="true"]'

/** Runs `then` once the tab that holds `el` is on show, which is at once for one that already is. */
export function whenTabShown(el: Element, then: () => void): void {
  const stage = el.closest('[data-tab-body="coming"]')?.parentElement
  if (!stage) then()
  // Another tab may have been chosen in between, and this one is gone then.
  else stage.addEventListener(TAB_SHOWN, () => el.isConnected && then(), { once: true })
}

/**
 * For tabs that live in the address. The router draws a new address as a transition, so tabs that read it
 * would only move once the new body is ready. `marked` is the tab to mark as open, and it moves with the
 * press. When `go` leads nowhere (unsaved edits were kept), the mark goes back.
 */
export function useTabPress(value: string) {
  const [marked, mark] = useOptimistic(value)
  const press = useCallback(
    (next: string, go: () => void) =>
      startTransition(() => {
        mark(next)
        go()
      }),
    [mark],
  )
  return [marked, press] as const
}

/** The tab under the pointer or the focus, so its data can load before the press. Spread `near(value)` on each tab. */
export function useTabNear<T extends string>() {
  const [value, setValue] = useState<T | null>(null)
  const near = (tab: T) => {
    const come = () => startTransition(() => setValue(tab))
    const go = () => startTransition(() => setValue((now) => (now === tab ? null : now)))
    return { onPointerEnter: come, onFocus: come, onPointerLeave: go, onBlur: go }
  }
  return [value, near] as const
}

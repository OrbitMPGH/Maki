import { useContext, useEffect, useRef } from 'react'
import { UNSAFE_NavigationContext, parsePath, type To } from 'react-router-dom'
// Its listener has to be there first: a window over the page takes Back before the page is asked.
import './useModalHistory'

export type LeaveTarget = { pathname: string; search: string }

/** The mounted guard's answer to the browser's own Back and Forward. */
let onPopState: ((event: PopStateEvent) => void) | null = null
// Added as the module loads (main.tsx), so ahead of the router's: on the window itself listeners run in the order
// they were added, capturing or not, and the router's has drawn the next page by the time it is done.
if (typeof window !== 'undefined') window.addEventListener('popstate', (event) => onPopState?.(event), true)

// BrowserRouter has no useBlocker, so this wraps the history object's push/replace/go and catches
// the browser's own Back/Forward at the window. `blocks` decides per destination; `onBlock` receives
// a `proceed` that replays the held navigation past the guard.
export function useLeaveGuard(
  blocks: (target: LeaveTarget) => boolean,
  onBlock: (proceed: () => void) => void,
) {
  const { navigator } = useContext(UNSAFE_NavigationContext)
  const latest = useRef({ blocks, onBlock })
  latest.current = { blocks, onBlock }

  useEffect(() => {
    const nav = navigator as typeof navigator & { go(delta: number): void }
    const { push, replace, go } = nav
    let bypass = false
    // A popstate this hook triggered itself. Entries expire because a go() that leaves the document
    // (or a cancelled beforeunload prompt) never delivers one, and a stale entry would let the next
    // real Back through unguarded.
    let expectedPops: { expiry: number; landed?: () => void }[] = []
    const expectPop = (landed?: () => void) => expectedPops.push({ expiry: Date.now() + 1000, landed })
    const takeExpectedPop = () => {
      const now = Date.now()
      expectedPops = expectedPops.filter(({ expiry }) => expiry > now)
      return expectedPops.shift()
    }
    let idx: number | null = window.history.state?.idx ?? null
    const readIdx = () => {
      idx = window.history.state?.idx ?? null
    }
    const pass = (run: () => void) => {
      bypass = true
      try {
        run()
      } finally {
        bypass = false
      }
      readIdx()
    }
    const toTarget = (to: To): LeaveTarget => {
      const path = typeof to === 'string' ? parsePath(to) : to
      return { pathname: path.pathname ?? window.location.pathname, search: path.search ?? '' }
    }

    nav.push = (to, state, opts) => {
      if (!bypass && latest.current.blocks(toTarget(to))) {
        latest.current.onBlock(() => pass(() => push.call(nav, to, state, opts)))
        return
      }
      push.call(nav, to, state, opts)
      readIdx()
    }
    nav.replace = (to, state, opts) => {
      if (!bypass && latest.current.blocks(toTarget(to))) {
        latest.current.onBlock(() => pass(() => replace.call(nav, to, state, opts)))
        return
      }
      replace.call(nav, to, state, opts)
      readIdx()
    }
    nav.go = (delta) => {
      if (!bypass && latest.current.blocks({ pathname: '', search: '' })) {
        latest.current.onBlock(() => {
          expectPop()
          go.call(nav, delta)
        })
        return
      }
      go.call(nav, delta)
    }

    // A blocked Back/Forward is stopped before the router's own listener and undone with history.go; the
    // router never saw it.
    const onPop = (event: PopStateEvent) => {
      const expected = takeExpectedPop()
      if (expected) {
        readIdx()
        expected.landed?.()
        return
      }
      const next: number | null = window.history.state?.idx ?? null
      if (idx === null || next === null || next === idx) {
        readIdx()
        return
      }
      const delta = next - idx
      if (!latest.current.blocks({ pathname: window.location.pathname, search: window.location.search })) {
        idx = next
        return
      }
      event.stopImmediatePropagation()
      // Asked once the page's entry is back on top: on a phone the question puts one of its own over it, which
      // the app's `go` steps over and the browser's would not.
      expectPop(() =>
        latest.current.onBlock(() => {
          expectPop()
          go.call(nav, delta)
        }),
      )
      window.history.go(-delta)
    }
    onPopState = onPop

    return () => {
      nav.push = push
      nav.replace = replace
      nav.go = go
      if (onPopState === onPop) onPopState = null
    }
  }, [navigator])
}

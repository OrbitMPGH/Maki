import { useCallback } from 'react'
import { useSearchParams } from 'react-router-dom'
import { scrollBehavior } from '../../../lib/scrollBehavior'
import { sectionElementId } from '../sectionList'
import { isDayKey } from './days'

export const DIARY_ID = 'stats-diary'
/** Set on the open day's panel, which takes the focus. */
export const DAY_PANEL_ID = 'stats-diary-day'

/** Where Stats opens on one day. */
export const dayHref = (date: string) => `/stats?section=rhythm&day=${date}`

/** The day in the address, and the way to change it. It is replaced, so Back leaves the page. */
export function useOpenDay(): [string | undefined, (day: string | undefined) => void] {
  const [params, setParams] = useSearchParams()
  const asked = params.get('day')
  const open = useCallback(
    (day: string | undefined) =>
      setParams(
        (prev) => {
          const next = new URLSearchParams(prev)
          if (day === undefined) next.delete('day')
          else {
            next.set('section', 'rhythm')
            next.set('day', day)
          }
          return next
        },
        { replace: true },
      ),
    [setParams],
  )
  return [isDayKey(asked) ? asked : undefined, open]
}

/** How often to look for the diary, for how long, and how often to go there again once it is there. */
const LOOK_MS = 350
const GIVE_UP_MS = 6000
const TIMES = 3

/**
 * Scrolls to the diary. Rhythm loads late and the parts above it still grow, so it goes there again
 * shortly after, unless the reader has moved the page by then. Returns how to call it off.
 */
export function jumpToDiary({ smooth = false, focus = false } = {}): () => void {
  const started = Date.now()
  let timer = 0
  let times = 0
  let focused = !focus
  const events = ['wheel', 'touchstart', 'keydown', 'pointerdown'] as const
  const stop = () => {
    window.clearTimeout(timer)
    for (const event of events) window.removeEventListener(event, stop)
  }
  const go = () => {
    const diary = document.getElementById(DIARY_ID)
    const target = diary ?? document.getElementById(sectionElementId('rhythm'))
    target?.scrollIntoView({ block: 'start', behavior: smooth ? scrollBehavior() : 'auto' })
    if (diary) times++
    const panel = focused ? null : document.getElementById(DAY_PANEL_ID)
    if (panel) {
      panel.focus({ preventScroll: true })
      focused = true
    }
    if (times >= TIMES || Date.now() - started > GIVE_UP_MS) stop()
    else timer = window.setTimeout(go, LOOK_MS)
  }
  for (const event of events) window.addEventListener(event, stop, { passive: true })
  // After the press that asked for it has been drawn.
  timer = window.setTimeout(go, 0)
  return stop
}

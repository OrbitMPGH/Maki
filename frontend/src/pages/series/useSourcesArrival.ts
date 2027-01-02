import { useEffect, useRef } from 'react'
import { useLocation } from 'react-router-dom'
import { goToOnPage } from '../../lib/pageScroll'

/** How long the page may still fill above the panel after it opened. */
const FILLING_MS = 2000

/** `/series/5#sources` leads to the Sources panel, once per press and once it is there. */
export function useSourcesArrival(ready: boolean) {
  const panel = useRef<HTMLDivElement>(null)
  const { hash, key } = useLocation()
  const shownFor = useRef<string | null>(null)
  useEffect(() => {
    const target = panel.current
    const page = target?.closest('.series-detail-overview')
    if (hash !== '#sources' || !ready || !target || !page || shownFor.current === key) return
    // What still opens above would push the panel away, so it goes there again until someone acts.
    const observer = new ResizeObserver(() => goToOnPage(target, 'instant'))
    observer.observe(page)
    const acts = ['wheel', 'touchstart', 'pointerdown', 'keydown'] as const
    const stop = () => {
      observer.disconnect()
      window.clearTimeout(timer)
      for (const act of acts) window.removeEventListener(act, done)
    }
    const done = () => {
      shownFor.current = key
      stop()
    }
    const timer = window.setTimeout(done, FILLING_MS)
    for (const act of acts) window.addEventListener(act, done, { passive: true })
    return stop
  }, [hash, key, ready])
  return panel
}

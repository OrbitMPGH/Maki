import { useLayoutEffect, useRef, type RefObject } from 'react'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'

/** The skeleton showed the real ones already. */
const STAYS = '.series-hero-poster, .series-hero-title'
/** A skeleton gone sooner than this was never seen: the page itself is still fading in. */
const SEEN_MS = 150

/** Everything in `el` but what stays, in as few parts as that allows. */
function partsAround(el: Element): Element[] {
  if (el.matches(STAYS)) return []
  return el.querySelector(STAYS) ? [...el.children].flatMap(partsAround) : [el]
}

/**
 * Fades the page in around the poster and title it was opened with, once its data takes the skeleton's
 * place. The band's art has nothing standing in for it in the skeleton, so it always fades in.
 */
export function useArrival(handed: boolean, loaded: boolean): RefObject<HTMLDivElement | null> {
  const surface = useRef<HTMLDivElement>(null)
  const since = useRef<number | null>(null)
  useLayoutEffect(() => {
    if (!handed) return
    if (!loaded) {
      since.current ??= performance.now()
      return
    }
    const waited = since.current !== null && performance.now() - since.current > SEEN_MS
    since.current = null
    if (!surface.current || reduceMotion()) return
    if (!waited) {
      surface.current
        .querySelector('.series-hero-ground')
        ?.animate({ opacity: [0, 1] }, { duration: pacedMs(DUR.slow), easing: EASE_MOVE_CSS })
      return
    }
    for (const part of partsAround(surface.current)) {
      part.animate({ opacity: [0, 1] }, { duration: pacedMs(DUR.medium), easing: EASE_MOVE_CSS })
    }
  }, [handed, loaded])
  return surface
}

import { DUR, EASE_CSS, EASE_MOVE_CSS, PAGE, pacedMs } from './motion'
import { pageScroller } from './pageScroll'

/** Where a cover stands in the window, with the radius of its corners. */
export interface CoverPlace {
  left: number
  top: number
  width: number
  height: number
  radius: string
}

/** A copy of a cover that travels between two places on the page. The covers themselves never move. */
export interface CoverCopy {
  place(): CoverPlace
  /** Travels from wherever it is now. Called again under way, it bends towards the new place. */
  flyTo(to: CoverPlace): void
  /** Resolves once it rests, also when it was sent somewhere else meanwhile. */
  landed(): Promise<void>
  /** From here on it scrolls along with the page. Once it rests: under way, this would start its movement over. */
  anchor(): void
  /** What it stands on is there, so it fades off it. */
  fade(): void
  /** It has nowhere to land, so it goes under the page that comes in and fades with the one it was on. */
  leave(): void
  remove(): void
}

/** Closer than this, two places count as one. A card under the pointer is lifted by as much. */
export const SAME_PLACE = 2

export const placeOf = (el: Element): CoverPlace => {
  const { left, top, width, height } = el.getBoundingClientRect()
  return { left, top, width, height, radius: getComputedStyle(el).borderTopLeftRadius }
}

export const farApart = (a: CoverPlace, b: CoverPlace) =>
  (['left', 'top', 'width', 'height'] as const).some((side) => Math.abs(a[side] - b[side]) > SAME_PLACE)

/**
 * The installed iOS app scrolls <main>, so an anchored copy sits in <main> and <main> has to be its
 * containing block. Held until the last copy is gone: dropped while a copy was still fading out, the
 * copy re-anchored outside the scroller and jumped by the scroll offset.
 */
let anchors = 0
let anchorSet = false
function anchorIn(scroller: HTMLElement): () => void {
  if (anchors++ === 0 && getComputedStyle(scroller).position === 'static') {
    scroller.style.position = 'relative'
    anchorSet = true
  }
  return () => {
    if (--anchors === 0 && anchorSet) {
      scroller.style.removeProperty('position')
      anchorSet = false
    }
  }
}

/**
 * The copy lives in the page and moves on a transform alone, which the compositor keeps running while
 * React renders the page it flies to. `over` lifts it above windows; without it it stays under the top bar.
 */
export function copyCover(src: string, at: CoverPlace, over?: number): CoverCopy {
  const el = document.createElement('img')
  el.className = 'cover-ghost'
  el.src = src
  el.alt = ''
  el.decoding = 'sync'
  el.style.position = 'fixed'
  if (over !== undefined) el.style.zIndex = String(over)
  // Where the box it is placed in starts: the window, and the page once it is anchored.
  let origin = () => ({ x: 0, y: 0 })
  const stand = ({ left, top, width, height, radius }: CoverPlace) =>
    Object.assign(el.style, {
      left: `${left - origin().x}px`,
      top: `${top - origin().y}px`,
      width: `${width}px`,
      height: `${height}px`,
      borderRadius: radius,
    })
  stand(at)
  document.body.append(el)

  let radius = at.radius
  let flight: Animation | null = null
  let took = 0
  let ends = 0
  let unanchor: (() => void) | null = null
  const remove = () => {
    el.remove()
    unanchor?.()
    unanchor = null
  }

  /**
   * Where it is to the eye. A frame that waited behind a long render still carries the time it was asked
   * for, so the animation as script sees it lags behind the one the compositor drew meanwhile. Until the next
   * frame it has no start time at all, and counts from the moment it was sent.
   */
  const seen = () => {
    if (flight?.playState === 'running') {
      const began = typeof flight.startTime === 'number' ? flight.startTime : took
      flight.currentTime = Math.max(performance.now() - began, 0)
    }
    return el.getBoundingClientRect()
  }

  const fadeOver = (seconds: number) => {
    el.animate({ opacity: [1, 0] }, { duration: pacedMs(seconds), easing: EASE_MOVE_CSS, fill: 'forwards' }).finished.then(
      remove,
      remove,
    )
  }

  return {
    place: () => {
      const { left, top, width, height } = seen()
      return { left, top, width, height, radius }
    },
    flyTo: (to) => {
      const from = seen()
      const now = performance.now()
      const underWay = flight !== null && now < ends
      // Under way it keeps its time of arrival, and the curve without a slow start, so it doesn't stall.
      const duration = underWay ? Math.max(ends - now, pacedMs(DUR.fast)) : pacedMs(PAGE.coverFlight)
      flight?.cancel()
      radius = to.radius
      stand(to)
      flight = el.animate(
        [
          {
            transform: `translate(${from.left - to.left}px, ${from.top - to.top}px) scale(${from.width / to.width}, ${from.height / to.height})`,
          },
          { transform: 'none' },
        ],
        { duration, easing: underWay ? EASE_CSS : EASE_MOVE_CSS },
      )
      took = now
      ends = now + duration
    },
    landed: async () => {
      for (let last = null as Animation | null; flight && flight !== last; ) {
        last = flight
        await last.finished.catch(() => {})
      }
    },
    anchor: () => {
      if (unanchor || !el.isConnected) return
      const scroller = pageScroller()
      if (scroller) {
        unanchor = anchorIn(scroller)
        scroller.append(el)
        origin = () => {
          const box = scroller.getBoundingClientRect()
          return { x: box.left - scroller.scrollLeft, y: box.top - scroller.scrollTop }
        }
      } else {
        unanchor = () => {}
        origin = () => ({ x: -window.scrollX, y: -window.scrollY })
      }
      el.style.left = `${parseFloat(el.style.left) - origin().x}px`
      el.style.top = `${parseFloat(el.style.top) - origin().y}px`
      el.style.position = 'absolute'
    },
    fade: () => fadeOver(DUR.base),
    leave: () => {
      el.style.zIndex = '-1'
      fadeOver(PAGE.rise)
    },
    remove,
  }
}

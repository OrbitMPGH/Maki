import { useEffect, useState, type RefObject } from 'react'
import { onPageScroll, pageScroller, pageScrollTop } from '../../lib/pageScroll'

/** So far in one direction folds it, so far in the other brings it back. */
const TRAVEL_PX = 24
/** This close to the top of the page it is always there. */
const NEAR_TOP_PX = 80
/** A scroll that has been still for so long is over, its glide after the finger included. */
const STILL_MS = 150

const SCROLL_KEYS = new Set(['PageUp', 'PageDown', 'Home', 'End', 'ArrowUp', 'ArrowDown', ' '])

/**
 * Whether something at the bottom of the page is folded away: down folds it, up brings it back. Only
 * a scroll by hand counts. One made by script (Back, a figure that leads down the page) leaves it as it
 * was, and sends no wheel, touch or key first, which is how the two are told apart.
 *
 * It never folds with the focus in it, and comes back for a keyboard that reaches the bar below it.
 */
export function useFoldOnScroll(ref: RefObject<HTMLElement | null>, active: boolean): boolean {
  const [folded, setFolded] = useState(false)

  useEffect(() => {
    if (!active) return
    let byHand = false
    let timer = 0
    let last = pageScrollTop()
    let turn = last

    const hand = () => {
      byHand = true
      window.clearTimeout(timer)
      timer = window.setTimeout(() => {
        byHand = false
      }, STILL_MS)
    }
    const onKey = (e: KeyboardEvent) => {
      if (!SCROLL_KEYS.has(e.key)) return
      // Space presses a button, and what the button does may scroll.
      if (e.key === ' ' && e.target instanceof Element && e.target.closest('button, a, summary, [role]')) return
      hand()
    }
    // The window's own scroll bar.
    const onPointerDown = (e: PointerEvent) => {
      if (e.target === document.documentElement) hand()
    }
    const onScroll = () => {
      const box = pageScroller() ?? document.documentElement
      // Safari bounces past both ends, which is no change of direction.
      const top = Math.min(Math.max(pageScrollTop(), 0), Math.max(0, box.scrollHeight - box.clientHeight))
      const was = last
      last = top
      if (byHand) hand()
      if (top <= NEAR_TOP_PX || !byHand) {
        if (top <= NEAR_TOP_PX) setFolded(false)
        turn = top
        return
      }
      if ((top - was) * (was - turn) < 0) turn = was
      if (top - turn > TRAVEL_PX) {
        if (!ref.current?.contains(document.activeElement)) setFolded(true)
      } else if (turn - top > TRAVEL_PX) setFolded(false)
    }
    const onFocus = (e: FocusEvent) => {
      const el = e.target instanceof Element ? e.target : null
      if (el?.closest('.phone-bar') && el.matches(':focus-visible')) setFolded(false)
    }

    const unlisten = onPageScroll(onScroll)
    window.addEventListener('wheel', hand, { passive: true })
    window.addEventListener('touchmove', hand, { passive: true })
    window.addEventListener('keydown', onKey)
    window.addEventListener('pointerdown', onPointerDown)
    document.addEventListener('focusin', onFocus)
    return () => {
      unlisten()
      window.clearTimeout(timer)
      window.removeEventListener('wheel', hand)
      window.removeEventListener('touchmove', hand)
      window.removeEventListener('keydown', onKey)
      window.removeEventListener('pointerdown', onPointerDown)
      document.removeEventListener('focusin', onFocus)
      setFolded(false)
    }
  }, [active, ref])

  return folded
}

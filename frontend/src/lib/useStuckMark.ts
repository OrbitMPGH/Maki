import { useEffect, type RefObject } from 'react'
import { onPageScroll } from './pageScroll'

/**
 * Sets `data-stuck` on a sticky bar while it is pinned, so it can draw the edge the content scrolls
 * under. The same check as the Library toolbar and the Stats rail.
 */
export function useStuckMark(ref: RefObject<HTMLElement | null>) {
  useEffect(() => {
    const el = ref.current
    if (!el) return
    let frame = 0
    const check = () => {
      frame = 0
      const style = getComputedStyle(el)
      const stuck = style.position === 'sticky' && el.getBoundingClientRect().top <= (parseFloat(style.top) || 0) + 0.5
      if (stuck) el.dataset.stuck = ''
      else delete el.dataset.stuck
    }
    const schedule = () => {
      if (!frame) frame = requestAnimationFrame(check)
    }
    check()
    const stop = onPageScroll(schedule)
    window.addEventListener('resize', schedule)
    return () => {
      cancelAnimationFrame(frame)
      stop()
      window.removeEventListener('resize', schedule)
    }
  }, [ref])
}

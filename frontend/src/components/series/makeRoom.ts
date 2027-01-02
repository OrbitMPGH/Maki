import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'

/** Ref for something that joins the page while it is being looked at: what stands below makes room for it. */
export const makeRoom = (el: HTMLElement | null) => {
  if (!el || reduceMotion()) return
  el.animate(
    [
      { height: '0px', marginBlock: '0px', overflow: 'clip' },
      { height: `${el.offsetHeight}px`, overflow: 'clip' },
    ],
    { duration: pacedMs(DUR.slide), easing: EASE_MOVE_CSS },
  )
}

/** The way out for the same: what stands below takes the room back, then `leave` runs. It comes back when that fails. */
export function giveRoomBack(el: HTMLElement | null, leave: () => Promise<unknown>) {
  if (!el || reduceMotion()) {
    void leave()?.catch(() => {})
    return
  }
  if (el.inert) return
  el.inert = true
  const fold = el.animate(
    [
      { height: `${el.offsetHeight}px`, opacity: 1, overflow: 'clip' },
      { height: '0px', marginBlock: '0px', opacity: 0, overflow: 'clip' },
    ],
    { duration: pacedMs(DUR.slide), easing: EASE_MOVE_CSS, fill: 'forwards' },
  )
  fold.onfinish = () => {
    leave().catch(() => {
      fold.cancel()
      el.inert = false
    })
  }
}

import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_CSS, EASE_MOVE_CSS, MOVE, pacedMs } from '../../lib/motion'

/** Maki's mark in the header or the sidebar hops once, for a series read to its end. */
export function hopMark() {
  if (reduceMotion()) return
  const mark = [...document.querySelectorAll<SVGElement>('.brand-mark svg')].find((el) => {
    const { width, right, bottom } = el.getBoundingClientRect()
    return width > 0 && right > 0 && bottom > 0
  })
  mark?.animate(
    [
      { translate: '0 0', easing: EASE_CSS },
      { translate: `0 ${-MOVE.rise}px`, offset: 0.45, easing: EASE_MOVE_CSS },
      { translate: '0 0' },
    ],
    { duration: pacedMs(DUR.slow) },
  )
}

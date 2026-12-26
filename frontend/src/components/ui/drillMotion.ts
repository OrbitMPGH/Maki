import { DUR, EASE_CSS, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'

/** Nothing has the focus, or only something in a page that is gone from the screen. */
export function focusIsLoose() {
  const at = document.activeElement
  return !at || at === document.body || at.closest('[inert], [hidden]') !== null
}

let quiet = false
/** Runs a change of page that nobody asked for with a press: it leaves the focus where it is. */
export function quietly(run: () => void) {
  quiet = true
  try {
    run()
  } finally {
    quiet = false
  }
}
export const isQuiet = () => quiet

/** In percent of the pane, which is narrow and clipped, so a page seems to come from its edge. */
const SHIFT = 24
const shift = (dir: number) => (document.documentElement.dir === 'rtl' ? -dir : dir) * SHIFT

/**
 * A page of a drill arriving. `dir` is 1 for a deeper page and -1 for the way back. The returned function
 * stops it. Nothing here asks about reduced motion: the caller doesn't call it then.
 */
export function slideIn(el: HTMLElement, dir: number): () => void {
  if (typeof el.animate !== 'function') return () => {}
  const move = el.animate(
    [{ transform: `translateX(${shift(dir)}%)` }, { transform: 'translateX(0)' }],
    { duration: pacedMs(DUR.slide), easing: EASE_CSS },
  )
  const fade = el.animate([{ opacity: 0 }, { opacity: 1 }], {
    duration: pacedMs(DUR.medium),
    delay: pacedMs(DUR.fast / 2),
    fill: 'backwards',
    easing: EASE_MOVE_CSS,
  })
  return () => {
    move.cancel()
    fade.cancel()
  }
}

/** The page it replaces, leaving to the other side. `done` runs once it is gone, unless it was stopped. */
export function slideOut(el: HTMLElement, dir: number, done: () => void): () => void {
  if (typeof el.animate !== 'function') {
    done()
    return () => {}
  }
  const move = el.animate(
    [{ transform: 'translateX(0)' }, { transform: `translateX(${shift(-dir)}%)` }],
    { duration: pacedMs(DUR.slide), easing: EASE_CSS, fill: 'forwards' },
  )
  const fade = el.animate([{ opacity: 1 }, { opacity: 0 }], {
    duration: pacedMs(DUR.fast),
    easing: EASE_MOVE_CSS,
    fill: 'forwards',
  })
  let cancelled = false
  const finish = () => {
    if (!cancelled) done()
  }
  void move.finished.then(finish, finish)
  return () => {
    cancelled = true
    move.cancel()
    fade.cancel()
  }
}

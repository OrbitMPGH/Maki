import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_CSS, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'

/*
 * What a chapter row plays when it is marked read. All of it runs on the row's own elements through
 * element.animate: a class or a property on the table would restyle every row in it, and a press never
 * has to wait for the one before.
 */

/** The eye, on the press itself rather than once the row has changed. */
export function pressEye(button: Element) {
  if (reduceMotion()) return
  button.querySelector('.mantine-ActionIcon-icon')?.animate(
    { scale: [1, 0.84, 1] },
    { duration: pacedMs(DUR.medium), easing: EASE_MOVE_CSS },
  )
}

let marked: HTMLElement[] = []

/**
 * Call from a layout effect of the row that has just become read. The rows of one commit belong
 * together: alone, a row tints and its pill pops, and several only tint.
 */
export function rowMarked(row: HTMLElement) {
  if (marked.push(row) > 1) return
  queueMicrotask(() => {
    const rows = marked
    marked = []
    for (const each of rows) {
      each.animate(
        // Out of the row's own ground and back into the one it has as a read row.
        [{ offset: 0.25, backgroundColor: 'color-mix(in srgb, var(--chapter-accent) 26%, transparent)' }],
        { duration: pacedMs(DUR.slow), easing: EASE_MOVE_CSS },
      )
    }
    if (rows.length > 1 || reduceMotion()) return
    rows[0].querySelector('.chapter-read-tag')?.animate(
      { scale: [0.8, 1.1, 1], opacity: [0, 1, 1] },
      { duration: pacedMs(DUR.slide), delay: pacedMs(DUR.fast / 2), easing: EASE_CSS, fill: 'backwards' },
    )
  })
}

/** Moves the Next tag from the row it left to the one it is on now, when both are on screen. Else it fades in. */
export function moveNextTag(tbody: HTMLElement) {
  const tag = tbody.querySelector<HTMLElement>('.chapter-next-tag:not([data-gone])')
  if (!tag) return
  tag.style.visibility = ''
  for (const running of tag.getAnimations()) running.cancel()
  const seen = (box: DOMRect) => box.height > 0 && box.bottom > 0 && box.top < window.innerHeight
  const to = tag.getBoundingClientRect()
  // Quick presses leave several fading: the ones a glide already took over are hidden, and the last
  // one may still be on its way, which its box includes.
  const left = [...tbody.querySelectorAll<HTMLElement>('.chapter-next-tag[data-gone]')].find(
    (each) => each.style.visibility !== 'hidden' && seen(each.getBoundingClientRect()),
  )
  const from = left?.getBoundingClientRect()
  if (left && from && seen(to) && !reduceMotion()) {
    left.style.visibility = 'hidden'
    tag.animate(
      {
        translate: [`${from.left - to.left}px ${from.top - to.top}px`, '0 0'],
        // Solid on its way: it crosses the text and the pills of the row it leaves.
        backgroundColor: Array(2).fill('color-mix(in srgb, var(--brand) 16%, var(--surface-2))'),
      },
      { duration: pacedMs(DUR.slide), easing: EASE_MOVE_CSS },
    )
    return
  }
  tag.animate({ opacity: [0, 1] }, { duration: pacedMs(DUR.medium), easing: EASE_MOVE_CSS })
}

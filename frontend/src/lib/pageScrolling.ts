import { onPageScroll, pageScroller } from './pageScroll'

/**
 * Knows whether the page is scrolling right now, so work that can wait (a library refetch during a
 * bulk download) does, and under a mouse keeps the pointer off the page content.
 *
 * With the wheel turning and the cursor still, every card that slides under it gets :hover (the
 * poster zoom animates layout properties), a `pointerover` the tooltip layer answers with a
 * forced layout, and a series prefetch once it lingers 80 ms. None of that is wanted mid-scroll.
 * Touch has no hover, and there a tap that stops a fling must still land, so phones only get the
 * flag, never the shield.
 *
 * A transparent shield over the page takes the pointer meanwhile. `pointer-events: none` on the page
 * does the same, but it is inherited, so each start and each stop of a scroll restyled every element
 * on it. It still does the job in two places: where <main> is the scroller, a fixed shield would keep
 * the wheel from it; and while a button is held, dragging a selection past the edge has to find the
 * text under the pointer.
 * Imported for its side effect in main.tsx.
 */

const IDLE_MS = 120

let timer = 0
let lower: (() => void) | null = null

export function isPageScrolling(): boolean {
  return timer !== 0
}

/** Hands a plain click that began on the shield to what lies under the pointer, so none is lost to it. */
function passClickOn(down: PointerEvent) {
  if (down.button !== 0 || down.ctrlKey || down.metaKey || down.shiftKey || down.altKey) return
  window.addEventListener(
    'pointerup',
    (up) => {
      lower?.()
      lower = null
      if (up.pointerId !== down.pointerId || Math.hypot(up.clientX - down.clientX, up.clientY - down.clientY) > 4) return
      document
        .elementFromPoint(up.clientX, up.clientY)
        ?.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, view: window, clientX: up.clientX, clientY: up.clientY }))
    },
    { once: true, capture: true },
  )
}

function raise(): (() => void) | null {
  const main = document.getElementById('main')
  if (!main) return null
  const shield = document.querySelector('.scroll-shield')
  const [el, mark] = shield && !pageScroller() && !main.matches(':active') ? [shield, 'data-up'] : [main, 'data-scrolling']
  el.setAttribute(mark, '')
  if (el === shield) shield.addEventListener('pointerdown', passClickOn as EventListener)
  return () => {
    el.removeAttribute(mark)
    shield?.removeEventListener('pointerdown', passClickOn as EventListener)
  }
}

if (typeof window !== 'undefined') {
  const hover = window.matchMedia('(hover: hover) and (pointer: fine)').matches
  onPageScroll(() => {
    if (timer) window.clearTimeout(timer)
    else if (hover) lower = raise()
    timer = window.setTimeout(() => {
      timer = 0
      lower?.()
      lower = null
    }, IDLE_MS)
  })
}

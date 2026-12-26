import { useLayoutEffect, type RefObject } from 'react'

/** Pixels from the top of the window to where this page's content can be read (`--page-top-edge`). */
export function pageTopEdge(el: Element): number {
  return parseFloat(getComputedStyle(el).getPropertyValue('--page-top-edge')) || 0
}

/**
 * The elements that keep clear of what covers the bottom of the window. `--page-bottom-edge` is written
 * on these alone and doesn't inherit, so a change restyles a handful of elements and not the library.
 */
export const BOTTOM_EDGE_READERS = ['.mantine-AppShell-main', '.maki-toaster', '.lucky-pill', '.above-bottom-edge']

const owners = new Map<string, number>()
const readers = BOTTOM_EDGE_READERS.join(',')
let edge = 0
/** Finds readers that arrive while something covers the bottom, before they are painted. */
let arrivals: MutationObserver | null = null

function write() {
  // On the elements, not in a stylesheet: a changed one restyles the whole page in Safari.
  for (const el of document.querySelectorAll<HTMLElement>(readers)) {
    const value = edge ? `${edge}px` : ''
    if (el.style.getPropertyValue('--page-bottom-edge') === value) continue
    if (value) el.style.setProperty('--page-bottom-edge', value)
    else el.style.removeProperty('--page-bottom-edge')
  }
}

function report(owner: string, height: number) {
  if (height > 0) owners.set(owner, height)
  else owners.delete(owner)
  const next = Math.max(0, ...owners.values())
  if (next === edge) return
  edge = next
  write()
  if (edge && !arrivals) {
    arrivals = new MutationObserver(write)
    arrivals.observe(document.body, { childList: true, subtree: true })
  } else if (!edge) {
    arrivals?.disconnect()
    arrivals = null
  }
}

/**
 * Tells the page how much of its bottom this fixed element covers: from the window's edge to the
 * element's top, with whatever safe area it has below or inside it. It counts while the component is
 * mounted and its page is visible. With several owners the tallest counts, not the sum.
 */
export function useBottomEdge(owner: string, ref: RefObject<HTMLElement | null>) {
  useLayoutEffect(() => {
    const el = ref.current
    if (!el) return
    // Its place in the layout, not its box on screen, which is still further down while it slides in.
    const measure = () => {
      const height = el.offsetHeight
      report(owner, height && Math.ceil(height + (parseFloat(getComputedStyle(el).bottom) || 0)))
    }
    measure()
    const observer = new ResizeObserver(measure)
    observer.observe(el)
    // Turning a phone changes the safe area, which moves the element without resizing it.
    window.addEventListener('resize', measure)
    return () => {
      observer.disconnect()
      window.removeEventListener('resize', measure)
      report(owner, 0)
    }
  }, [owner, ref])
}

import type { StripAnchor, StripPlace } from './stripPosition'

const BOTTOM_EPSILON = 2
const ANCHOR_HEIGHT_EPSILON = 2
/** Pages stepped over looking for the one under the middle of the screen; it is never far from the current one. */
const MAX_STEPS = 24

function clamp01(value: number): number {
  return Number.isFinite(value) ? Math.min(1, Math.max(0, value)) : 0
}

/**
 * Where `scroller` is in the chapter `pages` are of, relative to `page`, the page the band tracker calls
 * current. `ends` is false while another chapter follows in the strip, whose bottom is then not this one's.
 */
export function measureStrip(
  scroller: HTMLElement,
  pages: readonly (HTMLImageElement | null)[],
  page: number,
  count: number,
  ends = true,
): StripPlace | null {
  const element = pages[page]
  if (!element || count === 0) return null
  const view = scroller.getBoundingClientRect()
  const box = element.getBoundingClientRect()
  const offset = box.height > 0 ? clamp01((view.top - box.top) / box.height) : 0

  const middle = view.top + view.height / 2
  let index = page
  let rect = box
  for (let step = 0; step < MAX_STEPS && index < count - 1 && rect.bottom < middle; step++) {
    const next = pages[index + 1]
    if (!next) break
    index++
    rect = next.getBoundingClientRect()
  }
  for (let step = 0; step < MAX_STEPS && index > 0 && rect.top > middle; step++) {
    const previous = pages[index - 1]
    if (!previous) break
    index--
    rect = previous.getBoundingClientRect()
  }
  const within = rect.height > 0 ? clamp01((middle - rect.top) / rect.height) : 0
  const atBottom = ends && scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight < BOTTOM_EPSILON
  const progress = atBottom ? 1 : clamp01((index + within) / count)

  return { page, offset, tall: box.height > view.height, progress }
}

/** Scrolls so the point `progress` of the way through the chapter, one equal step per page, is mid-screen. */
export function seekStrip(
  scroller: HTMLElement,
  pages: readonly (HTMLImageElement | null)[],
  count: number,
  progress: number,
  /** Keeps the jump inside the chapter while the strip holds another one. */
  clamp: (top: number) => number = (top) => Math.max(0, top),
): void {
  if (count === 0) return
  const share = clamp01(progress)
  if (share >= 1) {
    scroller.scrollTo({ top: clamp(scroller.scrollHeight) })
    return
  }
  const index = Math.min(count - 1, Math.floor(share * count))
  const element = pages[index]
  if (!element) return
  const box = element.getBoundingClientRect()
  const view = scroller.getBoundingClientRect()
  const point = box.top - view.top + scroller.scrollTop + box.height * (share * count - index)
  scroller.scrollTo({ top: clamp(point - scroller.clientHeight / 2) })
}

/** The box a page is seen in: its own, or the shorter one it is cut in. */
export function shownBox(element: HTMLImageElement): DOMRect {
  return (element.parentElement?.dataset.cut ? element.parentElement : element).getBoundingClientRect()
}

function pageMetrics(element: HTMLImageElement, origin: number) {
  const box = element.getBoundingClientRect()
  const clip = shownBox(element)
  return {
    top: box.top - origin,
    height: box.height,
    /** The first line of it that is drawn, below `top` only where its top is cut. */
    clipTop: Math.max(box.top, clip.top) - origin,
    clipHeight: Math.max(0, Math.min(box.bottom, clip.bottom) - box.top),
  }
}

/** Pins a strip scroll position `y` to the nearest rendered page so layout changes below it do not shift it. */
export function anchorStripAt(
  scroller: HTMLElement,
  pages: readonly (HTMLImageElement | null)[],
  hintPage: number,
  count: number,
  y: number,
): StripAnchor | null {
  if (count === 0) return null
  const origin = scroller.getBoundingClientRect().top + scroller.clientTop - scroller.scrollTop
  let index = Math.min(count - 1, Math.max(0, hintPage))
  while (index < count && !pages[index]) index++
  if (index >= count) {
    index = Math.min(count - 1, Math.max(0, hintPage))
    while (index >= 0 && !pages[index]) index--
  }
  if (index < 0) return null
  let metrics = pageMetrics(pages[index]!, origin)
  while (index > 0 && y < metrics.clipTop) {
    const prev = pages[index - 1]
    if (!prev) break
    const prevMetrics = pageMetrics(prev, origin)
    if (y >= prevMetrics.top + prevMetrics.clipHeight && metrics.clipTop - y <= y - (prevMetrics.top + prevMetrics.clipHeight)) {
      break
    }
    index--
    metrics = prevMetrics
  }
  while (index < count - 1 && y > metrics.top + metrics.clipHeight) {
    const next = pages[index + 1]
    if (!next) break
    const nextMetrics = pageMetrics(next, origin)
    if (y <= nextMetrics.clipTop && y - (metrics.top + metrics.clipHeight) <= nextMetrics.clipTop - y) {
      break
    }
    index++
    metrics = nextMetrics
  }
  if (metrics.height <= 0) return null
  return {
    page: index,
    fraction: (y - metrics.top) / metrics.height,
    height: metrics.height,
    clipHeight: metrics.clipHeight,
  }
}

/** The scrollTop that shows a saved anchor's point again, at whatever size its page is drawn now. */
export function stripAnchorTop(
  scroller: HTMLElement,
  pages: readonly (HTMLImageElement | null)[],
  anchor: StripAnchor,
): number | null {
  const element = pages[anchor.page]
  if (!element) return null
  const origin = scroller.getBoundingClientRect().top + scroller.clientTop - scroller.scrollTop
  const metrics = pageMetrics(element, origin)
  return metrics.height > 0 ? metrics.top + anchor.fraction * metrics.height : null
}

/** Reprojects a saved strip anchor to a live scrollTop, or null if the anchored page itself resized. */
export function resolveStripAnchor(
  scroller: HTMLElement,
  pages: readonly (HTMLImageElement | null)[],
  anchor: StripAnchor,
): number | null {
  const element = pages[anchor.page]
  if (!element) return null
  const origin = scroller.getBoundingClientRect().top + scroller.clientTop - scroller.scrollTop
  const metrics = pageMetrics(element, origin)
  if (metrics.height <= 0) return null
  if (
    Math.abs(metrics.height - anchor.height) > ANCHOR_HEIGHT_EPSILON ||
    Math.abs(metrics.clipHeight - anchor.clipHeight) > ANCHOR_HEIGHT_EPSILON
  ) {
    return null
  }
  return metrics.top + anchor.fraction * metrics.height
}

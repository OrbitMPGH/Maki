import { afterPaint } from './afterPaint'
import { scrollBehavior } from './scrollBehavior'

// Sideways strips (tab rows, the stats range, the Library's filter chips) clip on a phone with no hint
// that more sits off screen. This marks each strip's overflowing edges so theme.css can fade them, puts an
// arrow button on each, and on first sight scrolls the active item into view so a deep tab is never hidden
// past the edge.
const STRIPS =
  '.series-tabs, .stats-range, .stats-rail-links, .library-filter-strip, .discover-seeds-row, .discover-taste-chips, .chip-strip'
const ACTIVE = '[aria-selected="true"], [data-active="true"], [data-active=""], [aria-current="page"]'

const seen = new WeakSet<HTMLElement>()
/** Each strip on the page with the items observed in it: one that grows, as a tab does when its count comes, widens the row. */
const activeStrips = new Map<HTMLElement, Set<Element>>()
const targetToStrip = new WeakMap<Element, HTMLElement>()

// A strip sized to its content can still report a few pixels of overflow from subpixel rounding at
// some zoom levels, which faded the last item of a row that fits (the stats range's "All").
const SLACK = 4

/** An arrow with the fade beside it (theme.css), which whatever is scrolled into view stays clear of. */
const EDGE_PX = 64

type Arrows = Record<'start' | 'end', HTMLButtonElement>
const arrowsOf = new WeakMap<HTMLElement, Arrows>()

/** Moves on by what stands between the two arrows, in reading direction. */
function turn(el: HTMLElement, direction: -1 | 1) {
  const by = Math.max(el.clientWidth / 2, el.clientWidth - 2 * EDGE_PX)
  const forward = getComputedStyle(el).direction === 'rtl' ? -1 : 1
  el.scrollBy({ left: by * direction * forward, behavior: scrollBehavior() })
}

/**
 * The strips are drawn by React and Mantine all over the app, so their arrows are put in from here, after the
 * items, and CSS places them. They are for a pointer: the items themselves take the focus and scroll into view.
 */
function addArrows(el: HTMLElement): Arrows {
  const make = (edge: keyof Arrows) => {
    const button = document.createElement('button')
    button.type = 'button'
    button.className = 'strip-arrow'
    button.dataset.edge = edge
    button.tabIndex = -1
    button.setAttribute('aria-hidden', 'true')
    // The focus stays where it is.
    button.addEventListener('mousedown', (event) => event.preventDefault())
    button.addEventListener('click', (event) => {
      event.stopPropagation()
      turn(el, edge === 'start' ? -1 : 1)
    })
    return button
  }
  const arrows = { start: make('start'), end: make('end') }
  el.append(arrows.start, arrows.end)
  arrowsOf.set(el, arrows)
  return arrows
}

const itemsOf = (el: HTMLElement) => [...el.children].filter((child) => !child.classList.contains('strip-arrow'))

function setFadeAttr(el: HTMLElement, attr: 'fadeStart' | 'fadeEnd', on: boolean) {
  const has = Object.prototype.hasOwnProperty.call(el.dataset, attr)
  if (on && !has) el.dataset[attr] = ''
  else if (!on && has) delete el.dataset[attr]
}

interface Edges {
  el: HTMLElement
  start: boolean
  end: boolean
  /** The strip's own gap, which its arrows take back so that they need no room. */
  gap: string
}

function measureFade(el: HTMLElement, scrollLeft = el.scrollLeft): Edges {
  const max = el.scrollWidth - el.clientWidth
  if (max <= SLACK) return { el, start: false, end: false, gap: '' }
  const style = getComputedStyle(el)
  const px = (value: string) => parseFloat(value) || 0
  // Right to left it counts down from zero.
  const at = Math.min(Math.abs(scrollLeft), max)
  // Within the strip's own padding nothing is cut off yet.
  return {
    el,
    start: at > Math.max(1, px(style.paddingInlineStart)),
    end: max - at > Math.max(1, px(style.paddingInlineEnd)),
    gap: `${px(style.columnGap)}px`,
  }
}

function draw({ el, start, end, gap }: Edges) {
  setFadeAttr(el, 'fadeStart', start)
  setFadeAttr(el, 'fadeEnd', end)
  if (!start && !end) return
  const arrows = arrowsOf.get(el) ?? addArrows(el)
  for (const arrow of [arrows.start, arrows.end]) arrow.style.setProperty('--strip-gap', gap)
}

function markMany(els: Iterable<HTMLElement>) {
  const results: Edges[] = []
  for (const el of els) {
    if (el.isConnected) results.push(measureFade(el))
  }
  results.forEach(draw)
}

const pendingMarks = new Set<HTMLElement>()
let markFrame = 0
function scheduleMark(el: HTMLElement) {
  pendingMarks.add(el)
  if (markFrame) return
  markFrame = requestAnimationFrame(() => {
    markFrame = 0
    const batch = [...pendingMarks]
    pendingMarks.clear()
    markMany(batch)
  })
}

const resize = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver((entries) => {
  for (const entry of entries) {
    const target = entry.target as HTMLElement
    const strip = targetToStrip.get(target) ?? target
    if (!strip.isConnected) {
      unobserveStrip(strip)
      continue
    }
    scheduleMark(strip)
  }
})

function unobserveStrip(strip: HTMLElement) {
  resize?.unobserve(strip)
  for (const item of activeStrips.get(strip) ?? []) {
    resize?.unobserve(item)
    targetToStrip.delete(item)
  }
  activeStrips.delete(strip)
  pendingMarks.delete(strip)
}

function cleanupRemovedStrips(nodes: NodeList) {
  for (const node of nodes) {
    if (!(node instanceof HTMLElement)) continue
    if (activeStrips.has(node) && !node.isConnected) unobserveStrip(node)
    for (const strip of node.querySelectorAll<HTMLElement>(STRIPS)) {
      if (activeStrips.has(strip) && !strip.isConnected) unobserveStrip(strip)
    }
  }
}

/** Whether the items of a strip are others than before. */
function observeItems(strip: HTMLElement): boolean {
  const old = activeStrips.get(strip)
  const items = new Set(itemsOf(strip))
  let changed = false
  for (const item of old ?? []) {
    if (items.has(item)) continue
    resize?.unobserve(item)
    targetToStrip.delete(item)
    changed = true
  }
  for (const item of items) {
    if (old?.has(item)) continue
    targetToStrip.set(item, strip)
    resize?.observe(item)
    changed = true
  }
  activeStrips.set(strip, items)
  return changed
}

export function adopt() {
  for (const el of activeStrips.keys()) if (!el.isConnected) unobserveStrip(el)

  const fresh: HTMLElement[] = []
  for (const el of document.querySelectorAll<HTMLElement>(STRIPS)) {
    if (activeStrips.has(el)) {
      if (observeItems(el)) scheduleMark(el)
      continue
    }
    fresh.push(el)
  }
  if (fresh.length === 0) return

  // Read phase: compute active scroll offsets and fades for every new strip before writing DOM.
  const scrollWrites: Array<{ el: HTMLElement; nextScrollLeft: number }> = []
  const fadeWrites: Edges[] = []
  for (const el of fresh) {
    const firstSight = !seen.has(el)
    seen.add(el)
    let scrollLeft = el.scrollLeft
    const max = el.scrollWidth - el.clientWidth
    if (firstSight && max > 0) {
      const active = el.querySelector<HTMLElement>(ACTIVE)
      if (active) {
        const box = el.getBoundingClientRect()
        const item = active.getBoundingClientRect()
        // Of one wider than the room between the arrows its start stays in view.
        if (item.right > box.right - EDGE_PX)
          scrollLeft += Math.max(0, Math.min(item.right - box.right + EDGE_PX, item.left - box.left))
        else if (item.left < box.left + EDGE_PX) scrollLeft -= box.left + EDGE_PX - item.left
        // No further than the strip goes, or the fades below count what it can't scroll.
        scrollLeft = getComputedStyle(el).direction === 'rtl' ? Math.min(0, Math.max(-max, scrollLeft)) : Math.max(0, Math.min(max, scrollLeft))
        if (scrollLeft !== el.scrollLeft) scrollWrites.push({ el, nextScrollLeft: scrollLeft })
      }
    }
    fadeWrites.push(measureFade(el, scrollLeft))
  }

  // Write phase + attach observers.
  for (const w of scrollWrites) w.el.scrollLeft = w.nextScrollLeft
  for (const f of fadeWrites) {
    draw(f)
    resize?.observe(f.el)
    observeItems(f.el)
  }
}

if (typeof document !== 'undefined') {
  document.addEventListener(
    'scroll',
    (event) => {
      const el = event.target
      if (el instanceof HTMLElement && seen.has(el)) scheduleMark(el)
    },
    { capture: true, passive: true },
  )
  let cancelAdopt: (() => void) | null = null
  new MutationObserver((records) => {
    for (const record of records) {
      if (record.removedNodes.length > 0) cleanupRemovedStrips(record.removedNodes)
    }
    if (cancelAdopt) return
    cancelAdopt = afterPaint(() => {
      cancelAdopt = null
      adopt()
    })
  }).observe(document.documentElement, { childList: true, subtree: true })
}

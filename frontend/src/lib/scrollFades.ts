import { afterPaint } from './afterPaint'

// Sideways strips (tab rows, the stats range, saved filters) clip on a phone with no hint that more
// sits off screen. This marks each strip's overflowing edges so theme.css can fade them, and on
// first sight scrolls the active item into view so a deep tab is never hidden past the edge.
const STRIPS =
  '.series-tabs, .stats-range, .stats-rail-links, .library-saved-filters, .discover-seeds-row, .discover-taste-chips, .chip-strip'
const ACTIVE = '[aria-selected="true"], [data-active="true"], [data-active=""], [aria-current="page"]'

const seen = new WeakSet<HTMLElement>()
const activeStrips = new Map<HTMLElement, Element | null>()
const targetToStrip = new WeakMap<Element, HTMLElement>()

// A strip sized to its content can still report a few pixels of overflow from subpixel rounding at
// some zoom levels, which faded the last item of a row that fits (the stats range's "All").
const SLACK = 4

function setFadeAttr(el: HTMLElement, attr: 'fadeStart' | 'fadeEnd', on: boolean) {
  const has = Object.prototype.hasOwnProperty.call(el.dataset, attr)
  if (on && !has) el.dataset[attr] = ''
  else if (!on && has) delete el.dataset[attr]
}

function measureFade(el: HTMLElement) {
  const max = el.scrollWidth - el.clientWidth
  return {
    el,
    start: max > SLACK && el.scrollLeft > 1,
    end: max > SLACK && el.scrollLeft < max - 1,
  }
}

function markMany(els: Iterable<HTMLElement>) {
  const results: Array<{ el: HTMLElement; start: boolean; end: boolean }> = []
  for (const el of els) {
    if (el.isConnected) results.push(measureFade(el))
  }
  for (const r of results) {
    setFadeAttr(r.el, 'fadeStart', r.start)
    setFadeAttr(r.el, 'fadeEnd', r.end)
  }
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
  const child = activeStrips.get(strip) ?? null
  resize?.unobserve(strip)
  if (child) {
    resize?.unobserve(child)
    targetToStrip.delete(child)
  }
  activeStrips.delete(strip)
}

export function adopt() {
  for (const [el, child] of activeStrips) {
    if (!el.isConnected) {
      unobserveStrip(el)
    } else if (child && (!child.isConnected || el.firstElementChild !== child)) {
      resize?.unobserve(child)
      targetToStrip.delete(child)
      activeStrips.set(el, null)
    }
  }

  const fresh: HTMLElement[] = []
  for (const el of document.querySelectorAll<HTMLElement>(STRIPS)) {
    if (activeStrips.has(el)) {
      const nextChild = el.firstElementChild
      if (nextChild && activeStrips.get(el) !== nextChild) {
        targetToStrip.set(nextChild, el)
        resize?.observe(nextChild)
        activeStrips.set(el, nextChild)
        scheduleMark(el)
      }
      continue
    }
    fresh.push(el)
  }
  if (fresh.length === 0) return

  // Read phase: compute active scroll offsets and fades for every new strip before writing DOM.
  const scrollWrites: Array<{ el: HTMLElement; nextScrollLeft: number }> = []
  const fadeWrites: Array<{ el: HTMLElement; start: boolean; end: boolean }> = []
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
        const pad = 24
        if (item.right > box.right - pad) scrollLeft += item.right - box.right + pad
        else if (item.left < box.left + pad) scrollLeft -= box.left + pad - item.left
        if (scrollLeft !== el.scrollLeft) scrollWrites.push({ el, nextScrollLeft: scrollLeft })
      }
    }
    fadeWrites.push({
      el,
      start: max > SLACK && scrollLeft > 1,
      end: max > SLACK && scrollLeft < max - 1,
    })
  }

  // Write phase + attach observers.
  for (const w of scrollWrites) w.el.scrollLeft = w.nextScrollLeft
  for (const f of fadeWrites) {
    setFadeAttr(f.el, 'fadeStart', f.start)
    setFadeAttr(f.el, 'fadeEnd', f.end)
    resize?.observe(f.el)
    const child = f.el.firstElementChild
    if (child) {
      targetToStrip.set(child, f.el)
      resize?.observe(child)
    }
    activeStrips.set(f.el, child)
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
  new MutationObserver(() => {
    if (cancelAdopt) return
    cancelAdopt = afterPaint(() => {
      cancelAdopt = null
      adopt()
    })
  }).observe(document.documentElement, { childList: true, subtree: true })
}

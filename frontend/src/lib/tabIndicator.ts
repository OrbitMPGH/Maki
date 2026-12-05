import { afterPaint } from './afterPaint'

// Drives the sliding ink-bar (`::before`) on every `.series-tabs` rail (page tabs, series tabs,
// and sub-tabs). Mirrors scrollFades.ts so every tab strip picks it up without per-page wiring.
const LIST_SELECTOR = '.series-tabs'
const ACTIVE_SELECTOR = '.series-tab[data-active], .series-tab[aria-selected="true"]'

interface ListState {
  ready: boolean
  visible: boolean
  lastActive: HTMLElement | null
  enableFrame: number
}

const states = new WeakMap<HTMLElement, ListState>()
const observedTabs = new WeakSet<HTMLElement>()
const pending = new Map<HTMLElement, boolean>() // list -> animate
let flushFrame = 0

function schedule(list: HTMLElement, animate: boolean) {
  const prev = pending.get(list)
  // A non-animated layout sync (resize, visibility restore) wins over an animation in the same frame.
  pending.set(list, prev === undefined ? animate : prev && animate)
  if (flushFrame) return
  flushFrame = requestAnimationFrame(() => {
    flushFrame = 0
    const batch = [...pending.entries()]
    pending.clear()
    flush(batch)
  })
}

function flush(batch: Array<[HTMLElement, boolean]>) {
  // Read phase: measure every queued tab strip before mutating any DOM styles or attributes.
  const measurements: Array<{
    list: HTMLElement
    animate: boolean
    active: HTMLElement | null
    x: number
    width: number
    visible: boolean
  }> = []

  for (const [list, animate] of batch) {
    if (!list.isConnected) continue
    const active = list.querySelector<HTMLElement>(ACTIVE_SELECTOR)
    if (!active) {
      measurements.push({ list, animate: false, active: null, x: 0, width: 0, visible: false })
      continue
    }
    const listRect = list.getBoundingClientRect()
    const tabRect = active.getBoundingClientRect()
    const visible = listRect.width > 0 && tabRect.width > 0 && list.offsetWidth > 0
    const scaleX = visible ? listRect.width / list.offsetWidth : 1
    const x = visible ? (tabRect.left - listRect.left) / scaleX + list.scrollLeft - list.clientLeft : 0
    const width = visible ? tabRect.width / scaleX : 0
    measurements.push({ list, animate, active, x, width, visible })
  }

  // Write phase.
  for (const m of measurements) {
    const state = states.get(m.list)
    if (!state) continue

    if (!m.active) {
      if (state.enableFrame) {
        cancelAnimationFrame(state.enableFrame)
        state.enableFrame = 0
      }
      state.ready = false
      state.visible = false
      state.lastActive = null
      delete m.list.dataset.inkReady
      delete m.list.dataset.inkAnimated
      continue
    }

    if (!m.visible) {
      state.visible = false
      continue
    }

    const shouldAnimate = m.animate && state.ready && state.visible && state.lastActive !== null && state.lastActive !== m.active
    state.lastActive = m.active
    state.visible = true
    state.ready = true

    if (state.enableFrame) {
      cancelAnimationFrame(state.enableFrame)
      state.enableFrame = 0
    }

    if (shouldAnimate) {
      m.list.dataset.inkAnimated = ''
    } else {
      delete m.list.dataset.inkAnimated
    }

    m.list.style.setProperty('--tab-ink-x', `${m.x}px`)
    m.list.style.setProperty('--tab-ink-w', `${m.width}`)
    m.list.dataset.inkReady = ''

    if (!shouldAnimate) {
      const target = m.list
      state.enableFrame = requestAnimationFrame(() => {
        state.enableFrame = 0
        if (target.isConnected && states.get(target)?.ready) {
          target.dataset.inkAnimated = ''
        }
      })
    }
  }
}

const resize =
  typeof ResizeObserver === 'undefined'
    ? null
    : new ResizeObserver((entries) => {
        for (const entry of entries) {
          const el = entry.target as HTMLElement
          const list = el.matches(LIST_SELECTOR) ? el : el.closest<HTMLElement>(LIST_SELECTOR)
          if (list && states.has(list)) schedule(list, false)
        }
      })

function observeTabChildren(list: HTMLElement) {
  if (!resize) return
  for (const tab of list.querySelectorAll<HTMLElement>('.series-tab')) {
    if (observedTabs.has(tab)) continue
    observedTabs.add(tab)
    resize.observe(tab)
  }
}

function adoptList(list: HTMLElement) {
  if (states.has(list)) {
    observeTabChildren(list)
    return
  }
  states.set(list, { ready: false, visible: false, lastActive: null, enableFrame: 0 })
  resize?.observe(list)
  observeTabChildren(list)
  schedule(list, false)
}

function adoptAll() {
  for (const list of document.querySelectorAll<HTMLElement>(LIST_SELECTOR)) {
    adoptList(list)
  }
}

if (typeof document !== 'undefined') {
  let cancelAdopt: (() => void) | null = null
  const scheduleAdopt = () => {
    if (cancelAdopt) return
    cancelAdopt = afterPaint(() => {
      cancelAdopt = null
      adoptAll()
    })
  }

  new MutationObserver((records) => {
    let sawTreeChange = false
    for (const record of records) {
      if (record.type === 'attributes') {
        const target = record.target
        if (target instanceof HTMLElement && target.classList.contains('series-tab')) {
          const list = target.closest<HTMLElement>(LIST_SELECTOR)
          if (list) {
            if (!states.has(list)) adoptList(list)
            else schedule(list, true)
          }
        }
      } else if (record.type === 'childList') {
        const target = record.target
        if (target instanceof HTMLElement) {
          const list = target.matches(LIST_SELECTOR) ? target : target.closest<HTMLElement>(LIST_SELECTOR)
          if (list && states.has(list)) {
            observeTabChildren(list)
            schedule(list, false)
            continue
          }
        }
        sawTreeChange = true
      }
    }
    if (sawTreeChange) scheduleAdopt()
  }).observe(document.documentElement, {
    childList: true,
    subtree: true,
    attributes: true,
    attributeFilter: ['data-active', 'aria-selected'],
  })

  if (document.fonts?.ready) {
    void document.fonts.ready.then(() => {
      for (const list of document.querySelectorAll<HTMLElement>(LIST_SELECTOR)) {
        if (states.has(list)) schedule(list, false)
      }
    })
  }

  scheduleAdopt()
}

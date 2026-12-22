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
  tabs: Set<HTMLElement>
}

const states = new WeakMap<HTMLElement, ListState>()
const pending = new Set<HTMLElement>()
let flushFrame = 0

function schedule(list: HTMLElement) {
  pending.add(list)
  if (flushFrame) return
  flushFrame = requestAnimationFrame(() => {
    flushFrame = 0
    const batch = [...pending]
    pending.clear()
    flush(batch)
  })
}

function unobserveList(list: HTMLElement) {
  const state = states.get(list)
  if (!state) return
  if (state.enableFrame) {
    cancelAnimationFrame(state.enableFrame)
    state.enableFrame = 0
  }
  resize?.unobserve(list)
  for (const tab of state.tabs) resize?.unobserve(tab)
  state.tabs.clear()
  states.delete(list)
  pending.delete(list)
}

function flush(batch: HTMLElement[]) {
  // Read phase: measure every queued tab strip before mutating any DOM styles or attributes.
  const measurements: Array<{
    list: HTMLElement
    active: HTMLElement | null
    x: number
    width: number
    visible: boolean
  }> = []

  for (const list of batch) {
    if (!list.isConnected) {
      unobserveList(list)
      continue
    }
    const active = list.querySelector<HTMLElement>(ACTIVE_SELECTOR)
    if (!active) {
      measurements.push({ list, active: null, x: 0, width: 0, visible: false })
      continue
    }
    const listRect = list.getBoundingClientRect()
    const tabRect = active.getBoundingClientRect()
    const visible = listRect.width > 0 && tabRect.width > 0 && list.offsetWidth > 0
    const scaleX = visible ? listRect.width / list.offsetWidth : 1
    const x = visible ? (tabRect.left - listRect.left) / scaleX + list.scrollLeft - list.clientLeft : 0
    const width = visible ? tabRect.width / scaleX : 0
    measurements.push({ list, active, x, width, visible })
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

    // Only snap on first placement or when a hidden rail becomes visible again; once visible, keep
    // `data-ink-animated` so a same-frame scrollbar resize retargets instead of aborting the glide.
    const keepAnimated = state.ready && state.visible
    state.lastActive = m.active
    state.visible = true
    state.ready = true

    if (state.enableFrame) {
      cancelAnimationFrame(state.enableFrame)
      state.enableFrame = 0
    }

    if (keepAnimated) {
      m.list.dataset.inkAnimated = ''
    } else {
      delete m.list.dataset.inkAnimated
    }

    m.list.style.setProperty('--tab-ink-x', `${m.x}px`)
    // The bar is 100px wide in theme.css, so this is its scale.
    m.list.style.setProperty('--tab-ink-w', `${m.width / 100}`)
    m.list.dataset.inkReady = ''

    if (!keepAnimated) {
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
          if (list && states.has(list)) schedule(list)
        }
      })

function syncTabObservers(list: HTMLElement, state: ListState) {
  if (!resize) return
  const current = new Set(list.querySelectorAll<HTMLElement>('.series-tab'))
  for (const oldTab of state.tabs) {
    if (!current.has(oldTab)) {
      resize.unobserve(oldTab)
      state.tabs.delete(oldTab)
    }
  }
  for (const tab of current) {
    if (!state.tabs.has(tab)) {
      state.tabs.add(tab)
      resize.observe(tab)
    }
  }
}

function adoptList(list: HTMLElement) {
  const existing = states.get(list)
  if (existing) {
    syncTabObservers(list, existing)
    return
  }
  const state: ListState = {
    ready: false,
    visible: false,
    lastActive: null,
    enableFrame: 0,
    tabs: new Set(),
  }
  states.set(list, state)
  resize?.observe(list)
  syncTabObservers(list, state)
  schedule(list)
}

function adoptAll() {
  for (const list of document.querySelectorAll<HTMLElement>(LIST_SELECTOR)) {
    adoptList(list)
  }
}

function cleanupRemoved(nodes: NodeList) {
  for (const node of nodes) {
    if (!(node instanceof HTMLElement)) continue
    if (node.matches(LIST_SELECTOR) && !node.isConnected) {
      unobserveList(node)
    }
    for (const list of node.querySelectorAll<HTMLElement>(LIST_SELECTOR)) {
      if (!list.isConnected) unobserveList(list)
    }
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
            else schedule(list)
          }
        }
      } else if (record.type === 'childList') {
        if (record.removedNodes.length > 0) cleanupRemoved(record.removedNodes)
        const target = record.target
        if (target instanceof HTMLElement) {
          const list = target.matches(LIST_SELECTOR) ? target : target.closest<HTMLElement>(LIST_SELECTOR)
          if (list && states.has(list)) {
            syncTabObservers(list, states.get(list)!)
            schedule(list)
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
        if (states.has(list)) schedule(list)
      }
    })
  }

  scheduleAdopt()
}

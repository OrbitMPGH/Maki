import { copyText } from '../../lib/clipboard'
import type { StripBand } from './stripFraming'

export const ADAPTIVE_DEBUG_STORAGE_KEY = 'maki-adaptive-debug'
const MAX_TURNS = 120
const MAX_EVENTS = 160

export interface AnchorSnapshot {
  page: number
  chapterPage: number
  fraction: number
  imgTop: number
  imgBottom: number
  imgHeight: number
  naturalWidth: number
  naturalHeight: number
  complete: boolean
  loadedAttr: boolean
  src: string
}

export interface TurnTrigger {
  source: 'key' | 'tap' | 'other'
  key?: string
  code?: string
  combo?: string
  repeat?: boolean
  timeStamp?: number
  targetTag?: string
  pointerType?: string
  clientX?: number
  clientY?: number
  yShare?: number
}

export interface StripFramingTrace {
  direction: 1 | -1
  from: number
  height: number
  max: number
  start: number
  edge: number
  coverage: StripBand[]
  gaps: StripBand[]
  cutGaps?: StripBand[]
  range?: StripBand
  rangeStart?: number
  rangeEnd?: number
  firstGap: number
  usedNextSection: boolean
  beforeIndex?: number
  afterIndex?: number
  sectionTop?: number
  sectionBottom?: number
  beforeGap?: StripBand
  joinedEarlier: number
  joinedLater: number
  rawNext?: number
  returned?: number
  candidateCount?: number
  planSteps?: number[]
  chosenCost?: number
  outcome:
    | 'no-coverage'
    | 'no-section'
    | 'unsampled-top'
    | 'gap-guard'
    | 'min-step'
    | 'centered'
    | 'tall-bottom'
    | 'tall-top-after-gutter'
    | 'dp-plan'
}

export interface GutterTileDebug {
  id: string
  pageIndex: number
  chunk: number
  cachedBefore: boolean
  sampledNow: boolean
  guttersCount: number
  fullGutter: boolean
  sampleMs?: number
}

export interface GutterPageDebug {
  index: number
  top: number
  bottom: number
  height: number
  naturalWidth: number
  naturalHeight: number
  complete: boolean
  loadedAttr: boolean
  tileCount: number
}

export interface GutterPlanTrace {
  canSample: boolean
  pageRef: number
  low: number
  high: number
  pages: GutterPageDebug[]
  tiles: GutterTileDebug[]
  syncSampledCount: number
  framing?: StripFramingTrace
  returned?: number
}

export interface SkippedPageInspection {
  page: number
  chapterPage: number
  fromFrac: number
  toFrac: number
  heightPx: number
  sampledWidth: number
  sampledHeight: number
  maxRowVar: number
  maxRowRange: number
  nonQuietRows: number
  totalRows: number
  blankDraw: boolean
  loadedAttr: boolean
  naturalWidth: number
  naturalHeight: number
}

export interface ScrollSample {
  t: number
  scrollTop: number
  scrollHeight: number
}

export interface AdaptiveTurnRecord {
  id: number
  isoTime: string
  at: number
  msSincePrevTurn: number | null
  chapterId: number | null
  seriesTitle: string | null
  chapterLabel: string | null
  trigger: TurnTrigger
  direction: 1 | -1
  prefs: {
    fit: string
    scale: number
    pageGap: number
    adaptiveScroll: boolean
    enhance: string
    zoom: number
    chrome: boolean
    scrollBehavior: ScrollBehavior
  }
  before: {
    scrollTop: number
    clientHeight: number
    clientWidth: number
    scrollHeight: number
    max: number
    topAnchor: AnchorSnapshot | null
    bottomAnchor: AnchorSnapshot | null
  }
  step: {
    last: { from: number; top: number; at: number; max: number; width: number; height: number } | null
    sameLayout: boolean
    arrived: boolean
    chained: boolean
    reversing: boolean
    from: number
    fallback: number
    target: number
    usedFallback: boolean
    plannedDelta: number
    plannedSkipPx: number
  }
  gutters: GutterPlanTrace | null
  settled: {
    ms: number
    reason: 'scrollend' | 'quiet' | 'next-turn' | 'timeout'
    scrollTop: number
    scrollHeight: number
    scrollHeightDelta: number
    overshootPx: number
    topAnchor: AnchorSnapshot | null
    bottomAnchor: AnchorSnapshot | null
    samples: ScrollSample[]
    skippedBand: SkippedPageInspection[] | null
    skippedHasContent: boolean
  } | null
  flags: string[]
  userMarked: boolean
}

export interface AdaptiveAuxEvent {
  at: number
  isoTime: string
  kind: string
  detail: Record<string, unknown>
}

export interface AdaptiveDebugSnapshot {
  enabled: boolean
  turns: AdaptiveTurnRecord[]
  flaggedCount: number
  debouncedCount: number
  lastTurn: AdaptiveTurnRecord | null
}

let enabledCache: boolean | null = null

export function isAdaptiveDebugEnabled(): boolean {
  if (typeof window === 'undefined') return false
  if (enabledCache !== null) return enabledCache
  try {
    const params = new URLSearchParams(window.location.search)
    if (params.get('debugScroll') === '1') {
      localStorage.setItem(ADAPTIVE_DEBUG_STORAGE_KEY, '1')
      enabledCache = true
      return true
    }
    if (params.get('debugScroll') === '0') {
      localStorage.removeItem(ADAPTIVE_DEBUG_STORAGE_KEY)
      enabledCache = false
      return false
    }
    enabledCache = localStorage.getItem(ADAPTIVE_DEBUG_STORAGE_KEY) === '1'
  } catch {
    enabledCache = false
  }
  return enabledCache
}

function round1(value: number): number {
  return Math.round(value * 10) / 10
}

function round4(value: number): number {
  return Math.round(value * 10000) / 10000
}

export function roundBand(band: StripBand): StripBand {
  return { top: round1(band.top), bottom: round1(band.bottom) }
}

function listStripImages(scroller: HTMLElement): HTMLImageElement[] {
  return Array.from(scroller.querySelectorAll<HTMLImageElement>('.reader-continuous img[data-page]'))
}

export function anchorAtY(scroller: HTMLElement, y: number, firstPage: number): AnchorSnapshot | null {
  const origin = scroller.getBoundingClientRect().top + scroller.clientTop - scroller.scrollTop
  const images = listStripImages(scroller)
  for (const image of images) {
    const box = image.getBoundingClientRect()
    const clip = image.parentElement?.dataset.cut ? image.parentElement.getBoundingClientRect().bottom : box.bottom
    const top = box.top - origin
    const bottom = Math.min(box.bottom, clip) - origin
    if (bottom > top && y >= top - 0.5 && y <= bottom + 0.5) {
      const page = Number(image.dataset.page)
      return {
        page,
        chapterPage: firstPage + page,
        fraction: round4(Math.min(1, Math.max(0, (y - top) / (box.height || 1)))),
        imgTop: round1(top),
        imgBottom: round1(bottom),
        imgHeight: round1(box.height),
        naturalWidth: image.naturalWidth,
        naturalHeight: image.naturalHeight,
        complete: image.complete,
        loadedAttr: image.dataset.loaded === 'true',
        src: image.currentSrc || image.src,
      }
    }
  }
  return null
}

/**
 * Samples the actual pixels of the band skipped between two anchors (forward: old bottom -> new top,
 * backward: new bottom -> old top) using a scratch canvas. Detects both real art and blank draws.
 */
function inspectSkippedBand(
  scroller: HTMLElement,
  firstPage: number,
  fromAnchor: AnchorSnapshot,
  toAnchor: AnchorSnapshot,
): SkippedPageInspection[] {
  const images = listStripImages(scroller)
  const byPage = new Map<number, HTMLImageElement>()
  for (const image of images) {
    const idx = Number(image.dataset.page)
    if (Number.isFinite(idx)) byPage.set(idx, image)
  }

  const results: SkippedPageInspection[] = []
  const canvas = document.createElement('canvas')
  const startPage = Math.min(fromAnchor.page, toAnchor.page)
  const endPage = Math.max(fromAnchor.page, toAnchor.page)

  for (let p = startPage; p <= endPage; p++) {
    const image = byPage.get(p)
    if (!image) continue
    const fromFrac = p === startPage ? (startPage === fromAnchor.page ? fromAnchor.fraction : toAnchor.fraction) : 0
    const toFrac = p === endPage ? (endPage === toAnchor.page ? toAnchor.fraction : fromAnchor.fraction) : 1
    if (toFrac <= fromFrac + 0.0005) continue

    const box = image.getBoundingClientRect()
    const heightPx = round1((toFrac - fromFrac) * box.height)
    const { naturalWidth: nw, naturalHeight: nh } = image
    if (!image.complete || !nw || !nh) {
      results.push({
        page: p,
        chapterPage: firstPage + p,
        fromFrac: round4(fromFrac),
        toFrac: round4(toFrac),
        heightPx,
        sampledWidth: 0,
        sampledHeight: 0,
        maxRowVar: 0,
        maxRowRange: 0,
        nonQuietRows: 0,
        totalRows: 0,
        blankDraw: true,
        loadedAttr: image.dataset.loaded === 'true',
        naturalWidth: nw,
        naturalHeight: nh,
      })
      continue
    }

    const sy = Math.max(0, Math.floor(fromFrac * nh))
    const ey = Math.min(nh, Math.ceil(toFrac * nh))
    const sh = Math.max(1, ey - sy)
    const sw = Math.min(nw, 320)
    const dh = Math.max(1, Math.min(2000, Math.round((sh * sw) / nw)))
    canvas.width = sw
    canvas.height = dh
    const ctx = canvas.getContext('2d', { willReadFrequently: true })
    if (!ctx) continue
    ctx.clearRect(0, 0, sw, dh)
    let data: Uint8ClampedArray
    try {
      ctx.drawImage(image, 0, sy, nw, sh, 0, 0, sw, dh)
      data = ctx.getImageData(0, 0, sw, dh).data
    } catch {
      continue
    }

    let anyAlpha = false
    let maxRowVar = 0
    let maxRowRange = 0
    let nonQuietRows = 0
    const sums = [0, 0, 0]
    const squares = [0, 0, 0]
    const mins = [255, 255, 255]
    const maxs = [0, 0, 0]
    const lastMean = [0, 0, 0]

    for (let y = 0; y < dh; y++) {
      sums.fill(0)
      squares.fill(0)
      mins.fill(255)
      maxs.fill(0)
      for (let x = 0; x < sw; x++) {
        const off = (y * sw + x) * 4
        if (data[off + 3] > 0) anyAlpha = true
        for (let c = 0; c < 3; c++) {
          const v = data[off + c]
          sums[c] += v
          squares[c] += v * v
          if (v < mins[c]) mins[c] = v
          if (v > maxs[c]) maxs[c] = v
        }
      }
      let quiet = true
      for (let c = 0; c < 3; c++) {
        const mean = sums[c] / sw
        const variance = squares[c] / sw - mean * mean
        const range = maxs[c] - mins[c]
        if (variance > maxRowVar) maxRowVar = variance
        if (range > maxRowRange) maxRowRange = range
        if (variance > 16 || (y > 0 && Math.abs(mean - lastMean[c]) > 5)) quiet = false
        lastMean[c] = mean
      }
      if (!quiet) nonQuietRows++
    }

    results.push({
      page: p,
      chapterPage: firstPage + p,
      fromFrac: round4(fromFrac),
      toFrac: round4(toFrac),
      heightPx,
      sampledWidth: sw,
      sampledHeight: dh,
      maxRowVar: round1(maxRowVar),
      maxRowRange,
      nonQuietRows,
      totalRows: dh,
      blankDraw: !anyAlpha,
      loadedAttr: image.dataset.loaded === 'true',
      naturalWidth: nw,
      naturalHeight: nh,
    })
  }

  return results
}

class AdaptiveDebugStore {
  private turns: AdaptiveTurnRecord[] = []
  private events: AdaptiveAuxEvent[] = []
  private listeners = new Set<() => void>()
  private nextId = 1
  private lastPlan: GutterPlanTrace | null = null
  private pendingSettle: (() => void) | null = null
  private snapshot: AdaptiveDebugSnapshot = { enabled: false, turns: [], flaggedCount: 0, debouncedCount: 0, lastTurn: null }

  private emit() {
    const flaggedCount = this.turns.filter((turn) => turn.userMarked || turn.flags.includes('CONTENT_SKIPPED') || turn.flags.includes('OVERSHOOT')).length
    const debouncedCount = this.events.filter((event) => event.kind === 'step-debounced').length
    this.snapshot = {
      enabled: isAdaptiveDebugEnabled(),
      turns: [...this.turns],
      flaggedCount,
      debouncedCount,
      lastTurn: this.turns.at(-1) ?? null,
    }
    for (const listener of this.listeners) listener()
  }

  subscribe = (listener: () => void) => {
    this.listeners.add(listener)
    return () => {
      this.listeners.delete(listener)
    }
  }

  getSnapshot = (): AdaptiveDebugSnapshot => {
    const enabled = isAdaptiveDebugEnabled()
    if (this.snapshot.enabled !== enabled) {
      this.snapshot = { ...this.snapshot, enabled }
    }
    return this.snapshot
  }

  setEnabled(value: boolean) {
    enabledCache = value
    try {
      if (value) localStorage.setItem(ADAPTIVE_DEBUG_STORAGE_KEY, '1')
      else localStorage.removeItem(ADAPTIVE_DEBUG_STORAGE_KEY)
    } catch {
      // ignore
    }
    this.emit()
  }

  recordEvent(kind: string, detail: Record<string, unknown>) {
    if (!isAdaptiveDebugEnabled()) return
    this.events.push({ at: round1(performance.now()), isoTime: new Date().toISOString(), kind, detail })
    if (this.events.length > MAX_EVENTS) this.events.shift()
    if (kind === 'step-debounced') this.emit()
  }

  setLastGutterPlan(trace: GutterPlanTrace) {
    if (!isAdaptiveDebugEnabled()) return
    this.lastPlan = trace
  }

  takeLastGutterPlan(): GutterPlanTrace | null {
    const plan = this.lastPlan
    this.lastPlan = null
    return plan
  }

  recordTurn(
    scroller: HTMLElement,
    firstPage: number,
    record: Omit<AdaptiveTurnRecord, 'id' | 'isoTime' | 'msSincePrevTurn' | 'settled' | 'flags' | 'userMarked'>,
  ) {
    if (!isAdaptiveDebugEnabled()) return
    this.pendingSettle?.()
    this.pendingSettle = null

    const prev = this.turns.at(-1)
    const flags: string[] = []
    if (record.trigger.repeat) flags.push('KEY_REPEAT')
    if (record.step.chained) flags.push('CHAINED')
    if (record.step.reversing) flags.push('REVERSING')
    if (record.step.usedFallback) flags.push('FALLBACK')
    if (record.gutters?.tiles.some((tile) => tile.fullGutter)) flags.push('FULL_CHUNK_GUTTER')
    if (record.step.plannedSkipPx > 20) flags.push(`PLANNED_SKIP_${Math.round(record.step.plannedSkipPx)}PX`)

    const entry: AdaptiveTurnRecord = {
      ...record,
      id: this.nextId++,
      isoTime: new Date().toISOString(),
      msSincePrevTurn: prev ? round1(record.at - prev.at) : null,
      settled: null,
      flags,
      userMarked: false,
    }
    this.turns.push(entry)
    if (this.turns.length > MAX_TURNS) this.turns.shift()
    this.emit()

    const samples: ScrollSample[] = [{ t: 0, scrollTop: round1(scroller.scrollTop), scrollHeight: scroller.scrollHeight }]
    const startAt = performance.now()
    let quietTimer = 0
    let hardTimer = 0
    let finalized = false

    const finalize = (reason: 'scrollend' | 'quiet' | 'next-turn' | 'timeout') => {
      if (finalized) return
      finalized = true
      window.clearTimeout(quietTimer)
      window.clearTimeout(hardTimer)
      scroller.removeEventListener('scroll', onScroll)
      scroller.removeEventListener('scrollend', onScrollEnd)
      if (this.pendingSettle === cancelForNext) this.pendingSettle = null

      const settledTop = scroller.scrollTop
      const settledHeight = scroller.scrollHeight
      const overshootPx = round1(settledTop - entry.step.target)
      const scrollHeightDelta = settledHeight - entry.before.scrollHeight
      const topAnchor = anchorAtY(scroller, settledTop, firstPage)
      const bottomAnchor = anchorAtY(scroller, settledTop + scroller.clientHeight, firstPage)

      let skippedBand: SkippedPageInspection[] | null = null
      let skippedHasContent = false
      if (
        entry.direction > 0 &&
        entry.before.bottomAnchor &&
        topAnchor &&
        topAnchor.page + topAnchor.fraction > entry.before.bottomAnchor.page + entry.before.bottomAnchor.fraction + 0.001
      ) {
        skippedBand = inspectSkippedBand(scroller, firstPage, entry.before.bottomAnchor, topAnchor)
        skippedHasContent = skippedBand.some((band) => band.nonQuietRows >= 2 || band.maxRowRange > 50 || band.blankDraw)
      } else if (
        entry.direction < 0 &&
        entry.before.topAnchor &&
        bottomAnchor &&
        bottomAnchor.page + bottomAnchor.fraction < entry.before.topAnchor.page + entry.before.topAnchor.fraction - 0.001
      ) {
        skippedBand = inspectSkippedBand(scroller, firstPage, bottomAnchor, entry.before.topAnchor)
        skippedHasContent = skippedBand.some((band) => band.nonQuietRows >= 2 || band.maxRowRange > 50 || band.blankDraw)
      }

      if (Math.abs(overshootPx) > 15 && reason !== 'next-turn') entry.flags.push('OVERSHOOT')
      if (Math.abs(scrollHeightDelta) > 20) entry.flags.push('LAYOUT_SHIFT')
      if (skippedHasContent) entry.flags.push('CONTENT_SKIPPED')

      entry.settled = {
        ms: round1(performance.now() - startAt),
        reason,
        scrollTop: round1(settledTop),
        scrollHeight: settledHeight,
        scrollHeightDelta,
        overshootPx,
        topAnchor,
        bottomAnchor,
        samples,
        skippedBand,
        skippedHasContent,
      }
      this.emit()
    }

    const cancelForNext = () => finalize('next-turn')
    this.pendingSettle = cancelForNext

    const onScroll = () => {
      const elapsed = round1(performance.now() - startAt)
      if (samples.length < 16 && elapsed - (samples.at(-1)?.t ?? 0) >= 40) {
        samples.push({ t: elapsed, scrollTop: round1(scroller.scrollTop), scrollHeight: scroller.scrollHeight })
      }
      window.clearTimeout(quietTimer)
      quietTimer = window.setTimeout(() => finalize('quiet'), 220)
    }
    const onScrollEnd = () => finalize('scrollend')

    scroller.addEventListener('scroll', onScroll, { passive: true })
    scroller.addEventListener('scrollend', onScrollEnd, { passive: true })
    quietTimer = window.setTimeout(() => finalize('quiet'), 320)
    hardTimer = window.setTimeout(() => finalize('timeout'), 1600)
  }

  markLastTurn(): AdaptiveTurnRecord | null {
    const last = this.turns.at(-1) ?? null
    if (last) {
      last.userMarked = true
      if (!last.flags.includes('USER_MARKED')) last.flags.push('USER_MARKED')
      this.emit()
    }
    return last
  }

  clear() {
    this.turns = []
    this.events = []
    this.emit()
  }

  buildReport(limit = 30) {
    return {
      capturedAt: new Date().toISOString(),
      userAgent: typeof navigator !== 'undefined' ? navigator.userAgent : '',
      devicePixelRatio: typeof window !== 'undefined' ? window.devicePixelRatio : 1,
      viewport: typeof window !== 'undefined' ? { width: window.innerWidth, height: window.innerHeight } : null,
      turnCount: this.turns.length,
      turns: this.turns.slice(-limit),
      events: this.events.slice(-60),
    }
  }

  async copyReport(limit = 20): Promise<boolean> {
    const text = JSON.stringify(this.buildReport(limit), null, 2)
    return copyText(text)
  }

  downloadReport() {
    const report = this.buildReport(MAX_TURNS)
    const blob = new Blob([JSON.stringify(report, null, 2)], { type: 'application/json' })
    const url = URL.createObjectURL(blob)
    const link = document.createElement('a')
    const stamp = new Date().toISOString().replace(/[:.]/g, '-')
    const chapter = this.turns.at(-1)?.chapterId ?? 'reader'
    link.href = url
    link.download = `maki-adaptive-debug-ch${chapter}-${stamp}.json`
    document.body.appendChild(link)
    link.click()
    link.remove()
    URL.revokeObjectURL(url)
  }
}

export const adaptiveDebug = new AdaptiveDebugStore()

declare global {
  interface Window {
    __makiAdaptiveDebug?: {
      enable: () => void
      disable: () => void
      dump: (limit?: number) => ReturnType<AdaptiveDebugStore['buildReport']>
      copy: (limit?: number) => Promise<boolean>
      download: () => void
      mark: () => AdaptiveTurnRecord | null
      clear: () => void
    }
  }
}

if (typeof window !== 'undefined') {
  window.__makiAdaptiveDebug = {
    enable: () => adaptiveDebug.setEnabled(true),
    disable: () => adaptiveDebug.setEnabled(false),
    dump: (limit = 30) => adaptiveDebug.buildReport(limit),
    copy: (limit = 20) => adaptiveDebug.copyReport(limit),
    download: () => adaptiveDebug.downloadReport(),
    mark: () => adaptiveDebug.markLastTurn(),
    clear: () => adaptiveDebug.clear(),
  }
}

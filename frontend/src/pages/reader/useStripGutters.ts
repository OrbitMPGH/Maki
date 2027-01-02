import { useEffect, type RefObject } from 'react'
import { adaptiveDebug, isAdaptiveDebugEnabled, type GutterTileDebug, type StripFramingTrace } from './adaptiveDebug'
import { shownBox } from './stripMeasure'
import type { StripTracker } from './stripPosition'
import { frameStripSection, mergeStripBands, type StripBand } from './stripFraming'

type Page = StripBand & { index: number; image: HTMLImageElement; height: number; clipTop: number }
type Sample = StripBand & { gutters: StripBand[]; cutBands: StripBand[] }
type Tile = StripBand & { image: HTMLImageElement; chunk: number; id: string }

const SAMPLE_WIDTH = 320
const CHUNK_ASPECT = 2
const SAMPLE_OVERLAP = 16
const MIN_BAND_ROWS = 3
const MAX_CHUNKS = 96
const WARM_CHUNKS = 24
const MAX_NEARBY_PAGES = 24
const LOOKAHEAD = 2.2
const TURN_SAMPLE_LIMIT = 4
const TURN_SAMPLE_BUDGET_MS = 32
const SCROLL_SETTLE_MS = 160
const IDLE_MIN_MS = 4
const IDLE_TIMEOUT_MS = 500
const IDLE_BACKOFF_MS = 100
const MAX_IDLE_DEFERRALS = 3
const FLAT_ROW_VAR_MAX = 16
const FLAT_ROW_MEAN_STEP_MAX = 16
const FADE_ROW_D2_MAX = 20
// Cut-cost-only bright background thresholds (never grant permission to skip unseen rows).
const BRIGHT_GROUND_MIN = 190
const GROUND_VAR_CAP = FLAT_ROW_VAR_MAX * 4
const GROUND_MIN_ROW_SHARE = 0.08
const BG_PIXEL_TOLERANCE = 55
const BG_ROW_SHARE_MIN = 0.92
const BG_ROW_EDGE_MAX = 55
const BG_ROW_D2_MAX = 22
const BOX_EDGE_MIN = 45
const BOX_EDGE_PERSIST_ROWS = 4
const BOX_EDGE_MIN_COL_GAP = 4

function distanceTo(band: StripBand, point: number): number {
  return Math.max(0, band.top - point, point - band.bottom)
}

function nearbyPages(
  scroller: HTMLElement,
  images: readonly (HTMLImageElement | null)[],
  page: number,
  low: number,
  high: number,
): Page[] {
  const origin = scroller.getBoundingClientRect().top + scroller.clientTop - scroller.scrollTop
  const pages: Page[] = []
  const add = (index: number) => {
    const image = images[index]
    if (!image) return null
    const box = image.getBoundingClientRect()
    const clip = shownBox(image)
    const top = box.top - origin
    const bottom = Math.min(box.bottom, clip.bottom) - origin
    const clipTop = Math.max(box.top, clip.top) - origin
    if (bottom > top && bottom >= low && top <= high) pages.push({ index, image, top, bottom, height: box.height, clipTop })
    return { top, bottom }
  }
  const anchor = Math.min(Math.max(0, page), images.length - 1)
  add(anchor)
  for (const direction of [-1, 1]) {
    for (let step = 1; step <= MAX_NEARBY_PAGES; step++) {
      const index = anchor + step * direction
      if (index < 0 || index >= images.length) break
      const box = add(index)
      if (box && (direction < 0 ? box.bottom < low : box.top > high)) break
    }
  }
  return pages
}

function chunks(page: Page, low: number, high: number, focus: number): number[] {
  const { image, top, height } = page
  if (!image.complete || !image.naturalWidth || !image.naturalHeight || image.dataset.failed) return []
  const chunkHeight = height * (image.naturalWidth * CHUNK_ASPECT) / image.naturalHeight
  const first = Math.floor(Math.max(0, low - top) / chunkHeight)
  const last = Math.min(Math.ceil(height / chunkHeight) - 1, Math.floor((Math.min(high, page.bottom) - top) / chunkHeight))
  const middle = Math.min(last, Math.max(first, Math.floor((focus - top) / chunkHeight)))
  const from = Math.max(first, middle - WARM_CHUNKS / 2)
  const to = Math.min(last, middle + WARM_CHUNKS / 2)
  return Array.from({ length: to - from + 1 }, (_, index) => from + index)
}

function extractRuns(mask: Uint8Array, share: (row: number) => number): StripBand[] {
  const bands: StripBand[] = []
  let from = -1
  for (let y = 0; y < mask.length; y++) {
    if (mask[y] && from < 0) from = y
    if (!mask[y] && from >= 0) {
      if (y - from >= MIN_BAND_ROWS) bands.push({ top: share(from), bottom: share(y) })
      from = -1
    }
  }
  if (from >= 0 && mask.length - from >= MIN_BAND_ROWS) {
    bands.push({ top: share(from), bottom: share(mask.length) })
  }
  return bands
}

function medianOf(values: number[]): number {
  if (values.length === 0) return 0
  values.sort((a, b) => a - b)
  const mid = Math.floor(values.length / 2)
  return values.length % 2 === 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2
}

/**
 * Finds conservative skippable flat/fade bands (`gutters`) and permissive bright-background
 * edge bands (`cutBands`, never used to authorize skipping unseen rows). Ends are kept in
 * fractions of the original page.
 */
function sampleGutters(canvas: HTMLCanvasElement, image: HTMLImageElement, chunk: number): Sample | null {
  const { naturalWidth: width, naturalHeight: height } = image
  const chunkHeight = width * CHUNK_ASPECT
  const overlap = Math.ceil((SAMPLE_OVERLAP * width) / SAMPLE_WIDTH)
  const start = Math.max(0, chunk * chunkHeight - overlap)
  const end = Math.min(height, (chunk + 1) * chunkHeight + overlap)
  const sw = Math.min(width, SAMPLE_WIDTH)
  const sh = Math.max(1, Math.round(((end - start) * sw) / width))
  canvas.width = sw
  canvas.height = sh
  const context = canvas.getContext('2d', { alpha: false, willReadFrequently: true })
  if (!context) return null
  context.fillStyle = '#fff'
  context.fillRect(0, 0, sw, sh)
  context.imageSmoothingQuality = 'high'
  let data: Uint8ClampedArray
  try {
    context.drawImage(image, 0, start, width, end - start, 0, 0, sw, sh)
    data = context.getImageData(0, 0, sw, sh).data
  } catch {
    return null
  }

  const share = (row: number) => (start + (row / sh) * (end - start)) / height
  const means = new Float32Array(sh * 3)
  const maxVars = new Float32Array(sh)
  const hmax = new Uint8Array(sh)
  const insideBox = new Uint8Array(sh)
  const skippable = new Uint8Array(sh)
  const edgeRun = new Uint8Array(sw)
  const sums = [0, 0, 0]
  const squares = [0, 0, 0]
  const prevPixel = [0, 0, 0]

  for (let y = 0; y < sh; y++) {
    sums.fill(0)
    squares.fill(0)
    let rowMaxEdge = 0
    let firstEdgeCol = -1
    let hasBoxEdges = false
    for (let x = 0; x < sw; x++) {
      const offset = (y * sw + x) * 4
      let step = 0
      for (let channel = 0; channel < 3; channel++) {
        const value = data[offset + channel]
        sums[channel] += value
        squares[channel] += value * value
        if (x > 0) {
          const diff = Math.abs(value - prevPixel[channel])
          if (diff > step) step = diff
        }
        prevPixel[channel] = value
      }
      if (step > rowMaxEdge) rowMaxEdge = step
      if (step >= BOX_EDGE_MIN) {
        const run = edgeRun[x] < 255 ? edgeRun[x] + 1 : 255
        edgeRun[x] = run
        if (run >= BOX_EDGE_PERSIST_ROWS) {
          if (firstEdgeCol < 0) firstEdgeCol = x
          else if (x - firstEdgeCol >= BOX_EDGE_MIN_COL_GAP) hasBoxEdges = true
        }
      } else {
        edgeRun[x] = 0
      }
    }
    hmax[y] = rowMaxEdge
    if (hasBoxEdges) {
      for (let k = Math.max(0, y - BOX_EDGE_PERSIST_ROWS + 1); k <= y; k++) insideBox[k] = 1
    }
    let rowVar = 0
    let maxDMean = 0
    let maxD2Mean = 0
    for (let channel = 0; channel < 3; channel++) {
      const mean = sums[channel] / sw
      means[y * 3 + channel] = mean
      const variance = squares[channel] / sw - mean * mean
      if (variance > rowVar) rowVar = variance
      if (y > 0) {
        const d1 = Math.abs(mean - means[(y - 1) * 3 + channel])
        if (d1 > maxDMean) maxDMean = d1
      }
      if (y > 1) {
        const d2 = Math.abs(mean - 2 * means[(y - 1) * 3 + channel] + means[(y - 2) * 3 + channel])
        if (d2 > maxD2Mean) maxD2Mean = d2
      }
    }
    maxVars[y] = rowVar
    const smooth =
      y === 0 ||
      maxDMean <= FLAT_ROW_MEAN_STEP_MAX ||
      (y > 1 && maxVars[y - 1] <= FLAT_ROW_VAR_MAX && maxD2Mean <= FADE_ROW_D2_MAX)
    if (rowVar <= FLAT_ROW_VAR_MAX && smooth) skippable[y] = 1
  }

  const gutters = extractRuns(skippable, share)
  const cutMask = new Uint8Array(skippable)

  // Estimate vertical-window ground color from low-variance rows (capped so busy art chunks
  // do not fabricate a ground color); only bright grounds contribute permissive cut bands.
  const sortedVars = maxVars.slice().sort()
  const varCutoff = Math.min(GROUND_VAR_CAP, Math.max(20, sortedVars[Math.floor(sortedVars.length * 0.25)] ?? 20))
  const bgR: number[] = []
  const bgG: number[] = []
  const bgB: number[] = []
  for (let y = 0; y < sh; y++) {
    if (maxVars[y] <= varCutoff) {
      bgR.push(means[y * 3])
      bgG.push(means[y * 3 + 1])
      bgB.push(means[y * 3 + 2])
    }
  }
  const minGroundRows = Math.max(MIN_BAND_ROWS, Math.floor(sh * GROUND_MIN_ROW_SHARE))
  const groundR = medianOf(bgR)
  const groundG = medianOf(bgG)
  const groundB = medianOf(bgB)

  if (bgR.length >= minGroundRows && Math.min(groundR, groundG, groundB) >= BRIGHT_GROUND_MIN) {
    const needed = Math.ceil(sw * BG_ROW_SHARE_MIN)
    for (let y = 0; y < sh; y++) {
      if (cutMask[y] || insideBox[y] || hmax[y] > BG_ROW_EDGE_MAX) continue
      if (y > 1) {
        let maxD2 = 0
        for (let c = 0; c < 3; c++) {
          const d2 = Math.abs(means[y * 3 + c] - 2 * means[(y - 1) * 3 + c] + means[(y - 2) * 3 + c])
          if (d2 > maxD2) maxD2 = d2
        }
        if (maxD2 > BG_ROW_D2_MAX) continue
      }
      let matching = 0
      for (let x = 0; x < sw; x++) {
        const offset = (y * sw + x) * 4
        if (
          Math.abs(data[offset] - groundR) <= BG_PIXEL_TOLERANCE &&
          Math.abs(data[offset + 1] - groundG) <= BG_PIXEL_TOLERANCE &&
          Math.abs(data[offset + 2] - groundB) <= BG_PIXEL_TOLERANCE
        ) {
          matching++
        }
      }
      if (matching >= needed) cutMask[y] = 1
    }
  }

  const cutBands = extractRuns(cutMask, share)
  return { top: start / height, bottom: end / height, gutters, cutBands }
}

export function useStripGutters(
  enabled: boolean,
  tracker: StripTracker | undefined,
  container: RefObject<HTMLDivElement | null>,
  images: RefObject<(HTMLImageElement | null)[]>,
  page: RefObject<number>,
  urls: string[],
) {
  useEffect(() => {
    const strip = container.current
    const scroller = strip?.parentElement
    if (!enabled || !tracker || !strip || !scroller || urls.length === 0) return

    const canvas = document.createElement('canvas')
    const cache = new Map<string, Sample | null>()
    const key = (image: HTMLImageElement, chunk: number) => `${image.currentSrc || image.src}:${chunk}`
    const points = (low: number, high: number) => nearbyPages(scroller, images.current, page.current, low, high)
    const canSample = () => scroller.scrollWidth <= scroller.clientWidth + 2
    const tilesFor = (item: Page, low: number, high: number, focus: number): Tile[] => {
      const { image } = item
      return chunks(item, low, high, focus).map((chunk) => {
        const height = item.height * image.naturalWidth * CHUNK_ASPECT / image.naturalHeight
        const top = item.top + chunk * height
        return { image, chunk, id: key(image, chunk), top, bottom: Math.min(item.bottom, top + height) }
      })
    }
    const remember = ({ id, image, chunk }: Tile) => {
      if (cache.size >= MAX_CHUNKS) cache.delete(cache.keys().next().value!)
      cache.set(id, sampleGutters(canvas, image, chunk))
    }

    let cancel: (() => void) | undefined
    let scrolling = false
    let scrollTimer: number | undefined
    let deferrals = 0
    const warm = (deadline?: IdleDeadline) => {
      cancel = undefined
      if (scrolling || !canSample()) return
      if (deadline && !deadline.didTimeout && deadline.timeRemaining() < IDLE_MIN_MS && deferrals < MAX_IDLE_DEFERRALS) {
        deferrals++
        const timer = window.setTimeout(() => {
          cancel = undefined
          schedule()
        }, IDLE_BACKOFF_MS)
        cancel = () => window.clearTimeout(timer)
        return
      }
      deferrals = 0
      const height = scroller.clientHeight
      const top = scroller.scrollTop
      const bottom = top + height
      const low = top - height * LOOKAHEAD
      const high = bottom + height * LOOKAHEAD
      const nearby = points(low, high).flatMap((item) => tilesFor(item, low, high, top + height / 2))
      const distance = (tile: Tile) => Math.min(distanceTo(tile, bottom), distanceTo(tile, top) + height / 4)
      nearby.sort((a, b) => distance(a) - distance(b))
      const next = nearby.slice(0, WARM_CHUNKS).find(({ id }) => !cache.has(id))
      if (!next) return
      remember(next)
      schedule()
    }
    function schedule() {
      if (scrolling || cancel) return
      if (typeof requestIdleCallback === 'function') {
        const id = requestIdleCallback(warm, { timeout: IDLE_TIMEOUT_MS })
        cancel = () => cancelIdleCallback(id)
      } else {
        const id = window.setTimeout(() => warm(), 48)
        cancel = () => window.clearTimeout(id)
      }
    }
    const onScroll = () => {
      scrolling = true
      deferrals = 0
      if (cancel) {
        cancel()
        cancel = undefined
      }
      if (scrollTimer !== undefined) window.clearTimeout(scrollTimer)
      scrollTimer = window.setTimeout(() => {
        scrollTimer = undefined
        scrolling = false
        schedule()
      }, SCROLL_SETTLE_MS)
    }

    const plan = (
      pages: { item: Page; tiles: Tile[] }[],
      from: number,
      height: number,
      direction: 1 | -1,
      max: number,
      onTrace?: (trace: StripFramingTrace) => void,
    ) => {
      const coverage: StripBand[] = []
      const gutters: StripBand[] = []
      const cutBands: StripBand[] = []
      let previousGutterAtEnd = false
      let previousCutAtEnd = false
      let previousSampledAtEnd = false
      for (let i = 0; i < pages.length; i++) {
        const { item, tiles } = pages[i]
        const previous = pages[i - 1]?.item
        let gutterAtStart = false
        let gutterAtEnd = false
        let cutAtStart = false
        let cutAtEnd = false
        let sampledAtStart = false
        let sampledAtEnd = false
        const project = (band: StripBand) => ({
          top: Math.max(item.clipTop, item.top + band.top * item.height),
          bottom: Math.min(item.bottom, item.top + band.bottom * item.height),
        })
        for (const { id } of tiles) {
          const sample = cache.get(id)
          if (!sample) continue
          const range = project(sample)
          if (range.bottom <= range.top) continue
          coverage.push(range)
          sampledAtStart ||= range.top <= item.clipTop + 1
          sampledAtEnd ||= range.bottom >= item.bottom - 1
          for (const gutter of sample.gutters) {
            const band = project(gutter)
            if (band.bottom <= band.top) continue
            gutters.push(band)
            gutterAtStart ||= band.top <= item.clipTop + 1
            gutterAtEnd ||= band.bottom >= item.bottom - 1
          }
          for (const cutBand of sample.cutBands) {
            const band = project(cutBand)
            if (band.bottom <= band.top) continue
            cutBands.push(band)
            cutAtStart ||= band.top <= item.clipTop + 1
            cutAtEnd ||= band.bottom >= item.bottom - 1
          }
        }
        // An unsampled side of the gap may be art, so the gap only counts once both sides are known.
        if (previous?.index === item.index - 1 && previous.bottom < item.clipTop && previousSampledAtEnd && sampledAtStart) {
          const displayGap = { top: previous.bottom, bottom: item.clipTop }
          coverage.push(displayGap)
          // The gap between two chapters holds the next one's heading, which a turn never skips.
          const joint = previous.image.closest('.reader-strip-part') !== item.image.closest('.reader-strip-part')
          // A display gap extends a gutter when both images are blank at the join.
          if (!joint && previousGutterAtEnd && gutterAtStart) gutters.push(displayGap)
          if (!joint && previousCutAtEnd && cutAtStart) cutBands.push(displayGap)
        }
        previousGutterAtEnd = gutterAtEnd
        previousCutAtEnd = cutAtEnd
        previousSampledAtEnd = sampledAtEnd
      }
      const first = pages[0]?.item
      const last = pages.at(-1)?.item
      return frameStripSection(
        from, height, max, direction, mergeStripBands(coverage), mergeStripBands(gutters),
        first?.index === 0 ? first.clipTop : undefined,
        last?.index === urls.length - 1 ? last.bottom : undefined,
        onTrace,
        mergeStripBands(cutBands),
      )
    }

    tracker.framedTarget = (from, direction, max) => {
      const debug = isAdaptiveDebugEnabled()
      if (!canSample()) {
        if (debug) {
          adaptiveDebug.setLastGutterPlan({
            canSample: false,
            pageRef: page.current,
            low: 0,
            high: 0,
            pages: [],
            tiles: [],
            syncSampledCount: 0,
          })
        }
        return
      }
      const height = scroller.clientHeight
      const low = from - height * LOOKAHEAD
      const high = from + height * (1 + LOOKAHEAD)
      const pages = points(low, high).sort((a, b) => a.index - b.index)
        .map((item) => ({ item, tiles: tilesFor(item, low, high, from + height / 2) }))
      let framingTrace: StripFramingTrace | undefined
      const onTrace = debug ? (trace: StripFramingTrace) => { framingTrace = trace } : undefined
      const cachedBeforeIds = debug ? new Set(pages.flatMap(({ tiles }) => tiles.filter(({ id }) => cache.has(id)).map(({ id }) => id))) : null
      const syncSampleTimes = debug ? new Map<string, number>() : null

      const reportDebug = (returned: number | undefined) => {
        if (!debug) return
        const tileDebug: GutterTileDebug[] = []
        for (const { item, tiles } of pages) {
          for (const tile of tiles) {
            const sample = cache.get(tile.id)
            const fullGutter = Boolean(
              sample &&
                sample.gutters.some((g) => g.top <= sample.top + 0.001 && g.bottom >= sample.bottom - 0.001),
            )
            tileDebug.push({
              id: tile.id,
              pageIndex: item.index,
              chunk: tile.chunk,
              cachedBefore: cachedBeforeIds?.has(tile.id) ?? false,
              sampledNow: syncSampleTimes?.has(tile.id) ?? false,
              guttersCount: sample ? sample.gutters.length : -1,
              fullGutter,
              sampleMs: syncSampleTimes?.get(tile.id),
            })
          }
        }
        adaptiveDebug.setLastGutterPlan({
          canSample: true,
          pageRef: page.current,
          low: Math.round(low * 10) / 10,
          high: Math.round(high * 10) / 10,
          pages: pages.map(({ item, tiles }) => ({
            index: item.index,
            top: Math.round(item.top * 10) / 10,
            bottom: Math.round(item.bottom * 10) / 10,
            height: Math.round(item.height * 10) / 10,
            naturalWidth: item.image.naturalWidth,
            naturalHeight: item.image.naturalHeight,
            complete: item.image.complete,
            loadedAttr: item.image.dataset.loaded === 'true',
            tileCount: tiles.length,
          })),
          tiles: tileDebug,
          syncSampledCount: syncSampleTimes?.size ?? 0,
          framing: framingTrace,
          returned: returned === undefined ? undefined : Math.round(returned * 10) / 10,
        })
      }

      const target = plan(pages, from, height, direction, max, onTrace)
      if (target !== undefined) {
        reportDebug(target)
        return target
      }

      // Rapid turns can reach loaded images before the idle callback has sampled them.
      const edge = direction > 0 ? from + height : from
      const priority = (tile: Tile) => distanceTo(tile, edge) +
        ((direction > 0 ? tile.bottom <= from : tile.top >= from + height) ? height * 0.85 : 0)
      const missing = pages.flatMap(({ tiles }) => tiles).filter(({ id }) => !cache.has(id))
        .sort((a, b) => priority(a) - priority(b))
      const deadline = performance.now() + TURN_SAMPLE_BUDGET_MS
      for (const tile of missing.slice(0, TURN_SAMPLE_LIMIT)) {
        const started = debug ? performance.now() : 0
        remember(tile)
        if (syncSampleTimes) syncSampleTimes.set(tile.id, Math.round((performance.now() - started) * 10) / 10)
        const framed = plan(pages, from, height, direction, max, onTrace)
        if (framed !== undefined) {
          reportDebug(framed)
          return framed
        }
        if (performance.now() >= deadline) break
      }
      reportDebug(undefined)
    }

    const observer = new ResizeObserver(schedule)
    observer.observe(scroller)
    observer.observe(strip)
    scroller.addEventListener('scroll', onScroll, { passive: true })
    scroller.addEventListener('load', schedule, true)
    schedule()
    return () => {
      cancel?.()
      if (scrollTimer !== undefined) window.clearTimeout(scrollTimer)
      observer.disconnect()
      scroller.removeEventListener('scroll', onScroll)
      scroller.removeEventListener('load', schedule, true)
      tracker.framedTarget = null
    }
  }, [enabled, tracker, container, images, page, urls])
}

import { useEffect, useSyncExternalStore } from 'react'
import type { EnhanceEngine, EnhancePreset } from '../../lib/enhance'
import { isServerMethod } from './enhanceMethods'
import type { Region } from './pageShape'
import type { EnhanceFallback, EnhanceMethod } from './prefs'

export type EngineState =
  | { status: 'off' }
  | { status: 'loading' }
  | { status: 'ready'; engine: EnhanceEngine }
  | { status: 'unsupported' }
  | { status: 'broken' }

const OFF: EngineState = { status: 'off' }
let state: EngineState = OFF
const listeners = new Set<() => void>()

/** How long the engine outlives the last reader view, so a quick reopen keeps its worker and cache. */
const IDLE_DISPOSE_MS = 15_000
let consumers = 0
let idleTimer: ReturnType<typeof setTimeout> | undefined

function set(next: EngineState) {
  state = next
  for (const listener of listeners) listener()
}

function subscribe(listener: () => void) {
  listeners.add(listener)
  return () => listeners.delete(listener)
}

// The engine module, shaders included, is fetched only here and only once Enhance is on.
function start() {
  if (state.status !== 'off') return
  set({ status: 'loading' })
  import('../../lib/enhance')
    .then((module) => module.loadEnhanceEngine())
    .then(
      (engine) =>
        set(!engine.supported ? { status: 'unsupported' } : engine.broken ? { status: 'broken' } : { status: 'ready', engine }),
      () => set({ status: 'unsupported' }),
    )
}

function retain() {
  consumers++
  clearTimeout(idleTimer)
  idleTimer = undefined
}

function release() {
  consumers--
  if (consumers === 0) idleTimer = setTimeout(stop, IDLE_DISPOSE_MS)
}

// Frees the worker, its GPU context and the cached results once no reader view uses them.
// A broken engine stays broken; only its resources go.
function stop() {
  idleTimer = undefined
  if (consumers > 0) return
  if (state.status === 'loading') {
    idleTimer = setTimeout(stop, IDLE_DISPOSE_MS)
    return
  }
  if (state.status !== 'ready' && state.status !== 'broken') return
  if (state.status === 'ready') set(OFF)
  void import('../../lib/enhance')
    .then((module) => {
      // A reader view that came back meanwhile is loading or using the same cached engine.
      if (consumers > 0 || (state.status !== 'off' && state.status !== 'broken')) return
      module.disposeEnhanceEngine()
    })
    .catch(() => {})
}

/** The engine failed mid-session: every page falls back to the plain image until a reload. */
export function markEnhanceBroken() {
  if (state.status === 'ready') set({ status: 'broken' })
}

/** The session's enhance engine, loaded the first time `active` is true. */
export function useEnhanceEngine(active: boolean): EngineState {
  const current = useSyncExternalStore(subscribe, () => state)
  useEffect(() => {
    if (!active) return
    retain()
    start()
    return release
  }, [active])
  return active ? current : OFF
}

/**
 * The browser preset a method runs as. A server method shows its fallback until its upscale is
 * ready, and whenever the server tier cannot be used; null when that fallback is the plain page.
 */
export function presetFor(method: EnhanceMethod, fallback: EnhanceFallback): EnhancePreset | null {
  if (!isServerMethod(method)) return method as EnhancePreset
  return fallback === 'off' ? null : fallback
}

export function enhanceKey(src: string, region: Region): string {
  return `${src}#${region.x},${region.y},${region.w},${region.h}`
}

export interface EnhanceTarget {
  width: number
  height: number
  /** Shown at 1.2x its source or more on either axis, the `auto` threshold. */
  stretched: boolean
}

const STRETCH = 1.2

/**
 * Device pixels a region is displayed at, from the layout box that shows it. A quarter turn swaps
 * the box's axes back. The target never exceeds 2x the region's own pixels.
 */
export function measureTarget(
  box: HTMLElement,
  rotate: number,
  natural: { width: number; height: number },
  region: Region,
): EnhanceTarget | null {
  const rect = box.getBoundingClientRect()
  const [w, h] = rotate === 0 ? [rect.width, rect.height] : [rect.height, rect.width]
  if (w < 1 || h < 1) return null
  const dpr = window.devicePixelRatio || 1
  const nw = natural.width * region.w
  const nh = natural.height * region.h
  return {
    width: Math.max(1, Math.round(Math.min(w * dpr, nw * 2))),
    height: Math.max(1, Math.round(Math.min(h * dpr, nh * 2))),
    stretched: (w * dpr) / nw >= STRETCH || (h * dpr) / nh >= STRETCH,
  }
}

/** Device pixels per source pixel on the axis shown largest, as `stretched` compares it. */
export function shownScale(target: EnhanceTarget, regionWidth: number, regionHeight: number): number {
  return Math.max(target.width / regionWidth, target.height / regionHeight)
}

/** The region of a decoded page as a bitmap the engine can take ownership of. */
export async function regionBitmap(image: HTMLImageElement, region: Region): Promise<ImageBitmap> {
  const sx = Math.round(image.naturalWidth * region.x)
  const sy = Math.round(image.naturalHeight * region.y)
  const sw = Math.max(1, Math.round(image.naturalWidth * region.w))
  const sh = Math.max(1, Math.round(image.naturalHeight * region.h))
  if (sx === 0 && sy === 0 && sw === image.naturalWidth && sh === image.naturalHeight) {
    try {
      return await createImageBitmap(image)
    } catch {
      // Some browsers refuse an SVG or an undecoded element directly; a canvas copy always works.
    }
  }
  // A part is cut on a 2D canvas, never with createImageBitmap's crop: Chrome on a GPU uploads a
  // cropped bitmap's whole source to WebGL, which squeezed the whole page into the crop's box.
  const canvas = document.createElement('canvas')
  canvas.width = sw
  canvas.height = sh
  canvas.getContext('2d')?.drawImage(image, sx, sy, sw, sh, 0, 0, sw, sh)
  const bitmap = await createImageBitmap(canvas)
  canvas.width = 0
  return bitmap
}

export function isEnhanceError(error: unknown, code: string): boolean {
  return error instanceof Error && error.name === 'EnhanceError' && (error as Error & { code?: string }).code === code
}

/** The pages `auto` measured as wanted, and the ones it measured as fine to show plain. */
export type StretchedReport = (wanted: ReadonlySet<number>, plain: ReadonlySet<number>) => void

/**
 * The cache keys one view has asked the engine for, grouped by page URL, so pages that leave the
 * view's window are evicted. It also remembers what each region size was last measured at, which
 * is how a page not yet on screen can be enhanced ahead at the size it will be shown, and which
 * pages `auto` wants (stretched or soft), which is all it asks the server for. The pages it measured
 * and does not want are reported too, so the server can drop them.
 *
 * A stretched page makes every page of the same natural size wanted. Border crop trims each page
 * by a different amount, so pages of one release shown near the threshold would otherwise flip
 * between enhanced and plain from one page to the next.
 */
export class EnhanceScope {
  private readonly keys = new Map<string, Set<string>>()
  private readonly sizes = new Map<string, EnhanceTarget>()
  private readonly pages = new Map<number, { wanted: boolean; stretched: boolean; size: string }>()
  private readonly listeners = new Set<() => void>()
  private engine: EnhanceEngine | null = null
  private readonly onSize: () => void
  private readonly onStretched: StretchedReport

  constructor(onSize: () => void = () => {}, onStretched: StretchedReport = () => {}) {
    this.onSize = onSize
    this.onStretched = onStretched
  }

  attach(engine: EnhanceEngine | null) {
    this.engine = engine
  }

  note(src: string, key: string) {
    let set = this.keys.get(src)
    if (!set) this.keys.set(src, (set = new Set()))
    set.add(key)
  }

  noteSize(regionWidth: number, regionHeight: number, target: EnhanceTarget) {
    const id = `${Math.round(regionWidth)}x${Math.round(regionHeight)}`
    const known = this.sizes.get(id)
    if (known && known.width === target.width && known.height === target.height && known.stretched === target.stretched) return
    this.sizes.set(id, target)
    this.onSize()
  }

  sizeFor(regionWidth: number, regionHeight: number): EnhanceTarget | undefined {
    return this.sizes.get(`${Math.round(regionWidth)}x${Math.round(regionHeight)}`)
  }

  /**
   * Records what `auto` measured for a page: `wanted` is its own answer (stretched or soft),
   * `stretched` whether its own size alone crossed the threshold, and `size` its natural size.
   */
  notePage(page: number, wanted: boolean, stretched: boolean, size: string) {
    const known = this.pages.get(page)
    if (known && known.wanted === wanted && known.stretched === stretched && known.size === size) return
    const before = this.stretchedSizes()
    this.pages.set(page, { wanted, stretched, size })
    this.changed(before)
  }

  /** Whether a page of this natural size was measured as stretched. */
  sizeStretched(size: string): boolean {
    for (const entry of this.pages.values()) if (entry.stretched && entry.size === size) return true
    return false
  }

  subscribe = (listener: () => void) => {
    this.listeners.add(listener)
    return () => {
      this.listeners.delete(listener)
    }
  }

  /** Drops every page's stretched state, for a new chapter or a view going away. */
  forgetPages() {
    if (this.pages.size === 0) return
    const before = this.stretchedSizes()
    this.pages.clear()
    this.changed(before)
  }

  private stretchedSet(): Set<string> {
    const sizes = new Set<string>()
    for (const entry of this.pages.values()) if (entry.stretched) sizes.add(entry.size)
    return sizes
  }

  private stretchedSizes(): string {
    return [...this.stretchedSet()].sort().join(',')
  }

  /** Tells the listener what is known; again when its chapter becomes the present one. */
  report() {
    const stretched = this.stretchedSet()
    const wanted = new Set<number>()
    const plain = new Set<number>()
    for (const [page, entry] of this.pages) (entry.wanted || stretched.has(entry.size) ? wanted : plain).add(page)
    this.onStretched(wanted, plain)
  }

  private changed(before: string) {
    this.report()
    const stretched = this.stretchedSet()
    if ([...stretched].sort().join(',') !== before) for (const listener of this.listeners) listener()
  }

  /** Evicts every page whose URL is not in `srcs`. */
  retain(srcs: Set<string>) {
    for (const [src, keys] of this.keys) {
      if (srcs.has(src)) continue
      for (const key of keys) this.engine?.evict(key)
      this.keys.delete(src)
    }
  }

  /** The key `notePage` and `sizeStretched` group pages by. */
  static sizeKey(image: HTMLImageElement): string {
    return `${image.naturalWidth}x${image.naturalHeight}`
  }

  release() {
    this.retain(new Set())
    this.sizes.clear()
  }
}

/** What a view hands each page while Enhance is on and the engine is ready. */
export interface PageEnhance {
  mode: 'auto' | 'always'
  /** Null with an engine-less server method: pages stay plain until the server's upscale is ready. */
  preset: EnhancePreset | null
  /** Null while a server method runs without a usable engine or fallback: pages stay plain until the server's upscale is ready. */
  engine: EnhanceEngine | null
  scope: EnhanceScope
  /** Changes with fit, zoom and scale; a change re-measures the page after a short settle. */
  layout: string
}

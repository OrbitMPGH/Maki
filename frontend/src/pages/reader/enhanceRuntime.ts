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
const IDLE_DISPOSE_MS = 15_000
let consumers = 0
let idleTimer: ReturnType<typeof setTimeout> | undefined

function set(next: EngineState) {
  state = next
  for (const listener of listeners) listener()
}

function subscribe(listener: () => void) { listeners.add(listener); return () => listeners.delete(listener) }

function start() {
  if (state.status !== 'off') return
  set({ status: 'loading' })
  import('../../lib/enhance') .then((module) => module.loadEnhanceEngine())
    .then(
      (engine) => set(!engine.supported ? { status: 'unsupported' } : engine.broken ? { status: 'broken' } : { status: 'ready', engine }),
      () => set({ status: 'unsupported' }),
    )
}

function retain() { consumers++; clearTimeout(idleTimer); idleTimer = undefined }

function release() {
  consumers--
  if (consumers === 0) idleTimer = setTimeout(stop, IDLE_DISPOSE_MS)
}

function stop() {
  idleTimer = undefined
  if (consumers > 0) return
  if (state.status === 'loading') { idleTimer = setTimeout(stop, IDLE_DISPOSE_MS); return }
  if (state.status !== 'ready' && state.status !== 'broken') return
  if (state.status === 'ready') set(OFF)
  void import('../../lib/enhance')
    .then((module) => {
      if (consumers > 0 || (state.status !== 'off' && state.status !== 'broken')) return
      module.disposeEnhanceEngine()
    })
    .catch(() => {})
}

export function markEnhanceBroken() { if (state.status === 'ready') set({ status: 'broken' }) }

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

export function presetFor(method: EnhanceMethod, fallback: EnhanceFallback): EnhancePreset | null {
  if (!isServerMethod(method)) return method as EnhancePreset
  return fallback === 'off' ? null : fallback
}

export function enhanceKey(src: string, region: Region): string { return `${src}#${region.x},${region.y},${region.w},${region.h}` }
export interface EnhanceTarget { width: number; height: number; stretched: boolean }
const STRETCH = 1.2

export function measureTarget(box: HTMLElement, rotate: number, natural: { width: number; height: number }, region: Region): EnhanceTarget | null {
  const rect = box.getBoundingClientRect()
  const [w, h] = rotate === 0 ? [rect.width, rect.height] : [rect.height, rect.width]
  if (w < 1 || h < 1) return null
  const dpr = window.devicePixelRatio || 1
  const nw = natural.width * region.w
  const nh = natural.height * region.h
  return {
    width: Math.max(1, Math.round(Math.min(w * dpr, nw * 2))), height: Math.max(1, Math.round(Math.min(h * dpr, nh * 2))),
    stretched: (w * dpr) / nw >= STRETCH || (h * dpr) / nh >= STRETCH,
  }
}

export function shownScale(target: EnhanceTarget, regionWidth: number, regionHeight: number): number { return Math.max(target.width / regionWidth, target.height / regionHeight) }

export async function regionBitmap(image: HTMLImageElement, region: Region): Promise<ImageBitmap> {
  const sx = Math.round(image.naturalWidth * region.x)
  const sy = Math.round(image.naturalHeight * region.y)
  const sw = Math.max(1, Math.round(image.naturalWidth * region.w))
  const sh = Math.max(1, Math.round(image.naturalHeight * region.h))
  if (sx === 0 && sy === 0 && sw === image.naturalWidth && sh === image.naturalHeight) {
    try { return await createImageBitmap(image) } catch {
      // Some browsers refuse an SVG or an undecoded element directly; a canvas copy always works.
    }
  }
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
export type StretchedReport = (wanted: ReadonlySet<number>, plain: ReadonlySet<number>) => void

export class EnhanceScope {
  private readonly keys = new Map<string, Set<string>>()
  private readonly sizes = new Map<string, EnhanceTarget>()
  private readonly pages = new Map<number, { wanted: boolean; stretched: boolean; size: string }>()
  private readonly listeners = new Set<() => void>()
  private engine: EnhanceEngine | null = null
  private readonly onSize: () => void
  private readonly onStretched: StretchedReport
  constructor(onSize: () => void = () => {}, onStretched: StretchedReport = () => {}) { this.onSize = onSize; this.onStretched = onStretched }
  attach(engine: EnhanceEngine | null) { this.engine = engine }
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
  sizeFor(regionWidth: number, regionHeight: number): EnhanceTarget | undefined { return this.sizes.get(`${Math.round(regionWidth)}x${Math.round(regionHeight)}`) }
  notePage(page: number, wanted: boolean, stretched: boolean, size: string) {
    const known = this.pages.get(page)
    if (known && known.wanted === wanted && known.stretched === stretched && known.size === size) return
    const before = this.stretchedSizes()
    this.pages.set(page, { wanted, stretched, size })
    this.changed(before)
  }
  sizeStretched(size: string): boolean {
    for (const entry of this.pages.values()) if (entry.stretched && entry.size === size) return true
    return false
  }
  subscribe = (listener: () => void) => { this.listeners.add(listener); return () => { this.listeners.delete(listener) } }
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
  private stretchedSizes(): string { return [...this.stretchedSet()].sort().join(',') }
  private changed(before: string) {
    const stretched = this.stretchedSet()
    const wanted = new Set<number>()
    const plain = new Set<number>()
    for (const [page, entry] of this.pages) (entry.wanted || stretched.has(entry.size) ? wanted : plain).add(page)
    this.onStretched(wanted, plain)
    if ([...stretched].sort().join(',') !== before) for (const listener of this.listeners) listener()
  }
  retain(srcs: Set<string>) {
    for (const [src, keys] of this.keys) {
      if (srcs.has(src)) continue
      for (const key of keys) this.engine?.evict(key)
      this.keys.delete(src)
    }
  }
  static sizeKey(image: HTMLImageElement): string { return `${image.naturalWidth}x${image.naturalHeight}` }
  release() { this.retain(new Set()); this.sizes.clear() }
}
export interface PageEnhance {
  mode: 'auto' | 'always'; preset: EnhancePreset | null; engine: EnhanceEngine | null; scope: EnhanceScope; layout: string;
}

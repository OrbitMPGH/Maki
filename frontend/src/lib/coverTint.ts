import { useEffect, useLayoutEffect, useRef, useState } from 'react'
import { useThemeChoice } from '../theme-context'
import { smallCoverUrl } from './coverSrcSet'
import { DUR, EASE_LOOP_CSS, PAGE, pacedMs } from './motion'
import { prefersReducedMotion } from './motionPrefs'
import { webkit } from './webkit'

/**
 * The address a cover is sampled and remembered under. A picture handed over from another page comes as
 * the browser resolved it, with the host in front and its blur behind `#`, and has to find the same entry.
 */
function sampleUrlOf(coverUrl: string | null | undefined): string | null {
  if (!coverUrl) return null
  const { origin } = window.location
  const url = coverUrl.startsWith(`${origin}/`) ? coverUrl.slice(origin.length) : coverUrl
  return (smallCoverUrl(url) ?? url).replace(/#.*$/, '')
}

const MAX_TINT_CACHE = 32
const tintCache = new Map<string, string | null>()

function readCachedTint(url: string): { hit: true; tint: string | null } | { hit: false } {
  if (!tintCache.has(url)) return { hit: false }
  const tint = tintCache.get(url) ?? null
  tintCache.delete(url)
  tintCache.set(url, tint)
  return { hit: true, tint }
}

function writeCachedTint(url: string, tint: string | null) {
  tintCache.delete(url)
  tintCache.set(url, tint)
  if (tintCache.size > MAX_TINT_CACHE) {
    const oldest = tintCache.keys().next().value
    if (oldest !== undefined) tintCache.delete(oldest)
  }
}

/**
 * The Cover tint background mixes the ground toward the cover on screen instead of the accent.
 * Screens with one subject (the series page, Home's continue-reading hero) publish that cover's
 * colour as `--ground-tint` on the root; everywhere else theme.css falls back to the accent.
 */
const PROPERTY = '--ground-tint'
let owner = 0

function toHsl(r: number, g: number, b: number): [number, number, number] {
  r /= 255
  g /= 255
  b /= 255
  const max = Math.max(r, g, b)
  const min = Math.min(r, g, b)
  const l = (max + min) / 2
  if (max === min) return [0, 0, l]
  const d = max - min
  const s = l > 0.5 ? d / (2 - max - min) : d / (max + min)
  const h = max === r ? (g - b) / d + (g < b ? 6 : 0) : max === g ? (b - r) / d + 2 : (r - g) / d + 4
  return [h / 6, s, l]
}

function toHex(h: number, s: number, l: number): string {
  const f = (n: number) => {
    const k = (n + h * 12) % 12
    const c = l - s * Math.min(l, 1 - l) * Math.max(-1, Math.min(k - 3, 9 - k, 1))
    return Math.round(c * 255).toString(16).padStart(2, '0')
  }
  return `#${f(0)}${f(8)}${f(4)}`
}

/**
 * A vivid mid-tone average, so the paper white and line-art black that fill most covers don't
 * drag the result to grey. The answer is pinned to one lightness so every cover tints the ground
 * by about the same amount; a cover with no real colour returns null and the accent stays.
 */
function sampleTint(img: HTMLImageElement): string | null {
  const w = 24
  const h = 36
  const canvas = document.createElement('canvas')
  canvas.width = w
  canvas.height = h
  const ctx = canvas.getContext('2d', { willReadFrequently: true })
  if (!ctx) return null
  ctx.drawImage(img, 0, 0, w, h)
  let data: Uint8ClampedArray
  try {
    data = ctx.getImageData(0, 0, w, h).data
  } catch {
    return null
  }
  let r = 0
  let g = 0
  let b = 0
  let total = 0
  for (let i = 0; i < data.length; i += 4) {
    const [, s, l] = toHsl(data[i], data[i + 1], data[i + 2])
    const weight = s * s * Math.max(0, 1 - Math.abs(l - 0.5) * 1.8)
    r += data[i] * weight
    g += data[i + 1] * weight
    b += data[i + 2] * weight
    total += weight
  }
  if (total < w * h * 0.03) return null
  const [hue, sat] = toHsl(r / total, g / total, b / total)
  return toHex(hue, Math.min(0.75, Math.max(0.45, sat)), 0.55)
}

/** Samples a cover that is on screen already, so the page it opens has its colour from the first frame. */
export function sampleShownCover(img: HTMLImageElement | null | undefined) {
  const url = sampleUrlOf(img?.currentSrc || img?.src)
  if (!img || !url || !img.complete || img.naturalWidth === 0 || tintCache.has(url)) return
  writeCachedTint(url, sampleTint(img))
}

/**
 * How long a page that has gone keeps its tint, in case the next one brings its own. Writing the tint
 * restyles the whole page, which Safari takes long enough over to stop a cover flying back to its card.
 */
const RELEASE_MS = webkit ? 800 : 400

const ACCENT = 'var(--brand)'
/** What the property holds now: the last value written, or the accent when it is unset. */
let current = ACCENT
let veilAnim: Animation | null = null
let veilEl: HTMLDivElement | null = null

function clearVeil() {
  veilAnim?.cancel()
  veilAnim = null
  veilEl?.remove()
  veilEl = null
}

/**
 * Held by lib/pageTransition.ts while a page transition prepares the new page. Nothing is on screen
 * but the old page's picture, so a tint known by then is written at once: the new page is captured
 * on its own ground and never changes colour after it is up.
 */
let holds = 0
export function holdTint(): () => void {
  holds++
  let released = false
  return () => {
    if (released) return
    released = true
    holds--
  }
}

let settling: Promise<void> = Promise.resolve()
/** Resolves once the cover the current page asked for has been sampled. */
export const tintSettled = () => settling

function writeTint(value: string) {
  current = value
  const { style } = document.documentElement
  if (value === ACCENT) style.removeProperty(PROPERTY)
  else style.setProperty(PROPERTY, value)
}

/** Puts the ground on `tint` with no blend, for a page that has not been painted yet. */
function setTint(tint: string | null) {
  const to = tint ?? ACCENT
  // On its way there already, so the blend is left to finish.
  if (to === current) return
  clearVeil()
  writeTint(to)
}

const groundOf = (tint: string) => `color-mix(in srgb, #0b0b0b 93%, ${tint})`

/**
 * Moves the ground to `tint`, or back to the accent for null. Writes `--ground-tint` on `:root`
 * once (avoiding 60-120fps full-document style recalcs during route transitions) and cross-fades
 * the old ground colour out on a dedicated `z-index: -1` backdrop veil via a GPU-composited
 * opacity animation. Whatever paints the ground itself stands in front of that veil in the new colour
 * from the first frame, so it has to ease along (the top bar) or let the ground through (the series band).
 */
function easeTint(tint: string | null, seconds: number = PAGE.rise) {
  if (holds > 0) return setTint(tint)
  const root = document.documentElement
  const from = current
  const to = tint ?? ACCENT
  if (from === to) return
  clearVeil()

  const duration = pacedMs(seconds)
  if (
    prefersReducedMotion() ||
    duration <= 0 ||
    root.dataset.ground !== 'cover' ||
    root.dataset.contrast === 'more' ||
    !document.body
  ) {
    return writeTint(to)
  }

  // Capture the old ground colour on a dedicated backdrop layer, write the final tint once, and
  // fade the veil away on the compositor thread.
  const veil = document.createElement('div')
  veil.setAttribute('aria-hidden', 'true')
  veil.style.cssText =
    `position:fixed;inset:0;z-index:-1;pointer-events:none;background-color:${groundOf(from)};`
  document.body.prepend(veil)
  veilEl = veil

  writeTint(to)

  if (typeof veil.animate !== 'function') {
    clearVeil()
    return
  }
  document
    .querySelector('.app-header')
    ?.animate({ backgroundColor: [groundOf(from), groundOf(to)] }, { duration, easing: EASE_LOOP_CSS })
  const anim = veil.animate([{ opacity: 1 }, { opacity: 0 }], {
    duration,
    easing: EASE_LOOP_CSS,
    fill: 'forwards',
  })
  veilAnim = anim
  const cleanup = () => {
    if (veilAnim !== anim) return
    clearVeil()
  }
  void anim.finished.then(cleanup, cleanup)
}

type Sampled = { url: string; tint: string | null; late: boolean }

/**
 * The same sampled colour for a surface that owns its own ground (the reader's end screen), without
 * touching the app's. Null until the cover loads, and for a cover with no real colour or one the
 * canvas may not read.
 */
export function useCoverColour(coverUrl: string | null | undefined): string | null {
  return useSampledCover(coverUrl)?.tint ?? null
}

/** `useCoverColour`, and whether the colour came after the page was up and so has to ease in. */
export function useSampledCover(coverUrl: string | null | undefined): Pick<Sampled, 'tint' | 'late'> | null {
  const sampleUrl = sampleUrlOf(coverUrl)
  const [sampled, setSampled] = useState<Sampled | null>(() => {
    if (!sampleUrl) return null
    const cached = readCachedTint(sampleUrl)
    return cached.hit ? { url: sampleUrl, tint: cached.tint, late: false } : null
  })
  useEffect(() => {
    if (!sampleUrl) return
    const cached = readCachedTint(sampleUrl)
    if (cached.hit) {
      setSampled((prev) => (prev?.url === sampleUrl && prev.tint === cached.tint ? prev : { url: sampleUrl, tint: cached.tint, late: holds === 0 }))
      return
    }
    const img = new Image()
    img.decoding = 'async'
    img.onload = () => {
      const tint = sampleTint(img)
      writeCachedTint(sampleUrl, tint)
      setSampled({ url: sampleUrl, tint, late: holds === 0 })
    }
    img.src = sampleUrl
    return () => {
      img.onload = null
    }
  }, [sampleUrl])
  return sampled?.url === sampleUrl ? sampled : null
}

/** `easeIn` blends a colour known from the start too, for a page that comes up over the ground of the last one. */
export function useCoverTint(coverUrl: string | null | undefined, easeIn = false) {
  const { background } = useThemeChoice()
  const active = background === 'cover'
  const sampleUrl = sampleUrlOf(coverUrl)
  const mounted = useRef(false)

  // A layout effect so a page transition preparing this page sees the cover on its way during the
  // commit itself, rather than whenever React gets round to passive effects.
  useLayoutEffect(() => {
    if (!active || !sampleUrl) return
    const id = ++owner
    const cached = readCachedTint(sampleUrl)
    if (cached.hit) {
      settling = Promise.resolve()
      // Known before the page's first frame, it starts there. A new cover on a page already up eases.
      if (easeIn && !mounted.current) easeTint(cached.tint, PAGE.coverFlight)
      else if (mounted.current) easeTint(cached.tint)
      else setTint(cached.tint)
      mounted.current = true
      return () => {
        if (holds > 0) {
          if (id === owner) easeTint(null)
          return
        }
        window.setTimeout(() => {
          if (id === owner) easeTint(null)
        }, RELEASE_MS)
      }
    }
    mounted.current = true
    let done!: () => void
    settling = new Promise<void>((resolve) => (done = resolve))
    const img = new Image()
    img.decoding = 'async'
    img.onload = () => {
      const tint = sampleTint(img)
      writeCachedTint(sampleUrl, tint)
      if (id === owner) easeTint(tint, DUR.slow)
      done()
    }
    img.onerror = () => {
      if (id === owner) easeTint(null)
      done()
    }
    img.src = sampleUrl
    return () => {
      img.onload = null
      img.onerror = null
      done()
      // Inside a page transition the next page's cover is written right after, before anything paints.
      // Otherwise deferred, so moving from one series to the next goes straight from cover to cover
      // instead of dipping back to the accent in between.
      if (holds > 0) {
        if (id === owner) easeTint(null)
        return
      }
      window.setTimeout(() => {
        if (id === owner) easeTint(null)
      }, RELEASE_MS)
    }
  }, [active, sampleUrl, easeIn])
}

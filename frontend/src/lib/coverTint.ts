import { useEffect, useLayoutEffect, useState } from 'react'
import { useThemeChoice } from '../theme-context'
import { smallCoverUrl } from './coverSrcSet'
import { EASE_LOOP_CSS, PAGE, pacedMs } from './motion'
import { prefersReducedMotion } from './motionPrefs'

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
  try { data = ctx.getImageData(0, 0, w, h).data } catch { return null }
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
const ACCENT = 'var(--brand)'
let current = ACCENT
let veilAnim: Animation | null = null
let veilEl: HTMLDivElement | null = null

function clearVeil() { veilAnim?.cancel(); veilAnim = null; veilEl?.remove(); veilEl = null }
let holds = 0
let pending: string | null | undefined
export function holdTint(): () => void {
  holds++
  let released = false
  return () => {
    if (released) return
    released = true
    if (--holds > 0 || pending === undefined) return
    const tint = pending
    pending = undefined
    easeTint(tint)
  }
}
let settling: Promise<void> = Promise.resolve()
export const tintSettled = () => settling

function easeTint(tint: string | null) {
  if (holds > 0) { pending = tint; return }
  const root = document.documentElement
  clearVeil()
  const from = current
  const to = tint ?? ACCENT
  const write = (value: string) => {
    current = value
    if (value === ACCENT) root.style.removeProperty(PROPERTY)
    else root.style.setProperty(PROPERTY, value)
  }
  if (from === to) return write(to)
  const duration = pacedMs(PAGE.rise)
  if (prefersReducedMotion() || duration <= 0 || root.dataset.ground !== 'cover' || root.dataset.contrast === 'more' || !document.body) { return write(to) }
  const veil = document.createElement('div')
  veil.setAttribute('aria-hidden', 'true')
  veil.style.cssText = 'position:fixed;inset:0;z-index:-1;pointer-events:none;background-color:' + `color-mix(in srgb, #0b0b0b 93%, ${from});`
  document.body.prepend(veil)
  veilEl = veil
  write(to)
  if (typeof veil.animate !== 'function') { clearVeil(); return }
  const anim = veil.animate([{ opacity: 1 }, { opacity: 0 }], { duration, easing: EASE_LOOP_CSS, fill: 'forwards' })
  veilAnim = anim
  const cleanup = () => {
    if (veilAnim !== anim) return
    clearVeil()
  }
  void anim.finished.then(cleanup, cleanup)
}

export function useCoverColour(coverUrl: string | null | undefined): string | null {
  const sampleUrl = smallCoverUrl(coverUrl) ?? coverUrl ?? null
  const [sampled, setSampled] = useState<{ url: string; tint: string | null } | null>(() => {
    if (!sampleUrl) return null
    const cached = readCachedTint(sampleUrl)
    return cached.hit ? { url: sampleUrl, tint: cached.tint } : null
  })
  useEffect(() => {
    if (!sampleUrl) return
    const cached = readCachedTint(sampleUrl)
    if (cached.hit) { setSampled((prev) => (prev?.url === sampleUrl && prev.tint === cached.tint ? prev : { url: sampleUrl, tint: cached.tint })); return }
    const img = new Image()
    img.decoding = 'async'
    img.onload = () => { const tint = sampleTint(img); writeCachedTint(sampleUrl, tint); setSampled({ url: sampleUrl, tint }) }
    img.src = sampleUrl
    return () => { img.onload = null }
  }, [sampleUrl])
  return sampled && sampled.url === sampleUrl ? sampled.tint : null
}

export function useCoverTint(coverUrl: string | null | undefined) {
  const { background } = useThemeChoice()
  const active = background === 'cover'
  const sampleUrl = smallCoverUrl(coverUrl) ?? coverUrl ?? null
  useLayoutEffect(() => {
    if (!active || !sampleUrl) return
    const id = ++owner
    const cached = readCachedTint(sampleUrl)
    if (cached.hit) {
      settling = Promise.resolve()
      easeTint(cached.tint)
      return () => {
        if (holds > 0) {
          if (id === owner) easeTint(null)
          return
        }
        window.setTimeout(() => { if (id === owner) easeTint(null) }, 400)
      }
    }
    let done!: () => void
    settling = new Promise<void>((resolve) => (done = resolve))
    const img = new Image()
    img.decoding = 'async'
    img.onload = () => {
      const tint = sampleTint(img)
      writeCachedTint(sampleUrl, tint)
      if (id === owner) easeTint(tint)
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
      if (holds > 0) {
        if (id === owner) easeTint(null)
        return
      }
      window.setTimeout(() => { if (id === owner) easeTint(null) }, 400)
    }
  }, [active, sampleUrl])
}

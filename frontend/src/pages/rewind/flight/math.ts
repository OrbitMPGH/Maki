/** Curves and small helpers of the Rewind flight. Nothing here knows about the pages. */

export type Rgb = readonly [number, number, number]

export const TAU = Math.PI * 2
export const clamp = (v: number, a: number, b: number) => Math.min(b, Math.max(a, v))
export const mix = (a: number, b: number, t: number) => a + (b - a) * t
export const mixRgb = (a: Rgb, b: Rgb, t: number): Rgb => [mix(a[0], b[0], t), mix(a[1], b[1], t), mix(a[2], b[2], t)]
export const css = (c: Rgb) => `rgb(${c.map(Math.round).join(' ')})`

export function smooth(a: number, b: number, x: number): number {
  const t = clamp((x - a) / (b - a), 0, 1)
  return t * t * (3 - 2 * t)
}

/** The same "random" number for the same input every time, so a picture is the same twice. */
export function rnd(n: number): number {
  const x = Math.sin(n * 127.1 + 311.7) * 43758.5453
  return x - Math.floor(x)
}

export type Curve = (x: number) => number

export function bezier(x1: number, y1: number, x2: number, y2: number): Curve {
  return (x) => {
    if (x <= 0) return 0
    if (x >= 1) return 1
    let t = x
    for (let i = 0; i < 6; i++) {
      const a = 1 - t
      const off = 3 * a * a * t * x1 + 3 * a * t * t * x2 + t ** 3 - x
      const slope = 3 * a * a * x1 + 6 * a * t * (x2 - x1) + 3 * t * t * (1 - x2)
      if (Math.abs(slope) < 1e-4) break
      t = clamp(t - off / slope, 0, 1)
    }
    const a = 1 - t
    return 3 * a * a * t * y1 + 3 * a * t * t * y2 + t ** 3
  }
}

/** A curve looked up instead of worked out: thousands of pieces ask for it every frame. */
export function table(f: Curve): Curve {
  const a = Float32Array.from({ length: 513 }, (_, i) => f(i / 512))
  return (x) => {
    if (x <= 0) return 0
    if (x >= 1) return 1
    const i = (x * 512) | 0
    return a[i] + (a[i + 1] - a[i]) * (x * 512 - i)
  }
}

export const inverse = (f: Curve): Curve =>
  table((y) => {
    let a = 0
    let b = 1
    for (let i = 0; i < 24; i++) {
      const m = (a + b) / 2
      if (f(m) < y) a = m
      else b = m
    }
    return (a + b) / 2
  })

/** Between two places. */
export const MOVE = table(bezier(0.45, 0.05, 0.12, 1))
/** Something that arrives. */
export const OUT = table(bezier(0.16, 1, 0.3, 1))
export const INOUT = table(bezier(0.6, 0, 0.3, 1))
export const SPRING = table(bezier(0.32, 0, 0.14, 1))
/** The way back into the page Rewind was opened from. */
export const LEAVE = table(bezier(0.5, 0, 0.16, 1))
/** Falls, bounces once by a tenth, lies still. */
export const DROP: Curve = (() => {
  const f = table((t) => (t < 0.62 ? (t / 0.62) ** 2 : 1 - 0.09 * (1 - ((t - 0.81) / 0.19) ** 2)))
  return (t) => (t >= 1 ? 1 : f(t))
})()

/** Index of the last item for which `ok` holds, or -1. */
export function lastIndex<T>(list: readonly T[], ok: (item: T) => boolean): number {
  for (let i = list.length - 1; i >= 0; i--) if (ok(list[i])) return i
  return -1
}

import { mix } from './math'

/** Where the scene is seen from. x, y, z move the eye, rx, ry, rz turn the scene around the pivot px, py, pz. */
export interface Camera {
  x: number
  y: number
  z: number
  rx: number
  ry: number
  rz: number
  px: number
  py: number
  pz: number
  /** How much of the ground is mixed in per thousand units of depth, starting `near` behind the screen. */
  fog: number
  near: number
}

const REST: Camera = { x: 0, y: 0, z: 0, rx: 0, ry: 0, rz: 0, px: 0, py: 0, pz: 0, fog: 0, near: 0 }
const KEYS = Object.keys(REST) as (keyof Camera)[]

export const camOf = (c: Partial<Camera> = {}): Camera => ({ ...REST, ...c })

export function camMix(a: Camera, b: Camera, t: number): Camera {
  const c = { ...REST }
  for (const k of KEYS) c[k] = mix(a[k], b[k], t)
  return c
}

/**
 * From close up to far away, or back, at an even pace: each step makes the picture smaller by the
 * same share. `f` is the engine's focal length.
 */
export function zoom(f: number, a: Camera, b: Camera, t: number): Camera {
  const c = camMix(a, b, t)
  const da = f + a.z
  const db = f + b.z
  const d = Math.exp(mix(Math.log(da), Math.log(db), t))
  c.z = d - f
  c.x = d * mix(a.x / da, b.x / db, t)
  c.y = d * mix(a.y / da, b.y / db, t)
  c.near += d - f
  c.fog *= f / d
  return c
}

/** The scene's turn as a column-major 3x3 matrix. */
export function turnMatrix({ rx, ry, rz }: Camera): number[] {
  const a = Math.cos(rx)
  const b = Math.sin(rx)
  const c = Math.cos(ry)
  const d = Math.sin(ry)
  const e = Math.cos(rz)
  const f = Math.sin(rz)
  return [c * e, a * f + b * d * e, b * f - a * d * e, -c * f, a * e - b * d * f, b * e + a * d * f, d, -b * c, a * c]
}

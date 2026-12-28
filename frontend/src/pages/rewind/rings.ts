import { TAU } from './flight/math'
import type { RewindYear } from './year'

/** The clock face: every piece in the wedge of its hour, ring by ring from the inside out. */
export interface Rings {
  /** Inner radius and the size of a piece, in the units it was asked for. */
  r: number
  w: number
  h: number
  /** Ring and angle of every piece. */
  ring: Int16Array
  angle: Float32Array
  /** How far each hour reaches. */
  rims: number[]
}

/** An hour's wedge, a little narrower than its twelfth of half a turn so the hours stay apart. */
const WEDGE = (TAU / 24) * 0.94

/** As large as the pieces can be while the fullest hour stays inside `limit`. */
export function ringsOf(year: RewindYear, r: number, limit: number, ratio: number): Rings {
  const reach = (w: number, n: number) => {
    let k = 0
    for (let left = n; left > 0; k++) left -= Math.max(1, Math.floor((WEDGE * (r + k * w * ratio)) / w))
    return r + k * w * ratio
  }
  const most = Math.max(...year.tilesHour)
  let w = (WEDGE * r) / 2
  while (reach(w, most) > limit && w > r / 400) w *= 0.985
  const h = w * ratio
  const ring = new Int16Array(year.pieces.length)
  const angle = new Float32Array(year.pieces.length)
  const seats = Array.from({ length: 24 }, () => ({ k: 0, j: 0 }))
  for (const { i, hr } of year.pieces) {
    const seat = seats[hr]
    const room = Math.max(1, Math.floor((WEDGE * (r + seat.k * h)) / w))
    ring[i] = seat.k
    angle[i] = ((hr + 0.5 + ((seat.j + 0.5) / room - 0.5) * 0.94) / 24) * TAU
    if (++seat.j >= room) {
      seat.j = 0
      seat.k++
    }
  }
  return { r, w, h, ring, angle, rims: year.tilesHour.map((n) => reach(w, n)) }
}

/** Turned so a piece stands on the circle, never upside down by a full turn. */
export const upright = (a: number): number => (a > Math.PI ? a - TAU : a)

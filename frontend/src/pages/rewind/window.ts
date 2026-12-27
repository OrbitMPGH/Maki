import type { Camera } from './flight/camera'
import { camOf } from './flight/camera'
import type { Wall } from './wall'

/**
 * The wall of covers close up, as it stands in a window on the page. The card on Home draws it once
 * (still.ts), and the player starts at the same place, so pressing Play goes on with that picture.
 */

/** Narrower than this and the words stand above the picture. */
export const UPRIGHT = 0.86

/** A phone gets smaller pictures and fewer pieces to move. */
export const smallScreen = (): boolean => Math.min(window.innerWidth, window.innerHeight) < 600
/** How many pieces a frame can move. */
export const mostPieces = (): number => (smallScreen() ? 2600 : 5200)

/** The room the wall is seen in. */
export interface Room {
  w: number
  h: number
  /** Upright. */
  p: boolean
  /** Width of a cover. */
  ww: number
}

export const roomOf = (w: number, h: number): Room => {
  const p = w / h < UPRIGHT
  return { w, h, p, ww: p ? w / 3.7 : w / 7 }
}

/** Where a spot of the wall hangs. */
export function wallAt({ w, h, ww, wall }: Room & { wall: Wall }, spot: number) {
  const c = wall.col[spot]
  return {
    x: w / 2 + (c - wall.mid[0]) * ww * 1.07,
    y: h / 2 + (wall.row[spot] - wall.mid[1] + (c % 2 ? 0.5 : 0)) * ww * 1.57,
    w: ww,
    h: ww * 1.5,
    r: ww * 0.055,
  }
}

/** Neighbouring columns slide past each other, slowly. */
export const driftOf = (column: number, time: number): number =>
  (column % 2 ? 1 : -1) * Math.sin(time * 0.13 + (column % 5) * 0.4) * 60

/** Tilted: what the window on Home shows, and where the count begins. */
export function wallCamera({ w, h, p }: Pick<Room, 'w' | 'h' | 'p'>): Partial<Camera> {
  return p
    ? { rx: 0.2, ry: -0.2, rz: -0.14, x: w * 0.05, y: -h * 0.1, z: -40, fog: 0.4, near: 260 }
    : { rx: 0.24, ry: -0.5, rz: -0.13, x: w * 0.05, y: h * 0.02, z: -120, fog: 0.5, near: 120 }
}

/** Moves the wall so that covers, and not the gaps between them, stand in the window. */
export function windowCamera(w: number, h: number, r: DOMRect): Camera {
  const p = w / h < UPRIGHT
  const cam = camOf(wallCamera({ w, h, p }))
  cam.z += h * (p ? 0.5 : 0.9)
  if (!p) cam.x -= (r.left + r.width * 0.72 - w * 0.62) * 1.7
  cam.y -= (r.top + r.height / 2 - h / 2) * (p ? 1.3 : 1.7)
  return cam
}

/** How the wall was drawn into a window on the page. */
export interface WallView {
  w: number
  h: number
  /** The window it was drawn for, and the seconds the covers had been drifting. */
  rect: DOMRect
  time: number
}

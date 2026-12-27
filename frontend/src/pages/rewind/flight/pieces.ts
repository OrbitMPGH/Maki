import type { Rgb } from './math'
import { MOVE, clamp } from './math'
import type { Camera } from './camera'
import { camOf } from './camera'

/**
 * A picture is a list of flat pieces, each a row of numbers. A piece shows one layer of a texture,
 * or a plain fill. `c` and `e` are the dark and the light end of its own ink: ink 0 shows the
 * picture as it is, 1 prints it in those two.
 */
export const X = 0
export const Y = 1
export const Z = 2
export const W = 3
export const H = 4
export const RX = 5
export const RY = 6
export const RZ = 7
export const O = 8
export const R = 9
export const DIM = 10
export const INK = 11
export const C0 = 12
export const E0 = 15
export const U0 = 18
export const V0 = 19
export const U1 = 20
export const V1 = 21
export const ORD = 22
export const SK = 23
/** Numbers per piece. */
export const F = 24

/** Where a piece is and how it looks. Sizes and places are in CSS pixels of the stage. */
export interface Place {
  x?: number
  y?: number
  z?: number
  w?: number
  h?: number
  rx?: number
  ry?: number
  rz?: number
  /** Opacity. */
  o?: number
  /** Corner radius. */
  r?: number
  /** How far it is mixed into the ground. */
  dim?: number
  ink?: number
  /** Pieces with a higher order lie on top, whatever their depth. */
  ord?: number
  sk?: number
}

export interface Piece extends Place {
  /** Texture layer: under 1000 the small pictures, from 1000 the large ones, from 2000 the prints. */
  lay?: number
  fill?: Rgb
  c?: Rgb
  e?: Rgb
  uv?: readonly [number, number, number, number]
  /** Which part of a picture of another shape stays in view, from its top (0) to its foot (1). */
  focus?: number
}

const NAMED: [keyof Place, number][] = [
  ['x', X], ['y', Y], ['z', Z], ['w', W], ['h', H], ['rx', RX], ['ry', RY], ['rz', RZ],
  ['o', O], ['r', R], ['dim', DIM], ['ink', INK], ['ord', ORD], ['sk', SK],
]

/** Writes a place over a piece, or moves the piece `e` of the way there. */
export function set(out: Float32Array, i: number, p: Place, e = 1): void {
  const o = i * F
  for (const [name, j] of NAMED) {
    const v = p[name]
    if (v !== undefined) out[o + j] = e === 1 ? v : out[o + j] + (v - out[o + j]) * e
  }
}

/** Prints a piece in its own two colours. */
export function paint(out: Float32Array, i: number, c: Rgb, e: Rgb = c): void {
  const o = i * F
  out[o + INK] = 1
  for (let j = 0; j < 3; j++) {
    out[o + C0 + j] = c[j] / 255
    out[o + E0 + j] = e[j] / 255
  }
}

export function setUv(out: Float32Array, i: number, uv: readonly number[]): void {
  for (let j = 0; j < 4; j++) out[i * F + U0 + j] = uv[j]
}

export const copyPiece = (out: Float32Array, from: Float32Array, i: number): void => {
  const o = i * F
  for (let k = 0; k < F; k++) out[o + k] = from[o + k]
}

/** One arrangement of all pieces. */
export class Shot {
  readonly a: Float32Array
  readonly lay: Int16Array
  readonly on: Uint8Array

  constructor(n: number) {
    this.a = new Float32Array(n * F)
    this.lay = new Int16Array(n).fill(-1)
    this.on = new Uint8Array(n)
  }

  put(i: number, p: Piece, lay: number): void {
    const { a } = this
    const o = i * F
    this.on[i] = 1
    this.lay[i] = p.fill ? -1 : (p.lay ?? lay)
    a[o + O] = 1
    a[o + R] = 3
    a[o + U1] = 1
    a[o + V1] = 1
    set(a, i, p)
    const c = p.fill ?? p.c
    const e = p.fill ?? p.e ?? p.c
    if (p.fill) a[o + INK] = 1
    if (c && e) {
      for (let j = 0; j < 3; j++) {
        a[o + C0 + j] = c[j] / 255
        a[o + E0 + j] = e[j] / 255
      }
    }
    if (p.uv) setUv(a, i, p.uv)
    else if (!p.fill && p.w && p.h) {
      // A cover is 2 by 3; anything else shows the part of it that fits.
      const k = p.w / p.h / (2 / 3)
      const focus = p.focus ?? 0.24
      if (k > 1) {
        const s = 1 / k
        a[o + V0] = focus * (1 - s)
        a[o + V1] = focus * (1 - s) + s
      } else {
        a[o + U0] = 0.5 - k / 2
        a[o + U1] = 0.5 + k / 2
      }
    }
  }
}

/** Something for one piece, given what the shot it belongs to says about it. `o` is the piece's offset in `a`. */
type Edit = (i: number, a: Float32Array, o: number) => Place | null | undefined
export type Frame = (t: number, out: Float32Array, lay: Int16Array, leg: Leg) => void

/** How the picture gets from one stop to the next. Times inside a way are shares of `ms`. */
export interface Way {
  ms?: number
  /** How long one piece takes. */
  len?: number | ((i: number) => number)
  /** When a chapter's piece leaves, 0 first and 1 last. */
  delay?: (i: number, a: Float32Array, b: Float32Array, o: number) => number
  /** The same for every other piece. */
  big?: (i: number, a: Float32Array, b: Float32Array, o: number) => number
  /** How far a piece comes towards you on its way. */
  arc?: number | ((i: number) => number)
  /** Where a piece comes from that the stop before did not have, and where one goes that the next does not. */
  from?: Edit
  to?: Edit
  /** Changes where pieces start that both stops have. */
  before?: Edit
  ease?: (t: number) => number
  fn?: Frame
  dom?: (t: number) => void
  camA?: Partial<Camera>
  cam?: (t: number, a: Camera, b: Camera, eased: number) => Partial<Camera>
  camEase?: (t: number) => number
  wipe?: Wipe
  wipeAt?: [number, number]
  /** The words of the stop that is left are gone by here. */
  gone?: number
  /** The words of the next stop: when the first line comes, how long it takes, and the step between lines. */
  text?: [number, number, number?]
  /** Pieces this way turns over by itself, so what the buttons changed is not copied over them. */
  rawB?: (i: number) => boolean
}

export type Wipe = 'fade' | 'left' | 'dawn' | 'slant' | 'back' | 'up' | 'down' | 'right'

export interface LegEnd {
  shot: Shot
  cam: Camera
}

/** The way from one stop to the next. A piece that is missing on one side fades where the other side has it. */
export class Leg {
  readonly a: Float32Array
  readonly b: Float32Array
  readonly la: Int16Array
  readonly lb: Int16Array
  readonly camA: Camera
  readonly camB: Camera
  readonly way: Way
  readonly delay: Float32Array
  readonly len: Float32Array
  private readonly on: Uint8Array
  private readonly arc: Float32Array
  private readonly leaves: Uint8Array
  private readonly n: number
  ms: number
  /** Which state of the stops at either end was copied in, and what stood there before it. */
  from = 0
  into = 0
  b0: Float32Array | null = null
  lb0: Int16Array | null = null

  constructor(A: LegEnd, B: LegEnd, way: Way, n: number, chapters: number) {
    this.a = Float32Array.from(A.shot.a)
    this.b = Float32Array.from(B.shot.a)
    this.la = Int16Array.from(A.shot.lay)
    this.lb = Int16Array.from(B.shot.lay)
    this.camA = way.camA ? camOf(way.camA) : A.cam
    this.camB = B.cam
    this.way = way
    this.ms = way.ms ?? 1500
    this.n = n
    this.on = new Uint8Array(n)
    this.delay = new Float32Array(n)
    this.len = new Float32Array(n).fill(1)
    this.arc = new Float32Array(n)
    this.leaves = new Uint8Array(n)
    const { len = 0.62, arc = 0 } = way
    for (let i = 0; i < n; i++) {
      const here = A.shot.on[i]
      const there = B.shot.on[i]
      const o = i * F
      if (!here && !there) continue
      this.on[i] = 1
      if (!here) {
        this.a.set(this.b.subarray(o, o + F), o)
        this.a[o + O] = 0
        this.la[i] = this.lb[i]
        this.edit(this.a, i, way.from?.(i, this.b, o))
      }
      if (!there) {
        this.leaves[i] = 1
        this.b.set(this.a.subarray(o, o + F), o)
        this.b[o + O] = 0
        this.lb[i] = this.la[i]
        this.edit(this.b, i, way.to?.(i, this.a, o))
      }
      if (way.before) this.edit(this.a, i, way.before(i, this.a, o))
      this.len[i] = Math.max(0.02, typeof len === 'function' ? len(i) : len)
      const wait = i < chapters ? way.delay?.(i, this.a, this.b, o) : way.big?.(i, this.a, this.b, o)
      this.delay[i] = clamp(wait ?? 0, 0, 1) * (1 - this.len[i])
      this.arc[i] = typeof arc === 'function' ? (i < chapters ? arc(i) : 0) : arc
    }
  }

  edit(a: Float32Array, i: number, p: Place | null | undefined): void {
    if (p) set(a, i, p)
  }

  /** How far piece `i` has come at `t`, eased. */
  progress(i: number, t: number): number {
    return MOVE((t - this.delay[i]) / this.len[i])
  }

  at(t: number, out: Float32Array, lay: Int16Array): void {
    const { a, b, on, delay, len, arc, la, lb, leaves, n } = this
    const ease = this.way.ease ?? MOVE
    for (let i = 0; i < n; i++) {
      const o = i * F
      if (!on[i] || (t >= 1 && leaves[i])) {
        out[o + O] = 0
        continue
      }
      const e = ease((t - delay[i]) / len[i])
      if (e <= 0) {
        for (let j = 0; j < F; j++) out[o + j] = a[o + j]
        lay[i] = la[i]
        continue
      }
      if (e >= 1) {
        for (let j = 0; j < F; j++) out[o + j] = b[o + j]
        lay[i] = lb[i]
        continue
      }
      for (let j = 0; j < F; j++) out[o + j] = a[o + j] + (b[o + j] - a[o + j]) * e
      if (arc[i]) out[o + Z] += arc[i] * 4 * e * (1 - e)
      if (la[i] !== lb[i] && a[o + O] > 0.02 && b[o + O] > 0.02) {
        // It turns over, and the other side is the new picture.
        const first = e < 0.5
        const side = first ? a : b
        lay[i] = first ? la[i] : lb[i]
        out[o + RY] += (first ? e : e - 1) * Math.PI
        for (let j = U0; j <= V1; j++) out[o + j] = side[o + j]
        if (la[i] < 0 || lb[i] < 0) for (let j = INK; j < U0; j++) out[o + j] = side[o + j]
      } else lay[i] = b[o + O] > 0.02 ? lb[i] : la[i]
    }
  }
}

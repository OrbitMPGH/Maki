import type { ReactNode } from 'react'
import type { Camera } from './flight/camera'
import type { Engine, Shade } from './flight/engine'
import { HI, XL } from './flight/engine'
import type { Rgb } from './flight/math'
import { rnd } from './flight/math'
import type { Piece, Shot, Way } from './flight/pieces'
import { F, Y } from './flight/pieces'
import type { PageId } from './pages'
import type { Palette } from './palette'
import type { Race } from './race'
import { MOST_LEADERS } from './race'
import type { Ui } from './ui'
import type { Wall } from './wall'
import { driftOf } from './window'
import type { RewindYear } from './year'

/** Places among the pieces that belong to no series. */
export const EXTRA = {
  ninja: 0,
  night: 1,
  sleeper: 3,
  moon: 4,
  dots: 8,
  floors: 14,
  datePlates: 20,
  card: 40,
  cardBack: 41,
  strings: 50,
  wire: 66,
  stickers: 120,
  blanks: 140,
  ticks: 172,
  hand: 197,
  lookout: 198,
  count: 200,
} as const

export const MOST_BLANKS = 31
export const PER_SHEET = 64
/** Sheets of numbers for the floors of the biggest day; chapters beyond them get no number. */
const MOST_SHEETS = 4

/** Texture layers besides the series themselves. */
export interface Layers {
  /** Layer of a series, small and, where it is seen up close, large. */
  lo: Int16Array
  hi: Map<number, number>
  ninja: number
  asleep: number
  sheets: number[]
  plates: number
  blanks: number
  look: number
  stickers: number
  cardFront: number
  cardBack: number
  /** How many layers each size needs. */
  loCount: number
  hiCount: number
}

/** WebGL 2 promises 256 layers. Series beyond the last share the plain tinted ones. */
const MOST_COVERS = 244
const PLAIN = 7

export function layersOf(year: RewindYear, race: Race): Layers {
  const { series, dates, top } = year
  const shared = Math.max(0, series.length - MOST_COVERS)
  const covers = series.length - shared
  const lo = Int16Array.from(series, (s) => (s.i < covers ? s.i : covers + (s.i % PLAIN)))
  const loEnd = covers + (shared ? PLAIN : 0)
  const near = new Set<number>([0, 1, 2, 3, year.pieces[0]?.s ?? 0, ...race.slot.keys()])
  for (const d of dates.slice(0, 6)) near.add(d.s)
  const hi = new Map([...near].filter((s) => s < series.length).map((s, n) => [s, HI + n]))
  let next = HI + hi.size
  const take = (n: number) => {
    const from = next
    next += n
    return from
  }
  const sheets = Array.from({ length: Math.min(MOST_SHEETS, Math.ceil(top.pieces.length / PER_SHEET)) }, () => take(1))
  const plates = take(1)
  const blanks = take(3)
  const look = take(2)
  return {
    lo,
    hi,
    ninja: loEnd,
    asleep: loEnd + 1,
    sheets,
    plates,
    blanks,
    look,
    stickers: XL,
    cardFront: XL + 1,
    cardBack: XL + 2,
    loCount: loEnd + 2,
    hiCount: next - HI,
  }
}

export interface Slot {
  x: number
  y: number
  w: number
  h: number
}
/** Measured places of the words: every `data-slot`, and the lowest edge of the text. */
export interface Slots {
  text: number
  at: Partial<Record<string, Slot>>
}

/** A label that belongs to a place in the picture. */
export interface Pin {
  x: number
  y: number
  title?: string
  text?: string
  /** The ninja asleep instead of words. */
  nap?: boolean
  cls?: string
  /** When it comes in, as a share of the way. */
  at?: number
  /** Shown only while this is true of the picture. */
  while?: () => boolean
}

export type Tip = [x: number, y: number, title: string, text?: string]

/** One arrangement being filled in. */
export interface Pen {
  c(i: number, p: Piece): void
  filler(n: number, p: Piece): void
  small(s: number, p: Piece): void
  large(slot: number, s: number, p: Piece): void
  extra(n: number, p: Piece): void
}

export interface StopDef {
  id: PageId | 'pre'
  /** The words in front of the picture, and what stands behind it. */
  over?: ReactNode
  under?: ReactNode
  /** The whole screen in the accent instead of the dark ground. */
  ground?: 'brand'
  /** The series whose cover tints the ground. */
  lead?: number
  cam?: Partial<Camera>
  /** How much of the depth follows the pointer, and how far the scene turns with it. */
  depth?: number
  tilt?: number
  /** What a screen reader hears on arrival when the words are not in front of the picture. */
  says?(): string
  put?(pen: Pen, q: Slots): void
  /** Replaces the arrangement when it is not made with a pen. */
  shot?(): Shot
  pins?(q: Slots): Pin[]
  way?: Way | ((q: Slots, self: Stop) => Way)
  /** Moves the picture gently while it is looked at. `w` fades it in and out. */
  live?(out: Float32Array, time: number, w: number, cam: Camera): void
  /** What the buttons changed; runs whenever the page stands still. */
  pose?(out: Float32Array, lay: Int16Array): void
  last?(out: Float32Array, lay: Int16Array): void
  tip?(x: number, y: number): Tip | null | undefined
  /** A click on the picture itself. True when it was taken. */
  hit?(x: number, y: number): boolean
  press?(what: string): void
  /** Takes hold of whatever is under the pointer, if it can be moved. Also asked whether it could be, for the cursor. */
  grab?(x: number, y: number, target: Element | null): Grip | null
  /** Called when the page is left behind for good, so the next visit finds it as it was. */
  reset?(): void
}

export interface Word {
  n: HTMLElement
  /** When it comes, how long it takes, and when it goes, as shares of a way. */
  at: number
  len: number
  out: number
  count: number | null
  even: boolean
  /** Fades without moving, or stands as long as its page is there. */
  flat: boolean
  stay: boolean
  key: string
}

export interface Stop extends StopDef {
  k: number
  cam: Camera
  bg: Rgb
  tone: 'brand' | 'dark'
  picture: Shot
  q: Slots
  el: HTMLElement
  back: HTMLElement
  words: Word[]
  visible: boolean | null
  active: boolean | null
  /** The picture as the buttons left it. */
  rest: Float32Array | null
  restLay: Int16Array | null
  version: number
}

/** Something in the picture that is being held. `far` is how far the pointer went, in pixels. */
export interface Grip {
  move(x: number, y: number): void
  drop?(far: number): void
}

/** How far the page Rewind was opened from has become Rewind; see scenes/year. */
export interface Opening {
  /** The window: 0 the size of its slot, 1 the whole screen. */
  cut: number
  /** The camera, from close up to far away. */
  view: number
  /** The lights going out, and the digits lighting up. */
  off: number
  on: number
  /** The ninja looking over the last digit. */
  pop: number
  /** Whether the wall already says the next year. */
  turn: number
  /** How far the words have come. */
  said: number
}

/** Everything a page needs to know: the year, the window it is drawn for, and what moves on its own. */
export interface Scene {
  readonly year: RewindYear
  readonly race: Race
  readonly wall: Wall
  readonly layers: Layers
  readonly eng: Engine
  readonly pal: Palette
  readonly ui: Ui
  readonly shade: Shade
  readonly words: SceneWords
  readonly w: number
  readonly h: number
  /** Upright: the words stand above the picture instead of beside it. */
  readonly p: boolean
  /** The unit type and gaps are measured in, and the side margin. */
  readonly u: number
  readonly pad: number
  /** Width of a cover on the wall close up. */
  readonly ww: number
  readonly touch: boolean
  readonly still: boolean
  /** Seconds since it began, and since the last frame. */
  time: number
  dt: number
  opening: Opening | null
  /** Values that ease towards what the buttons ask for. */
  readonly warm: Map<string, number>
  readonly want: Map<string, number>
  readonly clocks: Map<string, { v: number; ms: number }>
  /** The race when it is dragged or replayed from the timeline. */
  replay: { ms: number; held: boolean; fast: number } | null
  /** Whether the race follows the page with the tower, whose tiles then turn back into covers. */
  tower: boolean
  /** The posters of the guess, which the race then takes over into its rows. Empty without that page. */
  picks: number[]
  /** The current stop, once the player runs. */
  here(): Stop | null
  hud(o: number, title: string, text: string, mode?: HudMode, x?: number, say?: number): void
  wake(): void
  /** The race's timeline was let go of: it plays on from there. */
  letGo(): void
  next(): void
  leave(): void
  again(): void
  announce(text: string): void
  /** Writes a number the picture sets the pace for into the figure of that name. */
  figure(name: string, text: string): void
}

export type HudMode = '' | 'big' | 'side'

/** What the pages say that also stands in the pictures, worked out by the overlay. */
export interface SceneWords {
  /** Where "Back to …" leads. */
  back: 'home' | 'stats'
  counts: { chapters: number; volumes: number }
}

// --- where a piece sits in the list ---
export const chaptersOf = (sc: Pick<Scene, 'year'>): number => sc.year.pieces.length
const fillersOf = (sc: Pick<Scene, 'wall'>) => sc.wall.fillers.length
const smallFrom = (sc: Scene) => chaptersOf(sc) + fillersOf(sc)
const largeFrom = (sc: Scene) => smallFrom(sc) + sc.year.series.length
const extraFrom = (sc: Scene) => largeFrom(sc) + MOST_LEADERS

export const pieceCount = (year: RewindYear, wall: Wall): number =>
  year.pieces.length + wall.fillers.length + year.series.length + MOST_LEADERS + EXTRA.count

export const ix = {
  filler: (sc: Scene, n: number) => chaptersOf(sc) + n,
  small: (sc: Scene, s: number) => smallFrom(sc) + s,
  large: (sc: Scene, slot: number) => largeFrom(sc) + slot,
  extra: (sc: Scene, n: number) => extraFrom(sc) + n,
}
export const isFiller = (sc: Scene, i: number): boolean => i >= chaptersOf(sc) && i < smallFrom(sc)
export const isExtra = (sc: Scene, i: number): boolean => i >= extraFrom(sc)

/** The piece on a spot of the wall. */
export const onWall = (sc: Scene, spot: number): number =>
  spot < sc.wall.chapters
    ? spot
    : spot === sc.wall.chapters
      ? ix.extra(sc, EXTRA.ninja)
      : ix.filler(sc, spot - sc.wall.chapters - 1)

export const largeLayer = (sc: Pick<Scene, 'layers'>, s: number): number => sc.layers.hi.get(s) ?? sc.layers.lo[s]

export function penFor(sc: Scene, shot: Shot): Pen {
  const { layers, year, wall } = sc
  return {
    c: (i, p) => shot.put(i, p, layers.lo[year.pieces[i].s]),
    filler: (n, p) => shot.put(ix.filler(sc, n), p, layers.lo[wall.fillers[n]]),
    small: (s, p) => shot.put(ix.small(sc, s), p, largeLayer(sc, s)),
    large: (slot, s, p) => shot.put(ix.large(sc, slot), p, largeLayer(sc, s)),
    extra: (n, p) => shot.put(ix.extra(sc, n), p, layers.ninja),
  }
}

/** Lets the covers of the wall drift. `w` fades it in and out. */
export function drift(sc: Scene, out: Float32Array, time: number, w: number): void {
  const { col } = sc.wall
  for (let spot = 0; spot < col.length; spot++) out[onWall(sc, spot) * F + Y] += driftOf(col[spot], time) * w
}

export const jitter = rnd

// --- clocks a button starts ---
/** Counts from 0 to 1 in `ms`; at rest it stands at 1. */
export function run(sc: Scene, key: string, ms: number): void {
  sc.clocks.set(key, { v: sc.still ? 1 : 0, ms })
}
export const clock = (sc: Scene, key: string): number => sc.clocks.get(key)?.v ?? 1



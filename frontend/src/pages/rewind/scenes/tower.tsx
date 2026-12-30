import { t } from '@lingui/core/macro'
import { Trans } from '@lingui/react/macro'
import { formatNumber } from '../../../format'
import { camOf } from '../flight/camera'
import type { Camera } from '../flight/camera'
import type { Rgb } from '../flight/math'
import { INOUT, MOVE, OUT, TAU, clamp, mix, mixRgb, rnd, smooth } from '../flight/math'
import type { Place } from '../flight/pieces'
import { F, H, O, ORD, RY, RZ, W, X, Y, Z, paint, set, setUv } from '../flight/pieces'
import { pagesOf } from '../pages'
import type { Pin, Scene, StopDef } from '../scene'
import { EXTRA, PER_SHEET, ix } from '../scene'
import { dayText, timeText } from '../texts'
import { Column, Figure, Heading, Say } from '../words'
import { dayGeo } from './days'

/** The biggest day as a tower: every chapter a tile on its walls, with a gap for the longest break in between. */

const TURN = 0.62
const SHEET = [8, 8] as const

interface Floors {
  /** Tiles along one side, and the size of one. */
  m: number
  a: number
  h: number
  /** Floors before the break, the height of the break, and floors in all. */
  low: number
  gap: number
  all: number
  x: number
  z: number
  tilt: number
  early: number
  roof(floor: number): number
}

function floorsOf(sc: Scene): Floors {
  const { w, h, p, year, eng } = sc
  const { pieces, early, pause } = year.top
  const m = Math.ceil(Math.sqrt(pieces.length / 16))
  const round = m * 4
  const low = Math.ceil(early / round)
  const gap = pause ? 1.5 : 0
  const all = low + gap + (pause ? Math.ceil((pieces.length - early) / round) : 0)
  // Tall or wide, it takes about the same room.
  const fit = Math.min(12.5 / all, 3.3 / m, 2.6)
  const a = (p ? h * (h < 700 ? 0.055 : 0.061) : h * 0.094) * fit
  const far = p ? h * 2.35 : h * 2.7
  const y0 = h * 0.5 + (p ? h * 0.9 : h * 0.87)
  const tall = a * 1.5
  return {
    m,
    a,
    h: tall,
    low,
    gap,
    all,
    x: w * 0.5 + (p ? w * 0.02 : w * 0.2) * (far / eng.f),
    z: eng.f - far,
    tilt: p ? 0 : 0.06,
    early,
    roof: (floor) => y0 - floor * tall,
  }
}

interface Tile extends Place {
  lay: number
  c: Rgb
  e: Rgb
  uv: [number, number, number, number]
}

function tileAt(sc: Scene, g: Floors, n: number, turn: number): Tile {
  const { pal, layers, eng } = sc
  const late = n >= g.early
  const round = g.m * 4
  const at = late ? n - g.early : n
  const floor = Math.floor(at / round)
  const k = at % round
  const th = Math.floor(k / g.m) * (Math.PI / 2) + turn
  const u = ((k % g.m) - (g.m - 1) / 2) * g.a
  const r = (g.m / 2) * g.a
  const sin = Math.sin(th)
  const cos = Math.cos(th)
  const x = g.x + sin * r + cos * u
  const z = g.z + cos * r - sin * u
  const away = sin * (sc.w / 2 - x) + cos * (eng.f - z) < 0
  // Lit from the front right.
  const lit = 0.5 + 0.5 * Math.sin(th + 0.95)
  const { ink, brand, deep } = pal
  const paper = late ? mixRgb(ink, brand, 0.06 + 0.5 * (1 - lit)) : mixRgb(deep, brand, 0.02 + 0.2 * lit)
  const inside = late ? mixRgb(ink, brand, 0.82) : mixRgb(deep, brand, 0.02)
  const cell = n % PER_SHEET
  const i = cell % SHEET[0]
  const j = Math.floor(cell / SHEET[0])
  const edge = 0.004
  const sheet = layers.sheets[Math.floor(n / PER_SHEET)] ?? -1
  return {
    x,
    y: g.roof((late ? g.low + g.gap : 0) + floor + 0.5),
    z,
    ry: th,
    rx: 0,
    rz: 0,
    w: g.a * 0.985,
    h: g.h * 0.985,
    r: g.a * 0.03,
    dim: 0,
    ink: 1,
    ord: 1,
    o: 1,
    lay: away ? -1 : sheet,
    c: away ? inside : sheet < 0 ? paper : late ? deep : mixRgb(brand, deep, 0.12 * (1 - lit)),
    e: away ? inside : paper,
    uv: [i / SHEET[0] + edge, j / SHEET[1] + edge, (i + 1) / SHEET[0] - edge, (j + 1) / SHEET[1] - edge],
  }
}

export function towerStop(sc: Scene): StopDef {
  const { h, w, p, year, pal, eng, layers } = sc
  const { pieces, chapters, early, earlyChapters, pause, day } = year.top
  const n = pieces.length
  const g = floorsOf(sc)
  const cam: Partial<Camera> = { rx: g.tilt, pz: eng.f }
  const { ink, brand, deep } = pal
  const night = ix.extra(sc, EXTRA.night)
  const sleeper = ix.extra(sc, EXTRA.sleeper)
  let spin = 0
  const turn = () => TURN + spin
  const tile = (k: number) => tileAt(sc, g, k, turn())
  const wear = (out: Float32Array, lay: Int16Array, i: number, q: Tile) => {
    set(out, i, q)
    paint(out, i, q.c, q.e)
    lay[i] = q.lay
    setUv(out, i, q.uv)
  }

  // When each chapter takes off: the first lot, a pause as long as it feels, and the second.
  const STAY = 0.1
  const starts = (k: number) =>
    !pause ? 0.05 + (0.68 * k) / n : k < early ? 0.05 + (0.34 * k) / early : 0.58 + (0.27 * (k - early)) / (n - early)
  const gone = (u: number) =>
    !pause
      ? clamp((u - 0.05) / 0.68, 0, 1) * n
      : clamp((u - 0.05) / 0.34, 0, 1) * early + clamp((u - 0.58) / 0.27, 0, 1) * (n - early)
  const upTo = pieces.reduce<number[]>((list, i) => [...list, (list[list.length - 1] ?? 0) + year.pieces[i].n], [])
  const landed = (u: number) => {
    let k = 0
    while (k < n && u >= starts(k) + STAY * 0.72) k++
    return k ? upTo[k - 1] : 0
  }
  const lifted = (u: number) => g.low + g.gap * smooth(0.585, 0.655, u)
  const rise = (u: number) => {
    if (!pause) return g.all
    const x = clamp((u - 0.662) / 0.235, 0, 1)
    const above = g.all - g.low - g.gap
    return lifted(u) + smooth(0.635, 0.695, u) + (above - 1) * mix(x, smooth(0, 1, x), 0.35)
  }
  const floor = (at: number): Place => ({
    x: g.x,
    y: g.roof(at),
    z: g.z,
    w: g.a * g.m,
    h: g.a * g.m,
    rx: Math.PI / 2,
    ry: turn(),
    r: 0,
    ord: 1,
  })
  const plates: { n: number; at: number; fill: Rgb; from: number }[] = pause
    ? [
        { n: EXTRA.floors, at: g.low - 1, fill: mixRgb(deep, brand, 0.36), from: 0.36 },
        { n: EXTRA.floors + 1, at: g.low + g.gap, fill: mixRgb(ink, brand, 0.66), from: 0.55 },
        { n: EXTRA.floors + 2, at: g.all, fill: mixRgb(ink, brand, 0.12), from: 0.87 },
      ]
    : [{ n: EXTRA.floors, at: g.all, fill: mixRgb(deep, brand, 0.36), from: 0.8 }]
  const napSize = clamp(g.a * g.m * 0.77, h * 0.16, h * 0.3)
  const nap = (at: number) => ({ x: g.x, y: g.roof(at) - napSize * 0.4, z: g.z, w: napSize, h: napSize, ord: 1.2 })
  /** When the ninja lands to sleep on it. */
  const drops = pause ? 0.4 : 0.84

  const date = dayText(year, day)
  const first = formatNumber(earlyChapters)
  const rest = formatNumber(chapters - earlyChapters)
  const again = pause ? timeText(pause[1]) : ''
  const figure = 'tower'
  const fromDays = pagesOf(year).includes('days')

  return {
    id: 'tower',
    ground: 'brand',
    depth: 0.7,
    tilt: 0.05,
    cam,
    // Its walls turn, so the page keeps drawing.
    live: () => {},
    put: (pen) => {
      pieces.forEach((i, k) => pen.c(i, tile(k)))
      for (const q of plates) pen.extra(q.n, { ...floor(q.at), fill: q.fill })
      pen.extra(EXTRA.sleeper, { ...nap(g.all), r: 0, uv: [0.12, 0.25, 0.88, 0.75], lay: layers.asleep })
    },
    pose: (out, lay) => {
      if (!sc.still) spin += sc.dt * 0.17
      pieces.forEach((i, k) => wear(out, lay, i, tile(k)))
      for (const q of plates) out[ix.extra(sc, q.n) * F + RY] = turn()
    },
    over: (
      <Column className={p ? 'rw-top' : undefined} z={40}>
        <Figure name={figure} at={0.1} len={0.08}>
          {formatNumber(chapters)}
        </Figure>
        <Heading at={0.13}>
          <Trans>in one day</Trans>
        </Heading>
        <Say at={0.82}>
          {!pause ? (
            <Trans>{date}. No break worth mentioning.</Trans>
          ) : pause[0] < 9 && pause[1] >= 17 ? (
            <Trans>
              {date}. {first} before breakfast, {rest} after dinner.
            </Trans>
          ) : (
            <Trans>
              {date}. {first} in one go, then {rest} more from {again}.
            </Trans>
          )}
        </Say>
      </Column>
    ),
    pins: () => {
      const beside = (at: number, title: string, text: string, when: number): Pin => {
        const q = eng.project(g.x + g.a * g.m * 0.83, g.roof(at), g.z, camOf(cam))
        return { x: q[0], y: q[1], title, text, cls: 'rw-l', at: when }
      }
      if (!pause) return [beside(g.all - 0.6, timeText(year.pieces[pieces[n - 1]].h), t`the last one`, 0.84)]
      return [
        beside(g.low - 0.4, timeText(pause[0]), t`${first} chapters in`, 0.48),
        beside(g.all - Math.min(1.7, (g.all - g.low - g.gap) * 0.4), again, t`back for more`, 0.74),
      ]
    },
    way: {
      ms: clamp(2600 + 16 * n, 3400, 5200),
      len: 0.2,
      gone: 0.05,
      delay: (i) => 0.12 * rnd(i),
      camEase: (u) => INOUT(u / 0.4),
      to: (i, a, o) => (i === night ? {} : { y: a[o + Y] + h, o: 1 }),
      from: () => ({ o: 1 }),
      text: [0.8, 0.18, 0.03],
      fn: (u, out, lay, leg) => {
        // The bar of that day is used up, chapter by chapter, and grows again as a building. Without the page of days they come from wherever they are.
        const days = fromDays ? dayGeo(sc) : null
        const left = gone(u)
        const aside = p ? w * 0.2 * INOUT(u / 0.2) : 0
        pieces.forEach((i, k) => {
          const e = MOVE((u - starts(k)) / STAY)
          const o = i * F
          const q = tile(k)
          if (e >= 1) return wear(out, lay, i, q)
          const { a } = leg
          const low = days?.sink(left, k) ?? 0
          for (let j = 0; j < F; j++) out[o + j] = a[o + j]
          out[o + O] = 1
          lay[i] = leg.la[i]
          if (e <= 0) {
            out[o + X] -= aside
            out[o + Y] += low
            return
          }
          const page = e >= 0.5
          if (page) wear(out, lay, i, q)
          out[o + X] = mix(a[o + X] - aside, q.x ?? 0, e)
          out[o + W] = mix(a[o + W], q.w ?? 0, e)
          out[o + H] = mix(a[o + H], q.h ?? 0, e)
          out[o + RZ] = mix(a[o + RZ], 0, e)
          out[o + Z] = mix(a[o + Z], q.z ?? 0, q.lay < 0 ? OUT(e) : e)
          out[o + Y] = mix(a[o + Y] + low, q.y ?? 0, e)
          out[o + RY] = (q.ry ?? 0) * e + (page ? e - 1 : e) * Math.PI
          out[o + ORD] = 1
        })
        plates.forEach((q, k) => {
          const s = OUT((u - q.from) / 0.07) * g.m * g.a
          set(out, ix.extra(sc, q.n), {
            w: s,
            h: s,
            o: s > 0 ? 1 : 0,
            ry: turn(),
            ...(pause && k === 1 ? { y: g.roof(lifted(u)) } : {}),
          })
        })
        // It falls asleep on the roof, until more of them lift it off.
        const x = clamp((u - drops) / 0.13, 0, 1)
        const hop = x < 0.6 ? (1 - (x / 0.6) ** 2) * h * 1.2 : g.a * 0.34 * Math.sin(((x - 0.6) / 0.4) * Math.PI)
        const flat = 0.16 * Math.sin(clamp((x - 0.58) / 0.2, 0, 1) * Math.PI)
        const z = nap(rise(u))
        const shaken = pause ? Math.sin(u * 90) * 0.05 * smooth(0.585, 0.62, u) * (1 - smooth(0.85, 0.91, u)) : 0
        set(out, sleeper, {
          ...z,
          y: z.y - hop + flat * z.h * 0.4,
          w: z.w * (1 + flat * 0.6),
          h: z.h * (1 - flat),
          o: u > drops ? 1 : 0,
          rz: shaken,
        })
      },
      dom: (u) => sc.figure(figure, formatNumber(u >= 1 ? chapters : Math.max(1, landed(u)))),
    },
  }
}

/** Angles of a turning wall, brought back to within half a turn. */
export const nearest = (a: number): number => a - Math.round(a / TAU) * TAU

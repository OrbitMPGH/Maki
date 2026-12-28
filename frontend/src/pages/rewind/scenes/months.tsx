import { t } from '@lingui/core/macro'
import { Plural, Trans } from '@lingui/react/macro'
import { formatNumber } from '../../../format'
import { IconChevronRight } from '../../../lib/icons'
import type { Camera } from '../flight/camera'
import { zoom } from '../flight/camera'
import { INOUT, MOVE, TAU, bezier, clamp, mix, rnd, smooth, table } from '../flight/math'
import type { Place } from '../flight/pieces'
import { DIM, F, RY, Y, set } from '../flight/pieces'
import type { Month } from '../year'
import { readBy } from '../year'
import type { Pen, Scene, StopDef } from '../scene'
import { EXTRA, chaptersOf, drift, ix } from '../scene'
import { chaptersText, dayText, monthText, timeText } from '../texts'
import { Column, Figure, Heading, Say, Scrim } from '../words'
import { wallCamera } from '../window'
import { DARK, hangWall, lookout } from './year'

// --- the opening: the camera goes into the wall and counts ---
/** How much of the year has been counted at a moment of the first way. */
export const counted = (u: number): number => smooth(0.36, 0.955, u)

export function openStop(sc: Scene): StopDef {
  const { year, p } = sc
  const all = chaptersOf(sc)
  const off = year.days - year.readDays
  const label = String(year.year)
  const { chapters, volumes } = sc.words.counts
  return {
    id: 'open',
    cam: wallCamera(sc),
    // The covers that only fill the wall stay dark: every light is a chapter.
    put: hangWall(sc, (spot) => (spot > sc.wall.chapters ? { dim: DARK } : undefined)),
    live: (out, time, w) => drift(sc, out, time, w),
    over: (
      <>
        <Scrim kind="rw-low-left" at={0.3} len={0.25} />
        <Column className={p ? 'rw-top' : 'rw-low'} z={35}>
          <Figure count={year.chapters} even at={0.36} len={0.2} />
          <Heading at={0.46} len={0.24}>
            {volumes === 0 ? (
              <Plural value={year.chapters} one={`chapter in ${label}`} other={`chapters in ${label}`} />
            ) : chapters === 0 ? (
              <Plural value={year.chapters} one={`volume in ${label}`} other={`volumes in ${label}`} />
            ) : (
              <Trans>chapters and volumes in {label}</Trans>
            )}
          </Heading>
          <Say at={0.66}>
            {off === 0 ? (
              <Trans>Not one day off.</Trans>
            ) : (
              <Trans>
                <Plural value={year.readDays} one="# day of reading" other="# days of reading" />,{' '}
                <Plural value={off} one="# day of excuses" other="# days of excuses" />.
              </Trans>
            )}
          </Say>
          <button type="button" className="rw-hint rw-in" data-at={0.78} onClick={sc.next}>
            {sc.touch ? <Trans>Tap or swipe to go on</Trans> : <Trans>Click or scroll to go on</Trans>}
            <IconChevronRight size={18} />
          </button>
        </Column>
      </>
    ),
    way: {
      ms: 2700,
      len: 0.42,
      gone: 0.08,
      big: () => 0,
      text: [0.26, 0.24, 0.06],
      cam: (u, a, b) => zoom(sc.eng.f, a, b, MOVE((u - 0.03) / 0.52)),
      to: () => ({ o: 0 }),
      fn: (u, out, _lay, leg) => {
        // The digits go dark, the wall comes close, and every chapter lights its cover as it is counted.
        if (u >= 1) return
        const n = counted(u) * 1.06
        const dark = smooth(0, 0.13, u)
        const light = (i: number, k: number) => {
          out[i * F + DIM] = mix(leg.a[i * F + DIM], DARK, dark) * (1 - smooth(0, 0.06, n - k))
        }
        for (let i = 0; i < all; i++) light(i, i / all)
        light(ix.extra(sc, EXTRA.ninja), 0.02)
        for (let k = 0; k < sc.wall.fillers.length; k++) {
          const i = ix.filler(sc, k)
          out[i * F + DIM] = mix(leg.a[i * F + DIM], DARK, dark)
        }
        set(out, ix.extra(sc, EXTRA.lookout), lookout(sc, 1 - clamp(u / 0.07, 0, 1)))
      },
    },
  }
}

// --- the tunnel: a day is a step ahead, and its covers hang around you as you reach it ---
/** Depth of one day. */
const STEP = 210
/** Where the flight waits before the first day. */
const START = -1.4
interface Spot {
  a: number
  r: number
  z: number
  rz: number
}
const FOG: Partial<Camera> = { fog: 0.3, near: 250 }
const GO = {
  first: table(bezier(0.3, 0.04, 0.5, 1)),
  busy: table(bezier(0.36, 0.04, 0.45, 1)),
}

interface Tunnel {
  cx: number
  cy: number
  wide: number
  /** The first chapter, up close. */
  one: { x: number; y: number; w: number; h: number }
  blanks: (Spot & { d: number })[]
  /** The pieces of the busiest month, and the place of each in the rim. */
  rim: Map<number, number>
}

function tunnelOf(sc: Scene): Tunnel {
  const { year, w, h, p } = sc
  const { quiet, busy } = year
  const cx = p ? 0.5 : 0.67
  const inBusy = busy ? year.pieces.filter((c) => c.d >= busy.start && c.d < busy.end) : []
  const empty = quiet ? Array.from({ length: quiet.end - quiet.start }, (_, k) => quiet.start + k).filter((d) => !year.perDay[d]) : []
  return {
    cx,
    cy: p ? 0.68 : 0.5,
    wide: p ? 1.4 : 1.7,
    one: p ? { x: w * 0.5, y: h * 0.67, w: w * 0.42, h: w * 0.63 } : { x: w * cx, y: h * 0.5, w: h * 0.3, h: h * 0.45 },
    blanks: empty.map((d) => {
      const k = (d * 0.618) % 1
      return { d, a: p ? mix(-0.4, 3.54, k) : (k - 0.5) * 4.6, r: 0.1 + rnd(d * 3) * 0.4, z: 0.4, rz: rnd(d) - 0.5 }
    }),
    rim: new Map(inBusy.map((c, k) => [c.i, k / inBusy.length])),
  }
}

const spotOf = (i: number): Spot => ({ a: rnd(i * 1.7) * TAU, r: rnd(i * 3.1 + 5), z: rnd(i + 9), rz: rnd(i + 77) - 0.5 })

/** Where something of day `d` hangs once the flight has reached day `at`. cx and cy are where the tunnel leads. */
function tubeAt(sc: Scene, u: Spot, d: number, at: number, cx: number, cy: number, wide = 1): Place & { x: number; y: number; z: number; rx: number; ry: number; rz: number } {
  const { w, h, p, eng } = sc
  const z = -(d + u.z * 0.9 - at) * STEP
  const open = smooth(-3000, -500, z)
  const r =
    mix(0.3 + u.r * 0.7, 0.72 + u.r * 0.5, open) * wide * (p ? 1 + 1.5 * smooth(-0.25 * eng.f, 0.6 * eng.f, z) : 1)
  const size = p ? w * 0.27 : h * 0.185
  return {
    x: w * cx + Math.cos(u.a) * r * (p ? w * 0.95 : w * 0.6),
    y: h * cy + Math.sin(u.a) * r * h * (p ? 0.5 : 0.78),
    z,
    w: size,
    h: size * 1.5,
    ry: -Math.cos(u.a) * 0.8 * open,
    rx: Math.sin(u.a) * 0.5 * open,
    rz: u.rz * 0.34,
    r: size * 0.05,
  }
}

/**
 * The flight takes its time by what was read: a day with 52 chapters lasts longer than an empty one,
 * and it brakes before a full day, not at its door.
 */
function pace(sc: Scene, a: number, b: number, day: number, one: number): (e: number) => number {
  const n = 400
  const usual = Math.max(1, sc.year.chapters / sc.year.days)
  const weigh = (8.3 / usual) * one
  const soften = (w: number[]) =>
    w.map((_, i) => {
      let s = 0
      for (let j = i - 6; j <= i + 6; j++) s += w[clamp(j, 0, n - 1)]
      return s / 13
    })
  const w = soften(
    soften(Array.from({ length: n }, (_, i) => day + weigh * (sc.year.perDay[Math.floor(a + ((b - a) * (i + 0.5)) / n)] ?? 0))),
  )
  const c = [0]
  for (let i = 0; i < n; i++) c.push(c[i] + w[i])
  return (e) => {
    const x = clamp(e, 0, 1) * c[n]
    let lo = 0
    let hi = n
    while (hi - lo > 1) {
      const m = (lo + hi) >> 1
      if (c[m] <= x) lo = m
      else hi = m
    }
    return a + ((b - a) * (lo + (x - c[lo]) / (c[hi] - c[lo] || 1))) / n
  }
}

/**
 * The busiest month does not pass you by. Each of its chapters stops at the rim, one behind the
 * other, until the way ahead has closed.
 */
function rimAt(sc: Scene, tn: Tunnel, i: number, q: ReturnType<typeof tubeAt>): ReturnType<typeof tubeAt> {
  const { w, h, p, eng } = sc
  const k = tn.rim.get(i) ?? 0
  const a = k * tn.rim.size * 2.39996
  const z = mix(230, -1500, k ** 0.8)
  const far = (eng.f - z) / eng.f
  const ro = mix(1.2, p ? 0.72 : 0.68, k ** 0.7) + (rnd(i) - 0.5) * 0.06
  return {
    ...q,
    x: w / 2 + Math.cos(a) * ro * (w / 2) * far,
    y: h / 2 + Math.sin(a) * ro * (h / 2) * far * (p ? 0.94 : 1),
    z,
    ry: -Math.cos(a) * 0.55,
    rx: Math.sin(a) * 0.4,
  }
}

/** On its way to the rim: it slows down before it stops. */
function toRim(sc: Scene, tn: Tunnel, i: number, at: number, cx: number, cy: number, wide = 1) {
  const q = tubeAt(sc, spotOf(i), sc.year.pieces[i].d, at, cx, cy, wide)
  const r = rimAt(sc, tn, i, q)
  const d = q.z - r.z
  const soft = 900
  if (d >= soft) return r
  const g = smooth(-2600, soft, d)
  const o = { ...q }
  for (const k of ['x', 'y', 'rx', 'ry'] as const) o[k] = mix(q[k], r[k], g)
  o.z = d <= -soft ? q.z : r.z - (d - soft) ** 2 / (4 * soft)
  return o
}

const sway =
  (reach: number): StopDef['live'] =>
  (_out, time, w, cam) => {
    cam.rz += Math.sin(time * 0.17) * 0.022 * w
    cam.z += Math.sin(time * 0.4) * reach * w
    cam.x += Math.sin(time * 0.23) * reach * 0.5 * w
  }

const putBlanks = (sc: Scene, tn: Tunnel, pen: Pen, at: number, wide?: number) =>
  tn.blanks.forEach((u, k) =>
    pen.extra(EXTRA.blanks + k, {
      ...tubeAt(sc, u, u.d, at, tn.cx, tn.cy, wide),
      lay: sc.layers.blanks + Math.floor(k / 12),
      uv: [(k % 4) / 4, Math.floor((k % 12) / 4) / 3, ((k % 4) + 1) / 4, (Math.floor((k % 12) / 4) + 1) / 3],
    }),
  )

const waits = (m: Month) => ({ quiet: m.start + (m.end - m.start) * 0.665, busy: m.end + 0.4 })

/** The first chapter and the two months: one tunnel, flown through in whichever order the year has them. */
export function monthStops(sc: Scene): StopDef[] {
  const { year, w, h, p, eng, shade } = sc
  const { quiet, busy, pieces } = year
  const tn = tunnelOf(sc)
  const all = chaptersOf(sc)
  const { cx, cy, one } = tn
  const first = pieces[0]
  const large = sc.layers.hi.get(first.s) ?? sc.layers.lo[first.s]
  const firstDay = year.perDay[first.d]
  const firstTime = timeText(first.h)
  const firstDate = dayText(year, first.d)

  const start: StopDef = {
    id: 'first',
    cam: FOG,
    depth: 1.4,
    tilt: 0.04,
    put: (pen) => {
      for (let i = 1; i < all; i++) {
        pen.c(i, { ...tubeAt(sc, spotOf(i), pieces[i].d, START, cx, cy, tn.wide), dim: 0.48, o: pieces[i].d < 3 ? 0 : 1 })
      }
      pen.c(0, { ...one, z: 0, ry: -0.2, rz: 0.02, r: 11, ord: 6, lay: large })
      putBlanks(sc, tn, pen, START, tn.wide)
    },
    live: (out, time, k, cam) => {
      out[Y] += Math.sin(time * 0.8) * 7 * k
      out[RY] += Math.sin(time * 0.5) * 0.05 * k
      cam.z += Math.sin(time * 0.3) * 24 * k
    },
    over: (
      <>
        <Scrim kind="rw-words" at={0.5} len={0.3} />
        <Column className={p ? 'rw-top' : undefined} z={50}>
          <Figure>{formatNumber(1)}</Figure>
          <Heading>
            <Trans>chapter, at {firstTime}</Trans>
          </Heading>
          <Say>
            {firstDay >= 10 ? <Trans>{firstDate}. You did not stop there.</Trans> : <Trans>{firstDate}. It started small.</Trans>}
          </Say>
        </Column>
      </>
    ),
    way: {
      ms: 2200,
      ease: INOUT,
      len: (i) => (i === ix.extra(sc, EXTRA.ninja) ? 0.2 : 0.46),
      // The year moves off into the distance, its first days first, and one chapter comes back.
      delay: (i, a, _b, o) =>
        i
          ? 0.02 + mix(0.24, 0.66, smooth(0.45, 1.1, Math.hypot(a[o] - w * 0.6, a[o + 1] - h / 2) / Math.max(w, h))) * (i / all)
          : 0.66,
      arc: (i) => (i ? -500 * rnd(i + 5) : 0),
      before: (i) => (i ? null : { x: w * cx, y: h * cy, z: -1700, w: one.w, h: one.h, ry: 0.5, rx: 0, rz: -0.2, o: 0 }),
      to: () => ({ z: -900, o: 0 }),
      text: [0.71, 0.17, 0.06],
      dom: (u) => {
        shade.cast[0] = 0.07 * smooth(0.5, 0.8, u)
      },
    },
  }

  /** The first chapter leaves past the camera as the flight begins. */
  const passFirst = (u: number, out: Float32Array) => {
    if (tn.rim.has(0) && u > 0.3) return
    const e = INOUT(u / 0.13)
    set(out, 0, {
      ...one,
      x: mix(one.x, w * (p ? 0.82 : 0.86), e),
      y: mix(one.y, h * (p ? 0.58 : 0.47), e),
      z: e * eng.f * 0.46,
      o: 1 - smooth(0.025, 0.085, u),
      ry: -0.2 - e * 0.5,
      rz: 0.02 + e * 0.2,
      rx: 0,
      r: 11,
      ord: 6,
    })
  }

  const legTo = (month: Month, kind: 'quiet' | 'busy', from: { at: number; stop: 'first' | 'quiet' | 'busy' }): StopDef => {
    const to = waits(month)[kind]
    const span = Math.max(1, to - from.at)
    const isBusy = kind === 'busy'
    const fly = pace(sc, from.at, to, isBusy ? 1 : 0.6, isBusy ? 0.03 : 0.035)
    const ease = isBusy ? GO.busy : GO.first
    /** The rim is shut a little before the words come. */
    const until = isBusy ? 0.84 : 1
    const dayOf = (u: number) => fly(ease(u / until))
    const fromFirst = from.stop === 'first'
    const name = monthText(month)
    const figure = 'busy'
    const landed = (at: number) => {
      let n = 0
      for (const i of tn.rim.keys()) if (pieces[i].d + spotOf(i).z * 0.9 <= at) n += pieces[i].n
      return n
    }
    const average = year.chapters / year.months.length

    return {
      id: kind,
      cam: isBusy ? { fog: 0.22, near: 260 } : FOG,
      depth: isBusy ? 1.2 : 1.4,
      put: (pen) => {
        for (let i = 0; i < all; i++) {
          if (isBusy) {
            pen.c(i, tn.rim.has(i) ? toRim(sc, tn, i, to, 0.5, 0.5) : { ...tubeAt(sc, spotOf(i), pieces[i].d, to, 0.5, 0.5), o: 0 })
          } else pen.c(i, { ...tubeAt(sc, spotOf(i), pieces[i].d, to, cx, cy), o: i ? 1 : 0 })
        }
        if (!isBusy) putBlanks(sc, tn, pen, to)
      },
      live: sway(isBusy ? 36 : 30),
      over: isBusy ? (
        <>
          <Scrim kind="rw-eye" at={0.2} len={0.2} />
          <Column className="rw-mid" z={p ? 40 : 43}>
            <Figure at={0.24} len={0.12} name={figure}>
              {formatNumber(month.chapters)}
            </Figure>
            <Heading at={0.74} len={0.16}>
              <Trans>in {name}</Trans>
            </Heading>
            <Say at={0.82} len={0.16}>
              <Trans>It got a bit out of hand.</Trans>
            </Say>
          </Column>
        </>
      ) : (
        <>
          <Scrim kind="rw-words" at={0.7} len={0.14} />
          <Column className={p ? 'rw-top' : undefined} z={38}>
            <Figure>{formatNumber(month.chapters)}</Figure>
            <Heading>
              <Plural value={month.chapters} one={`chapter in ${name}`} other={`chapters in ${name}`} />
            </Heading>
            <Say>
              {month.chapters === 0 ? (
                <Trans>Not one. Where were you?</Trans>
              ) : month.chapters < average * 0.5 ? (
                <Trans>Did you go outside?</Trans>
              ) : (
                <Trans>And that was the quiet one.</Trans>
              )}
            </Say>
          </Column>
        </>
      ),
      pins: () =>
        !isBusy && busy && busy.start > month.start
          ? [{ x: w * cx, y: h * (p ? 0.955 : 0.95), title: monthText(busy), text: t`straight ahead`, cls: 'rw-plate' }]
          : [],
      way: {
        ms: clamp(2200 + 22 * span, 2600, 5600),
        len: isBusy ? 0.3 : 0.2,
        gone: fromFirst ? 0.05 : 0.08,
        text: isBusy ? [0.8, 0.18, 0.05] : [0.77, 0.17, 0.025],
        fn: (u, out) => {
          const at = dayOf(u)
          const wide = fromFirst ? mix(tn.wide, 1, INOUT(u / 0.3)) : 1
          // Where the tunnel leads moves over to the middle for the busiest month, and back out of it.
          const m = INOUT(u / 0.4)
          const x = isBusy ? mix(cx, 0.5, m) : from.stop === 'busy' ? mix(0.5, cx, m) : cx
          const y = isBusy ? mix(cy, 0.5, m) : from.stop === 'busy' ? mix(0.5, cy, m) : cy
          const apart = from.stop === 'busy' ? INOUT(u / 0.34) : 0
          for (let i = 0; i < all; i++) {
            const { d } = pieces[i]
            if (isBusy && tn.rim.has(i)) {
              set(out, i, { ...toRim(sc, tn, i, at, x, y, wide), o: fromFirst && d < 3 ? smooth(0, 0.07, u) : 1, ord: 0, dim: 0 })
              continue
            }
            if (from.stop === 'busy' && tn.rim.has(i)) {
              const q = rimAt(sc, tn, i, tubeAt(sc, spotOf(i), d, at, 0.5, 0.5))
              const k = 1 + apart * 2.4
              set(out, i, { ...q, x: w / 2 + (q.x - w / 2) * k, y: h / 2 + (q.y - h / 2) * k, z: q.z + apart * eng.f * 0.7, o: 1 - smooth(0.5, 0.95, apart) })
              continue
            }
            const q = tubeAt(sc, spotOf(i), d, at, x, y, wide)
            const shown = fromFirst && d < 3 ? smooth(0, 0.07, u) : 1
            const past = 1 - smooth(eng.f * 0.5, eng.f * 0.8, q.z)
            const ahead = isBusy && d >= month.end ? 1 - smooth(0, 0.25, u) : 1
            const back = from.stop === 'busy' ? smooth(0.08, 0.3, u) : 1
            set(out, i, { ...q, o: isBusy && u >= 1 ? 0 : shown * past * ahead * back, dim: fromFirst ? 0.48 * (1 - smooth(0, 0.2, u)) : 0 })
          }
          tn.blanks.forEach((b, k) => {
            const shown = isBusy ? (fromFirst ? 0 : 1 - smooth(0.5, 0.7, u)) : from.stop === 'busy' ? smooth(0.1, 0.4, u) : 1
            set(out, ix.extra(sc, EXTRA.blanks + k), { ...tubeAt(sc, b, b.d, at, x, y, wide), o: shown })
          })
          if (fromFirst) passFirst(u, out)
        },
        dom: (u) => {
          const at = clamp(dayOf(u), 0, year.days - 1)
          if (fromFirst) shade.cast[0] = 0.07 * (1 - smooth(0, 0.07, u))
          if (isBusy) {
            sc.figure(figure, formatNumber(u >= 1 ? month.chapters : landed(dayOf(u))))
            const day = Math.min(at, month.end - 0.01)
            const n = year.perDay[Math.floor(day)]
            sc.hud(smooth(0.09, 0.15, u) * (1 - smooth(0.7, 0.77, u)), dayText(year, day), n ? chaptersText(n) : t`Nothing`)
          } else {
            sc.hud(
              smooth(0.08, 0.12, u) * (1 - smooth(0.7, 0.76, u)),
              dayText(year, at),
              chaptersText(Math.max(1, readBy(year, Math.floor(at)))),
              '',
              cx,
            )
          }
        },
      },
    }
  }

  const stops = [start]
  const seen = [
    ...(quiet ? [{ month: quiet, kind: 'quiet' as const }] : []),
    ...(busy ? [{ month: busy, kind: 'busy' as const }] : []),
  ].sort((a, b) => a.month.start - b.month.start)
  let from: { at: number; stop: 'first' | 'quiet' | 'busy' } = { at: START, stop: 'first' }
  for (const { month, kind } of seen) {
    stops.push(legTo(month, kind, from))
    from = { at: waits(month)[kind], stop: kind }
  }
  return stops
}

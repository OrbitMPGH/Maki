import { Plural, Trans } from '@lingui/react/macro'
import { IconArrowBackUp, IconChevronRight, IconHome } from '../../../lib/icons'
import { INOUT, MOVE, clamp, mix, rnd, smooth } from '../flight/math'
import type { Place } from '../flight/pieces'
import { DIM, F, H, O, ORD, RX, RZ, W, Y, Z, set } from '../flight/pieces'
import type { Camera } from '../flight/camera'
import type { Opening, Scene, StopDef } from '../scene'
import { EXTRA, chaptersOf, drift, isFiller, ix, onWall } from '../scene'
import { ownMonth } from '../texts'
import { alongDigits } from '../wall'
import { wallAt, wallCamera } from '../window'
import { Action, Actions, Column, Say, Scrim, Title } from '../words'

/**
 * The first and the last page: every chapter of the year on one wall, seen from far enough away to
 * read what it says. Its lit covers write the year, or the month. At the end the same wall comes back, and at
 * the turn of the year its digits turn over into the next one.
 */

/** How far the unlit covers are mixed into the ground. */
export const DARK = 0.88
/** How far the digits stand out of the wall, in covers. */
const RAISE = 0.9

/** While the window grows out of the page it was opened from, and shrinks back into it. */
export const openingAt = (e: number): Opening => ({
  cut: MOVE(clamp(e / 0.42, 0, 1)),
  view: MOVE(clamp((e - 0.02) / 0.66, 0, 1)),
  off: smooth(0.16, 0.44, e),
  on: clamp((e - 0.46) / 0.36, 0, 1),
  pop: clamp((e - 0.8) / 0.2, 0, 1),
  said: e,
  turn: 0,
})
export const OPENED: Opening = openingAt(1)

const levelled = (view: number) => smooth(0.35, 0.97, view)

export interface YearGeo {
  open: boolean
  /** Column and row pitch close up, and how much smaller the wall is from far away. */
  k: number
  v: number
  s: number
  cam: Partial<Camera> & { x: number; y: number }
  /** Top middle of the last digit, the ninja's size, and where the words may begin. */
  nx: number
  ny: number
  size: number
  under: number
}

const geos = new WeakMap<Scene, YearGeo>()
export function yearGeo(sc: Scene): YearGeo {
  const known = geos.get(sc)
  if (known) return known
  const { w, h, p, ww, wall, eng } = sc
  const { left, top, cols, rows, gap, wide, count, perch } = wall.lettering
  const k = ww * 1.07
  const v = ww * 1.57
  const at = left + (wide - 1) / 2
  const pitch = p ? Math.min(w / (wide + 3), (h * 0.36) / (rows * (v / k))) : Math.min(w / (wide + 9), (h * 0.44) / (rows * (v / k)))
  const s = k / pitch
  const middle = p ? 0.385 : 0.345
  const cx = (at - wall.mid[0]) * k
  const cy = (top + (rows - 1) / 2 - wall.mid[1]) * v - (middle - 0.5) * h * s
  const on = (x: number, y: number): [number, number] => [
    w / 2 + ((x - wall.mid[0]) * k - cx) / s,
    h / 2 + ((y - wall.mid[1]) * v - cy) / s,
  ]
  const last = left + (count - 1) * (cols + gap)
  const rise = 1 / (1 - (RAISE * ww) / (eng.f * s))
  const [n0, n1] = on(last + perch, top - 0.5)
  const geo: YearGeo = {
    // Is the wall narrower than the screen? Then its sides fade.
    open: pitch * wall.cols < w + pitch,
    k,
    v,
    s,
    cam: { x: cx, y: cy, px: cx, py: cy, z: eng.f * (s - 1) },
    nx: w / 2 + (n0 - w / 2) * rise,
    ny: h / 2 + (n1 - h / 2) * rise,
    size: pitch * (p ? 3.2 : 2.5),
    under: h / 2 + (on(0, top + rows - 0.5)[1] - h / 2) * rise,
  }
  geos.set(sc, geo)
  return geo
}

/**
 * One cover of the wall. From far away (view 1) the columns stand level, close up they are shifted
 * by half a cover. `small` places it for a camera at rest instead of one that has moved away.
 */
function yearAt(sc: Scene, g: YearGeo, spot: number, q: Opening, small = false): Place {
  const { wall, ww, w, h } = sc
  const c = wall.col[spot]
  const r = wall.row[spot]
  const lit = mix(wall.now[spot], wall.next[spot], q.turn)
  const e = clamp((q.on - alongDigits(wall.lettering, c) * 0.62) / 0.38, 0, 1)
  const up = (e >= 1 ? 1 : 1 - (1 - e) ** 3 * Math.cos(e * 5.2)) * smooth(0, 1, q.view)
  const side = g.open ? 1 - smooth(0, 5, Math.min(c + 0.6, wall.cols - 0.4 - c)) : 0
  const x = (c - wall.mid[0]) * g.k
  const y = (r - wall.mid[1] + (c % 2 ? 0.5 * (1 - levelled(q.view)) : 0)) * g.v
  const z = lit * up * ww * RAISE
  const wide = ww * (1 + 0.2 * lit * Math.sin(Math.min(1, e * 1.5) * Math.PI))
  const dim = clamp(q.off * mix(DARK, 1, side) * (1 - lit * Math.min(1, e * 2.2)), 0, 1)
  const ord = lit > 0.3 ? 3 : 1
  const s = small ? g.s : 1
  return {
    x: w / 2 + (small ? (x - g.cam.x) / s : x),
    y: h / 2 + (small ? (y - g.cam.y) / s : y),
    z: z / s,
    w: wide / s,
    h: (wide * 1.5) / s,
    r: (wide * 0.055) / s,
    rx: 0,
    ry: 0,
    rz: 0,
    dim,
    ord,
  }
}

/** The ninja looks over the last digit. `up`: how far out from behind it, `lift`: how far above it. */
export function lookout(sc: Scene, up: number, small = false, lift = 0): Place {
  const g = yearGeo(sc)
  const e = up >= 1 ? 1 : 1 - (1 - up) ** 3 * Math.cos(up * 6)
  const z = g.size
  const at: Required<Pick<Place, 'x' | 'y' | 'z' | 'w' | 'h' | 'r' | 'ord' | 'o' | 'rz'>> = {
    x: g.nx,
    y: g.ny - z * (0.36 - (1 - e) * 0.9) - lift,
    z: 0,
    w: z,
    h: z * 1.5,
    r: 0,
    ord: 2.4,
    o: up > 0 ? 1 : 0,
    rz: 0,
  }
  if (small) return at
  return {
    ...at,
    x: sc.w / 2 + (at.x - sc.w / 2) * g.s + g.cam.x,
    y: sc.h / 2 + (at.y - sc.h / 2) * g.s + g.cam.y,
    w: at.w * g.s,
    h: at.h * g.s,
  }
}

/** Where a piece hangs when the whole wall is seen, for a way that starts there with the camera at rest. */
export function fromAfar(sc: Scene): (i: number) => Place | null {
  const g = yearGeo(sc)
  return (i) => {
    if (i < chaptersOf(sc)) return yearAt(sc, g, i, OPENED, true)
    // The ninja's own spot comes between the chapters and the fillers.
    if (isFiller(sc, i)) return yearAt(sc, g, i + 1, OPENED, true)
    if (i === ix.extra(sc, EXTRA.ninja)) return yearAt(sc, g, sc.wall.chapters, OPENED, true)
    return i === ix.extra(sc, EXTRA.lookout) ? lookout(sc, 1, true) : null
  }
}

/** Now and then a ripple runs through the digits. */
function glint(sc: Scene, lit: Uint8Array, out: Float32Array, time: number, w: number): void {
  const { wall } = sc
  const at = ((time * 0.16) % 1.9) * 1.5 - 0.3
  for (let spot = 0; spot < lit.length; spot++) {
    if (!lit[spot]) continue
    const d = Math.abs((wall.col[spot] - wall.lettering.left) / 36 + (wall.row[spot] - wall.lettering.top) * 0.012 - at)
    if (d >= 0.12) continue
    const o = onWall(sc, spot) * F
    const k = 0.16 * smooth(0, 1, 1 - d / 0.12) * w
    out[o + W] *= 1 + k
    out[o + H] *= 1 + k
    out[o + ORD] += k
  }
  out[ix.extra(sc, EXTRA.lookout) * F + RZ] += Math.sin(time * 1.7) * 0.07 * w
}

/** Hangs every cover on the wall. */
export function hangWall(sc: Scene, more?: (spot: number) => Place | undefined): StopDef['put'] {
  return (pen) => {
    for (let spot = 0; spot < sc.wall.col.length; spot++) {
      const p = { ...wallAt(sc, spot), ...more?.(spot) }
      if (spot < sc.wall.chapters) pen.c(spot, p)
      else if (spot === sc.wall.chapters) pen.extra(EXTRA.ninja, p)
      else pen.filler(spot - sc.wall.chapters - 1, p)
    }
  }
}

export const preStop = (sc: Scene): StopDef => ({ id: 'pre', cam: wallCamera(sc), put: hangWall(sc) })

function putYear(sc: Scene, q: Opening, small: boolean, mood: number): StopDef['put'] {
  const g = yearGeo(sc)
  return (pen) => {
    for (let spot = 0; spot < sc.wall.col.length; spot++) {
      const p = yearAt(sc, g, spot, q, small)
      if (spot < sc.wall.chapters) pen.c(spot, p)
      else if (spot === sc.wall.chapters) pen.extra(EXTRA.ninja, p)
      else pen.filler(spot - sc.wall.chapters - 1, p)
    }
    pen.extra(EXTRA.lookout, { ...lookout(sc, 1, small), lay: sc.layers.look + mood, uv: [0, 0, 1, 1] })
  }
}

export function helloStop(sc: Scene): StopDef {
  const g = yearGeo(sc)
  const month = ownMonth(sc.year)
  return {
    id: 'hello',
    cam: g.cam,
    tilt: 0.05,
    put: putYear(sc, OPENED, false, 0),
    pose: (out, lay) => {
      const q = sc.opening
      const look = ix.extra(sc, EXTRA.lookout)
      lay[look] = sc.layers.look + (q?.turn ? 1 : 0)
      if (!q) return
      for (let spot = 0; spot < sc.wall.col.length; spot++) set(out, onWall(sc, spot), yearAt(sc, g, spot, q))
      set(out, look, lookout(sc, q.pop))
    },
    live: (out, time, w) => {
      const q = sc.opening
      if (!q || q.view > 0.9) glint(sc, q?.turn ? sc.wall.next : sc.wall.now, out, time, w)
      if (q) drift(sc, out, time, w * (1 - levelled(q.view)))
    },
    over: (
      <>
        <Scrim kind="rw-foot" at={0.14} len={0.3} style={{ '--y': `${g.under}px` } as React.CSSProperties} />
        <Column className="rw-year" z={sc.p ? 11 : 9.4} style={{ top: g.under }}>
          <Title at={0.76} len={0.14}>
            {sc.year.month === null ? <Trans>Welcome to your year</Trans> : <Trans>Your {month}</Trans>}
          </Title>
          <Say at={0.81} len={0.14}>
            <Trans>It only moves when you do.</Trans>
          </Say>
          <Actions at={0.85} len={0.14}>
            <Action main onClick={sc.next}>
              <Trans>Start</Trans>
              <IconChevronRight size={20} />
            </Action>
          </Actions>
        </Column>
      </>
    ),
    way: { ms: 1000 },
  }
}

/** Whether the year ends about now, so the goodbye can turn it over. */
export function turnsOver(year: number, today = new Date()): boolean {
  const y = today.getFullYear()
  return (y === year && today.getMonth() === 11) || (y === year + 1 && today.getMonth() === 0)
}

const LAND = 0.66
/** The goodbye: the card lets its chapters go, they find their places on the wall again, and the ninja lands on the last digit. */
export function byeStop(sc: Scene): StopDef {
  const g = yearGeo(sc)
  const { wall, year } = sc
  const { left, top, cols, gap } = wall.lettering
  const today = new Date()
  const turns = year.month === null && turnsOver(year.year, today)
  const next = year.year + 1
  const nextText = String(next)
  const yearText = String(year.year)
  const month = ownMonth(year)
  const lit = turns ? wall.next : wall.now
  // Every digit that changes turns over from its own middle, the last one first.
  const starts = Float32Array.from(wall.col, (c, spot) => {
    if (!turns || (!wall.now[spot] && !wall.next[spot])) return -1
    const digit = Math.floor((c - left) / (cols + gap))
    if (yearText[digit] === nextText[digit]) return -1
    const x = c - left - digit * (cols + gap)
    return LAND + 0.03 * (3 - digit) + 0.012 * Math.hypot(x - (cols - 1) / 2, (wall.row[spot] - top) * 1.3)
  })
  const rest: Opening = { ...OPENED, turn: turns ? 1 : 0 }
  const look = ix.extra(sc, EXTRA.lookout)
  const ninja = ix.extra(sc, EXTRA.ninja)
  const said = turns
    ? today.getFullYear() === next
      ? 'started'
      : 'ahead'
    : today.getFullYear() === year.year && year.month === null
      ? 'running'
      : 'past'
  return {
    id: 'bye',
    tilt: 0.05,
    put: putYear(sc, rest, true, 1),
    live: (out, time, w) => glint(sc, lit, out, time, w),
    over: (
      <>
        <Scrim kind="rw-foot" at={0.14} len={0.3} style={{ '--y': `${g.under}px` } as React.CSSProperties} />
        <Column className="rw-year" z={sc.p ? 11 : 9.4} style={{ top: g.under }}>
          <Title at={0.84} len={0.14}>
            {year.month !== null ? (
              <Trans>That was {month}</Trans>
            ) : turns ? (
              <Trans>Have a good {nextText}</Trans>
            ) : said === 'running' ? (
              <Trans>That’s {yearText} so far</Trans>
            ) : (
              <Trans>That was {yearText}</Trans>
            )}
          </Title>
          <Say at={0.89} len={0.14}>
            {said === 'ahead' ? (
              <Trans>0 chapters so far. That won’t last.</Trans>
            ) : said === 'started' ? (
              <Trans>It has already started. So have you, probably.</Trans>
            ) : said === 'running' ? (
              <Trans>There is still time to make it worse.</Trans>
            ) : (
              <Plural value={year.chapters} one="# chapter you will never get back." other="# chapters you will never get back." />
            )}
          </Say>
          <Actions at={0.93} len={0.07}>
            <Action main onClick={sc.leave}>
              {sc.words.back === 'home' ? <IconHome size={20} /> : <IconArrowBackUp size={20} />}
              {sc.words.back === 'home' ? <Trans>Back to Home</Trans> : <Trans>Back to Stats</Trans>}
            </Action>
            <Action onClick={sc.again}>
              <Trans>Watch again</Trans>
            </Action>
          </Actions>
        </Column>
      </>
    ),
    way: {
      ms: 4400,
      gone: 0.06,
      wipeAt: [0.02, 0.14],
      len: (i) => (i < chaptersOf(sc) || isFiller(sc, i) ? 0.3 : 0.2),
      delay: (i) => clamp(((wall.col[i] - left) / wall.lettering.wide) * 0.36 + 0.2 * rnd(i + 6), 0, 1) * 0.62,
      big: (i) => (i === ninja ? 0.3 : isFiller(sc, i) ? 0.2 + 0.4 * rnd(i + 6) : 0),
      arc: (i) => 260 * rnd(i + 3),
      camEase: (t) => INOUT(t / 0.4),
      from: (i) => (i === ninja || isFiller(sc, i) ? { z: -300, o: 0 } : null),
      to: (i, a, o) => ({ y: a[o + Y] + sc.h * 1.3, rz: (rnd(i) - 0.5) * 0.5, o: a[o + O] }),
      fn: (t, out, lay, leg) => {
        for (let spot = 0; spot < starts.length; spot++) {
          const at = starts[spot]
          if (at < 0) continue
          const n = onWall(sc, spot)
          const o = n * F
          const e = clamp((t - at) / 0.075, 0, 1)
          const side = e < 0.5 ? 0 : 1
          const q = yearAt(sc, g, spot, { ...OPENED, turn: side }, true)
          const k = leg.progress(n, t)
          out[o + DIM] = mix(leg.a[o + DIM], q.dim ?? 0, k)
          if (t > at - 0.02) {
            out[o + Z] = (q.z ?? 0) + Math.sin(e * Math.PI) * g.size * 0.3
            out[o + RX] = (side ? e - 1 : e) * Math.PI
            out[o + ORD] = e > 0 && e < 1 ? 3.2 : (q.ord ?? 1)
          } else out[o + Z] += ((q.z ?? 0) - leg.b[o + Z]) * k
        }
        // It hops as the digit under it turns.
        const up = clamp((t - 0.42) / 0.1, 0, 1)
        const u = turns ? clamp((t - LAND + 0.1) / 0.1, 0, 1) : 0
        const air = 4 * u * (1 - u)
        const hit = turns ? Math.sin(clamp((t - LAND) / 0.05, 0, 1) * Math.PI) : 0
        const q = lookout(sc, up, true, air * g.size * 0.75)
        set(out, look, {
          ...q,
          w: (q.w ?? 0) * (1 + hit * 0.16),
          h: (q.h ?? 0) * (1 - hit * 0.16),
          y: (q.y ?? 0) + hit * g.size * 0.07,
          rz: -air * 0.16,
          ord: u > 0 && u < 1 ? 3.4 : 2.4,
        })
        lay[look] = sc.layers.look + (u > 0.5 || (!turns && up >= 1) ? 1 : 0)
      },
    },
  }
}

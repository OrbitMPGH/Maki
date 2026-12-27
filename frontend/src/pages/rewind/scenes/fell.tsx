import { t } from '@lingui/core/macro'
import { Plural, Trans } from '@lingui/react/macro'
import type { Camera } from '../flight/camera'
import { DROP, MOVE, clamp, mix, rnd, smooth } from '../flight/math'
import type { Place } from '../flight/pieces'
import { F, O, ORD, X, Y, Z, set } from '../flight/pieces'
import type { Scene, StopDef } from '../scene'
import { EXTRA, chaptersOf, ix } from '../scene'
import { Column, Figure, Heading, Say } from '../words'

/** Every series of the year as a line of dominoes. The unfinished ones fall, and the first finished one holds. */

/** As many as fall in the time the page has; the number at the top still counts all of them. */
const MOST_OPEN = 48
const MOST_DONE = 10
/** Size of a piece. The camera is what makes it large or small. */
const U = 400
const SPACE = 0.62
/** A falling piece touches the next one at this angle. */
const HIT = Math.asin(SPACE)
const FLAT = 1.5

type Tile = Required<Omit<Place, 'ink' | 'sk'>>

export function fellStop(sc: Scene): StopDef {
  const { w, h, p, year, eng } = sc
  const all = chaptersOf(sc)
  const open = year.open.slice(0, MOST_OPEN)
  const done = year.finished.slice(0, MOST_DONE)
  const n = open.length
  // Somebody has to stop it.
  const alone = done.length === 0
  const standing = Math.max(1, done.length)
  const total = year.series.length

  const f = eng.f
  const radius = (p ? 9 : 6.1) * U
  const step = SPACE * U
  const near = (p ? 3 : 2.3) * U
  const eye = (p ? 1.25 : 1.17) * U
  const end = near + n * step - (radius - 1.05 * U)
  const cam: Partial<Camera> = { rx: p ? -0.03 : -0.08, pz: f, fog: 0.07, near: 3 * U }

  const [T0, T1, T2] = [0.22, 0.74, 0.79]
  const fallen = (u: number) => {
    const x = (u - T0) / (T1 - T0)
    return x <= 0 ? 0 : x < 1 ? n * (x * 0.6 + smooth(0, 1, x) * 0.4) : n + (x - 1) * n * 0.6
  }
  // The camera follows, and slows down before the end of the line instead of stopping at it.
  const soft = (a: number, b: number, k: number) => {
    const x = clamp(0.5 + (0.5 * (b - a)) / k, 0, 1)
    return mix(b, a, x) - k * x * (1 - x)
  }
  const along = (u: number) => soft(-soft(-(fallen(u) - 2) * step, 0, 2 * step), Math.max(0, end), 3 * step)

  // Each leans on the one in front and slides down on it as that one falls, so every angle follows from the next.
  const angle = new Float32Array(n)
  const lean = (wave: number, drop: number) => {
    angle.fill(0)
    const head = Math.min(n - 1, Math.floor(wave))
    angle[head] = HIT * Math.min(1, wave - head) ** 1.7
    if (drop) angle[n - 1] = mix(HIT, FLAT, DROP(drop))
    for (let j = head - 1; j >= 0; j--) angle[j] = Math.min(FLAT, angle[j + 1] + Math.asin(SPACE * Math.cos(angle[j + 1])))
  }

  const bend = (p ? 0.24 : 1.25) * U
  const line = (j: number, a: number, moved: number): Tile => {
    const side = (k: number) => Math.sin((n + 2 - k) * 0.235) * bend * clamp((n + 2 - k) / 14, 0, 1)
    const turn = side(j + 0.5) - side(j - 0.5)
    const l = Math.hypot(turn, step)
    const sx = turn / l
    const sz = -step / l
    const d = Math.sin(a) * U * 0.5
    return {
      x: w / 2 + side(j) + sx * d,
      y: h / 2 + eye - Math.cos(a) * U * 0.5,
      z: f - near - j * step + moved + sz * d,
      w: U * 0.667,
      h: U,
      rx: a,
      ry: Math.atan2(-sx, -sz),
      rz: 0,
      r: U * 0.03,
      ord: 2,
      o: 1,
      dim: 0.62 * smooth(0.75, FLAT, a),
    }
  }
  /** The ones still standing, in an arc around you. */
  const kept = (j: number): Tile => {
    const row = p ? 5 : MOST_DONE
    const up = Math.floor(j / row)
    const inRow = Math.min(row, standing - up * row)
    const a = ((j % row) - (inRow - 1) / 2) * (p ? 0.078 : 0.117)
    const r = radius + up * 0.7 * U
    return {
      x: w / 2 + Math.sin(a) * r,
      y: h / 2 + eye - U * 0.5 - up * 1.12 * U,
      z: f - Math.cos(a) * r,
      w: U * 0.667,
      h: U,
      rx: 0,
      ry: -a,
      rz: 0,
      r: U * 0.03,
      ord: 2,
      o: 1,
      dim: 0,
    }
  }
  const ninja = (q: Tile): Tile => ({ ...q, r: 0 })
  const piece = (s: number) => (s ? ix.small(sc, s) : ix.large(sc, 0))
  const top = year.series[0].pieces
  const guard = ix.extra(sc, EXTRA.lookout)

  return {
    id: 'fell',
    ground: 'brand',
    depth: 0.6,
    tilt: 0.03,
    cam,
    put: (pen) => {
      open.forEach((s, j) => {
        const q = line(j, FLAT, end)
        if (s) pen.small(s, q)
        else pen.large(0, 0, q)
      })
      done.forEach((s, j) => {
        if (s) pen.small(s, kept(j))
        else pen.large(0, 0, kept(j))
      })
      if (alone) pen.extra(EXTRA.lookout, { ...ninja(kept(0)), lay: sc.layers.look + 1, uv: [0, 0, 1, 1] })
    },
    over: (
      <Column className="rw-top rw-count" z={34}>
        <Figure count={year.finished.length} />
        <div>
          <Heading>
            <Trans>finished</Trans>
          </Heading>
          <Say>
            {alone ? (
              <Plural value={total} one="Out of the # you read. At least one of us is still standing." other="Out of the # you read. At least one of us is still standing." />
            ) : year.finished.length * 2 > total ? (
              <Plural value={total} one="Out of the # you read. Show-off." other="Out of the # you read. Show-off." />
            ) : (
              <Plural value={total} one="Out of the # you read." other="Out of the # you read." />
            )}
          </Say>
        </div>
      </Column>
    ),
    way: {
      ms: 3600 + 70 * n,
      len: 0.02,
      wipe: 'up',
      wipeAt: [0, 0.12],
      camEase: (u) => smooth(0, 0.13, u),
      text: [0.83, 0.12, 0.015],
      gone: 0.028,
      to: (i, a, o) => (i < all ? { y: h * 2.6 - a[o + Z] * 1.2, o: a[o + O] } : { o: 0 }),
      delay: () => 0,
      big: () => 0,
      fn: (u, out, _lay, leg) => {
        const moved = along(u)
        lean(Math.min(n, fallen(u)), clamp((u - T2 - 0.024) / 0.06, 0, 1))
        const up = (j: number) => MOVE((u - 0.035 - j * 0.0006) / 0.07)
        const sink = (j: number, e: number) => (1 - e) * Math.max(h * 1.7, (near + j * step) * 0.45)
        const after = Math.max(0, u - T1) * 7
        // The chapters behind the winner drop out of the picture, last of all the nearest.
        for (const i of top) {
          const o = i * F
          const e = MOVE((u - 0.016 - rnd(i) * 0.03) / 0.1)
          for (const k of [X, Y, Z]) out[o + k] = mix(leg.a[o + k], leg.b[o + k], e)
          out[o + O] = leg.a[o + O] * (1 - smooth(0.55, 1, e))
          out[o + ORD] = 1
        }
        const rise = (i: number, q: Tile, j: number) => {
          // The winner's cover is already here: it becomes the first of the line, or one of those that stay.
          if (i === ix.large(sc, 0) && leg.a[i * F + O] > 0.5) {
            for (let k = 0; k < F; k++) out[i * F + k] = leg.a[i * F + k]
            set(out, i, q, MOVE((u - 0.02) / 0.13))
            return
          }
          const e = up(j)
          set(out, i, { ...q, y: q.y - sink(j, e), o: smooth(0, 0.35, e) })
        }
        open.forEach((s, j) => rise(piece(s), line(j, angle[j], moved), j))
        for (let j = 0; j < standing; j++) {
          const rock = j ? 0 : 0.17 * Math.sin(after * 8.5) * Math.exp(-after * 3.4)
          const q = line(n + j, rock, moved)
          const k = MOVE((u - T2 - 0.003 * j) / 0.1)
          const d = kept(j)
          q.dim = 0
          for (const key of ['x', 'y', 'z', 'rx', 'ry'] as const) q[key] = mix(q[key], d[key], k)
          if (alone) rise(guard, ninja(q), n + j)
          else rise(piece(done[j]), q, n + j)
        }
      },
      dom: (u) => {
        const wave = fallen(u)
        const down = Math.min(n, Math.ceil(wave))
        const o = smooth(0.112, 0.146, u) * (1 - smooth(0.785, 0.825, u)) * smooth(0, 0.012, Math.abs(u - T0))
        // While it counts there is one line of text, where the page's own number will stand.
        sc.hud(
          o,
          String(down ? Math.round((down * year.open.length) / n) : total),
          down ? t`not finished` : t`series this year`,
          'big',
        )
      },
    },
  }
}

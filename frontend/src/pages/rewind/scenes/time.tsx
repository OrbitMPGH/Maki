import { t } from '@lingui/core/macro'
import { Plural, Trans } from '@lingui/react/macro'
import { formatNumber, formatReadingTime } from '../../../format'
import { MOVE, clamp, mix, mixRgb, rnd, smooth } from '../flight/math'
import type { Place } from '../flight/pieces'
import { F, O, X, Y, set } from '../flight/pieces'
import type { Scene, StopDef } from '../scene'
import { EXTRA, chaptersOf, clock, isExtra, ix, run } from '../scene'
import { useUi } from '../ui'
import { Choices, Column, Figure, Heading, Say, Swap } from '../words'

/** The hours: the same covers fill a rocket that gets as far as they carried it, or a moon to sleep under. */

/** How long Apollo 11 took from launch to landing on the way into lunar orbit, rounded. */
const MOON = 76
const NIGHT = 8
/** Fewer covers than this make no shape. A short year fills it up with the covers that also fill its wall. */
const LEAST = 260

type Shape = (g: CanvasRenderingContext2D) => void
const ROCKET: Shape = (g) => {
  g.translate(50, 50)
  g.rotate(Math.PI / 4)
  g.beginPath()
  g.moveTo(0, -54)
  g.bezierCurveTo(12, -40, 17, -14, 13, 20)
  g.lineTo(-13, 20)
  g.bezierCurveTo(-17, -14, -12, -40, 0, -54)
  g.fill()
  for (const s of [1, -1]) {
    g.beginPath()
    g.moveTo(s * 17.6, -3)
    g.bezierCurveTo(s * 30, 5, s * 32, 19, s * 30, 33)
    g.lineTo(s * 16, 21)
    g.fill()
  }
  g.beginPath()
  g.moveTo(-9, 25)
  g.lineTo(9, 25)
  g.bezierCurveTo(12, 36, 4, 46, 0, 58)
  g.bezierCurveTo(-4, 46, -12, 36, -9, 25)
  g.fill()
  g.globalCompositeOperation = 'destination-out'
  g.beginPath()
  g.arc(0, -15, 7.2, 0, 7)
  g.fill()
}
const SLEEP: Shape = (g) => {
  g.beginPath()
  g.arc(42, 57, 40, 0, 7)
  g.fill()
  g.globalCompositeOperation = 'destination-out'
  g.beginPath()
  g.arc(63, 43, 36, 0, 7)
  g.fill()
  g.globalCompositeOperation = 'source-over'
  g.lineJoin = 'round'
  g.lineCap = 'round'
  const z = (x: number, y: number, s: number, width: number) => {
    g.lineWidth = width
    g.beginPath()
    g.moveTo(x, y)
    g.lineTo(x + s, y)
    g.lineTo(x, y + s * 1.1)
    g.lineTo(x + s, y + s * 1.1)
    g.stroke()
  }
  z(51, 47, 13, 5.4)
  z(73, 14, 19, 6.6)
}

interface Cells {
  w: number
  spots: [number, number][]
}
/** Covers side by side, as large as they can be while all of them fit into the shape. */
function cellsIn(shape: Shape, size: number, n: number): Cells {
  const R = 400
  const canvas = document.createElement('canvas')
  canvas.width = R
  canvas.height = R
  const g = canvas.getContext('2d', { willReadFrequently: true })
  if (!g) return { w: 1, spots: Array.from({ length: n }, () => [0, 0]) }
  g.scale(R / 100, R / 100)
  shape(g)
  const { data } = g.getImageData(0, 0, R, R)
  const at = (w: number) => {
    const spots: [number, number][] = []
    for (let y = 0; y < Math.ceil(size / (w * 1.5)); y++) {
      for (let x = 0; x < Math.ceil(size / w); x++) {
        const a = ((x + 0.5) * w) / size
        const b = ((y + 0.5) * w * 1.5) / size
        if (a < 1 && b < 1 && data[(Math.floor(b * R) * R + Math.floor(a * R)) * 4 + 3] > 120) {
          spots.push([(x + 0.5) * w - size / 2, (y + 0.5) * w * 1.5 - size / 2])
        }
      }
    }
    return spots
  }
  let lo = size / 240
  let hi = size / 14
  for (let i = 0; i < 22; i++) {
    const m = (lo + hi) / 2
    if (at(m).length >= n) lo = m
    else hi = m
  }
  return { w: lo, spots: at(lo).slice(0, n) }
}

function TimeWords({ sc, onPick, nights }: { sc: Scene; onPick: (k: number) => void; nights: number }) {
  const k = useUi(sc.ui, (s) => s.time)
  const { hours } = sc.year
  const total = formatReadingTime(Math.round(hours) * 3600)
  const share = hours / MOON
  return (
    <Column className={sc.p ? 'rw-time rw-top' : 'rw-time'} z={32}>
      <Figure>
        <Swap id={k} delay={280}>
          {k ? formatNumber(nights) : total}
        </Swap>
      </Figure>
      <Heading>
        <Swap id={k} delay={330}>
          {k ? (
            <Plural value={nights} one="full night of sleep" other="full nights of sleep" />
          ) : share >= 1 ? (
            <Trans>gets you to the Moon</Trans>
          ) : share >= 0.8 ? (
            <Trans>almost gets you to the Moon</Trans>
          ) : share >= 0.45 ? (
            <Trans>gets you more than halfway to the Moon</Trans>
          ) : (
            <Trans>gets you off the ground</Trans>
          )}
        </Swap>
      </Heading>
      <Say>
        <Swap id={k} delay={380}>
          {k ? (
            <Trans>You knew that.</Trans>
          ) : share >= 2 ? (
            <Trans>And back. Apollo 11 took {MOON}.</Trans>
          ) : (
            <Trans>Apollo 11 took {MOON}.</Trans>
          )}
        </Swap>
      </Say>
      <Choices
        label={t`What the time was worth`}
        value={k}
        onPick={onPick}
        options={
          nights >= 1
            ? [
                { value: 0, label: t`To the Moon` },
                { value: 1, label: t`In sleep` },
              ]
            : []
        }
      />
    </Column>
  )
}

export function timeStop(sc: Scene): StopDef {
  const { w, h, p, year, pal, ui } = sc
  const all = chaptersOf(sc)
  const n = Math.max(all, Math.min(LEAST, all + sc.wall.fillers.length))
  const pieceOf = (i: number) => (i < all ? i : ix.filler(sc, i - all))
  const nights = Math.floor(year.hours / NIGHT)
  const missing = Math.max(0, MOON - Math.round(year.hours))
  const size = p ? Math.min(w * 0.86, h * 0.45) : Math.min(h * 0.8, w * 0.49)
  const middle = p
    ? [
        [w * 0.44, h * 0.735],
        [w * 0.5, h * 0.72],
      ]
    : [
        [w * 0.64, h * 0.565],
        [w * 0.7, h * 0.53],
      ]
  const shapes = [ROCKET, SLEEP].map((s) => cellsIn(s, size, n))
  shapes[0].spots.sort((a, b) => a[0] - a[1] - b[0] + b[1])
  shapes[1].spots.sort((a, b) => b[1] - a[1])
  const spot = (k: number, i: number): [number, number, number] => {
    const [x, y] = shapes[k].spots[i] ?? [0, 0]
    return [middle[k][0] + x, middle[k][1] + y, shapes[k].w]
  }

  // The Moon, and one dot for every hour that is missing, up to five.
  const d = p ? w * 0.42 : h * 0.42
  const moon = p ? { x: w * 0.965, y: h * 0.44 } : { x: w * 0.965, y: h * 0.07 }
  const nose = [middle[0][0] + size * 0.383, middle[0][1] - size * 0.383]
  const far = Math.hypot(moon.x - nose[0], moon.y - nose[1])
  const gap = far - d / 2
  const to = [(moon.x - nose[0]) / far, (moon.y - nose[1]) / far]
  const dots = Math.min(5, missing)
  const disc = (slot: number, x: number, y: number, k: number, light: number): [number, Place & { fill: typeof pal.ink }] => [
    EXTRA.moon + slot,
    { x: moon.x + x * d, y: moon.y + y * d, w: d * k, h: d * k, r: (d * k) / 2, z: -40, ord: 0, fill: mixRgb(pal.bg, pal.ink, light) },
  ]
  const sky = [disc(0, 0, 0, 1, 0.13), disc(1, -0.2, 0.16, 0.2, 0.19), disc(2, -0.06, 0.32, 0.13, 0.19), disc(3, -0.3, -0.06, 0.1, 0.19)]
  for (let k = 0; k < dots; k++) {
    const s = (gap * (k + 1.4)) / (dots + 1.2)
    const z = Math.max(5, size * 0.011)
    sky.push([
      EXTRA.dots + k,
      { x: nose[0] + to[0] * s, y: nose[1] + to[1] * s, w: z, h: z, r: z / 2, z: 0, ord: 1, fill: mixRgb(pal.bg, pal.ink, 0.72) },
    ])
  }

  let was = ui.state.time
  const from = new Float32Array(n * 3)
  const at = (i: number): Place & { x: number; y: number; w: number } => {
    const u = clock(sc, 'time')
    const b = spot(ui.state.time, i)
    const e = u >= 1 ? 1 : MOVE((u - 0.3 * (i / n)) / 0.7)
    const lift = Math.sin(e * Math.PI)
    const j = i * 3
    const wide = u >= 1 ? b[2] : mix(from[j + 2], b[2], e)
    return {
      x: (u >= 1 ? b[0] : mix(from[j], b[0], e)) + lift * (rnd(i) - 0.5) * size * 0.16,
      y: (u >= 1 ? b[1] : mix(from[j + 1], b[1], e)) + lift * (rnd(i + 9) - 0.5) * size * 0.16,
      z: lift * (90 + 200 * rnd(i + 4)),
      w: wide - 1.2,
      h: wide * 1.5 - 1.2,
      r: 1.5,
      rz: lift * (rnd(i + 2) - 0.5) * 0.9,
      dim: 0,
      ord: 2,
    }
  }
  const flying = () => {
    const now = ui.state.time === 0
    return mix(+(was === 0), +now, smooth(now ? 0.55 : 0, now ? 0.95 : 0.3, clock(sc, 'time')))
  }
  const flameAt = shapes[0].spots.map(
    ([x, y]) => clamp((-(x - y) - size * 0.33) / (size * 0.07), 0, 1) * (Math.abs(x + y) < size * 0.2 ? 1 : 0),
  )
  const flame = (out: Float32Array, time: number, f: number) => {
    if (f <= 0.01) return
    flameAt.forEach((on, i) => {
      if (!on) return
      const [x, y] = shapes[0].spots[i]
      const back = (y - x) / size - 0.3
      const o = pieceOf(i) * F
      const push = on * f * (0.5 + 0.5 * Math.sin(time * 15 - back * 40 + (x + y) * 0.05)) * size * (0.012 + back * 0.09)
      const side = on * f * Math.sin(time * 11 - back * 26) * size * back * 0.03
      out[o + X] += side - push
      out[o + Y] += side + push
    })
  }
  const pick = (k: number) => {
    if (k === ui.state.time) return
    for (let i = 0; i < n; i++) {
      const q = at(i)
      from.set([q.x, q.y, q.w + 1.2], i * 3)
    }
    was = ui.state.time
    ui.set({ time: k })
    run(sc, 'time', 1000)
    sc.wake()
  }

  return {
    id: 'time',
    depth: 0.5,
    tilt: 0.05,
    over: <TimeWords sc={sc} onPick={pick} nights={nights} />,
    put: (pen) => {
      for (let i = 0; i < n; i++) {
        const [x, y, wide] = spot(ui.state.time, i)
        const q = { x, y, z: 0, w: wide - 1.2, h: wide * 1.5 - 1.2, r: 1.5, ord: 2 }
        if (i < all) pen.c(i, q)
        else pen.filler(i - all, q)
      }
      for (const [k, o] of sky) pen.extra(k, { ...o, o: +(ui.state.time === 0) })
    },
    pose: (out) => {
      if (clock(sc, 'time') < 1 || ui.state.time) for (let i = 0; i < n; i++) set(out, pieceOf(i), at(i))
      const f = flying()
      for (const [k] of sky) out[ix.extra(sc, k) * F + O] = f
    },
    live: (out, time, k) => {
      const f = flying() * k
      const bob = Math.sin(time * 0.9) * size * 0.012 * f
      if (f > 0.01) {
        for (let i = 0; i < n; i++) {
          out[pieceOf(i) * F + X] += bob
          out[pieceOf(i) * F + Y] -= bob
        }
      }
      flame(out, time, f)
    },
    pins: () => {
      if (!missing) return []
      const s = gap * 0.56
      return [
        {
          x: nose[0] + to[0] * s - (p ? 14 : 20),
          y: nose[1] + to[1] * s + (p ? 8 : 6),
          title: formatReadingTime(missing * 3600),
          text: t`to go`,
          cls: 'rw-r',
          at: 0.85,
          while: () => ui.state.time === 0,
        },
      ]
    },
    way: {
      ms: 3400,
      len: 0.3,
      gone: 0.09,
      delay: (i) => clamp((i / all) * 0.47 + rnd(i) * 0.14, 0, 1),
      arc: (i) => 320 * rnd(i + 1),
      big: (i) => (isExtra(sc, i) && i >= ix.extra(sc, EXTRA.dots) ? 1 : 0.42),
      text: [0.68, 0.2, 0.04],
      fn: (u, out, _lay, leg) => {
        // Built low on the left, it takes off, and stalls as far from the Moon as the hours leave it.
        if (ui.state.time) return
        const off = size * 0.24 * (1 - MOVE((u - 0.47) / 0.49))
        for (let i = 0; i < n; i++) {
          const e = leg.progress(pieceOf(i), u)
          out[pieceOf(i) * F + X] -= off * e
          out[pieceOf(i) * F + Y] += off * e * 0.92
        }
        flame(out, sc.time, smooth(0.42, 0.55, u) * (1 - smooth(0.6, 0.9, u)) * 2.4)
      },
    },
  }
}

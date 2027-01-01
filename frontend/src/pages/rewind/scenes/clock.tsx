import type { CSSProperties } from 'react'
import { t } from '@lingui/core/macro'
import { Plural, Trans } from '@lingui/react/macro'
import { formatNumber, formatPercent } from '../../../format'
import { IconGripVertical } from '../../../lib/icons'
import { camMix, camOf } from '../flight/camera'
import type { Camera } from '../flight/camera'
import { INOUT, SPRING, TAU, clamp, inverse, mix, mixRgb, rnd, smooth, table } from '../flight/math'
import type { Place, Way } from '../flight/pieces'
import { C0, DIM, E0, F, INK, RZ, X, Y, Z, paint, set } from '../flight/pieces'
import type { Rings } from '../rings'
import { ringsOf, upright } from '../rings'
import type { Scene, StopDef, Tip } from '../scene'
import { EXTRA, chaptersOf, isExtra, ix } from '../scene'
import { chaptersText, hourText } from '../texts'
import { useUi } from '../ui'
import { chaptersBefore } from '../year'
import { Column, Figure, Heading, Say, Title } from '../words'
import { fromAfar } from './year'

/** The clock, and the same hours unrolled into bars with the night on one side. */

interface Dial extends Rings {
  cx: number
  cy: number
  s: number
  /** How much nearer every ring is than the one inside it. */
  rise: number
}
const dials = new WeakMap<Scene, Dial>()
function dialOf(sc: Scene): Dial {
  const known = dials.get(sc)
  if (known) return known
  const { w, h, p, year } = sc
  const rings = ringsOf(year, 220, 500, 4 / 3)
  // The hours reach out by how much was read in them, so the circle is seldom in the middle of its picture.
  let [x0, x1, y0, y1] = [-240, 240, -240, 240]
  year.pieces.forEach(({ i }) => {
    const r = rings.r + (rings.ring[i] + 1) * rings.h
    const x = Math.sin(rings.angle[i]) * r
    const y = -Math.cos(rings.angle[i]) * r
    x0 = Math.min(x0, x)
    x1 = Math.max(x1, x)
    y0 = Math.min(y0, y)
    y1 = Math.max(y1, y)
  })
  const box = p ? [w * 0.07, w * 0.9, h * 0.31, h - 18] : [w * 0.04, w * 0.96, 100, h - 34]
  const s = Math.min((box[1] - box[0]) / (x1 - x0), (box[3] - box[2]) / (y1 - y0))
  const dial: Dial = {
    ...rings,
    r: rings.r * s,
    w: rings.w * s,
    h: rings.h * s,
    rims: rings.rims.map((r) => r * s),
    cx: (box[0] + box[1]) / 2 - ((x0 + x1) / 2) * s,
    cy: (box[2] + box[3]) / 2 - ((y0 + y1) / 2) * s,
    s,
    rise: Math.min(5, 80 / Math.max(1, ...rings.ring)),
  }
  dials.set(sc, dial)
  return dial
}

/** k 0 stacks everything on the inner ring, 1 spreads it out. */
function onDial(g: Dial, i: number, k = 1) {
  const a = g.angle[i]
  const r = g.r + (g.ring[i] * k + 0.5) * g.h
  return {
    a,
    r,
    x: g.cx + Math.sin(a) * r,
    y: g.cy - Math.cos(a) * r,
    z: g.ring[i] * g.rise * k,
    w: g.w * 0.9,
    h: g.h * 0.92,
    rz: upright(a),
  }
}

const handAt = (g: Dial, a: number, r0: number, r1: number): Place => {
  const r = (r0 + r1) / 2
  return { x: g.cx + Math.sin(a) * r, y: g.cy - Math.cos(a) * r, w: Math.max(3, g.s * 4), h: Math.max(0.1, r1 - r0), rz: a, z: 12 }
}

const sweep = table((x) => mix(x, smooth(0, 1, x), 0.7))
const sweepBack = inverse(sweep)

/** The dark side of the hours page; it already waits behind the clock. */
const nightTo = (sc: Scene, x: number): Place => ({ x: x / 2 - 1, y: sc.h / 2, w: x + 2, h: sc.h + 4, r: 0, ord: -5 })
export const nightAway = (sc: Scene): Place => ({ ...nightTo(sc, (sc.w * sc.year.seam) / 24), x: -(sc.w * sc.year.seam) / 24 })

const hourTip = (sc: Scene, x: number, y: number, h: number): Tip => [x, y, hourText(h), chaptersText(sc.year.perHour[h])]

export function dialStop(sc: Scene): StopDef {
  const { w, h, p, year, pal, eng } = sc
  const all = chaptersOf(sc)
  const g = dialOf(sc)
  const cam: Partial<Camera> = { rx: p ? 0 : -0.1, px: g.cx - w / 2, py: g.cy - h / 2 }
  const peak = ((year.peakHour + 0.5) / 24) * TAU
  const [T0, T1] = [0.42, 0.78]
  const hits = Float32Array.from(g.angle, (a) => T0 + (T1 - T0) * sweepBack(a / TAU))
  // The busiest hour is lit, its half of the day less so, the other one least.
  const dims = Array.from({ length: 24 }, (_, hr) =>
    hr === year.peakHour ? 0 : hr < year.seam === year.peakHour < year.seam ? 0.45 : 0.76,
  )
  const tick = (hr: number): Place => {
    const big = hr % 6 === 0
    return { ...handAt(g, (hr / 24) * TAU, g.r * (big ? 0.9 : 0.94), g.r * 0.975), w: big ? 3 : 2, z: 0 }
  }
  const isTick = (i: number) => isExtra(sc, i) && i >= ix.extra(sc, EXTRA.ticks) && i < ix.extra(sc, EXTRA.ticks + 24)
  const hand = ix.extra(sc, EXTRA.hand)
  const peakText = hourText(year.peakHour)
  const most = year.perHour[year.peakHour]
  return {
    id: 'dial',
    tilt: 0.04,
    cam,
    put: (pen) => {
      for (let i = 0; i < all; i++) pen.c(i, { ...onDial(g, i), r: 1.5, dim: dims[year.pieces[i].hr] })
      for (let hr = 0; hr < 24; hr++) {
        pen.extra(EXTRA.ticks + hr, { ...tick(hr), r: 1, ord: -1, fill: mixRgb(pal.bg, pal.ink, hr % 6 ? 0.3 : 0.6) })
      }
      pen.extra(EXTRA.hand, { ...handAt(g, peak, g.r * 0.8, g.r * 0.97), r: 2, ord: 3, fill: pal.brand })
      pen.extra(EXTRA.night, { ...nightTo(sc, (w * year.seam) / 24), fill: pal.bg })
    },
    live: (_out, time, k, c) => {
      c.rz += Math.sin(time * 0.15) * 0.012 * k
    },
    tip: (x, y) => {
      const c = eng.project(g.cx, g.cy, 0, camOf(cam))
      const dx = (x - c[0]) / c[2]
      const dy = (y - c[1]) / c[2]
      const hr = Math.floor((((Math.atan2(dx, -dy) + TAU) % TAU) / TAU) * 24)
      const r = Math.hypot(dx, dy)
      if (r < g.r * 0.86 || r > g.rims[hr] + 26) return null
      const a = ((hr + 0.5) / 24) * TAU
      const q = eng.project(g.cx + Math.sin(a) * g.rims[hr], g.cy - Math.cos(a) * g.rims[hr], 0, camOf(cam))
      return hourTip(sc, q[0], q[1] - 6, hr)
    },
    over: p ? (
      <Column className="rw-top" z={27}>
        <Figure>{peakText}</Figure>
        <Heading>
          <Trans>was your busiest hour</Trans>
        </Heading>
        <Say>
          <Plural value={most} one="That is # chapter." other="That is # chapters." />
        </Say>
      </Column>
    ) : (
      <Column
        className="rw-mid rw-inside"
        z={11 * g.s}
        style={{ left: g.cx - g.r * 0.78, width: g.r * 1.56, translate: `0 ${g.cy}px` } as CSSProperties}
      >
        <Figure>{peakText}</Figure>
        <Heading>
          <Trans>was your busiest hour</Trans>
        </Heading>
      </Column>
    ),
    pins: () =>
      [0, 6, 12, 18].map((hr) => {
        const a = (hr / 24) * TAU
        const r = g.r * (p ? 0.72 : 0.81)
        const q = eng.project(g.cx + Math.sin(a) * r, g.cy - Math.cos(a) * r, 0, camOf(cam))
        return { x: q[0], y: q[1], text: String(hr).padStart(2, '0'), cls: 'rw-centre', at: 0.3 }
      }),
    way: {
      ms: 3300,
      len: (i) => (i < all ? 0.24 : isTick(i) ? 0.14 : 0.1),
      gone: 0.08,
      delay: (i) => clamp((i / all) * 0.29, 0, 1),
      big: (i) => (isTick(i) ? 0.3 : i === hand ? 0.34 : 0),
      arc: () => 60,
      text: [0.84, 0.15, 0.03],
      fn: (u, out, _lay, leg) => {
        // A hand goes round once, and the chapters of an hour spring out as it passes.
        const lit = smooth(0.78, 0.94, u)
        for (let i = 0; i < all; i++) {
          const o = i * F
          const e = SPRING((u - hits[i]) / 0.16)
          const a = onDial(g, i, 0)
          const b = onDial(g, i)
          const k = leg.progress(i, u)
          out[o + X] += (mix(a.x, b.x, e) - b.x) * k
          out[o + Y] += (mix(a.y, b.y, e) - b.y) * k
          out[o + Z] += (mix(a.z, b.z, e) - b.z) * k
          out[o + DIM] = leg.a[o + DIM] + dims[year.pieces[i].hr] * lit
        }
        const s = clamp((u - T0) / (T1 - T0), 0, 1)
        const grow = SPRING((u - 0.37) / 0.1)
        const home = smooth(0, 1, (u - T1) / 0.16)
        const a = u < T1 ? sweep(s) * TAU : TAU + peak * home
        const r1 = mix(g.r * mix(1, 1.52, grow), g.r * 0.97, home)
        set(out, hand, {
          ...handAt(g, a, mix(g.r * 0.94, g.r * 0.8, smooth(0.45, 1, home)), r1),
          o: smooth(0.36, 0.4, u),
        })
      },
    },
  }
}

// --- the hours as bars ---
/** Text, and the share it names, for a line drawn at a full hour. From the afternoon on it speaks of what comes after. */
function splitText(sc: Scene, hour: number): string {
  const before = chaptersBefore(sc.year, hour) / sc.year.chapters
  const after = hour >= 15
  const share = after ? 1 - before : before
  const time = hourText(hour)
  const percent = formatPercent(share)
  if (share >= 0.47 && share <= 0.53) return after ? t`Half of it after ${time}` : t`Half of it before ${time}`
  return after ? t`${percent} of it after ${time}` : t`${percent} of it before ${time}`
}

function PeakLine({ hour }: { hour: number }) {
  const time = hourText(hour)
  if (hour < 5) return <Trans>{time} is not an early morning.</Trans>
  if (hour < 10) return <Trans>Most people have breakfast first.</Trans>
  if (hour < 18) return <Trans>Did anybody at work notice?</Trans>
  if (hour < 23) return <Trans>There is always time for one more.</Trans>
  return <Trans>Tomorrow you had to pay for that.</Trans>
}

const STEPS: Partial<Record<string, number>> = { ArrowRight: 1, ArrowUp: 1, ArrowLeft: -1, ArrowDown: -1, Home: -24, End: 24 }

function HoursWords({ sc, onSeam, left, width }: { sc: Scene; onSeam: (h: number) => void; left: number; width: number }) {
  const { year, w } = sc
  const hour = useUi(sc.ui, (s) => s.seam)
  const says = splitText(sc, hour)
  const onDark = left < (w * year.seam) / 24
  const labels = sc.p ? [0, 12] : [0, 6, 12, 18]
  const turned = hour > 19
  const near = (h: number) => {
    const px = ((h - hour) * w) / 24
    return px > (turned ? -150 : -80) && px < (turned ? 24 : 76)
  }
  return (
    <>
      <Column className={onDark ? 'rw-valley rw-top rw-on-dark' : 'rw-valley rw-top'} z={12} style={{ left, width }}>
        <div data-slot="split">
          <Title>{says}</Title>
          <Say>
            <PeakLine hour={year.peakHour} />
          </Say>
        </div>
      </Column>
      <div className="rw-axis rw-in rw-fade" data-at={0.81} data-len={0.17}>
        {labels.map((h) => (
          <span
            key={h}
            className={h < hour ? 'rw-on-dark' : undefined}
            // The handle and its own label need the room.
            style={{ left: `${(h / 24) * 100}%`, opacity: near(h) ? 0 : undefined }}
          >
            {hourText(h)}
          </span>
        ))}
        <button
          type="button"
          className="rw-seam"
          data-left={turned || undefined}
          // The picture moves it from here on.
          style={{ left: `${(year.seam / 24) * 100}%` }}
          role="slider"
          aria-label={t`Move the line to another hour`}
          aria-valuemin={0}
          aria-valuemax={24}
          aria-valuenow={hour}
          aria-valuetext={hourText(hour)}
          onKeyDown={(e) => {
            const step = STEPS[e.key] ?? 0
            if (!step) return
            e.preventDefault()
            e.stopPropagation()
            onSeam(hour + step)
          }}
        >
          <i>
            <IconGripVertical size={16} />
          </i>
          <b>{hourText(hour)}</b>
        </button>
      </div>
    </>
  )
}

export function hoursStop(sc: Scene): StopDef {
  const { w, h, p, year, pal, ui } = sc
  const all = chaptersOf(sc)
  const g = dialOf(sc)
  const seamX = (w * year.seam) / 24
  const most = Math.max(...year.tilesHour)
  const per = clamp(Math.round(Math.sqrt(most / (p ? 17 : 10))), 1, p ? 3 : 4)
  const base = h - 32
  const col = w / 24
  // The words stand on whichever side of the line has more of the day on it.
  const right = year.seam <= 12
  const from = right ? Math.max(seamX + (p ? 20 : col), w * (p ? 0.29 : 0.43)) : p ? 12 : sc.pad
  const width = right ? w - from - (p ? 12 : sc.pad) : Math.min(seamX - from - (p ? 12 : col), w * 0.54)
  let tall = p ? h * 0.47 : h * 0.74
  let range: [number, number] = right ? [2, 10] : [14, 22]
  const wide = (col * 0.8) / per
  const tile = (i: number) => {
    const { hr, nh } = year.pieces[i]
    const th = Math.min(tall / Math.ceil(most / per), wide * 1.6)
    const gapped = p ? 0.6 : 0.8
    return {
      x: (hr + 0.5) * col - (col * 0.8) / 2 + ((nh % per) + 0.5) * wide,
      y: base - (Math.floor(nh / per) + 0.5) * th,
      w: Math.max(0.6, wide - gapped),
      h: Math.max(0.5, th - gapped),
    }
  }
  const topOf = (hr: number) => base - Math.ceil(year.tilesHour[hr] / per) * Math.min(tall / Math.ceil(most / per), wide * 1.6)
  const peakTime = hourText(year.peakHour)
  const night = ix.extra(sc, EXTRA.night)
  const isNight = (i: number) => year.pieces[i].hr < year.seam
  // A month has no clock before this: the covers come off the wall one hour after the other and turn into bars.
  const fromWall: Way | null =
    year.month === null
      ? null
      : {
          ms: 2700,
          camA: {},
          before: fromAfar(sc),
          len: (i) => (i < all ? 0.4 : 0.26),
          delay: (i) => clamp((year.pieces[i].hr / 24) * 0.8 + 0.2 * rnd(i), 0, 1) * 0.8,
          big: (i) => (i === night ? 0.5 : 0.3 * rnd(i)),
          arc: (i) => 160 * rnd(i + 3),
          to: () => ({ z: -300, o: 0 }),
          gone: 0.08,
          wipe: 'dawn',
          wipeAt: [0.5, 0.78],
          text: [0.81, 0.18, 0.03],
        }
  const move = (to: number) => {
    const hour = clamp(Math.round(to), range[0], range[1])
    if (hour === ui.state.seam) return
    ui.set({ seam: hour })
    sc.want.set('seam', hour)
    sc.wake()
  }
  return {
    id: 'hours',
    ground: 'brand',
    depth: 0,
    over: <HoursWords sc={sc} onSeam={move} left={from} width={width} />,
    grab: (_x, _y, target) =>
      target?.closest('.rw-seam')
        ? {
            move: (x) => move((x / w) * 24),
            drop: (far) => {
              if (far <= 6) move(ui.state.seam >= range[1] ? range[0] : ui.state.seam + 1)
            },
          }
        : null,
    put: (pen, q) => {
      const words = q.at.split
      if (words) {
        // No bar grows into the words above it.
        const [x0, x1] = [words.x - words.w / 2 - 10, words.x + words.w / 2 + 10]
        const under = Math.max(0, ...year.tilesHour.filter((_, hr) => (hr + 1) * col > x0 && hr * col < x1)) / most
        const room = base - (words.y + words.h / 2) - 28
        if (under > 0) tall = Math.min(tall, Math.max(h * 0.2, room / under))
        range = right ? [2, clamp(Math.floor((x0 + 6) / col), 3, 22)] : [clamp(Math.ceil((x1 - 6) / col), 2, 21), 22]
      }
      pen.extra(EXTRA.night, { ...nightTo(sc, seamX), fill: pal.deep })
      for (let i = 0; i < all; i++) {
        pen.c(i, {
          ...tile(i),
          r: p ? 0.8 : 1.5,
          ink: 1,
          c: isNight(i) ? pal.nightLo : pal.printLo,
          e: isNight(i) ? pal.nightHi : pal.printHi,
        })
      }
    },
    tip: (x, y) => {
      const hr = Math.floor(x / col)
      if (hr < 0 || hr > 23 || y < topOf(hr) - 40 || y > base) return null
      return hourTip(sc, (hr + 0.5) * col, topOf(hr) - 10, hr)
    },
    pose: (out) => {
      const k = sc.warm.get('seam') ?? year.seam
      const el = sc.here()?.el.querySelector<HTMLElement>('.rw-seam')
      if (el) el.style.left = `${(w * k) / 24}px`
      set(out, night, nightTo(sc, (w * k) / 24))
      if (k === year.seam) return
      for (let i = 0; i < all; i++) {
        if (year.pieces[i].hr + 0.5 < k) paint(out, i, pal.nightLo, pal.nightHi)
        else paint(out, i, pal.printLo, pal.printHi)
      }
    },
    pins: () => [
      {
        // Words that reach over the line would stand on the wrong colour.
        x: year.peakHour < year.seam ? Math.min((year.peakHour + 0.5) * col, seamX - 54) : clamp((year.peakHour + 0.5) * col, seamX + 54, w - 50),
        y: topOf(year.peakHour),
        title: formatNumber(year.perHour[year.peakHour]),
        text: t`at ${peakTime}`,
        cls: year.peakHour < year.seam ? 'rw-on-dark' : undefined,
        at: 0.5,
      },
    ],
    way: fromWall ?? {
      ms: 2100,
      len: (i) => (i < all ? 0.3 : i === night ? 0.2 : 0.12),
      big: (i) => (i === night ? 0.95 : 0),
      gone: 0.1,
      wipe: 'dawn',
      wipeAt: [0.54, 0.82],
      text: [0.81, 0.18, 0.03],
      cam: (u, a, b) => camMix(a, b, smooth(0, 0.2, u)),
      fn: (u, out, _lay, leg) => {
        // The clock opens at midnight and straightens out into the bars. Only when they stand does the day come in from the right.
        const s = u / 0.52
        const e = INOUT(s)
        const k = Math.max(0.001, 1 - e)
        const rk = mix(g.r, w / TAU, e) / k
        const y0 = mix(g.cy - g.r, base, e)
        const x0 = mix(g.cx, 0, e)
        const fin = smooth(0.8, 1, s)
        const go = smooth(0, 0.07, s)
        const seam = sc.warm.get('seam') ?? year.seam
        const edge = mix(w, (w * seam) / 24, INOUT((u - 0.54) / 0.28))
        const ink = smooth(0.3, 0.85, s)
        for (let i = 0; i < all; i++) {
          const q = onDial(g, i)
          const b = tile(i)
          const a = mix(q.a, (b.x / w) * TAU, e)
          const r = mix(q.r - g.r, base - b.y, e)
          const psi = a * k
          const x = x0 + Math.sin(psi) * (rk + r)
          const y = y0 + rk - Math.cos(psi) * (rk + r)
          const o = i * F
          const day = year.pieces[i].hr + 0.5 < seam ? 0 : smooth(-6, 6, b.x - edge)
          out[o + X] = mix(mix(q.x, x, go), b.x, fin)
          out[o + Y] = mix(mix(q.y, y, go), b.y, fin)
          out[o + RZ] = upright(psi) * (1 - fin)
          out[o + DIM] = leg.a[o + DIM] * (1 - smooth(0.05, 0.5, s))
          out[o + INK] = ink
          for (let j = 0; j < 3; j++) {
            out[o + C0 + j] = mix(pal.nightLo[j], pal.printLo[j], day) / 255
            out[o + E0 + j] = mix(pal.nightHi[j], pal.printHi[j], day) / 255
          }
        }
      },
    },
  }
}

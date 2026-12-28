import { t } from '@lingui/core/macro'
import { Plural, Trans } from '@lingui/react/macro'
import { formatNumber } from '../../../format'
import { INOUT, MOVE, OUT, clamp, mix, smooth } from '../flight/math'
import type { Place } from '../flight/pieces'
import { F, O, RZ, X, Y, set } from '../flight/pieces'
import type { Scene, StopDef } from '../scene'
import { EXTRA, ix } from '../scene'
import { dayText, timeText } from '../texts'
import { useUi } from '../ui'
import type { FirstDate } from '../year'
import { MAX_DATES } from '../year'
import { Column, Figure, Heading, Say, Swap } from '../words'

/** Series tried once and never opened again: thrown on a pile one by one, and each can be picked up to see how it ended. */

/** Middle of each cover as shares of the screen, and how it lies. By how many there are. */
type Seat = [x: number, y: number, turn: number]
const SEATS: Record<number, Seat[]> = {
  3: [[0.46, 0.5, -0.12], [0.665, 0.46, 0.05], [0.87, 0.52, 0.13]],
  4: [[0.52, 0.325, -0.12], [0.77, 0.3, 0.07], [0.555, 0.69, 0.1], [0.8, 0.675, -0.09]],
  5: [[0.455, 0.335, -0.13], [0.65, 0.3, 0.06], [0.855, 0.345, 0.15], [0.56, 0.69, 0.1], [0.77, 0.68, -0.11]],
  6: [[0.455, 0.335, -0.13], [0.65, 0.3, 0.06], [0.855, 0.345, 0.15], [0.5, 0.68, 0.12], [0.695, 0.7, -0.08], [0.872, 0.665, -0.16]],
}
const UPRIGHT: Record<number, Seat[]> = {
  3: [[0.25, 0.57, -0.13], [0.73, 0.6, 0.12], [0.48, 0.81, -0.05]],
  4: [[0.28, 0.55, -0.13], [0.72, 0.54, 0.1], [0.3, 0.81, 0.09], [0.71, 0.82, -0.11]],
  5: [[0.225, 0.55, -0.13], [0.505, 0.53, 0.06], [0.775, 0.56, 0.15], [0.34, 0.815, 0.1], [0.67, 0.81, -0.1]],
  6: [[0.225, 0.55, -0.13], [0.505, 0.53, 0.06], [0.775, 0.56, 0.15], [0.24, 0.8, 0.11], [0.5, 0.825, -0.07], [0.765, 0.8, -0.14]],
}
/** How long each one is looked at: the first and the last longer than those in between. */
const BEATS = [820, 700, 600, 540, 520, 800]

/** What a date's label says. */
export const dateLabel = (d: FirstDate): string => {
  const n = formatNumber(d.chapters)
  const of = formatNumber(d.of ?? 0)
  return d.of === null ? t`${n}, deleted` : t`${n} of ${of}`
}

function DateWords({ sc, dates }: { sc: Scene; dates: FirstDate[] }) {
  const { year, ui, p, touch } = sc
  const at = useUi(ui, (s) => s.date)
  const d = at < 0 ? null : dates[at]
  const all = year.dates.length
  const last = d && year.pieces[d.last]
  const day = last ? dayText(year, last.d) : ''
  const time = last ? timeText(last.h) : ''
  const left = d?.of ? d.of - d.chapters : 0
  return (
    <Column className={p ? 'rw-top' : 'rw-narrow'} z={p ? 24 : 40}>
      <Figure>
        <Swap id={at}>{formatNumber(d ? d.chapters : all)}</Swap>
      </Figure>
      <Heading>
        <Swap id={at}>
          {!d ? (
            <Plural value={all} one="first date" other="first dates" />
          ) : d.of === null ? (
            <Plural value={d.chapters} one="chapter" other="chapters" />
          ) : (
            <Plural value={d.of} one="of # chapter" other="of # chapters" />
          )}
        </Swap>
      </Heading>
      <Say>
        <Swap id={at}>
          {!d ? (
            touch ? (
              <Trans>Nobody got a second one. Tap one to see how it ended.</Trans>
            ) : (
              <Trans>Nobody got a second one. Click one to see how it ended.</Trans>
            )
          ) : (
            <>
              <b>{year.series[d.s].title}</b>
              <br />
              {d.of === null ? (
                <Trans>Too late. It was deleted.</Trans>
              ) : (
                <Trans>
                  You left on {day}, {time}.{' '}
                  <Plural value={left} one="The other # is still waiting." other="The other # are still waiting." />
                </Trans>
              )}
            </>
          )}
        </Swap>
      </Say>
    </Column>
  )
}

/** The covers themselves are in the picture; these are what a keyboard and a screen reader find in their place. */
function DateButtons({ sc, dates, seats, cw, ch }: { sc: Scene; dates: FirstDate[]; seats: Seat[]; cw: number; ch: number }) {
  const picked = useUi(sc.ui, (s) => s.date)
  return (
    <div className="rw-dates" data-on={picked >= 0 || undefined}>
      {dates.map((d, j) => {
        const { title } = sc.year.series[d.s]
        const read = dateLabel(d)
        return (
          <button
            key={d.s}
            type="button"
            className="rw-date"
            aria-pressed={picked === j}
            aria-label={`${title}, ${read}`}
            style={{
              left: seats[j][0] * sc.w - cw / 2,
              top: seats[j][1] * sc.h - ch / 2,
              width: cw,
              height: ch,
              rotate: `${seats[j][2]}rad`,
            }}
            onClick={() => sc.here()?.press?.(String(j))}
          />
        )
      })}
    </div>
  )
}

export function datesStop(sc: Scene): StopDef {
  const { w, h, p, year, ui } = sc
  const dates = year.dates.slice(0, MAX_DATES)
  const n = dates.length
  const seats = (p ? UPRIGHT : SEATS)[n]
  const ch = p ? Math.min(h * 0.25, w * 0.46) : Math.min(h * 0.455, w * 0.29)
  const cw = ch / 1.5
  const solo = p ? { x: w * 0.5, y: h * 0.68, h: h * 0.56 } : { x: w * 0.67, y: h * 0.51, h: h * 0.84 }
  const key = (j: number) => `d${j}`
  const open = (j: number) => INOUT(sc.warm.get(key(j)) ?? 0)
  const upper = (j: number) => n > 3 && seats[j][1] < (p ? 0.7 : 0.5)
  // Whichever was picked up last lies on top.
  let top = -1
  let pile = dates.map((_, j) => j)

  const seat = (j: number) => {
    const [u, v, turn] = seats[j]
    const k = open(j)
    const any = Math.max(...dates.map((_, at) => open(at)))
    const at = pile.indexOf(j) * 0.1
    return {
      x: mix(u * w, solo.x, k),
      y: mix(v * h, solo.y, k),
      z: k * 40,
      w: mix(cw, solo.h / 1.5, k),
      h: mix(ch, solo.h, k),
      r: cw * 0.045,
      rz: mix(turn, 0.015, k),
      rx: 0,
      ry: 0,
      dim: 0.55 * (any - k),
      ord: k > 0.002 ? (j === top ? 5.5 + k * 3 : 5 + at) : 4 + at,
      o: 1,
    }
  }
  const plate = (j: number, q: ReturnType<typeof seat>): Required<Pick<Place, 'w' | 'h' | 'x' | 'y'>> & Place => {
    const wide = cw * 0.72
    const s = upper(j) ? -1 : 1
    const d = q.h / 2 - wide * 0.02
    return {
      x: q.x - Math.sin(q.rz) * d * s,
      y: q.y + Math.cos(q.rz) * d * s,
      z: q.z + 1,
      w: wide,
      h: (wide * 140) / 600,
      r: 0,
      rz: q.rz - 0.03,
      dim: q.dim,
      ord: q.ord + 0.05,
      o: 1 - open(j),
    }
  }

  const beats = BEATS.slice(0, n - 1).concat(BEATS[5])
  const sum = beats.reduce((a, b) => a + b, 0)
  const ms = sum * 1.36
  const from = beats.map((_, j) => 0.045 + (0.785 * beats.slice(0, j).reduce((a, b) => a + b, 0)) / sum)
  const long = beats.map((b) => (0.785 * b) / sum)
  const big = p ? { x: w * 0.5, y: h * 0.5, h: h * 0.51 } : { x: w * 0.62, y: h * 0.475, h: h * 0.67 }

  const pick = (j: number) => {
    const to = j === ui.state.date ? -1 : j
    if (to >= 0) {
      top = to
      pile = pile.filter((x) => x !== to).concat(to)
    }
    dates.forEach((_, at) => sc.want.set(key(at), Number(at === to)))
    ui.set({ date: to })
    if (to >= 0) sc.announce(`${year.series[dates[to].s].title}, ${dateLabel(dates[to])}`)
    sc.wake()
  }

  const cover = (j: number) => ix.small(sc, dates[j].s)
  const label = (j: number) => ix.extra(sc, EXTRA.datePlates + j)
  return {
    id: 'dates',
    ground: 'brand',
    depth: 0.6,
    tilt: 0.04,
    put: (pen) =>
      dates.forEach((d, j) => {
        const q = seat(j)
        pen.small(d.s, q)
        pen.extra(EXTRA.datePlates + j, {
          ...plate(j, q),
          lay: sc.layers.plates,
          uv: [0, (j * 150) / 900, 1, (j * 150 + 140) / 900],
        })
      }),
    pose: (out) =>
      dates.forEach((_, j) => {
        const q = seat(j)
        set(out, cover(j), q)
        set(out, label(j), plate(j, q))
      }),
    live: (out, time, k) =>
      dates.forEach((_, j) => {
        const a = Math.sin(time * 0.8 + j * 2) * 0.01 * k * (1 - (sc.warm.get(key(j)) ?? 0))
        const d = (seat(j).h / 2) * (upper(j) ? -1 : 1)
        out[cover(j) * F + RZ] += a
        out[label(j) * F + RZ] += a
        out[label(j) * F + X] -= a * d
      }),
    press: (what) => pick(Number(what)),
    hit: () => {
      if (ui.state.date < 0) return false
      pick(ui.state.date)
      return true
    },
    over: (
      <>
        <DateWords sc={sc} dates={dates} />
        <DateButtons sc={sc} dates={dates} seats={seats} cw={cw} ch={ch} />
      </>
    ),
    way: {
      ms,
      len: 0.12,
      wipe: 'up',
      wipeAt: p ? [0.01, 0.1] : [0.015, 0.13],
      gone: 0.05,
      text: [0.86, 0.12, 0.012],
      big: () => 0,
      to: (_i, a, o) => ({ y: a[o + Y] + h * 1.15, o: a[o + O] }),
      fn: (u, out, lay, leg) => {
        // One after the other gets a good look, and is thrown on the pile.
        if (u < 0.5) pile = dates.map((_, j) => j)
        dates.forEach((_, j) => {
          const i = cover(j)
          const a = (u - from[j]) / long[j]
          const e = OUT(a / 0.45)
          const z = MOVE((a - 0.68) / 0.6)
          const s = j % 2 ? 1 : -1
          const end = seat(j)
          const q = {
            ...end,
            x: mix(big.x + s * (1 - e) * w * 0.16, end.x, z),
            y: mix(big.y + (1 - e) * h * 1.2, end.y, z),
            w: mix(big.h / 1.5, end.w, z),
            h: mix(big.h, end.h, z),
            rz: mix(s * (0.34 * (1 - e) - 0.025), end.rz, z),
          }
          const air = Math.sin(clamp(z, 0, 1) * Math.PI)
          q.rz -= air * s * 0.3
          q.y -= air * h * 0.02
          set(out, i, { ...q, z: air * 45, ord: z >= 1 ? end.ord : 6 + j * 0.1, o: a > 0 ? 1 : 0 })
          lay[i] = leg.lb[i]
          const pop = OUT((a - 1.2) / 0.4)
          const l = plate(j, q)
          set(out, label(j), { ...l, w: l.w * mix(1.5, 1, pop), h: l.h * mix(1.5, 1, pop), o: pop })
        })
      },
      dom: (u) => {
        let j = 0
        while (j < n - 1 && u >= from[j + 1]) j++
        const a = (u - from[j]) / long[j]
        const last = j === n - 1
        const o = j ? (last ? 1 - smooth(0.66, 0.82, a) : 1) : p ? smooth(0.28, 0.42, a) : smooth(0.14, 0.28, a)
        const say = (j ? smooth(0.01, 0.12, a) : 1) * (last ? 1 : 1 - smooth(0.9, 1, a))
        sc.hud(o, dateLabel(dates[j]), year.series[dates[j].s].title, 'side', undefined, say)
      },
    },
  }
}

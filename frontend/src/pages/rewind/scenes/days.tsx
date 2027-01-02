import { plural, t } from '@lingui/core/macro'
import { Plural, Trans } from '@lingui/react/macro'
import { formatNumber } from '../../../format'
import { INOUT, clamp, mix, rnd } from '../flight/math'
import type { Place } from '../flight/pieces'
import { C0, E0, F, H, O, W, X, Y, Z } from '../flight/pieces'
import type { Pin, Scene, StopDef } from '../scene'
import { EXTRA, chaptersOf, ix } from '../scene'
import { chaptersText, dayText, monthText, ownMonth } from '../texts'
import type { Chapter } from '../year'
import { Column, Figure, Heading, Say } from '../words'
import { nightAway } from './clock'

/** The longest streak: first every day of the year at its place, then the streak is pulled wide. */

interface DayGeo {
  base: number
  /** Height of one piece outside the streak, and of a row of `per` pieces inside it. */
  k: number
  th: number
  per: number
  col: number
  /** Left edge of a day once the streak is wide. */
  edge(d: number): number
  /** How far the bar of the biggest day has sunk once `gone` of its pieces have left. */
  sink(gone: number, n: number): number
  line(c: Chapter): Place & { x: number; y: number; w: number; h: number }
  at(c: Chapter): Place & { x: number; y: number; w: number; h: number }
  inStreak(d: number): boolean
}

const geos = new WeakMap<Scene, DayGeo>()
/** `room`: how high bars may be under the words. */
export function dayGeo(sc: Scene, room?: number): DayGeo {
  const known = geos.get(sc)
  if (known && room === undefined) return known
  const { w, h, p, year } = sc
  const { from, to, days } = year.streak
  const inStreak = (d: number) => d >= from && d <= to
  // The day off after it belongs to the picture.
  const shown = days + (to + 1 < year.days ? 1 : 0)
  const end = from + shown
  const a = p ? 0.17 : 0.35
  const b = end >= year.days ? 0.97 : p ? 0.87 : 0.89
  const col = ((b - a) * w) / shown
  const per = clamp(Math.round(col / (p ? 6 : 13)), 1, p ? 3 : 4)
  const tw = (col * 0.88) / per
  const mostOf = (ok: (d: number) => boolean) => Math.max(1, ...year.tilesDay.filter((_, d) => ok(d)))
  const base = h - 32
  const left = mostOf((d) => d < from)
  const th = Math.min(
    tw * 1.65,
    (h * (p ? 0.5 : 0.68)) / Math.ceil(mostOf(() => true) / per),
    from > 0 && !p ? ((room ?? h * 0.3) * per) / left : Infinity,
  )
  const k = th / per
  const edge = (d: number) =>
    w *
    (d <= from
      ? from
        ? (d / from) * a
        : a
      : d <= end
        ? a + ((d - from) / shown) * (b - a)
        : b + ((d - end) / Math.max(1, year.days - end)) * (1 - b))
  const line: DayGeo['line'] = (c) => ({
    x: ((c.d + 0.5) / year.days) * w,
    y: base - (c.nd + 0.5) * k,
    w: Math.max(1, (w / year.days) * 0.8),
    h: k + 0.4,
  })
  const gapped = p ? 0.5 : 0.9
  const geo: DayGeo = {
    base,
    k,
    th,
    per,
    col,
    edge,
    inStreak,
    sink: (gone, n) => (inStreak(year.top.day) ? Math.min(gone / per, Math.floor(n / per)) * th : Math.min(gone, n) * k),
    line,
    at: (c) =>
      inStreak(c.d)
        ? {
            x: edge(c.d) + col * 0.06 + ((c.nd % per) + 0.5) * tw,
            y: base - (Math.floor(c.nd / per) + 0.5) * th,
            w: Math.max(0.6, tw - gapped),
            h: Math.max(0.5, th - gapped),
          }
        : {
            x: (edge(c.d) + edge(c.d + 1)) / 2,
            y: base - (c.nd + 0.5) * k,
            w: Math.max(1, (edge(c.d + 1) - edge(c.d)) * 0.8),
            h: k + 0.4,
          },
  }
  geos.set(sc, geo)
  return geo
}

function After({ sc }: { sc: Scene }) {
  const { year } = sc
  const { to } = year.streak
  const month = ownMonth(year)
  let off = 0
  while (to + 1 + off < year.days && !year.perDay[to + 1 + off]) off++
  if (to + 1 >= year.days && year.month !== null) return <Trans>Right up to the end of {month}.</Trans>
  if (to + 1 >= year.days) return year.over ? <Trans>Right up to New Year’s Eve.</Trans> : <Trans>And it is still going.</Trans>
  if (off === 1) return <Trans>Then a day off. One.</Trans>
  return <Plural value={off} one="Then # day off." other="Then # days off." />
}

export function daysStop(sc: Scene): StopDef {
  const { w, h, p, year, pal } = sc
  const all = chaptersOf(sc)
  const { from, to, days } = year.streak
  let g = dayGeo(sc)
  const middle = (d: number) => g.edge(d + 0.5)
  const night = ix.extra(sc, EXTRA.night)

  // Labels under the bars, the ends of the streak first; whatever would touch one of them stays away.
  const labels: { x: number; text: string; on?: boolean }[] = []
  const label = (x: number, text: string, on = false) => {
    const room = p ? 52 : 74
    if (x < w - 40 && labels.every((l) => Math.abs(l.x - x) > room)) labels.push({ x, text, on })
  }
  label(g.edge(from), dayText(year, from), true)
  if (!p) label(g.edge(to), dayText(year, to), true)
  for (const m of year.months) if (m.start < from || m.start > to) label(g.edge(m.start), monthText(m, 'short'))

  const height = (d: number) =>
    g.inStreak(d) ? Math.ceil(year.tilesDay[d] / g.per) * g.th : year.tilesDay[d] * g.k

  return {
    id: 'days',
    ground: 'brand',
    depth: 0.6,
    over: (
      <>
        <Figure className="rw-giant">{formatNumber(days)}</Figure>
        <Column className="rw-after">
          <Heading>
            <Trans>days in a row</Trans>
          </Heading>
          <Say>
            <After sc={sc} />
          </Say>
        </Column>
        <div className="rw-axis rw-in rw-fade" data-at={0.75} data-len={0.14}>
          {labels.map((l) => (
            <span key={`${l.text}-${Math.round(l.x)}`} data-on={l.on || undefined} style={{ left: l.x }}>
              {l.text}
            </span>
          ))}
        </div>
      </>
    ),
    put: (pen, q) => {
      g = dayGeo(sc, Math.max(h * 0.12, h - 32 - q.text - 24))
      pen.extra(EXTRA.night, { ...nightAway(sc), fill: pal.deep })
      for (let i = 0; i < all; i++) {
        const c = year.pieces[i]
        const on = g.inStreak(c.d)
        pen.c(i, { ...g.at(c), r: on ? 1 : 0, ink: 1, c: on ? pal.printLo : pal.onMid, e: on ? pal.printHi : pal.onMid })
      }
    },
    tip: (x, y) => {
      if (y > g.base) return null
      let d = 0
      while (d < year.days - 1 && g.edge(d + 1) < x) d++
      if (y < g.base - height(d) - 60) return null
      const n = year.perDay[d]
      return [middle(d), g.base - height(d) - 10, dayText(year, d), n ? chaptersText(n) : t`Nothing`]
    },
    pins: () => {
      const pins: Pin[] = []
      const { top } = year
      const taken: { x: number; y: number; w: number }[] = []
      if (g.inStreak(top.day)) {
        const x = middle(top.day)
        const y = g.base - height(top.day)
        pins.push({ x, y, title: formatNumber(top.chapters), text: dayText(year, top.day) })
        taken.push({ x, y, w: 150 })
      }
      // The sum of the streak stands where the bars leave the most room for it.
      const wide = p ? 96 : 190
      const gap = p ? 14 : 24
      let best: { x: number; y: number } | null = null
      for (let d = from; d <= to; d++) {
        const x = clamp(middle(d), g.edge(from) + wide / 2, Math.max(g.edge(from) + wide / 2, g.edge(to + 1) - wide / 2))
        let under = 0
        for (let e = from; e <= to; e++) if (Math.abs(middle(e) - x) < wide / 2 + g.col / 2) under = Math.max(under, height(e))
        const y = g.base - under - gap
        if (taken.some((q) => Math.abs(q.x - x) < (q.w + wide) / 2 && Math.abs(q.y - y) < 76)) continue
        if (!best || y >= best.y) best = { x, y }
      }
      if (best) {
        const text = p
          ? plural(days, { one: 'in # day', other: 'in # days' })
          : plural(days, { one: 'chapters in # day', other: 'chapters in # days' })
        pins.push({ ...best, title: formatNumber(year.streak.chapters), text })
      }
      if (to + 1 < year.days && g.col >= 14) pins.push({ x: middle(to + 1), y: g.base, nap: true, cls: 'rw-nap', at: 0.86 })
      return pins
    },
    way: {
      ms: 2700,
      len: (i) => (i === night ? 0.46 : 0.3),
      delay: (i) => (0.2 * (year.pieces[i].hr / 24) + 0.06 * rnd(i)) / 0.7,
      gone: 0.1,
      text: [0.75, 0.17, 0.035],
      fn: (u, out, _lay, leg) => {
        const { onMid, printLo, printHi } = pal
        const pulled = INOUT((u - 0.47) / 0.31)
        for (let i = 0; i < all; i++) {
          const e = leg.progress(i, u)
          if (e <= 0) continue
          const c = year.pieces[i]
          const o = i * F
          const on = g.inStreak(c.d)
          const a = g.line(c)
          const b = g.at(c)
          out[o + X] = mix(mix(leg.a[o + X], a.x, e), b.x, pulled)
          out[o + Y] = mix(mix(leg.a[o + Y], a.y, e), b.y, pulled)
          out[o + W] = mix(mix(leg.a[o + W], a.w, e), b.w, pulled)
          out[o + H] = mix(mix(leg.a[o + H], a.h, e), b.h, pulled)
          out[o + O] = 1
          out[o + Z] = Math.sin(e * Math.PI) * (30 + 90 * rnd(i))
          for (let j = 0; j < 3; j++) {
            const mid = onMid[j] / 255
            out[o + C0 + j] = mix(mix(leg.a[o + C0 + j], mid, e), (on ? printLo[j] : onMid[j]) / 255, pulled)
            out[o + E0 + j] = mix(mix(leg.a[o + E0 + j], mid, e), (on ? printHi[j] : onMid[j]) / 255, pulled)
          }
        }
      },
    },
  }
}

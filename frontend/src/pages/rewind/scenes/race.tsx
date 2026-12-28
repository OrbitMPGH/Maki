import { t } from '@lingui/core/macro'
import { Trans } from '@lingui/react/macro'
import { formatNumber } from '../../../format'
import { smallCoverUrl } from '../../../lib/coverSrcSet'
import { INOUT, MOVE, clamp, mix, rnd, smooth } from '../flight/math'
import type { Place } from '../flight/pieces'
import { F, INK, O, ORD, RY, Y, copyPiece, set } from '../flight/pieces'
import type { Runner } from '../race'
import { FLY, SHOWN, TAIL, leadAt, monthOfRace } from '../race'
import type { Scene, Slots, Stop, StopDef } from '../scene'
import { chaptersOf, ix } from '../scene'
import { dayText, monthText } from '../texts'
import { useUi } from '../ui'
import { nearest } from './tower'

/** Month by month: chapters fly out of the calendar into the row of their series, and the leader stands beside it. */

/** What came before lies down in the calendar first, and the months wait for it. */
const INTO = 1500

function RowName({ sc, s }: { sc: Scene; s: number }) {
  const mine = useUi(sc.ui, (state) => state.guess === s)
  return (
    <p>
      <span>{sc.year.series[s].title}</span>
      {mine && (
        <em>
          <Trans>Your guess</Trans>
        </em>
      )}
    </p>
  )
}

function RaceWords({ sc, ms }: { sc: Scene; ms: number }) {
  const { year, race } = sc
  return (
    <>
      {race.leads.map(({ from, s }) => {
        const url = smallCoverUrl(year.series[s].coverUrl)
        return url ? (
          <i key={from} className="rw-art" data-lead={from} style={{ backgroundImage: `url("${url}")`, opacity: 0 }} />
        ) : null
      })}
      <div className="rw-race rw-in" data-at={520 / ms} data-len={760 / ms}>
        <header>
          <h2 className="rw-h">
            <Trans>Month by month</Trans>
          </h2>
          <b className="rw-month" data-month>
            {monthText(year.months[0])}
          </b>
        </header>
        <div className="rw-rows" data-slot="rows">
          {race.racers.map((s) => (
            <div key={s} className="rw-row" data-row={s}>
              <RowName sc={sc} s={s} />
              <b>0</b>
            </div>
          ))}
        </div>
        <div className="rw-spark" data-many={year.months.length > 7 || undefined}>
          <i data-slot="spark" />
          <p>
            {year.months.map((m, k) => (
              <span key={m.month} data-m={k} style={{ left: `${(m.start / year.days) * 100}%` }}>
                {monthText(m, 'short')}
                <b>{formatNumber(m.chapters)}</b>
              </span>
            ))}
          </p>
          <em className="rw-now" />
          <input
            type="range"
            className="rw-when"
            min={0}
            max={year.days}
            step={0.25}
            defaultValue={year.days}
            aria-label={t`Day of the year`}
            onChange={(e) => {
              sc.replay = { ms: race.ms(Number(e.currentTarget.value)) + 900, held: true, fast: 1 }
              sc.wake()
            }}
            onPointerDown={() => {
              // It may be let go of beside the line.
              const up = () => {
                window.removeEventListener('pointerup', up)
                window.removeEventListener('pointercancel', up)
                sc.letGo()
              }
              window.addEventListener('pointerup', up)
              window.addEventListener('pointercancel', up)
            }}
            onKeyUp={() => sc.letGo()}
            onBlur={() => sc.letGo()}
          />
        </div>
      </div>
    </>
  )
}

export function raceStop(sc: Scene): StopDef {
  const { w, h, p, year, race, eng } = sc
  const all = chaptersOf(sc)
  const { pieces } = year
  const ms = INTO + race.total + TAIL
  const thin = (race.finalTop < 40 ? 1 : race.finalTop < 90 ? 2 : 3) + (p ? 1 : 0)
  const big = p
    ? { x: w * 0.5, y: h * 0.198, w: w * 0.94, h: h * 0.216, r: 12, focus: 0.32, ry: 0, z: 0 }
    : { x: w * 0.79, y: h * 0.52, w: h * 0.55, h: h * 0.825, ry: -0.24, r: 14, z: 0, focus: 0.24 }
  const into = Int16Array.from(pieces, (c) => race.rowOf[c.s])
  const launch = Float32Array.from(pieces, (c) => race.ms(c.d + c.h / 24))
  // In the calendar the ones that never leave lie at the bottom.
  const pile = new Int16Array(all)
  const piled = new Int16Array(year.days)
  for (const racing of [false, true]) {
    pieces.forEach((c, i) => {
      if (into[i] >= 0 === racing) pile[i] = piled[c.d]++
    })
  }
  const firstOf = sc.picks.map((s) => pieces.findIndex((c) => c.s === s))
  const mostDay = Math.max(1, ...year.tilesDay)
  // The count stands behind its row, so the longest row leaves it the room.
  const widest = Math.max(1, ...race.final.map((r) => r.wide))
  /** How much of the room a number of its pieces fills: the last column may be a piece or two short. */
  const fills = (r: Runner, n: number, top: number) => (n * r.wide) / (top + (thin - 1) * widest)
  const digits = formatNumber(Math.max(0, ...race.final.map((r) => Math.round(r.chapters)))).length
  const room = w < 520 ? Math.max(60, 18 + digits * 13) : Math.max(84, 18 + digits * 20)

  const layout = (q: Slots) => {
    const rows = q.at.rows ?? { x: w / 2, y: h / 2, w: w / 2, h: h / 2 }
    const spark = q.at.spark ?? { x: w / 2, y: h * 0.9, w: w / 2, h: 60 }
    const rh = rows.h / SHOWN
    const x0 = rows.x - rows.w / 2 + rh * 0.62
    const len = rows.w - rh * 0.62 - room
    const bh = (rh * 0.56) / thin
    const y0 = rows.y - rows.h / 2
    const sw = spark.w / year.days
    const sh = spark.h / mostDay
    return {
      rh,
      len,
      thumb: (r: Runner): Place => ({
        x: rows.x - rows.w / 2 + rh * 0.26,
        y: y0 + (r.rank + 0.5) * rh,
        w: rh * 0.5,
        h: rh * 0.75,
        r: 5,
        ord: 3 + (SHOWN - r.rank) * 0.04,
        dim: (1 - r.say) * 0.4,
        z: 0,
        rz: 0,
        ry: 0,
        o: clamp(r.v, 0, 1) * smooth(0.3, 1, r.inn),
      }),
      row: (i: number, r: Runner, top: number) => {
        const bw = len * fills(r, thin, top)
        const { ns } = pieces[i]
        return {
          x: x0 + (Math.floor(ns / thin) + 0.5) * bw,
          y: y0 + (Math.min(SHOWN, r.rank) + 0.5) * rh + rh * 0.13 + ((ns % thin) - (thin - 1) / 2) * bh,
          w: Math.max(0.6, bw - 1.2),
          h: bh - 1.2,
        }
      },
      day: (i: number, on: boolean) => ({
        x: spark.x - spark.w / 2 + (pieces[i].d + 0.5) * sw,
        y: spark.y + spark.h / 2 - (pile[i] + 0.5) * sh,
        w: Math.max(1, sw * 0.8),
        h: sh + 0.3,
        r: 0,
        dim: on ? 0 : 0.55,
        ord: 1,
        o: 1,
        z: 0,
      }),
    }
  }
  type Layout = ReturnType<typeof layout>
  const seat = (i: number, f: Layout, runners: Runner[], top: number, now: number, day: number) => {
    const q = f.day(i, day > pieces[i].d)
    const n = into[i]
    const go = n < 0 ? 0 : MOVE((now - launch[i]) / FLY) * runners[n].inn
    if (go <= 0) return q
    const r = f.row(i, runners[n], top)
    for (const k of ['x', 'y', 'w', 'h'] as const) q[k] = mix(q[k], r[k], go)
    q.dim = 0
    q.ord = 2 + (SHOWN - runners[n].rank) * 0.04
    q.z = Math.sin(go * Math.PI) * 80
    q.r = 1.5
    return q
  }

  /** The large cover turns over at the moment another row reaches the top: as fast on its edge going out as coming in. */
  const leaders = (out: Float32Array, now: number) => {
    for (const { s } of race.leads) out[ix.large(sc, race.slot.get(s) ?? 0) * F + O] = 0
    const n = leadAt(race, now)
    if (n < 0) return
    const lead = race.leads[n]
    const next = race.leads[n + 1]?.from ?? 1e9
    const a = 1 - (1 - clamp((now - lead.from + 130) / 520, 0, 1)) ** 3
    const z = clamp((now - next + 470) / 340, 0, 1) ** 2
    const edge = Math.PI / 2
    // Beside the middle a cover is on edge a little sooner.
    const off = Math.atan2(big.x - w / 2, eng.f)
    set(out, ix.large(sc, race.slot.get(lead.s) ?? 0), {
      ...big,
      o: n ? 1 : smooth(0, 0.3, a),
      ry: mix(mix(-edge - off, big.ry, a), edge - off, z),
      ord: 5,
    })
  }

  const raceTime = (u: number) => (u >= 1 && sc.replay ? sc.replay.ms : u * ms - INTO)
  let shown = ''
  const rows = (back: HTMLElement, day: number, top: number, runners: Runner[]) => {
    const key = `${day.toFixed(2)}|${top.toFixed(1)}|${runners.map((r) => r.v.toFixed(1) + r.rank.toFixed(2)).join()}|${!!sc.replay}`
    if (key === shown) return
    shown = key
    const m = monthOfRace(year, day)
    const head = back.querySelector('[data-month]')
    const says = sc.replay && day < year.days ? dayText(year, Math.max(0, day)) : monthText(year.months[m])
    if (head && head.textContent !== says) head.textContent = says
    back.style.setProperty('--d', clamp(day / year.days, 0, 1).toFixed(4))
    back.querySelectorAll('[data-m]').forEach((n, i) => n.toggleAttribute('data-on', i <= m))
    for (const r of runners) {
      const n = back.querySelector<HTMLElement>(`[data-row="${r.s}"]`)
      const number = n?.querySelector('b')
      if (!n || !number) continue
      const o = clamp(r.v, 0, 1) * smooth(0.3, 1, r.inn) * r.say
      n.style.opacity = o.toFixed(3)
      if (!o) continue
      n.style.setProperty('--v', fills(r, r.v + thin - 1, top).toFixed(4))
      n.style.setProperty('--at', r.rank.toFixed(3))
      n.toggleAttribute('data-first', r.rank < 0.5)
      const count = formatNumber(Math.round(r.chapters))
      if (number.textContent !== count) number.textContent = count
    }
  }

  return {
    id: 'race',
    lead: 0,
    depth: 0.5,
    under: <RaceWords sc={sc} ms={ms} />,
    says: () => {
      const five = race.final.filter((r) => r.inn).sort((a, b) => a.rank - b.rank)
      return [t`Month by month`, ...five.map((r) => `${year.series[r.s].title}: ${formatNumber(r.chapters)}`)].join('. ')
    },
    put: (pen, q) => {
      const f = layout(q)
      for (let i = 0; i < all; i++) pen.c(i, seat(i, f, race.final, race.finalTop, 1e9, year.days))
      for (const r of race.final) pen.small(r.s, f.thumb(r))
      const last = race.leads[race.leads.length - 1]?.s ?? 0
      for (const [s, slot] of race.slot) pen.large(slot, s, { ...big, ord: 5, o: s === last ? 1 : 0 })
    },
    way: (q, self: Stop) => {
      const f = layout(q)
      const { back } = self
      const tower = new Set(sc.tower ? year.top.pieces : [])
      const rises = (i: number) => (tower.has(i) ? 60 + 420 * rnd(i + 2) : 380 + 260 * (pieces[i].d / year.days))
      back.style.setProperty('--rh', `${f.rh}px`)
      back.style.setProperty('--len', `${f.len}px`)
      const slider = back.querySelector<HTMLInputElement>('.rw-when')
      const arts = [...back.querySelectorAll<HTMLElement>('[data-lead]')].map((n) => {
        const from = Number(n.dataset.lead)
        return { n, from, to: race.leads.find((l) => l.from > from)?.from ?? 1e9 }
      })
      return {
        ms,
        len: 760 / ms,
        text: [0.005, 0.035],
        gone: 300 / ms,
        delay: () => 0,
        // From the guess it goes from one dark ground to another.
        wipe: sc.picks.length ? 'fade' : 'down',
        wipeAt: [60 / ms, 820 / ms],
        camEase: (u) => INOUT((u * ms) / 1100),
        from: (i) => (i < all ? { ...f.day(i, false), y: h + 90, o: 1 } : null),
        to: (_i, a, o) => ({ y: a[o + Y] + h * 3.4, o: a[o + O] }),
        fn: (u, out, lay, leg) => {
          const now = raceTime(u)
          const day = race.day(now)
          const runners = race.at(now)
          const top = race.top(now)
          for (let i = 0; i < all; i++) {
            const e = MOVE((u * ms - rises(i)) / 880)
            const place = seat(i, f, runners, top, now, day)
            const o = i * F
            if (e >= 1) {
              copyPiece(out, leg.b, i)
              set(out, i, place)
              lay[i] = leg.lb[i]
              continue
            }
            const flat = { ...place, rx: 0, ry: 0, rz: 0 }
            if (!tower.has(i)) {
              for (let k = 0; k < F; k++) out[o + k] = k >= INK && k < ORD ? mix(leg.a[o + k], leg.b[o + k], e) : leg.a[o + k]
              lay[i] = leg.lb[i]
              set(out, i, flat, e)
              continue
            }
            // A tile of the tower changes its picture when it is on edge.
            const page = e < 0.5
            const from = page ? leg.a : leg.b
            for (let k = 0; k < F; k++) out[o + k] = k >= INK && k < ORD ? from[o + k] : leg.a[o + k]
            lay[i] = page ? leg.la[i] : leg.lb[i]
            set(out, i, flat, e)
            const a = nearest(leg.a[o + RY])
            const edge = a < 0 ? -Math.PI / 2 : Math.PI / 2
            out[o + RY] = page ? mix(a, edge, e * 2) : mix(-edge, 0, e * 2 - 1)
          }
          for (const r of runners) set(out, ix.small(sc, r.s), f.thumb(r))
          // The posters of the guess lie down in the calendar too, each on the day it was first read: lined up in
          // the rows they would tell who wins.
          sc.picks.forEach((s, j) => {
            const e = MOVE((u * ms - 60 - 70 * j) / 900)
            if (e >= 1) return
            const i = ix.small(sc, s)
            copyPiece(out, leg.a, i)
            set(out, i, { ...f.day(firstOf[j], true), ord: 4, rx: 0, ry: 0, rz: 0 }, e)
          })
          leaders(out, now)
        },
        dom: (u) => {
          const now = raceTime(u)
          const day = race.day(now)
          rows(back, day, race.top(now), race.at(now))
          if (slider && !sc.replay?.held) slider.value = String(clamp(day, 0, year.days))
          for (const { n, from, to } of arts) {
            n.style.opacity = (smooth(from - 200, from + 500, now) * (1 - smooth(to - 100, to + 600, now))).toFixed(3)
          }
        },
      }
    },
  }
}

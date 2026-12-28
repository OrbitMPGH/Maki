import { plural, t } from '@lingui/core/macro'
import { Plural, Trans } from '@lingui/react/macro'
import { smallCoverUrl } from '../../../lib/coverSrcSet'
import { camOf } from '../flight/camera'
import { MOVE, clamp, mix, rnd } from '../flight/math'
import type { Place } from '../flight/pieces'
import { DIM, F, H, O, RX, RY, RZ, W, X, Y, Z } from '../flight/pieces'
import type { Pin, Scene, Slots, Stop, StopDef, Tip } from '../scene'
import { chaptersOf, ix } from '../scene'
import { chaptersText, dayText, placeText, timeText } from '../texts'
import { useUi } from '../ui'
import { Column, Figure, Heading, Say } from '../words'

/** The most read series: its cover, and behind it every chapter of it, spaced by the time between them. */

/** How far back the last chapter stands, in steps. */
const LONGEST = 170

function WinSay({ sc }: { sc: Scene }) {
  const { year } = sc
  const top = year.series[0]
  const first = year.pieces[top.pieces[0]].d
  const last = year.pieces[top.pieces[top.pieces.length - 1]].d
  const from = dayText(year, first)
  const to = dayText(year, last)
  if (top.days <= 3 && top.chapters >= 30 * top.days) {
    return <Plural value={top.days} one="All of them in # day. Did you sleep?" other="All of them in # days. Did you sleep?" />
  }
  if (first === last) return <Trans>All of them on {from}.</Trans>
  if (last - first < 14) return <Plural value={top.days} one="All of them in # day." other="All of them in # days." />
  return (
    <Trans>
      It started on {from}. On {to} you were still at it.
    </Trans>
  )
}

/** Whether they guessed it. Its room is kept from the start, so the picture does not have to move for it. */
function Verdict({ sc }: { sc: Scene }) {
  const { year, picks, ui } = sc
  const guess = useUi(ui, (s) => s.guess)
  const say = (s: number) => {
    const { title, chapters } = year.series[s]
    const count = chaptersText(chapters)
    return s === 0 ? <Trans>You guessed it.</Trans> : <Trans>You guessed {title}: {count}.</Trans>
  }
  if (!picks.length) return null
  return (
    <p className="rw-say rw-verdict rw-in" data-right={guess === 0 || undefined}>
      {picks.map((s) => (
        <span key={s} data-on={guess === s || undefined}>
          {say(s)}
        </span>
      ))}
    </p>
  )
}

export function winStop(sc: Scene): StopDef {
  const { w, h, p, year, eng } = sc
  const all = chaptersOf(sc)
  const top = year.series[0]
  const { pieces, title } = top
  const last = pieces.length - 1
  const hero = p
    ? { x: w * 0.275, y: h * 0.75, w: w * 0.46, h: w * 0.69, ry: 0.3 }
    : { x: w * 0.205, y: h * 0.575, w: h * 0.45, h: h * 0.675, ry: 0.32 }
  const hours = pieces.map((i) => year.pieces[i].d * 24 + year.pieces[i].h)
  const span = hours[last] - hours[0] || 1
  const reach = Math.min(LONGEST, last * 7)
  // Mostly by time, a little by count: a night leaves a gap, but nothing disappears behind its neighbour.
  const far = pieces.map((_, n) => 1 + reach * mix(n / Math.max(1, last), (hours[n] - hours[0]) / span, 0.57))
  let steep = p ? 5.1 : 5.4
  const train = (n: number): Required<Pick<Place, 'x' | 'y' | 'z' | 'w' | 'h'>> & Place => {
    const k = hero.w / 504
    return {
      x: hero.x + far[n] * (p ? 6.3 : 11.6) * k,
      y: hero.y - far[n] * steep * k,
      z: -10 - far[n] * 14 * k,
      w: hero.w * 0.97,
      h: hero.h * 0.97,
      ry: hero.ry,
      rx: 0,
      rz: 0,
      r: hero.w * 0.026,
      dim: clamp(0.1 + far[n] / 260, 0, 0.7),
      ord: 3,
    }
  }
  const above = (n: number, up = 0) => {
    const q = train(n)
    return eng.project(q.x, q.y - q.h / 2 - up, q.z, camOf())
  }

  // The covers part under the pointer, like the edge of a deck of cards.
  const riffle = new Float32Array(pieces.length)
  let under = -1
  const url = smallCoverUrl(top.coverUrl)

  const pins = (): Pin[] => {
    const days = [...new Set(pieces.map((i) => year.pieces[i].d))]
    const pin = (n: number, title: string, text: string, up: number): Pin => {
      const a = above(n, hero.h * up)
      return { x: a[0], y: Math.max(a[1], 84), title, text, cls: 'rw-r', at: 0.6 + 0.24 * (n / Math.max(1, last)) }
    }
    if (last < 4) return []
    if (days.length === 2 || days.length === 3) {
      const groups = days.map((d) => pieces.flatMap((i, n) => (year.pieces[i].d === d ? [n] : [])))
      return groups.flatMap((g, k) => {
        // A day too thin to stand beside the next label goes without one.
        if (g.length < pieces.length * 0.12 && groups.length > 2) return []
        const n = g[Math.floor((g.length - 1) * (k ? 0.62 : 0.5))]
        const read = g.reduce((sum, at) => sum + year.pieces[pieces[at]].n, 0)
        return [pin(n, String(read), dayText(year, days[k]), k ? 0.075 : p ? 0.17 : 0.115)]
      })
    }
    const say = (n: number) => {
      const c = year.pieces[pieces[n]]
      return days.length === 1 ? timeText(c.h) : dayText(year, c.d)
    }
    return [
      pin(Math.floor(last * 0.16), say(0), t`the first one`, p ? 0.17 : 0.115),
      pin(last, say(last), t`the last one`, 0.075),
    ]
  }

  return {
    id: 'win',
    lead: 0,
    depth: 1.2,
    tilt: 0.05,
    put: (pen, q: Slots) => {
      steep = p ? 5.1 : 5.4
      while (p && steep > 1.5 && above(last, hero.h * 0.075)[1] < q.text + 86) steep -= 0.15
      pen.large(0, 0, { ...hero, r: 14, ord: 5 })
      const lay = sc.layers.lo[0]
      pieces.forEach((i, n) => pen.c(i, { ...train(n), lay, uv: [0.05, 0.03, 0.955, 0.97] }))
    },
    live: (out, time, k) => {
      pieces.forEach((i, n) => {
        riffle[n] += ((under === n ? 1 : under >= 0 && Math.abs(under - n) === 1 ? 0.35 : 0) - riffle[n]) * 0.18
        const o = i * F
        out[o + Y] += Math.sin(time * 1.1 + n * 0.09) * 5 * k - riffle[n] * hero.h * 0.13
        out[o + DIM] *= 1 - riffle[n]
      })
    },
    tip: (x, y): Tip | null => {
      under = -1
      const within = (q: { x: number; y: number; z: number; w: number; h: number }, more = 0) => {
        const [cx, cy, s] = eng.project(q.x, q.y, q.z, camOf())
        return Math.abs(x - cx) < (q.w / 2) * s * 0.95 && y < cy + (q.h / 2) * s && y > cy - (q.h / 2 + more) * s
      }
      if (within({ ...hero, z: 0 })) return null
      for (let n = 0; n <= last; n++) {
        if (!within(train(n), 12)) continue
        under = n
        const c = year.pieces[pieces[n]]
        const [ax, ay] = above(n, hero.h * 0.13)
        const upTo = pieces.slice(0, n + 1).reduce((sum, i) => sum + year.pieces[i].n, 0)
        return [ax, ay - 6, `${dayText(year, c.d)}, ${timeText(c.h)}`, placeText(upTo, top.chapters)]
      }
      return null
    },
    under: url ? (
      <i className="rw-art rw-in rw-fade" data-at={0} data-len={0.001} style={{ backgroundImage: `url("${url}")` }} />
    ) : undefined,
    over: (
      <Column className={p ? 'rw-top' : 'rw-low rw-right'} z={p ? 24 : 21}>
        <Figure count={top.chapters} />
        <Heading className="rw-long">
          {plural(top.chapters, { one: `chapter of ${title}`, other: `chapters of ${title}` })}
        </Heading>
        <Say>
          <WinSay sc={sc} />
        </Say>
        <Verdict sc={sc} />
      </Column>
    ),
    pins,
    way: (_q, self: Stop) => ({
      ms: 2600,
      len: (i) => (i < all ? 0.26 : 0.34),
      delay: (i) => {
        const c = year.pieces[i]
        return c.s ? 0.12 * rnd(i) : 0.12 + (0.7 * c.ns) / Math.max(1, last)
      },
      big: (i) => (i === ix.large(sc, 0) ? 0.06 : 0),
      arc: (i) => (year.pieces[i].s ? 0 : -40),
      gone: 0.06,
      to: (i) => (i < all ? { y: h + 80 + 300 * rnd(i), o: 1 } : { x: -w * 0.3, o: 0 }),
      text: [0.6, 0.26, 0.05],
      // This page has the same picture in the background, so the race's would only shine through it.
      dom: (u) => {
        for (const n of self.back.parentElement?.querySelectorAll<HTMLElement>('[data-lead]') ?? []) {
          n.style.visibility = u > 0 ? 'hidden' : ''
        }
      },
      fn: (u, out, _lay, leg) => {
        // The bar slips behind the cover, wherever that is by now, and is dealt out from there.
        const o0 = ix.large(sc, 0) * F
        const many = Math.max(1, last)
        pieces.forEach((i, n) => {
          const o = i * F
          const g = MOVE((u - 0.03 - (0.07 * (last - n)) / many) / 0.24)
          const d = MOVE((u - 0.2 - (0.38 * n) / many) / 0.27)
          for (let k = 0; k < F; k++) {
            const end = leg.b[o + k]
            let mid = end
            if (k === X || k === Y || k === RX || k === RY || k === RZ) mid = out[o0 + k]
            else if (k === Z) mid = out[o0 + Z] - 10 - n * 0.2
            else if (k === W || k === H) mid = out[o0 + k] * 0.96
            out[o + k] = mix(mix(leg.a[o + k], mid, g), end, d)
          }
          // Right behind the cover there is nothing to see, so nothing to draw.
          if (g > 0.995 && d <= 0) out[o + O] = 0
        })
      },
    }),
  }
}

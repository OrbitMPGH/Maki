import { t } from '@lingui/core/macro'
import { Plural, Trans } from '@lingui/react/macro'
import { formatDecimal, formatNumber } from '../../../format'
import { INOUT, MOVE, mixRgb, smooth } from '../flight/math'
import type { Place } from '../flight/pieces'
import { DIM, F, O, RZ, X, Y, copyPiece, set } from '../flight/pieces'
import type { Scene, Slots, StopDef } from '../scene'
import { EXTRA, ix } from '../scene'
import { Column, Figure, Heading, Say } from '../words'

/** The reader's scores on a wire: the wire is where everyone else is. What they liked more stands on it, what they liked less hangs from it. */

const MOST = 14
const MOST_UPRIGHT = 9

interface Wire {
  x0: number
  step: number
  y: number
  /** Pixels per point. */
  per: number
}

export function scoresStop(sc: Scene): StopDef {
  const { w, h, p, year, pal } = sc
  const all = year.scores
  const below = all.filter((s) => s.diff < 0).length
  const above = all.filter((s) => s.diff > 0).length
  const harsh = below >= above
  const same = below + above === 0
  // Upright there is room for one side of the wire only, so it is the one the words are about.
  const seen = p && !same ? all.filter((s) => (harsh ? s.diff < 0 : s.diff > 0)) : all
  const farthest = [...seen].sort((a, b) => Math.abs(b.diff) - Math.abs(a.diff))
  const most = p ? MOST_UPRIGHT : MOST
  // With more scores than fit, the side the words are about still gets its share of the wire.
  const major = farthest.filter((s) => (harsh ? s.diff < 0 : s.diff > 0))
  const room = Math.max(Math.ceil(most / 2), Math.round((most * major.length) / Math.max(1, seen.length)))
  const kept = new Set(major.slice(0, room))
  for (const s of farthest) if (kept.size < most) kept.add(s)
  const list = [...kept].sort((a, b) => b.diff - a.diff)
  const n = list.length
  /** The largest difference: it comes last, and alone. */
  const star = harsh ? n - 1 : 0
  const best = Math.max(0, ...list.map((s) => s.diff))
  const worst = Math.max(0, ...list.map((s) => -s.diff))
  const ups = list.some((s) => s.diff >= 0)
  const downs = list.some((s) => s.diff < 0)

  const wide = p ? w - 16 : w * 0.92
  const cw = Math.min((wide / Math.max(n, 6)) * 0.8, h * (p ? 0.09 : 0.105))
  const ch = cw * 1.5
  let g: Wire = { x0: 0, step: 1, y: h / 2, per: 1 }

  /** Room for the words first, then as much for every point as is left. */
  const layout = (q: Slots): Wire => {
    const head = p ? q.text + 46 : 86
    const foot = h - (p ? 40 : 62)
    const words = p ? undefined : q.at.words
    const wordsTop = words ? words.y - words.h / 2 : h
    const wordsEnd = words ? words.x + words.w / 2 : 0
    const full = (foot - head - ch * (+ups + +downs)) / Math.max(0.5, best + worst)
    let per = Math.min(h * 0.16, full)
    let y: number
    if (p) y = harsh ? head : foot - 26
    else if (harsh) y = Math.min(wordsTop - 40, Math.max(head + (ups ? ch + best * per : 0), h * 0.37))
    else y = Math.min(foot - (downs ? ch + worst * per : 30), wordsTop - 84)
    if (ups && best) per = Math.min(per, (y - head - ch) / best)
    if (downs && worst) per = Math.min(per, (foot - y - ch) / worst)
    per = Math.max(per, 4)

    const spread = (from: number): Wire => {
      const room = Math.min(p ? w - 8 - from : w * 0.965 - from, (cw / 0.8) * n * 1.5)
      return { x0: p ? (w - room) / 2 : w * 0.965 - room, step: room / n, y, per }
    }
    const wire = spread(p ? 8 : w * 0.045)
    // What hangs over the words may not reach them.
    let fits = per
    list.forEach((s, j) => {
      if (s.diff >= 0 || wire.x0 + (j + 0.5) * wire.step - cw / 2 > wordsEnd + 20) return
      fits = Math.min(fits, (wordsTop - 40 - y - ch) / -s.diff)
    })
    if (p || fits >= per * 0.75) return { ...wire, per: Math.max(4, Math.min(per, fits)) }
    return spread(wordsEnd + 40)
  }

  const px = (j: number) => g.x0 + (j + 0.5) * g.step
  const dipAt = (j: number, dip: number) => dip * Math.exp(-(((j - star) / 1.7) ** 2))
  const side = (j: number) => (list[j].diff < 0 ? 1 : -1)
  const cover = (j: number, e: number, dip = 0, k = 1) => ({
    x: px(j),
    y: g.y + dipAt(j, dip) + side(j) * (Math.abs(list[j].diff) * g.per * e + (ch / 2) * k),
    z: 0,
    w: cw,
    h: ch,
    r: cw * 0.06,
    rx: 0,
    ry: 0,
    rz: 0,
    ord: 3,
    dim: 0,
    o: 1,
  })
  const string = (j: number, e: number, dip = 0): Place => {
    const l = Math.max(0, Math.abs(list[j].diff) * g.per * e)
    return { x: px(j), y: g.y + dipAt(j, dip) + (side(j) * l) / 2, w: p ? 2.5 : 3.5, h: Math.max(0.1, l), o: l > 0 ? 1 : 0, rz: 0 }
  }
  const wires = n + 2
  const wire = (k: number, dip = 0): Place => {
    const j = k - 1
    const a = dipAt(j - 0.5, dip)
    const b = dipAt(j + 0.5, dip)
    return { x: px(j), y: g.y + (a + b) / 2, w: Math.hypot(g.step, b - a) + 1.5, h: 3, rz: Math.atan2(b - a, g.step) }
  }

  // Small differences go first, all together; the larger ones after each other, and the largest on its own.
  const large = list.map((_, j) => j).filter((j) => j !== star && Math.abs(list[j].diff) > 0.5)
  large.sort((a, b) => Math.abs(list[a].diff) - Math.abs(list[b].diff))
  const starts = (j: number) => {
    if (j === star) return 0.66
    const at = large.indexOf(j)
    return at < 0 ? 0.35 : 0.4 + (0.18 * at) / Math.max(1, large.length - 1)
  }
  /** A fall: slow at first, a little too far, and back. */
  const fall = (j: number, u: number) => {
    const x = (u - starts(j)) / (j === star ? 0.2 : 0.16)
    return x <= 0 ? 0 : x >= 1 ? 1 : 1 - Math.exp(-6 * x) * (Math.cos(9.5 * x) + 0.63 * Math.sin(9.5 * x)) * (1 - x * x)
  }
  const small = (j: number) => ix.small(sc, list[j].s)
  const cord = (j: number) => ix.extra(sc, EXTRA.strings + j)
  const stood = new Set(year.finished)

  return {
    id: 'scores',
    depth: 0.6,
    tilt: 0.04,
    put: (pen, q) => {
      g = layout(q)
      const soft = mixRgb(pal.bg, pal.ink, 0.5)
      list.forEach((s, j) => {
        pen.small(s.s, cover(j, 1))
        pen.extra(EXTRA.strings + j, { ...string(j, 1), r: 0, ord: 1, fill: (s.diff < 0) === harsh ? pal.brand : soft })
      })
      const line = mixRgb(pal.bg, pal.ink, 0.78)
      for (let k = 0; k < wires; k++) pen.extra(EXTRA.wire + k, { ...wire(k), r: 0, ord: 2, fill: line })
    },
    live: (out, time, k) => {
      list.forEach((s, j) => {
        if (s.diff >= 0) return
        const a = Math.sin(time * 1.15 + j * 1.3) * 0.022 * k
        const l = -s.diff * g.per
        const o = small(j) * F
        const c = cord(j) * F
        out[o + X] -= a * (l + ch / 2)
        out[o + RZ] += a
        out[c + X] -= (a * l) / 2
        out[c + RZ] += a
      })
    },
    tip: (x, y) => {
      const j = list.findIndex((_, at) => Math.abs(x - px(at)) < g.step / 2 && Math.abs(y - cover(at, 1).y) < ch * 0.6)
      if (j < 0) return null
      const mine = formatDecimal(list[j].mine)
      const theirs = formatDecimal(list[j].theirs)
      return [
        px(j),
        cover(j, 1).y - ch / 2 - (list[j].diff < 0 ? 8 : 40),
        year.series[list[j].s].title,
        t`You ${mine}, everyone else ${theirs}`,
      ]
    },
    over: (
      <Column className={p ? 'rw-top' : 'rw-low rw-under'} z={p ? 28 : 30}>
        <div data-slot="words">
          <Figure>{formatNumber(same ? all.length : harsh ? below : above)}</Figure>
          <Heading>
            {same ? (
              <Plural value={all.length} one="score exactly like everyone else’s" other="scores exactly like everyone else’s" />
            ) : harsh ? (
              <Plural
                value={all.length}
                one="of your # score was below everyone else’s"
                other="of your # scores were below everyone else’s"
              />
            ) : (
              <Plural
                value={all.length}
                one="of your # score was above everyone else’s"
                other="of your # scores were above everyone else’s"
              />
            )}
          </Heading>
          <Say>
            {same ? <Trans>Suspicious.</Trans> : harsh ? <Trans>Tough crowd of one.</Trans> : <Trans>You are easy to please.</Trans>}
          </Say>
        </div>
      </Column>
    ),
    pins: () => {
      const pins = list.flatMap((s, j) => {
        const c = cover(j, 1)
        const up = s.diff >= 0
        return [
          {
            x: px(j),
            y: up ? c.y - ch / 2 : c.y + ch / 2,
            title: formatDecimal(s.mine),
            cls: `rw-score rw-fade ${up ? '' : 'rw-below'} ${up !== harsh ? 'rw-mine' : ''}`,
            at: Math.min(0.9, starts(j) + (j === star ? 0.14 : 0.1)),
          },
          {
            x: px(j),
            y: up ? g.y + 3 : g.y - 1,
            title: formatDecimal(s.theirs),
            cls: `rw-crowd rw-fade ${up ? 'rw-below' : ''}`,
            at: starts(j) + 0.05,
          },
        ]
      })
      if (!n) return pins
      const c = cover(star, 1)
      const at = px(star)
      const crowd = { text: t`everyone else`, at: starts(star) + 0.05 }
      const you = { text: t`you`, at: 0.84 }
      if (harsh) {
        return [
          ...pins,
          { x: at + g.step * (p ? 0.5 : 0.42), y: g.y - (p ? 24 : 34), ...crowd, cls: 'rw-r rw-who rw-fade' },
          { x: at - cw * (p ? 0.3 : 0.24), y: c.y + ch / 2 + (p ? 30 : 38), ...you, cls: 'rw-r rw-who rw-fade' },
        ]
      }
      return [
        ...pins,
        { x: at - g.step * (p ? 0.5 : 0.42), y: g.y + (p ? 44 : 54), ...crowd, cls: 'rw-l rw-who rw-fade' },
        { x: at + cw * (p ? 0.4 : 0.34), y: c.y - ch / 2 - (p ? 8 : 12), ...you, cls: 'rw-l rw-who rw-fade' },
      ]
    },
    way: {
      ms: 4600,
      len: 0.24,
      wipe: 'down',
      wipeAt: [0, 0.2],
      gone: 0.06,
      text: [0.84, 0.15, 0.01],
      camEase: (u) => INOUT(u / 0.3),
      big: () => 0,
      to: (_i, a, o) => ({ y: a[o + Y] + h * 0.9, o: 0 }),
      fn: (u, out, lay, leg) => {
        // All on the wire first, then each goes to its place.
        const x = (u - starts(star)) / 0.2
        const dip = x > 0 && u < 1 ? h * 0.045 * Math.exp(-3 * x) * Math.sin(x * 8) * (harsh ? 1 : -0.6) : 0
        list.forEach((s, j) => {
          const i = small(j)
          const o = i * F
          const up = MOVE((u - 0.02 - j * 0.006) / 0.24)
          const e = fall(j, u)
          const c = cover(j, e, dip, MOVE((u - starts(j)) / 0.085))
          copyPiece(out, leg.a, i)
          out[o + O] = 1
          out[o + DIM] = 0
          // The finished ones still stand there from the page before and come along; the others rise from below.
          if (!leg.a[o + O] || !stood.has(s.s)) set(out, i, { ...c, y: h + ch, z: 0, rx: 0, ry: 0, rz: 0 })
          set(out, i, c, up)
          lay[i] = leg.lb[i]
          const since = u - starts(j)
          if (e > 0 && u < 1) out[o + RZ] += Math.sin(since * 60) * 0.1 * Math.exp(-since * 16)
          const l = cord(j)
          set(out, l, string(j, e, dip))
        })
        for (let k = 0; k < wires; k++) {
          set(out, ix.extra(sc, EXTRA.wire + k), { ...wire(k, dip), o: smooth(0.1 + k * 0.012, 0.16 + k * 0.012, u) })
        }
      },
    },
  }
}

import type { CSSProperties } from 'react'
import { useId } from 'react'
import { Trans } from '@lingui/react/macro'
import { clamp, rnd } from '../flight/math'
import type { Place } from '../flight/pieces'
import { O, Y, set } from '../flight/pieces'
import type { Scene, Slots, StopDef } from '../scene'
import { EXTRA, chaptersOf, drift, ix } from '../scene'
import { useUi } from '../ui'
import { Column, Title } from '../words'
import { wallAt } from '../window'
import type { RewindYear } from '../year'
import { hangWall } from './year'

/** A guess before the race gives it away: the four most read series as posters, and a click on one goes on. */

/** The four, in an order that does not say who won. */
export const picksOf = (year: RewindYear): number[] =>
  [0, 1, 2, 3].sort((a, b) => rnd(year.chapters + a * 17) - rnd(year.chapters + b * 17))

/** How long the pick is looked at before the page goes on. */
const LOOK = 620
/** The wall behind the posters: how far away, and how far it leans. */
const AWAY = { z: -1500, size: 0.8, lean: 0.12, dim: 0.82 }

const slotOf = (j: number) => `pick${j}`
const comesIn = (j: number) => 0.42 + j * 0.09

function GuessWords({ sc, picks, cover, light }: { sc: Scene; picks: number[]; cover: number; light: (j: number) => void }) {
  const guess = useUi(sc.ui, (s) => s.guess)
  const id = useId()
  return (
    <Column className="rw-mid rw-guess" z={sc.p ? 11 : 9.4}>
      <div id={id}>
        <Title at={0.5} len={0.28}>
          <Trans>Which one did you read most?</Trans>
        </Title>
      </div>
      <div className="rw-four" role="group" aria-labelledby={id} style={{ '--cover': `${cover}px` } as CSSProperties}>
        {picks.map((s, j) => (
          <button
            key={s}
            type="button"
            className="rw-pick rw-in rw-fade"
            data-slot={slotOf(j)}
            data-at={comesIn(j) + 0.16}
            data-len={0.2}
            aria-pressed={guess === s}
            onClick={() => sc.here()?.press?.(String(j))}
            onPointerEnter={(e) => e.pointerType === 'mouse' && light(j)}
            onPointerLeave={() => light(-1)}
            onFocus={(e) => e.currentTarget.matches(':focus-visible') && light(j)}
            onBlur={() => light(-1)}
          >
            <span>{sc.year.series[s].title}</span>
          </button>
        ))}
      </div>
    </Column>
  )
}

export function guessStop(sc: Scene): StopDef {
  const { w, h, p, u, ui } = sc
  const all = chaptersOf(sc)
  const picks = picksOf(sc.year)
  const night = ix.extra(sc, EXTRA.night)
  const piece = (j: number) => ix.small(sc, picks[j])
  const dealt = new Map(picks.map((_, j) => [piece(j), j]))
  const key = (j: number) => `g${j}`
  // What is left of the height once the question and the titles have theirs.
  const cover = Math.floor(
    p ? Math.min(w * 0.37, h * 0.205, (h - 262) / 3) : Math.min(w * 0.2, h * 0.37, (h - 106 - clamp(9.4 * u, 39, 144) - 5 * u) / 1.5),
  )

  let slots: Slots['at'] = {}
  const seat = (j: number) => {
    const k = sc.warm.get(key(j)) ?? 0
    const any = Math.max(...picks.map((_, at) => sc.warm.get(key(at)) ?? 0))
    const q = slots[slotOf(j)] ?? { x: w / 2, y: h / 2, w: cover, h: cover * 1.5 }
    // It grows upwards: its title stands right below.
    const grow = 1 + 0.07 * k
    return {
      x: q.x,
      y: q.y - ((grow - 1) * q.h) / 2,
      w: q.w * grow,
      h: q.h * grow,
      z: 0,
      // The outer ones turn towards the middle.
      ry: p ? 0 : (j - 1.5) * -0.16,
      rx: 0,
      rz: 0,
      r: 10,
      dim: 0.55 * (any - k),
      ord: 4 + k * 0.1,
      o: 1,
    }
  }
  const far = (spot: number): Place => {
    const q = wallAt(sc, spot)
    const x = (q.x - w / 2) * AWAY.size
    const y = (q.y - h / 2) * AWAY.size
    const cos = Math.cos(AWAY.lean)
    const sin = Math.sin(AWAY.lean)
    return {
      x: w / 2 + x * cos - y * sin,
      y: h / 2 + x * sin + y * cos,
      z: AWAY.z,
      w: q.w * AWAY.size,
      h: q.h * AWAY.size,
      r: q.r * AWAY.size,
      rz: AWAY.lean,
      dim: AWAY.dim,
    }
  }

  // The one that was picked stays lit, unless another one is pointed at.
  let pointed = -1
  let going = false
  const light = (j: number) => {
    pointed = j
    const lit = j < 0 ? picks.indexOf(ui.state.guess) : j
    picks.forEach((_, at) => sc.want.set(key(at), Number(at === lit)))
    sc.wake()
  }

  return {
    id: 'guess',
    cam: { fog: 0.05 },
    put: (pen, q) => {
      slots = q.at
      hangWall(sc, far)?.(pen, q)
      picks.forEach((s, j) => pen.small(s, seat(j)))
    },
    pose: (out) => picks.forEach((_, j) => set(out, piece(j), seat(j))),
    live: (out, time, k) => drift(sc, out, time, k),
    press: (what) => {
      const j = Number(what)
      ui.set({ guess: picks[j] })
      light(j)
      if (going) return
      going = true
      setTimeout(() => {
        // Whoever has gone on by hand in the meantime is not pushed any further.
        if (going && sc.here()?.id === 'guess') sc.next()
        going = false
      }, LOOK)
    },
    reset: () => {
      going = false
      if (pointed >= 0) light(-1)
    },
    over: <GuessWords sc={sc} picks={picks} cover={cover} light={light} />,
    way: {
      ms: 2100,
      len: (i) => (dealt.has(i) ? 0.36 : 0.5),
      wipe: 'down',
      wipeAt: [0.06, 0.5],
      gone: 0.12,
      delay: (i) => 0.55 * rnd(i),
      big: (i) => {
        const j = dealt.get(i)
        return j === undefined ? 0.35 + 0.3 * rnd(i) : (comesIn(j) - 0.12) / 0.64
      },
      arc: (i) => (i < all ? 300 * rnd(i + 4) : 0),
      from: (i, b, o) => (dealt.has(i) ? { y: b[o + Y] + h * 1.1, rz: 0.22, o: 1 } : { z: AWAY.z - 900 * rnd(i), o: 0 }),
      to: (i, a, o) => (i === night ? {} : { y: a[o + Y] + h * 1.6, o: a[o + O] }),
      text: [0.5, 0.28, 0.08],
    },
  }
}

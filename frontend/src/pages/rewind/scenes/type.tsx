import type { CSSProperties } from 'react'
import type { MessageDescriptor } from '@lingui/core'
import { i18n } from '@lingui/core'
import { msg } from '@lingui/core/macro'
import { Trans as Marked } from '@lingui/react'
import { Plural, Trans } from '@lingui/react/macro'
import type { Camera } from '../flight/camera'
import { MOVE, clamp, mix, rnd } from '../flight/math'
import { DIM, F, Y, Z } from '../flight/pieces'
import type { Scene, StopDef } from '../scene'
import { EXTRA, chaptersOf, clock, drift, isFiller, ix, run } from '../scene'
import { useUi } from '../ui'
import type { Habit, Pace, TimeOfDay } from '../year'
import { BINGE } from '../year'
import { Column, Scrim, Swap, Title } from '../words'
import { hangWall } from './year'

/** The reader type, and three scales it is made of. Each lights the chapters that put its dot where it is. */

/** The marked words are the ones in the accent colour. */
const NAMES: Record<TimeOfDay, Record<Pace, MessageDescriptor>> = {
  night: {
    binge: msg`<0>The sleepless</0> binge reader`,
    steady: msg`<0>The sleepless</0> regular`,
    sometimes: msg`<0>The midnight</0> snacker`,
  },
  early: {
    binge: msg`<0>The early</0> binge reader`,
    steady: msg`<0>The reliable</0> early bird`,
    sometimes: msg`<0>The occasional</0> early bird`,
  },
  day: {
    binge: msg`<0>The daylight</0> binge reader`,
    steady: msg`<0>The daytime</0> regular`,
    sometimes: msg`<0>The long lunch</0> reader`,
  },
  evening: {
    binge: msg`<0>The after-dinner</0> binge reader`,
    steady: msg`<0>The evening</0> regular`,
    sometimes: msg`<0>The now and then</0> evening reader`,
  },
}

const nameOf = (sc: Pick<Scene, 'year'>) => NAMES[sc.year.time][sc.year.pace]
/** The name without its marks, for the card: the marked words, and the rest. */
export function readerType(sc: Pick<Scene, 'year'>): string {
  return i18n._(nameOf(sc)).replace(/<\/?0>/g, '')
}

function Ends({ id }: { id: Habit['id'] }) {
  return (
    <>
      <span>
        {id === 'time' ? <Trans>Daylight</Trans> : id === 'pace' ? <Trans>A chapter or two</Trans> : <Trans>Finishes</Trans>}
      </span>
      <span>
        {id === 'time' ? <Trans>After dark</Trans> : id === 'pace' ? <Trans>All in one go</Trans> : <Trans>Moves on</Trans>}
      </span>
    </>
  )
}

function Lit({ id, right, chapters: n }: Habit) {
  if (id === 'time') {
    return right ? (
      <Plural value={n} one="# chapter after dark." other="# chapters after dark." />
    ) : (
      <Plural value={n} one="# chapter in daylight." other="# chapters in daylight." />
    )
  }
  if (id === 'pace') {
    return right ? (
      <Plural value={n} one={`# chapter on days of ${BINGE} or more.`} other={`# chapters on days of ${BINGE} or more.`} />
    ) : (
      <Plural value={n} one={`# chapter on days of fewer than ${BINGE}.`} other={`# chapters on days of fewer than ${BINGE}.`} />
    )
  }
  return right ? (
    <Plural value={n} one="# chapter of series you never finished." other="# chapters of series you never finished." />
  ) : (
    <Plural value={n} one="# chapter of series you finished." other="# chapters of series you finished." />
  )
}

function TypeWords({ sc }: { sc: Scene }) {
  const at = useUi(sc.ui, (s) => s.habit)
  const { habits } = sc.year
  const name = nameOf(sc)
  return (
    <Column className={sc.p ? 'rw-top' : 'rw-east'} z={sc.p ? 12.5 : 10.4}>
      <Title at={0.5} len={0.24}>
        <Marked id={name.id} message={name.message} components={{ 0: <em /> }} />
      </Title>
      <p className="rw-say rw-in" data-at={0.66} aria-live="polite">
        <Swap id={at}>
          <Lit {...habits[at]} />
        </Swap>
      </p>
      <div className="rw-scales">
        {habits.map((q, k) => (
          <button
            key={q.id}
            type="button"
            className="rw-in"
            data-at={0.68 + k * 0.06}
            data-len={0.18}
            data-scale={k}
            aria-pressed={k === at}
            style={{ '--pn': q.at.toFixed(3) } as CSSProperties}
            onClick={() => sc.here()?.press?.(String(k))}
          >
            <Ends id={q.id} />
            <i />
          </button>
        ))}
      </div>
    </Column>
  )
}

export function typeStop(sc: Scene): StopDef {
  const { w, h, p, year, ui } = sc
  const all = chaptersOf(sc)
  const { habits } = year
  const from = Float32Array.from(habits[ui.state.habit].lit)
  let to = habits[ui.state.habit].lit
  const litAt = (i: number) => {
    const k = clock(sc, 'habit')
    return k >= 1 ? to[i] : mix(from[i], to[i], MOVE((k - rnd(i + 21) * 0.45) / 0.55))
  }
  const relief = (k: number) => ({ dim: 0.8 * (1 - k), z: mix(-70, 90, k) })

  // What is beside the words comes first, and never before the dark has come that far.
  const lit = (b: Float32Array, o: number) => {
    const near = clamp(Math.hypot(b[o] - w * (p ? 0.5 : 0.32), b[o + Y] - h * (p ? 0.78 : 0.5)) / (Math.max(w, h) * 1.4), 0, 0.72)
    return (0.05 + 0.11 * clamp(mix(0.5, b[o + Y] / h, 0.6), 0, 1) + 0.3 * near) / 0.54
  }
  const ninja = ix.extra(sc, EXTRA.ninja)
  const cam: Partial<Camera> = p
    ? { rx: -0.2, ry: 0.16, rz: 0.12, x: -w * 0.03, y: h * 0.16, z: 60, fog: 0.3, near: 300 }
    : { rx: -0.16, ry: 0.42, rz: 0.09, x: -w * 0.04, y: -h * 0.02, z: 520, fog: 0.28, near: 500 }
  let scales: HTMLElement[] = []
  return {
    id: 'type',
    cam,
    put: hangWall(sc, (spot) =>
      spot < all ? relief(to[spot]) : spot === all ? undefined : { dim: 0.88, z: -70 },
    ),
    live: (out, time, k) => drift(sc, out, time, k),
    pose: (out) => {
      for (let i = 0; i < all; i++) {
        const q = relief(litAt(i))
        out[i * F + DIM] = q.dim
        out[i * F + Z] = q.z
      }
    },
    press: (what) => {
      const k = Number(what)
      if (k === ui.state.habit) return
      for (let i = 0; i < all; i++) from[i] = litAt(i)
      to = habits[k].lit
      ui.set({ habit: k })
      run(sc, 'habit', 900)
      sc.wake()
    },
    over: (
      <>
        <Scrim kind={p ? 'rw-side rw-far' : 'rw-right'} at={0.25} len={0.3} />
        <TypeWords sc={sc} />
      </>
    ),
    way: (_q, self) => ({
      ms: 2600,
      wipe: 'down',
      wipeAt: [0.02, 0.28],
      gone: 0.07,
      len: (i) => (i < all || i === ninja || isFiller(sc, i) ? 0.46 : 0.22),
      delay: (_i, _a, b, o) => lit(b, o),
      big: (i, _a, b, o) => (i === ninja || isFiller(sc, i) ? lit(b, o) : 0.02),
      arc: (i) => 200 * rnd(i),
      from: (i) => ({ z: -480 - 620 * rnd(i), o: 0 }),
      to: (_i, a, o) => ({ y: a[o + Y] + h * 1.1, o: 0 }),
      text: [0.6, 0.26, 0.05],
      dom: (u) => {
        if (!scales.length) scales = [...self.el.querySelectorAll<HTMLElement>('[data-scale]')]
        scales.forEach((n, k) => n.style.setProperty('--g', MOVE((u - 0.68 - k * 0.06) / 0.2).toFixed(3)))
      },
    }),
  }
}

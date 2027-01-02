import type { CSSProperties } from 'react'
import { useReducer } from 'react'
import { t } from '@lingui/core/macro'
import { Trans } from '@lingui/react/macro'
import { IconDownload } from '../../../lib/icons'
import type { CardPlan, Sticker } from '../card'
import { cellUv, inRing, planCard } from '../card'
import type { Camera } from '../flight/camera'
import { camOf } from '../flight/camera'
import { INOUT, MOVE, OUT, TAU, clamp, mix, mixRgb, rnd, smooth } from '../flight/math'
import type { Place } from '../flight/pieces'
import {
  DIM, F, H, INK, O, ORD, R, RX, RY, RZ, Shot, U0, U1, V0, V1, W, X, Y, Z,
} from '../flight/pieces'
import type { Scene, StopDef, Tip } from '../scene'
import { EXTRA, chaptersOf, isFiller, ix, largeLayer, pieceCount } from '../scene'
import { dayText, hourText } from '../texts'
import { useUi } from '../ui'
import { Action, Actions, Column, Say, Swap, Title } from '../words'

/** The card to keep. The whole year lands on it chapter by chapter; it turns over, its stickers move, and it can be saved. */

interface Sheet {
  x: number
  y: number
  w: number
  h: number
}

const plans = new WeakMap<Scene, CardPlan>()
export function planOf(sc: Scene): CardPlan {
  let plan = plans.get(sc)
  if (!plan) {
    plan = planCard(sc.year)
    plans.set(sc, plan)
  }
  return plan
}

/** Everything that makes the card, on a sheet of any size. `flat`: nothing stands off it, for the saved picture. */
function cardShot(sc: Scene, C: Sheet, flat = false): Shot {
  const { year, layers, pal, ui } = sc
  const plan = planOf(sc)
  const shot = new Shot(pieceCount(year, sc.wall))
  const at = (u: number, v: number, lift = 0) => ({ x: C.x + (u - 0.5) * C.w, y: C.y + (v - 0.625) * C.w, z: flat ? 0 : lift * C.w })
  const whole = { ...at(0.5, 0.625), w: C.w, h: C.h, r: flat ? 0 : C.w * 0.03, uv: [0, 0, 1, 1] as const, ord: 1 }
  shot.put(ix.extra(sc, EXTRA.card), whole, layers.cardFront)
  shot.put(ix.extra(sc, EXTRA.cardBack), { ...whole, o: 0 }, layers.cardBack)
  const plain = mixRgb(pal.deep, pal.brand, 0.4)
  for (const c of year.pieces) {
    const q = inRing(plan, c.i)
    shot.put(
      c.i,
      {
        ...at(q.u, q.v, 0.004),
        w: q.w * C.w,
        h: q.h * C.w,
        rz: q.rz,
        r: 1,
        ord: 2,
        // The card gets shown around, so series for adults only are plain on it.
        fill: year.series[c.s].shareable ? undefined : plain,
      },
      layers.lo[c.s],
    )
  }
  for (const q of plan.covers) {
    shot.put(
      ix.small(sc, q.s),
      { ...at(q.u, q.v, q.lift), w: q.w * C.w, h: q.w * 1.5 * C.w, rz: q.rz, r: 0.014 * C.w, ord: 3 },
      largeLayer(sc, q.s),
    )
  }
  plan.stickers.forEach((q, n) => {
    const [x, y] = ui.moved[n] ?? [0, 0]
    shot.put(
      ix.extra(sc, EXTRA.stickers + n),
      {
        ...at(q.u + x, q.v + y, 0.045),
        w: q.w * C.w,
        h: q.h * C.w,
        r: (q.w === q.h ? q.w / 2 : 0.034) * C.w,
        rz: q.rz,
        ord: 4,
        uv: cellUv(n, q.h / q.w),
      },
      layers.stickers,
    )
  })
  return shot
}

/** The side that shows, drawn once more at 1080 by 1350 by the same engine. */
function cardPicture(sc: Scene): HTMLCanvasElement {
  const shot = cardShot(sc, { x: 540, y: 675, w: 1080, h: 1350 }, true)
  if (sc.ui.state.flipped) {
    for (let o = O; o < shot.a.length; o += F) shot.a[o] = 0
    shot.a[ix.extra(sc, EXTRA.cardBack) * F + O] = 1
  }
  const picture = sc.eng.still(1080, 1350, shot.a, shot.lay, camOf(), sc.shade)
  sc.wake()
  if (!sc.eng.drawing) throw new Error('The graphics context is lost')
  return picture
}

async function save(sc: Scene): Promise<void> {
  const { ui } = sc
  if (ui.state.saved === 'busy') return
  ui.set({ saved: 'busy' })
  try {
    const blob = await new Promise<Blob | null>((done) => cardPicture(sc).toBlob(done, 'image/png'))
    if (!blob) throw new Error('No picture')
    const url = URL.createObjectURL(blob)
    const a = document.createElement('a')
    a.href = url
    a.download = `maki-rewind-${sc.year.year}.png`
    a.click()
    setTimeout(() => URL.revokeObjectURL(url), 10_000)
    ui.set({ saved: 'done' })
  } catch {
    ui.set({ saved: 'failed' })
  }
  setTimeout(() => ui.set({ saved: 'idle' }), 2600)
}

function SaveButton({ sc }: { sc: Scene }) {
  const saved = useUi(sc.ui, (s) => s.saved)
  return (
    <Action main disabled={saved === 'busy'} onClick={() => void save(sc)}>
      <IconDownload size={20} />
      <span aria-live="polite">
        {saved === 'done' ? (
          <Trans>Saved</Trans>
        ) : saved === 'failed' ? (
          <Trans>Could not save</Trans>
        ) : sc.p ? (
          <Trans>Save</Trans>
        ) : (
          <Trans>Save picture</Trans>
        )}
      </span>
    </Action>
  )
}

function CardWords({ sc, width, onFlip }: { sc: Scene; width?: number; onFlip: () => void }) {
  const flipped = useUi(sc.ui, (s) => s.flipped)
  return (
    <Column className={sc.p ? 'rw-top' : undefined} z={sc.p ? 10.5 : 12.4} style={{ width }}>
      <Title>
        <Trans>Yours to keep</Trans>
      </Title>
      <Say>
        <Swap id={String(flipped)}>
          {flipped ? <Trans>Every number of your year.</Trans> : <Trans>Put the stickers where you like.</Trans>}
        </Swap>
      </Say>
      <Actions>
        <SaveButton sc={sc} />
        <Action onClick={onFlip}>{flipped ? <Trans>Front side</Trans> : <Trans>Back side</Trans>}</Action>
        <Action onClick={sc.next}>
          <Trans>Done</Trans>
        </Action>
      </Actions>
    </Column>
  )
}

const ARROWS: Partial<Record<string, [number, number]>> = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] }

/** The stickers are part of the picture. For the keyboard each has a button over it, which the arrow keys move. */
function StickerKeys({ sc, stickers, box, onMove }: { sc: Scene; stickers: Sticker[]; box: (n: number) => CSSProperties; onMove: (n: number, dx: number, dy: number) => void }) {
  const flipped = useUi(sc.ui, (s) => s.flipped)
  const [, look] = useReducer((n: number) => n + 1, 0)
  if (flipped) return null
  return (
    <div role="group" aria-label={t`Stickers`}>
      {stickers.map((s, n) => {
        const name = s.ninja ? 'Maki' : `${s.big} ${s.text}`
        return (
          <button
            key={n}
            type="button"
            className="rw-sticker"
            style={box(n)}
            aria-label={t`Move the sticker ${name} with the arrow keys`}
            // A pointer may have moved it since.
            onFocus={look}
            onKeyDown={(e) => {
              const way = ARROWS[e.key]
              if (!way) return
              e.preventDefault()
              e.stopPropagation()
              onMove(n, way[0], way[1])
              look()
            }}
          />
        )
      })}
    </div>
  )
}

const late = (start: number, len: number) => clamp(start / (1 - len), 0, 1)

export function keepStop(sc: Scene): StopDef {
  const { w, h, p, year, layers, ui, eng, shade } = sc
  const all = chaptersOf(sc)
  const plan = planOf(sc)
  const { stickers } = plan
  const ch = p ? Math.min(h * 0.585, w * 1.14) : Math.min(h * 0.9, w * 0.62)
  const cw = ch * 0.8
  const C: Sheet = { w: cw, h: ch, x: p ? w * 0.5 : w - cw / 2 - w * 0.085, y: p ? Math.min(h * 0.615, h - ch / 2 - h * 0.02) : h * 0.505 }
  const cam: Partial<Camera> = { px: C.x - w / 2, py: C.y - h / 2, ry: p ? 0 : -0.13, rx: 0.02 }
  const front = ix.extra(sc, EXTRA.card)
  const back = ix.extra(sc, EXTRA.cardBack)
  const sticker = (n: number) => ix.extra(sc, EXTRA.stickers + n)
  const covers = plan.covers.map((q) => ix.small(sc, q.s))
  const rides = [front, ...stickers.map((_, n) => sticker(n)), ...covers]
  const seenFrom = { ...camOf(cam) }
  let held = -1

  const flip = () => {
    const flipped = !ui.state.flipped
    ui.set({ flipped })
    sc.want.set('flip', Number(flipped))
    sc.wake()
  }

  /** Everything on the card turns with it, and steps back while it does, so its near side stays inside the screen. */
  const turn = (out: Float32Array, a: number) => {
    const c = Math.cos(a)
    const s = Math.sin(a)
    const near = -Math.abs(s) * C.w * 0.42
    const one = (i: number) => {
      const o = i * F
      const x = out[o + X] - C.x
      const z = out[o + Z]
      out[o + X] = C.x + x * c + z * s
      out[o + Z] = z * c - x * s + near
      out[o + RY] += a
      if (c < 0) out[o + O] = 0
    }
    for (let i = 0; i < all; i++) one(i)
    for (const i of rides) one(i)
    const b = back * F
    out[b + X] = C.x
    out[b + Z] = near
    out[b + RY] = a + Math.PI
    out[b + O] = c < 0 ? 1 : 0
  }

  /** Which place on the card is under a place on the screen. The card is seen at an angle, so it is searched for. */
  const point = (mx: number, my: number): [u: number, v: number] => {
    let u = 0.5
    let v = 0.625
    const on = (a: number, b: number) => eng.project(C.x + (a - 0.5) * C.w, C.y + (b - 0.625) * C.w, 0, seenFrom)
    for (let k = 0; k < 4; k++) {
      const o = on(u, v)
      const a = on(u + 0.01, v)
      const b = on(u, v + 0.01)
      const [ax, ay, bx, by] = [a[0] - o[0], a[1] - o[1], b[0] - o[0], b[1] - o[1]]
      const d = ax * by - ay * bx
      const [x, y] = [mx - o[0], my - o[1]]
      u += (0.01 * (x * by - y * bx)) / d
      v += (0.01 * (ax * y - ay * x)) / d
    }
    return [u, v]
  }
  const within = ([u, v]: [number, number]) => u > 0 && u < 1 && v > 0 && v < 1.25
  const stickerAt = (x: number, y: number): number => {
    if (ui.state.flipped) return -1
    const [u, v] = point(x, y)
    for (let n = stickers.length - 1; n >= 0; n--) {
      const s = stickers[n]
      const [a, b] = ui.moved[n] ?? [0, 0]
      if (Math.abs(u - s.u - a) < s.w * 0.56 && Math.abs(v - s.v - b) < s.h * 0.62) return n
    }
    return -1
  }

  /** Moves a sticker as far as asked, but never off the card. */
  const stick = (n: number, x: number, y: number) => {
    const s = stickers[n]
    const mx = s.w * 0.45
    const my = s.h * 0.45
    ui.moved[n] = [clamp(x, mx - s.u, 1 - mx - s.u), clamp(y, my - s.v, 1.25 - my - s.v)]
    sc.wake()
  }

  /** The chapters leave the wall as a swarm around the card and dive into their places, hour by hour. */
  const swarm = (u: number, out: Float32Array, lay: Int16Array, a: Float32Array, b: Float32Array, la: Int16Array, lb: Int16Array) => {
    const size = C.w * 0.036
    for (const { i, hr, s } of year.pieces) {
      const o = i * F
      const e = MOVE((u - 0.1 * rnd(i + 31)) / 0.26)
      const z = MOVE((u - 0.3 - (0.28 * (hr + rnd(i))) / 24) / 0.15)
      if (z >= 1) {
        for (let k = 0; k < F; k++) out[o + k] = b[o + k]
        lay[i] = lb[i]
        continue
      }
      const round = rnd(i + 11) * TAU + u * 2.2
      const r = 0.6 + 0.5 * rnd(i + 12)
      const own = e > 0.3 && z < 0.5
      const from = z >= 0.5 ? b : a
      for (let k = 0; k < F; k++) out[o + k] = from[o + k]
      const fly = (k: number, v: number) => {
        out[o + k] = mix(mix(a[o + k], v, e), b[o + k], z)
      }
      fly(X, C.x + Math.cos(round) * r * C.w)
      fly(Y, C.y + (rnd(i + 13) - 0.5) * C.h * 1.1)
      fly(Z, Math.sin(round) * r * C.w * 0.8)
      fly(W, size)
      fly(H, size * 1.5)
      fly(RX, 0)
      fly(RY, Math.cos(round) * 0.6)
      fly(RZ, (rnd(i + 14) - 0.5) * 0.7)
      fly(R, size * 0.055)
      fly(DIM, 0)
      fly(O, 1)
      lay[i] = own ? layers.lo[s] : z >= 0.5 ? lb[i] : la[i]
      if (own) {
        out[o + U0] = 0
        out[o + V0] = 0
        out[o + INK] = 0
        out[o + U1] = 1
        out[o + V1] = 1
      } else if (z >= 0.5) out[o + INK] = b[o + INK] * smooth(0.5, 0.95, z)
      // On top while it flies, and under the covers before it lands.
      const air = mix(a[o + ORD], out[o + Z] < -10 ? 0.5 : 3.3, smooth(0.05, 0.3, e))
      out[o + ORD] = mix(air, b[o + ORD], smooth(0.6, 0.9, z))
    }
  }

  return {
    id: 'keep',
    depth: 0.3,
    tilt: 0.1,
    cam,
    shot: () => {
      for (const i of [...rides, back]) shade.cast[i] = i === front || i === back ? 0.05 : 0.07
      return cardShot(sc, C)
    },
    pose: (out) => {
      stickers.forEach((s, n) => {
        const o = sticker(n) * F
        const [x, y] = ui.moved[n] ?? [0, 0]
        out[o + X] = C.x + (s.u + x - 0.5) * C.w
        out[o + Y] = C.y + (s.v + y - 0.625) * C.w
        if (held !== n) return
        out[o + W] *= 1.12
        out[o + H] *= 1.12
        out[o + Z] += C.w * 0.08
        out[o + ORD] = 4.5
      })
    },
    last: (out) => {
      const k = sc.warm.get('flip') ?? 0
      if (k > 0.001) turn(out, Math.PI * INOUT(k))
    },
    live: (_out, time, k, c) => {
      c.ry += Math.sin(time * 0.5) * 0.035 * k
      c.rx += Math.sin(time * 0.37) * 0.015 * k
      Object.assign(seenFrom, c)
    },
    hit: (x, y) => {
      if (!within(point(x, y))) return false
      flip()
      return true
    },
    grab: (x, y) => {
      const n = stickerAt(x, y)
      if (n < 0) return null
      const [a, b] = ui.moved[n] ?? [0, 0]
      return {
        move: (tx, ty) => {
          held = n
          stick(n, a + (tx - x) / C.w, b + (ty - y) / C.w)
        },
        drop: () => {
          held = -1
          sc.wake()
        },
      }
    },
    reset: () => {
      if (!ui.state.flipped) return
      ui.set({ flipped: false })
      sc.want.set('flip', 0)
    },
    tip: (x, y): Tip | null => {
      const at = point(x, y)
      if (!within(at) || ui.state.flipped || stickerAt(x, y) >= 0) return null
      let best = -1
      let near = 0.02
      for (let i = 0; i < all; i++) {
        const q = inRing(plan, i)
        const d = Math.hypot(q.u - at[0], q.v - at[1])
        if (d < near) {
          near = d
          best = i
        }
      }
      if (best < 0) return null
      const c = year.pieces[best]
      const { title, shareable } = year.series[c.s]
      const when = `${dayText(year, c.d)}, ${hourText(c.hr)}`
      return shareable ? [x, y - h * 0.05, title, when] : [x, y - h * 0.05, when]
    },
    over: (
      <>
        <CardWords sc={sc} onFlip={flip} width={p ? undefined : C.x - cw / 2 - w * 0.09} />
        <StickerKeys
          sc={sc}
          stickers={stickers}
          box={(n) => {
            const s = stickers[n]
            const [a, b] = ui.moved[n] ?? [0, 0]
            const [x, y, k] = eng.project(C.x + (s.u + a - 0.5) * C.w, C.y + (s.v + b - 0.625) * C.w, 0.045 * C.w, camOf(cam))
            return { left: x, top: y, width: s.w * C.w * k, height: s.h * C.w * k, rotate: `${s.rz}rad`, borderRadius: s.w === s.h ? '50%' : undefined }
          }}
          onMove={(n, dx, dy) => {
            const [a, b] = ui.moved[n] ?? [0, 0]
            stick(n, a + dx * 0.03, b + dy * 0.03)
          }}
        />
      </>
    ),
    way: {
      ms: 3800,
      camEase: (u) => INOUT(u / 0.55),
      text: [0.83, 0.14, 0.012],
      gone: 0.09,
      len: (i) => (i < all ? 1 : i === front ? 0.32 : covers.includes(i) ? 0.16 : i >= sticker(0) && i < sticker(stickers.length) ? 0.11 : 0.26),
      delay: () => 0,
      big: (i) => {
        if (i === front) return late(0.12, 0.32)
        const n = i - sticker(0)
        if (n >= 0 && n < stickers.length) return late(0.7 + n * 0.022, 0.11)
        // The most read one lands last, on top of the other two.
        const c = covers.indexOf(i)
        return c < 0 ? 0 : late(0.57 + [0.09, 0.04, 0][c], 0.16)
      },
      from: (i, b, o): Place => {
        if (i < all || i === front || i === back) return { o: 1 }
        if (covers.includes(i)) return { y: -h * 0.7, z: 420, rz: 0.8, o: 1 }
        return { w: b[o + W] * 1.3, h: b[o + H] * 1.3, z: 80, o: 0 }
      },
      to: (i) => (isFiller(sc, i) ? { z: -400, o: 0 } : { o: 0 }),
      fn: (u, out, lay, leg) => {
        if (u >= 1) return
        // The card rises, and the year lands on it.
        const o = front * F
        for (let k = 0; k < F; k++) out[o + k] = leg.b[o + k]
        lay[front] = layers.cardFront
        out[o + Y] += (1 - OUT((u - 0.1) / 0.36)) * h * 1.35
        out[o + RY] = 0.7 * (1 - OUT((u - 0.1) / 0.42))
        out[o + Z] -= Math.abs(Math.sin(out[o + RY])) * C.w * 0.42
        out[back * F + O] = 0
        swarm(u, out, lay, leg.a, leg.b, leg.la, leg.lb)
      },
    },
  }
}

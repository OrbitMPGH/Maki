import { i18n } from '@lingui/core'
import { t } from '@lingui/core/macro'
import { Trans } from '@lingui/react/macro'
import { GENRE_LABELS } from '../../../components/CatalogueFilters'
import { formatPercent } from '../../../format'
import { MOVE, clamp, mix, mixRgb, rnd } from '../flight/math'
import { F, H, O, RY, W, Z, paint } from '../flight/pieces'
import type { Scene, StopDef } from '../scene'
import { chaptersOf, clock, run } from '../scene'
import { chaptersText, dayText, placeText } from '../texts'
import { useUi } from '../ui'
import type { GenreView } from '../year'
import { Choices, Column, Figure, Heading, Swap } from '../words'

/** Every chapter of the year in reading order. What does not match turns its back on you. */

const nameOf = (genre: string) => (GENRE_LABELS[genre] ? i18n._(GENRE_LABELS[genre]) : genre)

function optionLabel({ kind, genres: [a, b] }: GenreView): string {
  const first = nameOf(a)
  if (kind === 'top') return first
  if (kind === 'neither') return t`Neither`
  const second = nameOf(b)
  return t`${first} + ${second}`
}

function What({ view }: { view: GenreView }) {
  const [a, b = ''] = view.genres
  const first = nameOf(a)
  const second = nameOf(b)
  if (view.kind === 'top') return <Trans>had {first} in them</Trans>
  if (view.kind === 'pair') return <Trans>were {first} and {second} at once</Trans>
  return <Trans>had neither {first} nor {second}</Trans>
}

function GenreWords({ sc, onPick }: { sc: Scene; onPick: (k: number) => void }) {
  const k = useUi(sc.ui, (s) => s.genre)
  const views = sc.year.genres
  const view = views[k]
  return (
    <Column className={sc.p ? 'rw-top' : undefined} z={34}>
      <div data-slot="hole" className="rw-hole">
        <Figure>
          <Swap id={k}>{formatPercent(view.share)}</Swap>
        </Figure>
        <Heading>
          <Swap id={k}>
            <What view={view} />
          </Swap>
        </Heading>
        <Choices
          label={t`Genres`}
          value={k}
          onPick={onPick}
          options={views.map((v, n) => ({ value: n, label: optionLabel(v) }))}
        />
      </div>
    </Column>
  )
}

interface Mosaic {
  w: number
  spots: [number, number][]
}

/** Whole covers only, as large as they can be, around the words. */
function mosaicAround(w: number, h: number, p: boolean, n: number, hole: { x0: number; x1: number; y0: number; y1: number }): Mosaic {
  const top = p ? 30 : 68
  const grid = (size: number) => {
    const cols = Math.floor((w - 16) / size)
    const rows = Math.floor((h - top - 6) / (size * 1.5))
    const ox = (w - cols * size) / 2
    const oy = top + (h - top - 6 - rows * size * 1.5) / 2
    const spots: [number, number][] = []
    for (let y = 0; y < rows; y++) {
      for (let x = 0; x < cols; x++) {
        const cx = ox + (x + 0.5) * size
        const cy = oy + (y + 0.5) * size * 1.5
        const inHole =
          cx + size / 2 > hole.x0 && cx - size / 2 < hole.x1 && cy + size * 0.75 > hole.y0 && cy - size * 0.75 < hole.y1
        if (!inHole) spots.push([cx, cy])
      }
    }
    return spots
  }
  let size = Math.min(p ? 110 : 150, h * 0.2)
  let spots = grid(size)
  while (spots.length < n && size > 3) {
    size -= Math.max(0.05, size * 0.004)
    spots = grid(size)
  }
  // The last row stands in the middle of its place instead of at its start.
  const y = spots[Math.min(n, spots.length) - 1]?.[1]
  const all = spots.filter((q) => q[1] === y)
  const used = spots.slice(0, n)
  const row = used.filter((q) => q[1] === y)
  const move = row.length && row.length < all.length ? (all[all.length - 1][0] - row[row.length - 1][0]) / 2 : 0
  return { w: size, spots: used.map((q) => (q[1] === y ? [q[0] + move, q[1]] : q)) }
}

export function genreStop(sc: Scene): StopDef {
  const { w, h, p, year, pal, ui } = sc
  const all = chaptersOf(sc)
  const backs = (k: number) => Float32Array.from(year.pieces, (c) => +!year.genres[k].on[c.s])
  let from = backs(ui.state.genre)
  let to = from
  let mosaic: Mosaic = { w: 10, spots: [] }
  const grey = mixRgb(pal.bg, pal.ink, 0.16)
  const spot = (i: number) => mosaic.spots[i] ?? [w / 2, h * 2]
  const tile = (i: number) => {
    const [x, y] = spot(i)
    return { x, y, z: 0, w: mosaic.w - 2, h: mosaic.w * 1.5 - 2, r: 2 }
  }
  const wave = (i: number, u: number) => {
    const [x, y] = spot(i)
    return MOVE((u - 0.62 * ((x / w) * 0.65 + (y / h) * 0.35)) / 0.38)
  }
  const backAt = (i: number) => mix(from[i], to[i], wave(i, clock(sc, 'genre')))
  /** 0 shows the cover, 1 its back. */
  const turn = (out: Float32Array, lay: Int16Array, i: number, q: number) => {
    if (q <= 0) return
    const o = i * F
    out[o + RY] += (q < 0.5 ? q : q - 1) * Math.PI
    out[o + Z] += Math.sin(q * Math.PI) * 46
    const k = mix(1, 0.74, q)
    out[o + W] *= k
    out[o + H] *= k
    if (q < 0.5) return
    lay[i] = -1
    paint(out, i, grey)
  }
  const pick = (k: number) => {
    if (k === ui.state.genre) return
    from = Float32Array.from({ length: all }, (_, i) => backAt(i))
    to = backs(k)
    ui.set({ genre: k })
    run(sc, 'genre', 850)
    sc.wake()
  }
  return {
    id: 'genre',
    depth: 0,
    over: <GenreWords sc={sc} onPick={pick} />,
    put: (pen, q) => {
      const hole = q.at.hole ?? { x: w / 4, y: h / 2, w: w / 2, h: h / 2 }
      mosaic = mosaicAround(w, h, p, all, {
        x0: 0,
        x1: p ? w : hole.x + hole.w / 2 + 26,
        y0: p ? 0 : hole.y - hole.h / 2 - 16,
        y1: hole.y + hole.h / 2 + 16,
      })
      for (let i = 0; i < all; i++) pen.c(i, tile(i))
    },
    pose: (out, lay) => {
      for (let i = 0; i < all; i++) turn(out, lay, i, backAt(i))
    },
    tip: (x, y) => {
      const i = mosaic.spots.findIndex(([a, b]) => Math.abs(x - a) < mosaic.w / 2 && Math.abs(y - b) < mosaic.w * 0.75)
      if (i < 0 || i >= all) return null
      const c = year.pieces[i]
      const [a, b] = spot(i)
      return [a, b - mosaic.w * 0.8, year.series[c.s].title, `${dayText(year, c.d)} · ${c.n > 1 ? chaptersText(c.n) : placeText(i + 1, all)}`]
    },
    way: {
      ms: 3200,
      len: 0.36,
      gone: 0.1,
      rawB: (i) => i < all,
      delay: (i) => clamp((i / all) * 0.25 + rnd(i) * 0.1, 0, 1),
      arc: (i) => -260 * rnd(i + 1),
      // What the flight has left behind comes in from far ahead again.
      before: (i, a, o) =>
        i < all && (a[o + O] < 0.02 || a[o + Z] > sc.eng.f * 0.6)
          ? { x: w * (rnd(i) * 1.6 - 0.3), y: h * (rnd(i + 3) * 1.6 - 0.3), z: -2800 - 1600 * rnd(i + 5), ry: 0, rx: 0, o: 0 }
          : null,
      text: [0.58, 0.22, 0.05],
      fn: (u, out, lay) => {
        // The year stands complete for a moment, then the others turn over.
        const k = clamp((u - 0.64) / 0.36, 0, 1)
        if (k <= 0 || u >= 1) return
        for (let i = 0; i < all; i++) if (to[i]) turn(out, lay, i, wave(i, k))
      },
    },
  }
}

import type { RewindDto } from '../../api/rewind'
import { smallCoverUrl } from '../../lib/coverSrcSet'
import { fill, load, loadFonts, ninjaTile, svgUrl, titleCard } from './covers'
import { Engine, focal, project } from './flight/engine'
import { Shot } from './flight/pieces'
import { readPalette } from './palette'
import { buildWall } from './wall'
import type { WallView } from './window'
import { driftOf, mostPieces, roomOf, smallScreen, wallAt, windowCamera } from './window'
import { readYear } from './year'

export interface Still {
  canvas: HTMLCanvasElement
  view: WallView
}

/**
 * The picture in the window on Home: the wall of covers from where the player starts, drawn once. Only
 * the covers that can be seen are fetched, and the graphics context is given back straight away.
 */
export async function drawStill(
  slot: HTMLElement,
  data: RewindDto,
  { ninja, time, signal }: { ninja: string; time: number; signal: AbortSignal },
): Promise<Still | null> {
  const rect = slot.getBoundingClientRect()
  const room = roomOf(document.documentElement.clientWidth, window.innerHeight)
  const { w, h, ww } = room
  if (rect.width < 1 || rect.height < 1) return null
  const year = readYear(data, mostPieces())
  const wall = buildWall(year, room.p)
  const cam = windowCamera(w, h, rect)
  const stage = { w, h, f: focal(w, h) }

  const layers = new Map<number, number>()
  const seen: { spot: number; y: number; series: number }[] = []
  for (let spot = 0; spot < wall.col.length; spot++) {
    const at = wallAt({ ...room, wall }, spot)
    const y = at.y + driftOf(wall.col[spot], time)
    const [sx, sy, scale] = project(stage, at.x, y, 0, cam)
    const reach = ww * scale
    if (scale <= 0 || sx < rect.left - reach || sx > rect.right + reach || sy < rect.top - reach || sy > rect.bottom + reach) continue
    const series = spot < wall.chapters ? year.pieces[spot].s : spot === wall.chapters ? -1 : wall.fillers[spot - wall.chapters - 1]
    if (!layers.has(series)) layers.set(series, layers.size)
    seen.push({ spot, y, series })
  }

  const pal = readPalette(slot)
  const wide = smallScreen() ? 160 : 240
  const eng = new Engine(document.createElement('canvas'), [
    { w: wide, h: wide * 1.5, n: Math.max(1, layers.size) },
    { w: 2, h: 3, n: 1 },
    { w: 2, h: 2, n: 1 },
  ])
  try {
    if (eng.plain) return null
    await loadFonts(pal)
    await Promise.all(
      [...layers].map(async ([s, layer]) => {
        if (s < 0) return eng.picture(layer, ninjaTile(await load(svgUrl(ninja)), pal))
        const { title, coverUrl } = year.series[s]
        const url = smallCoverUrl(coverUrl)
        const img = url ? await load(url).catch(() => null) : null
        signal.throwIfAborted()
        eng.picture(layer, img ? fill(img) : titleCard(title, pal.tints[s % pal.tints.length] ?? pal.brand, pal))
      }),
    )
    signal.throwIfAborted()
    eng.finishPictures()
    eng.ground = pal.bg
    const shot = new Shot(seen.length)
    seen.forEach(({ spot, y, series }, i) => shot.put(i, { ...wallAt({ ...room, wall }, spot), y }, layers.get(series) ?? 0))
    const shade = { cast: new Float32Array(seen.length), line: new Uint8Array(seen.length).fill(1) }
    return { canvas: eng.still(w, h, shot.a, shot.lay, cam, shade, rect), view: { w, h, rect, time } }
  } finally {
    eng.dispose()
  }
}

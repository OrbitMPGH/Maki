import { formatNumber } from '../../format'
import type { BrandMood } from '../../components/IconBrandMark'
import { preferWebpCover, smallCoverUrl } from '../../lib/coverSrcSet'
import type { Draw } from './card'
import { drawBack, drawFront, drawStickers, planCard } from './card'
import { fill, load, loadFonts, middle, ninjaTile, svgUrl, titleCard } from './covers'
import type { Engine, Shelf, Shelves } from './flight/engine'
import type { Rgb } from './flight/math'
import { css, mixRgb } from './flight/math'
import type { Palette } from './palette'
import { coverTone } from './palette'
import type { Layers } from './scene'
import { PER_SHEET } from './scene'
import { dateLabel } from './scenes/dates'
import type { RewindYear } from './year'
import { MAX_DATES, dateAt } from './year'

/**
 * Everything the engine draws with: the covers in two sizes, the ninja, numbered tiles, labels and
 * the card. All of it is on the graphics card before Rewind opens, so no page waits for a picture.
 */

/** Large pictures are drawn as if they were this size, whatever size their layer has. */
const WIDE = 600
const TALL = 900
const AT_ONCE = 8

/** Small layers get smaller the more series there are: a year of 200 series needs no more memory than one of 60. */
export function shelvesFor(layers: Layers, phone: boolean): Shelves {
  const n = layers.loCount
  const step = (n <= 66 ? 0 : n <= 112 ? 1 : 2) + (phone ? 1 : 0)
  const w = [320, 240, 160, 120][step]
  const lo: Shelf = { w, h: w * 1.5, n }
  const hi: Shelf = phone ? { w: 440, h: 660, n: layers.hiCount } : { w: WIDE, h: TALL, n: layers.hiCount }
  return [lo, hi, { w: 1080, h: 1350, n: 3 }]
}

type Marks = Record<Exclude<BrandMood, 'asking'>, string>
/** The mascot's drawings, read from where they are rendered. */
export function marksIn(host: HTMLElement | null | undefined): Marks {
  const mood = (id: keyof Marks) => {
    const svg = host?.querySelector(`[data-mood="${id}"] svg`)
    return svg ? new XMLSerializer().serializeToString(svg) : '<svg xmlns="http://www.w3.org/2000/svg" width="1" height="1"/>'
  }
  return { awake: mood('awake'), asleep: mood('asleep'), pleased: mood('pleased') }
}

const scaled =
  (draw: (g: CanvasRenderingContext2D) => void): Draw =>
  (g, w, h) => {
    g.scale(w / WIDE, h / TALL)
    draw(g)
  }

/** The numbers of the biggest day, black on white: the picture prints them in the colours of the wall they are on. */
const numbers = (labels: string[], pal: Palette) =>
  scaled((g) => {
    g.fillStyle = '#fff'
    g.fillRect(0, 0, WIDE, TALL)
    g.fillStyle = '#000'
    g.textAlign = 'center'
    g.textBaseline = 'middle'
    labels.forEach((label, i) => {
      g.font = `800 ${label.length > 3 ? 25 : 34}px ${pal.display}`
      g.fillText(label, (i % 8) * 75 + 37.5, Math.floor(i / 8) * 112.5 + 58)
    })
  })

/** An empty page for every day of the quietest month without a chapter. */
const blankPages = (days: string[], pal: Palette) =>
  scaled((g) => {
    const { bg, ink } = pal
    days.forEach((day, k) => {
      g.save()
      g.translate((k % 4) * 150, Math.floor(k / 4) * 300)
      g.scale(1, 300 / 225)
      g.fillStyle = css(mixRgb(bg, ink, 0.07))
      g.strokeStyle = css(mixRgb(bg, ink, 0.42))
      g.lineWidth = 2
      g.setLineDash([9, 6])
      g.beginPath()
      g.roundRect(3, 3, 144, 219, 9)
      g.fill()
      g.stroke()
      g.fillStyle = css(mixRgb(bg, ink, 0.6))
      g.textAlign = 'center'
      g.textBaseline = 'middle'
      g.font = `800 54px ${pal.display}`
      g.fillText(day, 75, 116)
      g.restore()
    })
  })

const datePlates = (labels: string[], pal: Palette) =>
  scaled((g) =>
    labels.forEach((label, j) => {
      const y = j * 150
      g.fillStyle = css(pal.deep)
      g.beginPath()
      g.roundRect(0, y, WIDE, 140, 26)
      g.fill()
      g.fillStyle = css(pal.brand)
      g.textAlign = 'center'
      g.textBaseline = 'middle'
      g.font = `800 82px ${pal.display}`
      g.fillText(label, WIDE / 2, y + 74, 560)
    }),
  )

interface Order {
  year: RewindYear
  layers: Layers
  pal: Palette
  marks: Marks
  /** The reader type, as the card prints it. */
  type: string
  phone: boolean
}

const breathe = () => new Promise<void>((done) => setTimeout(done))

/** Resolves with the main colour of the most read cover, or null when it has none. */
export async function hangPictures(eng: Engine, order: Order, signal: AbortSignal): Promise<Rgb | null> {
  const { year, layers, pal, marks, type, phone } = order
  const { series } = year
  const stop = () => signal.throwIfAborted()
  let tone: Rgb | null = null

  const svg = (mood: keyof Marks) => load(svgUrl(marks[mood]))
  const [awake, asleep, pleased] = await Promise.all([
    svg('awake'),
    svg('asleep'),
    svg('pleased'),
    loadFonts(pal),
  ] as const)
  stop()

  const shared = new Set(layers.lo).size < series.length
  const own = (i: number) => !shared || layers.lo.indexOf(layers.lo[i]) === layers.lo.lastIndexOf(layers.lo[i])
  const cover = async (i: number) => {
    const s = series[i]
    const large = preferWebpCover(s.coverUrl)
    const hi = layers.hi.get(i)
    const plain = titleCard(s.title, pal.tints[i % pal.tints.length] ?? pal.brand, pal)
    if (!own(i)) {
      // Many series share these few, so they carry no title.
      if (layers.lo.indexOf(layers.lo[i]) === i) eng.picture(layers.lo[i], titleCard('', pal.tints[i % pal.tints.length] ?? pal.brand, pal))
    } else {
      const url = hi === undefined || phone ? smallCoverUrl(s.coverUrl) : large
      const img = url ? await load(url).catch(() => null) : null
      stop()
      eng.picture(layers.lo[i], img ? fill(img) : plain)
    }
    if (hi === undefined) return
    const img = large ? await load(large).catch(() => null) : null
    stop()
    eng.picture(hi, img ? fill(img) : plain)
    if (img && i === 0) tone = coverTone(img)
  }
  const waiting = series.map((s) => s.i)
  await Promise.all(
    Array.from({ length: AT_ONCE }, async () => {
      for (let i = waiting.shift(); i !== undefined; i = waiting.shift()) {
        await cover(i)
        await breathe()
      }
    }),
  )
  stop()

  eng.picture(layers.ninja, ninjaTile(pleased, pal))
  eng.picture(layers.asleep, middle(asleep))
  for (const [n, img] of [awake, pleased].entries()) {
    eng.picture(layers.look + n, (g, w, h) => g.drawImage(img, 0, (h - w) / 2, w, w))
  }
  let upTo = 0
  const labels = year.top.pieces.map((i) => formatNumber((upTo += year.pieces[i].n)))
  layers.sheets.forEach((lay, k) => eng.picture(lay, numbers(labels.slice(k * PER_SHEET, (k + 1) * PER_SHEET), pal)))
  await breathe()
  stop()
  eng.picture(layers.plates, datePlates(year.dates.slice(0, MAX_DATES).map(dateLabel), pal))
  const { quiet } = year
  const empty = quiet
    ? Array.from({ length: quiet.end - quiet.start }, (_, k) => quiet.start + k)
        .filter((d) => !year.perDay[d])
        .map((d) => formatNumber(dateAt(year, d).getDate()))
    : []
  for (let k = 0; k < 3; k++) eng.picture(layers.blanks + k, blankPages(empty.slice(k * 12, k * 12 + 12), pal))
  await breathe()
  stop()
  eng.picture(layers.stickers, drawStickers(planCard(year), pal, pleased))
  await breathe()
  eng.picture(layers.cardFront, drawFront(year, pal, type))
  eng.picture(layers.cardBack, drawBack(year, pal))
  await breathe()
  stop()
  eng.finishPictures()
  return tone
}

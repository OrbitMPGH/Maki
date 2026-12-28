import { plural, t } from '@lingui/core/macro'
import { formatNumber } from '../../format'
import type { Rgb } from './flight/math'
import { css, mixRgb } from './flight/math'
import type { Palette } from './palette'
import type { Rings } from './rings'
import { ringsOf, upright } from './rings'
import { dayText, hourText, spanText } from './texts'
import type { RewindYear } from './year'

/**
 * The card to keep: a ring of every chapter by the hour, the most read covers in the middle, and
 * loose stickers. All sizes are shares of the card's width; it is 4 by 5.
 */

const RING = { x: 0.5, y: 0.46, r: 0.262, limit: 0.45, ratio: 1.54 }

interface CardCover {
  s: number
  u: number
  v: number
  /** Width, turn, and how far it stands off the card. */
  w: number
  rz: number
  lift: number
}

export interface Sticker {
  /** Where it sticks, and its size. */
  u: number
  v: number
  w: number
  h: number
  rz: number
  dark?: boolean
  ninja?: boolean
  big: string
  text: string
}

export interface CardPlan {
  ring: Rings
  /** Empty when nothing read may be shown on a card that leaves the house. */
  covers: CardCover[]
  stickers: Sticker[]
}

const SPOTS: Omit<Sticker, 'big' | 'text'>[] = [
  { u: 0.135, v: 0.155, w: 0.2, h: 0.2, rz: -0.16, dark: true },
  { u: 0.885, v: 0.135, w: 0.17, h: 0.17, rz: 0.14, ninja: true },
  { u: 0.875, v: 0.66, w: 0.2, h: 0.2, rz: 0.12 },
  { u: 0.17, v: 0.765, w: 0.26, h: 0.165, rz: -0.1 },
  { u: 0.5, v: 0.075, w: 0.24, h: 0.146, rz: 0.03 },
  { u: 0.62, v: 0.815, w: 0.25, h: 0.159, rz: 0.06, dark: true },
]
const COVERS: Omit<CardCover, 's'>[] = [
  { u: 0.5, v: 0.46, w: 0.245, rz: 0, lift: 0.045 },
  { u: 0.355, v: 0.475, w: 0.19, rz: -0.14, lift: 0.028 },
  { u: 0.645, v: 0.475, w: 0.19, rz: 0.14, lift: 0.02 },
]

/** What the stickers say, the ones worth a sticker first. Whatever the year has too little of is left out. */
function facts(year: RewindYear): [big: string, text: string][] {
  const { streak, top, series, finished } = year
  const hours = Math.round(year.hours)
  const time = formatNumber(hours)
  const done = formatNumber(finished.length)
  const all = formatNumber(series.length)
  const list: ([string, string] | false)[] = [
    hours >= 2 && [t`${time} h`, t`of reading`],
    top.chapters >= 5 && [formatNumber(top.chapters), t`in one day`],
    streak.days >= 3 && [formatNumber(streak.days), t`days in a row`],
    [hourText(year.peakHour), t`busiest hour`],
    finished.length > 0 && [t`${done} of ${all}`, t`finished`],
    [all, plural(series.length, { one: 'series', other: 'series' })],
    [formatNumber(year.readDays), plural(year.readDays, { one: 'day with a chapter', other: 'days with a chapter' })],
    [formatNumber(year.chapters), plural(year.chapters, { one: 'chapter', other: 'chapters' })],
  ]
  return list.filter((f) => f !== false)
}

export function planCard(year: RewindYear): CardPlan {
  const says = facts(year)
  let next = 0
  const shown = year.series.filter((s) => s.shareable).slice(0, 3)
  return {
    ring: ringsOf(year, RING.r, RING.limit, RING.ratio),
    covers: shown.map((s, n) => ({ ...COVERS[n], s: s.i })),
    stickers: SPOTS.flatMap((spot) => {
      const fact = spot.ninja ? (['', ''] as const) : says[next++]
      return fact ? [{ ...spot, big: fact[0], text: fact[1] }] : []
    }),
  }
}

/** Where a chapter sits in the ring. */
export function inRing({ ring }: CardPlan, i: number) {
  const a = ring.angle[i]
  const r = ring.r + (ring.ring[i] + 0.5) * ring.h
  return { u: RING.x + Math.sin(a) * r, v: RING.y - Math.cos(a) * r, w: ring.w * 0.9, h: ring.h * 0.92, rz: upright(a) }
}

// --- what is printed: drawn once, 1080 wide ---
export type Draw = (g: CanvasRenderingContext2D, w: number, h: number) => void

/** The stickers share one sheet of three columns; the rows are as high as they are wide. */
const CELL = 360
export const cellUv = (n: number, k: number): [number, number, number, number] => [
  (n % 3) / 3,
  (Math.floor(n / 3) * CELL) / 1350,
  ((n % 3) + 1) / 3,
  (Math.floor(n / 3) * CELL + CELL * k) / 1350,
]

/** Shrinks the type until the line fits. */
function fitType(g: CanvasRenderingContext2D, text: string, size: number, width: number, font: (size: number) => string): void {
  let z = size
  do {
    g.font = font(z)
    z *= 0.96
  } while (g.measureText(text).width > width && z > 8)
}

export const drawStickers =
  ({ stickers }: CardPlan, pal: Palette, face: CanvasImageSource): Draw =>
  (g) => {
    const { ink, deep, brand } = pal
    stickers.forEach((s, n) => {
      const x = (n % 3) * CELL
      const y = Math.floor(n / 3) * CELL
      const h = (CELL * s.h) / s.w
      const round = s.w === s.h
      const r = round ? CELL / 2 : 53
      const edge = 15.6
      g.fillStyle = css(ink)
      g.beginPath()
      g.roundRect(x, y, CELL, h, r)
      g.fill()
      g.beginPath()
      g.roundRect(x + edge, y + edge, CELL - 2 * edge, h - 2 * edge, r - edge)
      g.fillStyle = css(s.ninja || s.dark ? deep : ink)
      g.fill()
      if (s.ninja) {
        g.drawImage(face, x + 50, y + 50, CELL - 100, CELL - 100)
        return
      }
      g.textAlign = 'center'
      g.textBaseline = 'middle'
      g.fillStyle = css(s.dark ? brand : deep)
      fitType(g, s.big, h * (round ? 0.36 : 0.46), CELL * (round ? 0.72 : 0.77), (z) => `800 ${z}px ${pal.display}`)
      g.fillText(s.big, x + CELL / 2, y + h * 0.43)
      fitType(g, s.text, round ? 38 : 43, CELL * (round ? 0.7 : 0.82), (z) => `700 ${z}px ${pal.body}`)
      g.fillText(s.text, x + CELL / 2, y + h * (round ? 0.7 : 0.77))
    })
  }

/** Text placed by shares of the card's width. A line that is too long is shortened. */
function writer(g: CanvasRenderingContext2D, w: number, pal: Palette) {
  return (text: string, x: number, y: number, z: number, weight: number, colour: Rgb, align: CanvasTextAlign = 'left', max?: number) => {
    g.textAlign = align
    g.textBaseline = 'alphabetic'
    g.font = `${weight} ${w * z}px ${weight > 750 ? pal.display : pal.body}`
    let s = text
    while (max && s.length > 4 && g.measureText(s).width > max * w) s = `${s.replace(/.…?$/u, '').trimEnd()}…`
    g.fillStyle = css(colour)
    g.fillText(s, x * w, y * w)
  }
}

/** In two lines about as long as each other, as large as they fit. */
function twoLines(g: CanvasRenderingContext2D, text: string, size: number, width: number, font: (size: number) => string): { lines: string[]; size: number } {
  const words = text.split(' ')
  g.font = font(100)
  const wide = (s: string) => g.measureText(s).width / 100
  let lines = [text]
  let widest = wide(text)
  for (let k = 1; k < words.length; k++) {
    const split = [words.slice(0, k).join(' '), words.slice(k).join(' ')]
    const m = Math.max(...split.map(wide))
    if (m < widest) {
      widest = m
      lines = split
    }
  }
  return { lines, size: Math.min(size, width / widest) }
}

export const drawFront =
  (year: RewindYear, pal: Palette, type: string): Draw =>
  (g, w) => {
    const { brand, deep } = pal
    const write = writer(g, w, pal)
    g.fillStyle = css(brand)
    g.fillRect(0, 0, w, w * 1.25)
    const { lines, size } = twoLines(g, type, w * 0.1, w * 0.88, (z) => `800 ${z}px ${pal.display}`)
    const z = size / w
    lines.forEach((line, k) => write(line, 0.06, 1.1 - (lines.length - 1 - k) * z * 0.9, z, 800, deep))
    const y = String(year.year)
    const count = plural(year.chapters, { one: `# chapter in ${y}`, other: `# chapters in ${y}` })
    write(count, 0.062, 1.186, 0.047, 700, deep, 'left', 0.7)
    write('Maki', 0.94, 1.188, 0.056, 800, deep, 'right')
  }

export const drawBack =
  (year: RewindYear, pal: Palette): Draw =>
  (g, w) => {
    const { brand, deep, ink, pale } = pal
    const write = writer(g, w, pal)
    const m = 0.07
    const y = String(year.year)
    const { streak, top, perDay, finished, series, days } = year
    const time = formatNumber(Math.round(year.hours))
    const done = formatNumber(finished.length)
    const all = formatNumber(series.length)
    const most = series[0]
    const title = most?.title ?? ''
    const day = dayText(year, top.day)
    const rows: ([string, string] | false)[] = [
      [formatNumber(year.chapters), plural(year.chapters, { one: 'chapter', other: 'chapters' })],
      year.hours >= 1 && [t`${time} h`, t`of reading`],
      [formatNumber(year.readDays), plural(year.readDays, { one: 'day with a chapter', other: 'days with a chapter' })],
      [formatNumber(streak.days), plural(streak.days, { one: 'day in a row', other: 'days in a row' })],
      [formatNumber(top.chapters), t`on ${day}`],
      [hourText(year.peakHour), t`busiest hour`],
      [t`${done} of ${all}`, t`finished`],
      // What is on a card that may be shown around is never named when it is for adults only.
      most && most.shareable && [formatNumber(most.chapters), t`of ${title}`],
    ]
    const line = (at: number) => {
      g.fillStyle = css(mixRgb(deep, brand, 0.3))
      g.fillRect(m * w, at * w, (1 - 2 * m) * w, 2.4)
    }
    g.fillStyle = css(deep)
    g.fillRect(0, 0, w, w * 1.25)
    write(t`${y}, all of it`, m, 0.125, 0.066, 800, brand, 'left', 0.86)
    rows
      .filter((r) => r !== false && r !== undefined)
      .forEach(([big, text], k) => {
        const x = k % 2 ? 0.52 : m
        const at = 0.31 + Math.floor(k / 2) * 0.178
        if (!(k % 2)) line(at - 0.128)
        write(big, x, at - 0.022, 0.092, 800, ink, 'left', 0.42)
        write(text, x, at + 0.022, 0.029, 600, pale, 'left', 0.41)
      })
    line(0.895)
    // Every day of the year, the longest streak in white.
    const step = (1 - 2 * m) / days
    perDay.forEach((n, d) => {
      if (!n) return
      const h = Math.max(0.004, (n / top.chapters) * 0.185)
      g.fillStyle = css(d >= streak.from && d <= streak.to ? ink : brand)
      g.fillRect((m + d * step) * w, (1.125 - h) * w, Math.max(1.2, step * 0.78 * w), h * w)
    })
    write(spanText(year), m, 1.19, 0.029, 600, pale, 'left', 0.6)
    write('Maki', 1 - m, 1.19, 0.05, 800, brand, 'right')
  }

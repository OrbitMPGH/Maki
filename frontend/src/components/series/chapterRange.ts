import type { ChapterProgressDto } from '../../api/reader'
import type { ChapterDto } from '../../api/types'
import type { RenderedRow } from './ChapterTableBody'
import { numbersRestart, readStateOf } from './chapterTable'

/** Fewer numbered chapters than this need no bar. */
export const RANGE_MIN_CHAPTERS = 100
const MAX_BUCKETS = 60
const STEPS = [1, 2, 5, 10, 20, 25, 50, 100, 200, 250, 500, 1000]

/** The numbers the bar runs over, in equal buckets. */
export interface RangeScale {
  /** The lowest and the highest whole number. */
  first: number
  last: number
  /** Where the first bucket would start if the series did too: 1, 26, 51 with 25 to a bucket. */
  start: number
  step: number
  count: number
}

/**
 * The scale for a whole series, or null when a bar of its numbers says nothing: too few chapters, or
 * numbers so far apart (dates, a stray 9999) that most of the bar would stand for none, or numbers that
 * start over in each volume and name no one place in the list.
 */
export function rangeScale(chapters: readonly ChapterDto[]): RangeScale | null {
  const whole = new Set<number>()
  let numbered = 0
  for (const c of chapters) {
    if (c.number === null || c.isOneShot) continue
    numbered++
    whole.add(Math.floor(c.number))
  }
  if (numbered < RANGE_MIN_CHAPTERS || numbersRestart(chapters)) return null
  let first = Infinity
  let last = -Infinity
  for (const n of whole) {
    if (n < first) first = n
    if (n > last) last = n
  }
  if (last - first + 1 > whole.size * 4) return null
  const step = STEPS.find((s) => Math.ceil((last - first + 1) / s) <= MAX_BUCKETS - 1) ?? Math.ceil((last - first + 1) / MAX_BUCKETS)
  // Chapter 0 shares the first bucket.
  const start = Math.floor((Math.max(first, 1) - 1) / step) * step + 1
  return { first, last, start, step, count: Math.max(1, Math.ceil((last - start + 1) / step)) }
}

/** The bucket of a number. A decimal belongs to its whole number: 25.5 is with 25. */
export function bucketOf({ start, step, count }: RangeScale, number: number): number {
  return Math.min(count - 1, Math.max(0, Math.floor((Math.floor(number) - start) / step)))
}

/** The whole numbers a bucket stands for, both included. */
export function bucketEnds({ first, last, start, step, count }: RangeScale, bucket: number): [number, number] {
  return [bucket === 0 ? first : start + bucket * step, bucket === count - 1 ? last : start + (bucket + 1) * step - 1]
}

/** How far along the bar a number stands, from 0 to 1, lowest number first. */
export function shareOf({ start, step, count }: RangeScale, number: number): number {
  return Math.min(1, Math.max(0, (number - start) / (step * count)))
}

/** The whole number at a share of the bar. */
export function numberAt(scale: RangeScale, share: number): number {
  const at = scale.start + Math.floor(Math.min(1, Math.max(0, share)) * scale.step * scale.count)
  return Math.min(scale.last, Math.max(scale.first, at))
}

export interface RangeBucket {
  /** Numbers the list holds here. A number in two languages counts once. */
  total: number
  read: number
  onDisk: number
  missing: number
  /** Where each colour ends, in percent from the bottom: read, watched, on disk, file missing. */
  fill: readonly [number, number, number, number]
}

/** What the list holds in each bucket, lowest numbers first. A number with two copies shows the best of them. */
export function rangeBuckets(
  scale: RangeScale,
  chapters: readonly ChapterDto[],
  progress: ReadonlyMap<number, ChapterProgressDto>,
): RangeBucket[] {
  const numbers = new Map<number, { read: boolean; watched: boolean; onDisk: boolean; missing: boolean }>()
  for (const c of chapters) {
    if (c.number === null || c.isOneShot) continue
    let at = numbers.get(c.number)
    if (!at) numbers.set(c.number, (at = { read: false, watched: false, onDisk: false, missing: false }))
    const state = readStateOf(progress.get(c.id))
    if (state.watched) at.watched = true
    else if (state.read) at.read = true
    if (c.hasFile && !c.fileMissing) at.onDisk = true
    else if (c.hasFile) at.missing = true
  }
  const tally = Array.from({ length: scale.count }, () => ({ total: 0, read: 0, watched: 0, unread: 0, gone: 0, onDisk: 0, missing: 0 }))
  for (const [number, at] of numbers) {
    const b = tally[bucketOf(scale, number)]
    b.total++
    if (at.onDisk) b.onDisk++
    else if (at.missing) b.missing++
    if (at.read) b.read++
    else if (at.watched) b.watched++
    else if (at.onDisk) b.unread++
    else if (at.missing) b.gone++
  }
  return tally.map((b) => {
    const percent = (n: number) => (b.total === 0 ? 0 : Math.round((n / b.total) * 1000) / 10)
    return {
      total: b.total,
      read: b.read + b.watched,
      onDisk: b.onDisk,
      missing: b.missing,
      fill: [
        percent(b.read),
        percent(b.read + b.watched),
        percent(b.read + b.watched + b.unread),
        percent(b.read + b.watched + b.unread + b.gone),
      ],
    }
  })
}

export interface RangeRows {
  /** The numbers the list holds, ascending, each with the first row it is at. */
  stops: { number: number; row: number }[]
  /** Per row the lowest and highest number it stands for, or NaN for a row with none. */
  low: Float64Array
  high: Float64Array
}

/** Which row holds which number. A folded volume or season holds all of its chapters. */
export function rangeRows(rows: readonly RenderedRow[]): RangeRows {
  const low = new Float64Array(rows.length).fill(NaN)
  const high = new Float64Array(rows.length).fill(NaN)
  const at = new Map<number, number>()
  for (const [i, row] of rows.entries()) {
    const held =
      row.kind === 'chapter' ? [row.chapter] : row.kind === 'span' ? row.rows : row.collapsed ? row.group.chapters : []
    for (const c of held) {
      if (c.number === null || c.isOneShot) continue
      if (!at.has(c.number)) at.set(c.number, i)
      if (!(c.number >= low[i])) low[i] = c.number
      if (!(c.number <= high[i])) high[i] = c.number
    }
  }
  const stops = [...at].map(([number, row]) => ({ number, row })).sort((a, b) => a.number - b.number)
  return { stops, low, high }
}

/** The row for a number: its own, else the next one up, else the last. Null when no row has a number. */
export function stopFor({ stops }: RangeRows, number: number): { number: number; row: number } | null {
  let lo = 0
  let hi = stops.length
  while (lo < hi) {
    const mid = (lo + hi) >>> 1
    if (stops[mid].number < number) lo = mid + 1
    else hi = mid
  }
  return stops[Math.min(lo, stops.length - 1)] ?? null
}

/** The numbers of the rows from `from` to `to`, or null when none of them has one. */
export function numbersOn({ low, high }: RangeRows, from: number, to: number): [number, number] | null {
  let lowest = Infinity
  let highest = -Infinity
  for (let i = Math.max(0, from); i <= to && i < low.length; i++) {
    if (low[i] < lowest) lowest = low[i]
    if (high[i] > highest) highest = high[i]
  }
  return lowest === Infinity ? null : [lowest, highest]
}

/** Round numbers under the bar, with their places: 1, 100, 200, 1200. `most` is how many have room. */
export function rangeMarks(scale: RangeScale, most: number): { number: number; share: number }[] {
  const span = scale.last - scale.first
  const step = [10, 20, 25, 50, 100, 200, 250, 500, 1000, 2000, 5000].find((s) => span / s <= most - 1) ?? span
  const marks = [{ number: scale.first, share: 0 }]
  for (let n = Math.ceil((scale.first + 1) / step) * step; n <= scale.last; n += step) {
    const share = shareOf(scale, n)
    if (share > 0.5 / most) marks.push({ number: n, share })
  }
  return marks
}

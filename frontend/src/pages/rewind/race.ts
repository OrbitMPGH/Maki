import { clamp, lastIndex, mix, smooth } from './flight/math'
import type { RewindYear } from './year'
import { monthAt, sum } from './year'

/**
 * The race of the series, worked out once: where every row stands at every moment. It is paced by
 * what happens and not by the calendar, so a day takes longer the more was read on it, and every
 * month ends in a short rest.
 */

/** Rows on screen. */
export const SHOWN = 5
const MOST_RACERS = 24
/** Series that may stand beside the race as a large cover. */
export const MOST_LEADERS = 12
/** How long the last chapters take to land once the last day is over, and one on its way, in ms. */
export const TAIL = 1250
export const FLY = 950
const REST = 420
/** The tables hold one value per this many ms. */
const STEP = 20

export interface Runner {
  s: number
  /** Pieces and chapters so far. */
  v: number
  chapters: number
  /** How wide its pieces are: a row is as long as its chapters, also when a piece stands for several. */
  wide: number
  rank: number
  /** How clearly its words can be read, and whether it is one of the five. */
  say: number
  inn: number
}

export interface Race {
  total: number
  racers: number[]
  /** Row of a series, or -1. */
  rowOf: Int16Array
  /** When a day begins, in ms, and which day it is at a moment. */
  ms(day: number): number
  day(ms: number): number
  at(ms: number): Runner[]
  /** How many pieces of width 1 fill the width at a moment. */
  top(ms: number): number
  final: Runner[]
  finalTop: number
  /** Who leads from which moment on. */
  leads: { from: number; s: number }[]
  /** Slot of a leader's large cover. */
  slot: Map<number, number>
}

export function runRace(year: RewindYear): Race {
  const { days, months, pieces, series } = year
  const began = pieces[0]?.d ?? 0
  const rests = months.slice(0, -1).flatMap((m) => (m.end > began ? [m.end] : []))
  const total = clamp(2130 * months.length, 7000, 19000)
  // Nothing happens before the first chapter, and little in a week without one.
  let idle = 0
  const weight = year.perDay.map((n, d) => {
    idle = n ? 0 : idle + 1
    return d < began ? 0.04 : idle > 7 ? 0.3 : 1 + 0.2 * n
  })
  const perWeight = (total - REST * rests.length) / weight.reduce((a, b) => a + b, 0)
  const starts: number[] = []
  let clock = 0
  weight.forEach((w, d) => {
    starts.push(clock)
    clock += w * perWeight
    if (rests.includes(d + 1)) clock += REST
  })
  const ms = (x: number) => {
    const d = clamp(Math.floor(x), 0, days - 1)
    return starts[d] + clamp(x - d, 0, 1) * weight[d] * perWeight
  }
  const day = (s: number) => {
    if (s <= 0) return clamp(s / 200, -1, 0)
    if (s >= total) return days
    let lo = 0
    let hi = days - 1
    while (lo < hi) {
      const m = (lo + hi + 1) >> 1
      if (starts[m] <= s) lo = m
      else hi = m - 1
    }
    return lo + clamp((s - starts[lo]) / (weight[lo] * perWeight), 0, 1)
  }

  // Everybody who was ever in the top five.
  const counts = new Float64Array(series.length)
  const ever = new Set<number>()
  let next = 0
  for (let d = 0; d < days; d++) {
    const from = next
    for (; next < pieces.length && pieces[next].d === d; next++) counts[pieces[next].s] += pieces[next].n
    if (next === from) continue
    const ranked = series.map((s) => s.i).filter((s) => counts[s] > 0).sort((a, b) => counts[b] - counts[a] || a - b)
    for (const s of ranked.slice(0, SHOWN)) ever.add(s)
  }
  const racers = [...ever].sort((a, b) => a - b).slice(0, MOST_RACERS)
  const rowOf = new Int16Array(series.length).fill(-1)
  racers.forEach((s, a) => (rowOf[s] = a))

  // How far each has come after every day. On a tie, whoever was ahead stays ahead.
  const cumulate = (of: (p: (typeof pieces)[number]) => number) =>
    racers.map((s) => {
      const per = new Float64Array(days + 1)
      for (const i of series[s].pieces) per[pieces[i].d + 1] += of(pieces[i])
      for (let d = 1; d <= days; d++) per[d] += per[d - 1]
      return per
    })
  const tiles = cumulate(() => 1)
  const chapters = pieces.length === year.chapters ? tiles : cumulate((p) => p.n)
  let last = racers.map((_, a) => a)
  const place = Array.from({ length: days + 1 }, (_, d) => {
    const order = racers.map((_, a) => a).sort((a, b) => chapters[b][d] - chapters[a][d] || last[a] - last[b])
    last = [...last]
    order.forEach((a, i) => (last[a] = i))
    return last
  })

  // Days are steps; a soft window over them makes one even glide of it.
  const n = Math.ceil((total + TAIL) / STEP) + 1
  const soft = (f: (ms: number) => number, from: number, len: number): Float32Array => {
    const m = Math.round(len / STEP)
    const w = Array.from({ length: m + 1 }, (_, k) => 1 - Math.cos((2 * Math.PI * (k + 0.5)) / (m + 1)))
    const all = w.reduce((a, b) => a + b, 0)
    const back = Math.round(from / STEP)
    const pre = Math.max(0, back) + m + 1
    const raw = Float32Array.from({ length: n + pre + Math.max(0, -back) + 1 }, (_, j) => f((j - pre) * STEP))
    return Float32Array.from({ length: n }, (_, j) => {
      let v = 0
      for (let k = 0; k <= m; k++) v += w[k] * raw[clamp(j + pre - back - k, 0, raw.length - 1)]
      return v / all
    })
  }
  const along = (per: ArrayLike<number>, s: number) => {
    const d = clamp(day(s), 0, days)
    const i = Math.min(days - 1, Math.floor(d))
    return mix(per[i], per[i + 1], d - i)
  }
  const glide = (l: Float32Array, s: number) => {
    const x = clamp(s / STEP, 0, n - 1)
    const i = Math.min(n - 2, Math.floor(x))
    return mix(l[i], l[i + 1], x - i)
  }
  const rank = racers.map((_, a) => {
    const mine = place.map((r) => Math.min(SHOWN + 0.2, r[a]))
    return soft((s) => along(mine, s), 240, 1160)
  })
  // The count follows the chapters as they land, and a row starts to climb once they have.
  const v = tiles.map((per) => soft((s) => along(per, s), 480, 280))
  const count = chapters === tiles ? v : chapters.map((per) => soft((s) => along(per, s), 480, 280))
  const each = sum(chapters.map((per) => per[days])) / Math.max(1, sum(tiles.map((per) => per[days])))
  const wide = racers.map((_, a) => (chapters === tiles ? 1 : chapters[a][days] / tiles[a][days] / each))
  const long = v.map((l, a) => l.map((x) => x * wide[a]))
  const longest = Math.max(0, ...tiles.map((per, a) => per[days] * wide[a]))
  const least = Math.max(12, longest * 0.38)
  const most = Float32Array.from({ length: n }, (_, j) => Math.max(least, ...long.map((l) => l[j])))
  // Where two rows cross, the one behind steps back, and never within a blink.
  const say = racers.map((_, a) => {
    const clear = Float32Array.from({ length: n }, (_, j) => {
      let o = 1
      for (let b = 0; b < racers.length; b++) {
        if (b === a) continue
        const behind = smooth(-0.5, 0.5, long[b][j] - long[a][j]) * smooth(0.5, 1.5, long[b][j])
        o = Math.min(o, 1 - behind * (1 - smooth(0.45, 0.9, Math.abs(rank[b][j] - rank[a][j]))))
      }
      return o
    })
    return soft((s) => clear[clamp(Math.round(s / STEP), 0, n - 1)], -120, 240)
  })
  const inn = rank.map((l) => soft((s) => +(l[clamp(Math.round(s / STEP), 0, n - 1)] < SHOWN - 0.7), -260, 520))
  // The width belongs to the leader, and gives way before the leader needs it.
  const width = soft((s) => most[clamp(Math.round(s / STEP), 0, n - 1)], -800, 800)

  const at = (s: number): Runner[] =>
    racers.map((q, a) => ({
      s: q,
      v: glide(v[a], s),
      chapters: glide(count[a], s),
      wide: wide[a],
      rank: glide(rank[a], s),
      say: glide(say[a], s),
      inn: glide(inn[a], s),
    }))

  const changes: { from: number; s: number }[] = []
  for (let s = 0; s <= total + TAIL; s += STEP) {
    const first = at(s).reduce((a, b) => (b.rank < a.rank ? b : a))
    if (first.v > 0.5 && first.s !== changes[changes.length - 1]?.s) changes.push({ from: s, s: first.s })
  }
  const slot = new Map<number, number>([[0, 0]])
  const leads = changes
    .filter(({ from }, i) => (changes[i + 1]?.from ?? Infinity) - from > 640)
    .filter(({ s }, i, list) => s !== list[i - 1]?.s)
    .filter(({ s }) => {
      if (!slot.has(s) && slot.size < MOST_LEADERS) slot.set(s, slot.size)
      return slot.has(s)
    })

  return {
    total,
    racers,
    rowOf,
    ms,
    day,
    at,
    top: (s) => glide(width, s),
    final: racers.map((s, a) => ({
      s,
      v: tiles[a][days],
      chapters: chapters[a][days],
      wide: wide[a],
      rank: place[days][a],
      say: 1,
      inn: +(place[days][a] < SHOWN),
    })),
    finalTop: Math.max(least, longest),
    leads,
    slot,
  }
}

/** Which leader stands beside the race at a moment, or -1 before the first. */
export const leadAt = (race: Race, s: number): number => lastIndex(race.leads, (l) => s >= l.from - 130)

export const monthOfRace = (year: RewindYear, day: number): number =>
  year.months.indexOf(monthAt(year, Math.max(0, day - 0.02)))

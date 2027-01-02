import type { RewindDto, RewindSeriesDto } from '../../api/rewind'

/**
 * The payload turned into what the pages of Rewind ask for. Plain numbers and no words, so every
 * decision about what a year has to say is in one place and can be tested without a screen.
 */

export interface YearSeries extends RewindSeriesDto {
  /** Its place by chapters read, 0 for the most. */
  i: number
  chapters: number
  /** How many days of the year it was read on. */
  days: number
  /** Its pieces, in reading order. */
  pieces: number[]
  /** May be named and shown on the card, which is made to be passed around. A series that left the library has no rating to go by, so it may not. */
  shareable: boolean
}

/** One piece of the picture: a chapter, or a few of them when somebody read more than can be drawn. */
export interface Chapter {
  i: number
  /** Series, by place. */
  s: number
  /** Day of the year, counted from the first one Rewind shows. */
  d: number
  /** Time of day in hours. */
  h: number
  hr: number
  /** How many chapters it stands for. */
  n: number
  /** Its place among the pieces of its day, its hour and its series. */
  nd: number
  nh: number
  ns: number
}

export interface Month {
  /** 1 to 12. */
  month: number
  /** The first of its days, and the first that is no longer one of them. */
  start: number
  end: number
  chapters: number
  /** False for the month reading began in and the one still running. */
  whole: boolean
}

export interface Streak {
  from: number
  to: number
  days: number
  chapters: number
}

export interface BiggestDay {
  day: number
  chapters: number
  pieces: number[]
  /** How many of its pieces came before the longest break, or all of them when there was none. */
  early: number
  /** The same in chapters. */
  earlyChapters: number
  /** When the reading stopped and when it went on, in hours. Null without a break worth showing. */
  pause: [number, number] | null
}

export interface GenreView {
  kind: 'top' | 'pair' | 'neither'
  genres: string[]
  /** Share of the chapters whose genres are known. */
  share: number
  /** Per series. */
  on: boolean[]
}

export interface Score {
  s: number
  mine: number
  theirs: number
  /** Mine minus theirs. */
  diff: number
}

export interface FirstDate {
  s: number
  chapters: number
  /** Chapters it has in all, null once it was removed. */
  of: number | null
  /** The last piece read of it. */
  last: number
}

export type TimeOfDay = 'night' | 'early' | 'day' | 'evening'
export type Pace = 'binge' | 'steady' | 'sometimes'

export interface Habit {
  id: 'time' | 'pace' | 'finish'
  /** Which end of the scale the reader is on. */
  right: boolean
  /** Where the dot stands, 0 left and 1 right. */
  at: number
  /** Which pieces light up: the ones that put the dot on its side. */
  lit: Uint8Array
  /** How many chapters those are. */
  chapters: number
}

export interface RewindYear {
  year: number
  /** 1 to 12 when this is one month of it, which every page then speaks of. */
  month: number | null
  firstDay: Date
  lastDay: Date
  /** Days Rewind covers. */
  days: number
  /** The year is over, or this is its last day. */
  over: boolean
  chapters: number
  hours: number
  series: YearSeries[]
  pieces: Chapter[]
  /** Chapters per day and per hour, and the same in pieces. */
  perDay: number[]
  perHour: number[]
  tilesDay: number[]
  tilesHour: number[]
  readDays: number
  months: Month[]
  quiet: Month | null
  busy: Month | null
  genres: GenreView[]
  /** The hour with the most chapters. */
  peakHour: number
  /** The full hour that splits the reading most evenly, and the share before it. */
  seam: number
  streak: Streak
  top: BiggestDay
  finished: number[]
  open: number[]
  scores: Score[]
  dates: FirstDate[]
  time: TimeOfDay
  pace: Pace
  habits: Habit[]
}

/** A day with this many chapters counts as reading in one go. */
export const BINGE = 15
/** A pause shorter than this does not split the biggest day in two. */
const BREAK_HOURS = 2
const DATE_CHAPTERS = 5
const DATE_LEFT = 20
const DATE_DAYS = 30
export const MAX_DATES = 6

/** Who something was made for, or a rating rather than a subject: true of a series, but no answer to "what did you read". */
const NO_SUBJECT = new Set([
  'Josei', 'Seinen', 'Shoujo', 'Shounen', 'Ecchi', 'Adult', 'Erotica', 'Hentai', 'Pornographic', 'Smut',
])

export const sum = (list: readonly number[]) => list.reduce((a, b) => a + b, 0)
const DAY = 86_400_000
const utc = (day: string) => {
  const [y, m, d] = day.split('-').map(Number)
  return Date.UTC(y, m - 1, d)
}

export function isNight(hour: number): boolean {
  return hour >= 23 || hour < 7
}
export function timeOf(hour: number): TimeOfDay {
  return isNight(hour) ? 'night' : hour < 11 ? 'early' : hour < 18 ? 'day' : 'evening'
}

interface Read {
  s: number
  d: number
  h: number
  n: number
}

/**
 * Chapters of a series share a piece once there are too many to draw: those of the same hour first, and only
 * when that is not enough those of the same day, which then lie in the hour of the first. A year with more
 * series on more days than that keeps one piece for each.
 */
function packed(reads: Read[], most: number): Read[] {
  const pack = (key: (r: Read) => string, k: number): Read[] => {
    const out: Read[] = []
    const open = new Map<string, Read>()
    for (const r of reads) {
      let left = r.n
      const at = key(r)
      const last = open.get(at)
      if (last && last.n < k) {
        const take = Math.min(left, k - last.n)
        last.n += take
        left -= take
      }
      for (; left > 0; left -= k) {
        const piece = { ...r, n: Math.min(k, left) }
        out.push(piece)
        open.set(at, piece)
      }
    }
    return out
  }
  const byHour = (r: Read) => `${r.s} ${r.d} ${Math.floor(r.h)}`
  const byDay = (r: Read) => `${r.s} ${r.d}`
  if (sum(reads.map((r) => r.n)) <= most) return pack(byHour, 1)
  for (const key of [byHour, byDay]) {
    if (new Set(reads.map(key)).size > most) continue
    for (let k = 2; ; k++) {
      const out = pack(key, k)
      if (out.length <= most) return out
    }
  }
  return pack(byDay, Infinity)
}

function monthsOf(first: Date, days: number, perDay: number[], from: string, to: string): Month[] {
  const out: Month[] = []
  for (let d = 0; d < days; d++) {
    const at = new Date(first.getFullYear(), first.getMonth(), first.getDate() + d)
    const last = out[out.length - 1]
    if (!last || last.month !== at.getMonth() + 1) {
      out.push({ month: at.getMonth() + 1, start: d, end: d + 1, chapters: perDay[d], whole: true })
    } else {
      last.end = d + 1
      last.chapters += perDay[d]
    }
  }
  if (out.length && !from.endsWith('-01')) out[0].whole = false
  if (out.length) {
    const [y, m, d] = to.split('-').map(Number)
    if (d < new Date(y, m, 0).getDate()) out[out.length - 1].whole = false
  }
  return out
}

function longestStreak(perDay: number[]): Streak {
  let best: Streak = { from: 0, to: -1, days: 0, chapters: 0 }
  for (let d = 0; d < perDay.length; d++) {
    if (!perDay[d]) continue
    const from = d
    let chapters = 0
    while (d < perDay.length && perDay[d]) chapters += perDay[d++]
    const run = { from, to: d - 1, days: d - from, chapters }
    if (run.days > best.days || (run.days === best.days && run.chapters > best.chapters)) best = run
  }
  return best
}

function biggestDay(pieces: Chapter[], perDay: number[]): BiggestDay {
  const chapters = Math.max(0, ...perDay)
  const day = Math.max(0, perDay.indexOf(chapters))
  const mine = pieces.filter((p) => p.d === day)
  let early = mine.length
  let pause: [number, number] | null = null
  for (let k = 1; k < mine.length; k++) {
    const gap = mine[k].h - mine[k - 1].h
    // A single straggler on either side is no second round.
    if (gap >= BREAK_HOURS && gap > (pause ? pause[1] - pause[0] : 0) && k >= 3 && mine.length - k >= 3) {
      early = k
      pause = [mine[k - 1].h, mine[k].h]
    }
  }
  return {
    day,
    chapters,
    pieces: mine.map((p) => p.i),
    early,
    earlyChapters: sum(mine.slice(0, early).map((p) => p.n)),
    pause,
  }
}

function genreViews(series: YearSeries[]): GenreView[] {
  const known = sum(series.filter((s) => s.genres.length > 0).map((s) => s.chapters))
  if (known < 10) return []
  const share = (on: (s: YearSeries) => boolean) => sum(series.filter((s) => s.genres.length > 0 && on(s)).map((s) => s.chapters)) / known
  const names = [...new Set(series.flatMap((s) => s.genres))].filter((g) => !NO_SUBJECT.has(g))
  const ranked = names.map((g) => ({ g, share: share((s) => s.genres.includes(g)) })).sort((a, b) => b.share - a.share)
  const top = ranked[0]
  if (!top) return []
  const view = (kind: GenreView['kind'], genres: string[], on: (s: YearSeries) => boolean): GenreView => ({
    kind,
    genres,
    share: share(on),
    on: series.map(on),
  })
  const views = [view('top', [top.g], (s) => s.genres.includes(top.g))]
  // The second is the one that turns up with the first most often, not the one that is merely frequent.
  const partner = ranked
    .slice(1)
    .map(({ g }) => ({ g, share: share((s) => s.genres.includes(top.g) && s.genres.includes(g)) }))
    .sort((a, b) => b.share - a.share)[0]
  if (partner && partner.share >= 0.05) {
    views.push(view('pair', [top.g, partner.g], (s) => s.genres.includes(top.g) && s.genres.includes(partner.g)))
    const neither = view(
      'neither',
      [top.g, partner.g],
      (s) => s.genres.length > 0 && !s.genres.includes(top.g) && !s.genres.includes(partner.g),
    )
    if (neither.share >= 0.01) views.push(neither)
  }
  return views
}

/** The full hour that comes closest to splitting the reading in two. Kept off the edges, where one half would have no room. */
function evenSplit(perHour: number[], all: number): number {
  let best = 12
  let off = 2
  let before = sum(perHour.slice(0, 2))
  for (let h = 2; h <= 22; h++) {
    const far = Math.abs(before / all - 0.5)
    if (far < off) {
      off = far
      best = h
    }
    before += perHour[h]
  }
  return best
}

function readingHabits(pieces: Chapter[], series: YearSeries[], perDay: number[], perHour: number[], chapters: number, readDays: number) {
  const times: Record<TimeOfDay, number> = { night: 0, early: 0, day: 0, evening: 0 }
  perHour.forEach((n, h) => {
    times[timeOf(h)] += n
  })
  const time = (Object.keys(times) as TimeOfDay[]).reduce((a, b) => (times[b] > times[a] ? b : a))
  const inOneGo = sum(perDay.filter((n) => n >= BINGE)) / chapters
  const pace: Pace = inOneGo >= 0.5 ? 'binge' : readDays / perDay.length >= 0.5 ? 'steady' : 'sometimes'

  const habit = (id: Habit['id'], onRight: (p: Chapter) => boolean): Habit => {
    const rightChapters = sum(pieces.filter(onRight).map((p) => p.n))
    const at = rightChapters / chapters
    const right = at >= 0.5
    return {
      id,
      right,
      at,
      lit: Uint8Array.from(pieces, (p) => +(onRight(p) === right)),
      chapters: right ? rightChapters : chapters - rightChapters,
    }
  }
  return {
    time,
    pace,
    habits: [
      habit('time', (p) => p.hr >= 18 || p.hr < 7),
      habit('pace', (p) => perDay[p.d] >= BINGE),
      habit('finish', (p) => !series[p.s].finished),
    ],
  }
}

function firstDates(series: YearSeries[], pieces: Chapter[], days: number): FirstDate[] {
  return series
    .filter((s) => {
      const last = pieces[s.pieces[s.pieces.length - 1]]
      return (
        s.started &&
        !s.finished &&
        s.days === 1 &&
        s.chapters <= DATE_CHAPTERS &&
        (s.left === null || s.left >= DATE_LEFT) &&
        days - 1 - last.d >= DATE_DAYS
      )
    })
    .sort((a, b) => Number(!!b.coverUrl) - Number(!!a.coverUrl) || (b.left ?? 0) - (a.left ?? 0))
    .map((s) => ({
      s: s.i,
      chapters: s.chapters,
      of: s.left === null ? null : s.left + s.chapters,
      last: s.pieces[s.pieces.length - 1],
    }))
}

/** `most`: how many pieces can be drawn. */
export function readYear(data: RewindDto, most: number): RewindYear {
  const [fy, fm, fd] = data.firstDay.split('-').map(Number)
  const [ly, lm, ld] = data.lastDay.split('-').map(Number)
  const firstDay = new Date(fy, fm - 1, fd)
  const lastDay = new Date(ly, lm - 1, ld)
  const days = Math.max(1, Math.round((utc(data.lastDay) - utc(data.firstDay)) / DAY) + 1)
  const inRange = data.reads.filter(([s, d, , n]) => n > 0 && d >= 0 && d < days && data.series[s])

  const counts = data.series.map(() => 0)
  const seen = data.series.map(() => Infinity)
  const daySets = data.series.map(() => new Set<number>())
  inRange.forEach(([s, d, , n], at) => {
    counts[s] += n
    seen[s] = Math.min(seen[s], at)
    daySets[s].add(d)
  })
  const order = data.series
    .map((_, s) => s)
    .filter((s) => counts[s] > 0)
    .sort((a, b) => counts[b] - counts[a] || seen[a] - seen[b])
  const place = new Map(order.map((s, i) => [s, i]))
  const series = order.map(
    (s, i): YearSeries => ({ ...data.series[s], i, chapters: counts[s], days: daySets[s].size, pieces: [], shareable: data.series[s].mature === false }),
  )

  const perDay = Array<number>(days).fill(0)
  const perHour = Array<number>(24).fill(0)
  const tilesDay = Array<number>(days).fill(0)
  const tilesHour = Array<number>(24).fill(0)
  const reads = inRange.map(([s, d, m, n]) => ({ s: place.get(s) ?? 0, d, h: Math.min(23.99, m / 60), n }))
  for (const r of reads) {
    perDay[r.d] += r.n
    perHour[Math.floor(r.h)] += r.n
  }
  const pieces = packed(reads, most).map((r, i): Chapter => {
    const hr = Math.floor(r.h)
    const mine = series[r.s].pieces
    mine.push(i)
    return { i, ...r, hr, nd: tilesDay[r.d]++, nh: tilesHour[hr]++, ns: mine.length - 1 }
  })

  const chapters = sum(perDay)
  const readDays = perDay.filter((n) => n > 0).length
  const months = monthsOf(firstDay, days, perDay, data.firstDay, data.lastDay)
  const read = months.filter((m) => m.chapters > 0)
  const busy = read.length >= 2 && chapters >= 20 ? read.reduce((a, b) => (b.chapters > a.chapters ? b : a)) : null
  const calm = months.filter((m) => m.whole && m !== busy)
  const quiet = busy && months.length >= 3 && calm.length ? calm.reduce((a, b) => (b.chapters < a.chapters ? b : a)) : null

  return {
    year: data.year,
    month: data.month,
    firstDay,
    lastDay,
    days,
    over: lm === 12 && ld === 31,
    chapters,
    hours: data.readingSeconds / 3600,
    series,
    pieces,
    perDay,
    perHour,
    tilesDay,
    tilesHour,
    readDays,
    months,
    quiet,
    busy,
    genres: genreViews(series),
    peakHour: perHour.indexOf(Math.max(...perHour)),
    seam: evenSplit(perHour, Math.max(1, chapters)),
    streak: longestStreak(perDay),
    top: biggestDay(pieces, perDay),
    finished: series.filter((s) => s.finished).map((s) => s.i),
    open: series.filter((s) => !s.finished).map((s) => s.i),
    scores: series
      .filter((s) => s.rating !== null && s.communityRating !== null)
      .map((s) => {
        const theirs = Math.round((s.communityRating ?? 0) * 10) / 10
        const mine = s.rating ?? 0
        return { s: s.i, mine, theirs, diff: Math.round((mine - theirs) * 10) / 10 }
      })
      .sort((a, b) => b.diff - a.diff),
    dates: firstDates(series, pieces, days),
    ...readingHabits(pieces, series, perDay, perHour, Math.max(1, chapters), readDays),
  }
}

/** The day `d` of a year as a date. */
export const dateAt = (y: RewindYear, d: number): Date =>
  new Date(y.firstDay.getFullYear(), y.firstDay.getMonth(), y.firstDay.getDate() + Math.floor(d))

export const monthAt = (y: RewindYear, d: number): Month =>
  y.months.find((m) => d < m.end) ?? y.months[y.months.length - 1]

/** Chapters read up to and including day `d`. */
export function readBy(y: RewindYear, d: number): number {
  let n = 0
  for (let i = 0; i <= Math.min(y.days - 1, d); i++) n += y.perDay[i]
  return n
}
export const chaptersBefore = (y: RewindYear, hour: number): number => sum(y.perHour.slice(0, hour))

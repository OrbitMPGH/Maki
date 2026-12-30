import type { RewindCardDto, RewindDto, RewindSeriesDto, RewindShelfItemDto } from '../../src/api/rewind'

/** Made-up series, so a story never leans on what is in the library of the other mocks. */
const TITLES: [title: string, genres: string[]][] = [
  ['Lanterns over Kitahama', ['Drama', 'Romance']],
  ['The Clockmaker’s Third Son', ['Action', 'Fantasy']],
  ['Saltwater Alchemist', ['Action', 'Fantasy', 'Adventure']],
  ['Nine Steps to the Moon', ['Romance', 'Slice of Life']],
  ['Paper Dragon Express', ['Action', 'Comedy']],
  ['Midnight Ramen Club', ['Comedy', 'Slice of Life']],
  ['A Garden for the Last Titan', ['Action', 'Drama']],
  ['Hollow Star Courier', ['Action', 'Sci-Fi']],
  ['The Quiet Exorcist', ['Horror', 'Supernatural']],
  ['Second Base, First Love', ['Romance', 'Sports']],
  ['Wolves of the Tram Line', ['Mystery', 'Thriller']],
  ['Tiny Witch, Big Mortgage', ['Comedy', 'Fantasy']],
  ['Ash and Umbrella', ['Drama', 'Mystery']],
  ['Checkmate at Dawn', ['Drama', 'Psychological']],
  ['My Neighbour Is a Lighthouse', ['Comedy', 'Romance']],
  ['Iron Petals', ['Action', 'Historical']],
  ['The Last Vending Machine', ['Mystery', 'Sci-Fi']],
  ['Goodbye, Professor Crow', ['Drama', 'Supernatural']],
]

/** The series from here on are opened once and left alone. */
const TRIED = 12

/** Deterministic 0..1 noise: the same year every time. */
const noise = (i: number) => {
  const x = Math.sin(i * 127.1 + 311.7) * 43758.5453
  return x - Math.floor(x)
}

const series = (count: number): RewindSeriesDto[] =>
  TITLES.slice(0, count).map(([title, genres], i) => {
    const finished = i < TRIED && i % 4 === 1
    return {
      seriesId: i + 1,
      title,
      coverUrl: `/mock/cover/rewind-${i + 1}.svg`,
      left: finished ? 0 : 24 + i * 7,
      genres,
      mature: false,
      finished,
      started: i >= TRIED || i % 3 !== 0,
      rating: i % 5 === 4 ? null : 5 + (i % 5),
      communityRating: 7.2 + (i % 4) * 0.4,
    }
  })

const total = (reads: RewindDto['reads']) => reads.reduce((sum, r) => sum + r[3], 0)

/** A whole year with something to say on every page. */
export function fullYear(year = 2026): RewindDto {
  const reads: RewindDto['reads'] = []
  const tried = new Map([20, 45, 80, 130, 170, 220].map((d, i) => [d, TRIED + i]))
  for (let d = 0; d < 365; d++) {
    const at = (minute: number, s: number, n = 1) => reads.push([s, d, minute, n])
    const once = tried.get(d)
    if (once !== undefined) for (let k = 0; k < 2; k++) at(600 + k * 6, once)
    if (d === 200) {
      // One long day, with a break in the middle of it.
      for (let k = 0; k < 22; k++) at(540 + k * 7, 1)
      for (let k = 0; k < 24; k++) at(1200 + k * 7, 2)
      continue
    }
    const quiet = d >= 32 && d < 59
    const run = d >= 100 && d < 124
    if (!run && noise(d) < (quiet ? 0.92 : 0.4)) continue
    const chapters = 1 + Math.floor(noise(d + 500) * 7)
    const late = noise(d + 900) < 0.6
    const s = Math.min(11, Math.floor(noise(Math.floor(d / 9) + 70) * 5) + Math.floor(d / 60))
    for (let k = 0; k < chapters; k++) at((late ? 1290 : 420) + k * 9, s)
  }
  return {
    year,
    month: null,
    firstDay: `${year}-01-01`,
    lastDay: `${year}-12-31`,
    chapters: total(reads),
    volumes: 0,
    readingSeconds: total(reads) * 330,
    series: series(TITLES.length),
    reads,
  }
}

/** Somebody who found Maki in December and read a little. */
export function smallYear(year = 2026): RewindDto {
  const reads: RewindDto['reads'] = [[0, 0, 1200, 3], [0, 1, 1210, 2], [1, 4, 800, 1]]
  return {
    year,
    month: null,
    firstDay: `${year}-12-20`,
    lastDay: `${year}-12-31`,
    chapters: total(reads),
    volumes: 0,
    readingSeconds: total(reads) * 330,
    series: series(2),
    reads,
  }
}

/** One finished month of the full year, with one long evening added. */
export function oneMonth(month = 4, year = 2026): RewindDto {
  const whole = fullYear(year)
  const pad = (n: number) => String(n).padStart(2, '0')
  const from = Math.round((Date.UTC(year, month - 1, 1) - Date.UTC(year, 0, 1)) / 86_400_000)
  const days = new Date(year, month, 0).getDate()
  const evening = Array.from({ length: 14 }, (_, k): RewindDto['reads'][number] => [2, 11, 1200 + k * 7, 1])
  const reads = whole.reads
    .flatMap(([s, d, m, n]): RewindDto['reads'] => (d >= from && d < from + days ? [[s, d - from, m, n]] : []))
    .concat(evening)
    .sort((a, b) => a[1] - b[1] || a[2] - b[2])
  return {
    ...whole,
    month,
    firstDay: `${year}-${pad(month)}-01`,
    lastDay: `${year}-${pad(month)}-${pad(days)}`,
    chapters: total(reads),
    readingSeconds: total(reads) * 330,
    reads,
  }
}

const covers = (...of: number[]) => of.map((i) => `/mock/cover/rewind-${i}.svg`)

/** The running year, five months with fewer covers each time, and the year before. */
export const rewindShelf: RewindShelfItemDto[] = [
  { year: 2026, month: null, chapters: 675, covers: covers(1, 2, 3, 4), running: true, new: false },
  { year: 2026, month: 9, chapters: 279, covers: covers(5, 6, 7, 8), running: false, new: true },
  { year: 2026, month: 8, chapters: 142, covers: covers(2, 9, 4), running: false, new: false },
  { year: 2026, month: 6, chapters: 61, covers: covers(3, 1), running: false, new: false },
  { year: 2026, month: 4, chapters: 133, covers: covers(10), running: false, new: false },
  { year: 2025, month: 12, chapters: 12, covers: [], running: false, new: false },
  { year: 2025, month: null, chapters: 1204, covers: covers(11, 12, 1, 6), running: false, new: true },
]

export const rewindCard: RewindCardDto = { show: true, year: 2026, watched: false, page: null }

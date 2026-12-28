import { clamp, rnd } from './flight/math'
import type { RewindYear } from './year'

/**
 * The wall of covers: which cover hangs where, and which of them write the year. Columns are shifted
 * by half a cover close up, and stand level from far away, where the digits are read.
 */

const COLS = 48
const ROWS = 28
/** Where the ninja hangs: close enough to the middle to be found. */
const NINJA_AT = 24

const DIGITS = {
  wide: {
    0: '.#####. ####### ###.### ###.### ###.### ###.### ###.### ####### .#####.',
    1: '...###. ..####. .#####. ...###. ...###. ...###. ...###. .###### .######',
    2: '.#####. ####### ###.### ....### ...###. ..###.. .###... ####### #######',
    3: '.#####. ####### ###.### ....### ..####. ....### ###.### ####### .#####.',
    4: '....### ...#### ..##### .###### ###.### ####### ####### ....### ....###',
    5: '####### ####### ###.... ######. ####### ....### ###.### ####### .#####.',
    6: '.#####. ####### ###.### ###.... ######. ###.### ###.### ####### .#####.',
    7: '####### ####### ....### ...###. ...###. ..###.. ..###.. .###... .###...',
    8: '.#####. ####### ###.### ###.### .#####. ###.### ###.### ####### .#####.',
    9: '.#####. ####### ###.### ###.### .###### ....### ###.### ####### .#####.',
  },
  narrow: {
    0: '.####. ###### ##..## ##..## ##..## ##..## ##..## ###### .####.',
    1: '..##.. .###.. ####.. ..##.. ..##.. ..##.. ..##.. ###### ######',
    2: '.####. ###### ##..## ....## ...### ..###. .###.. ###### ######',
    3: '.####. ###### ##..## ....## ..###. ....## ##..## ###### .####.',
    4: '...### ..#### .##.## ##..## ##..## ###### ###### ....## ....##',
    5: '###### ###### ##.... #####. ###### ....## ##..## ###### .####.',
    6: '.####. ###### ##..## ##.... #####. ##..## ##..## ###### .####.',
    7: '###### ###### ....## ...##. ...##. ..##.. ..##.. .##... .##...',
    8: '.####. ###### ##..## ##..## .####. ##..## ##..## ###### .####.',
    9: '.####. ###### ##..## ##..## .##### ....## ##..## ###### .####.',
  },
} as const

/** The four digits as places in the wall's grid. */
export interface Lettering {
  left: number
  top: number
  /** Covers per digit, and between two of them. */
  cols: number
  gap: number
  rows: number
  /** Covers over all four. */
  wide: number
}

export interface Wall {
  cols: number
  rows: number
  /** The cover that hangs in the middle of the screen close up. */
  mid: [number, number]
  /** Column and row of each spot: first the chapters, then the ninja, then the covers that only fill the wall. */
  col: Int16Array
  row: Int16Array
  chapters: number
  /** Which series each filler shows. */
  fillers: Int16Array
  lettering: Lettering
  /** Which spots write the year, and which the next one. */
  now: Uint8Array
  next: Uint8Array
}

function letters(year: number, col: Int16Array, row: Int16Array, at: Lettering, narrow: boolean): Uint8Array {
  const shapes = String(year)
    .padStart(4, '0')
    .slice(-4)
    .split('')
    .map((n) => DIGITS[narrow ? 'narrow' : 'wide'][Number(n) as 0].split(' '))
  return Uint8Array.from(col, (c, i) => {
    const x = c - at.left
    const y = row[i] - at.top
    const digit = Math.floor(x / (at.cols + at.gap))
    const a = x - digit * (at.cols + at.gap)
    if (x < 0 || digit > 3 || a >= at.cols || y < 0 || y >= at.rows) return 0
    return +(shapes[digit][y][a] === '#')
  })
}

export function buildWall(year: RewindYear, narrow: boolean): Wall {
  const chapters = year.pieces.length
  const grow = Math.max(1, Math.sqrt((chapters + 1) / (COLS * ROWS)))
  const cols = Math.ceil((COLS * grow) / 2) * 2
  const rows = Math.ceil((ROWS * grow) / 2) * 2
  const mid: [number, number] = [cols / 2 + 3, rows / 2]
  const far = ([c, r]: [number, number]) => Math.hypot((c - mid[0]) * 0.7, (r + (c % 2 ? 0.5 : 0) - mid[1]) * 1.06)
  const cells: [number, number][] = []
  for (let c = 0; c < cols; c++) for (let r = 0; r < rows; r++) cells.push([c, r])
  cells.sort((a, b) => far(a) - far(b))

  const n = cells.length
  const col = new Int16Array(n)
  const row = new Int16Array(n)
  const fillers = new Int16Array(Math.max(0, n - chapters - 1))
  const place = (spot: number, [c, r]: [number, number]) => {
    col[spot] = c
    row[spot] = r
  }

  // Different covers wherever you look first: each spot takes the next series that is not near it yet.
  const { series } = year
  const left = series.map((s) => [...s.pieces])
  const shuffled = (list: typeof series) =>
    list.map((s) => [rnd(s.i + 3), s.i]).sort((a, b) => a[0] - b[0]).map((x) => x[1])
  const order = [...shuffled(series.filter((s) => s.coverUrl)), ...shuffled(series.filter((s) => !s.coverUrl))]
  const at = new Map<number, number>()
  const key = (c: number, r: number) => (c + 4) * 1000 + r + 4
  const nearby = (c: number, r: number) => {
    const found = new Set<number>()
    for (let a = -2; a <= 2; a++) for (let b = -2; b <= 2; b++) found.add(at.get(key(c + a, r + b)) ?? -1)
    return found
  }
  let turn = 0
  const pick = (near: Set<number>, ok: (s: number) => boolean) => {
    for (let j = 0; j < order.length; j++) {
      const s = order[(turn + j) % order.length]
      if (ok(s) && !near.has(s)) {
        turn += j + 1
        return s
      }
    }
    return -1
  }
  const ninja = Math.min(NINJA_AT, chapters)
  let hung = 0
  let filled = 0
  cells.forEach((cell, spot) => {
    const [c, r] = cell
    if (spot === ninja) return place(chapters, cell)
    const near = nearby(c, r)
    if (hung < chapters) {
      let s = pick(near, (x) => left[x].length > 0 && (series[x].coverUrl !== null || hung > 60))
      if (s < 0) s = left.reduce((best, list, x) => (list.length > (left[best]?.length ?? 0) ? x : best), 0)
      const piece = left[s].shift()
      if (piece === undefined) return
      at.set(key(c, r), s)
      place(piece, cell)
      hung++
      return
    }
    let s = pick(near, (x) => series[x].coverUrl !== null)
    if (s < 0) s = order[(turn = (turn + 1) % order.length)]
    at.set(key(c, r), s)
    fillers[filled] = s
    place(chapters + 1 + filled++, cell)
  })

  const digit = narrow ? { cols: 6, gap: 1, rows: 9, drop: 3 } : { cols: 7, gap: 1, rows: 9, drop: 6 }
  const wide = digit.cols * 4 + digit.gap * 3
  const lettering: Lettering = {
    left: Math.round((cols - wide) / 2),
    top: rows / 2 - digit.drop,
    cols: digit.cols,
    gap: digit.gap,
    rows: digit.rows,
    wide,
  }
  const wall: Wall = {
    cols,
    rows,
    mid,
    col,
    row,
    chapters,
    fillers,
    lettering,
    now: letters(year.year, col, row, lettering, narrow),
    next: letters(year.year + 1, col, row, lettering, narrow),
  }
  dress(wall, year)
  return wall
}

/** What is lit should be worth looking at: a series without a cover gives its place in the digits to one that has one. */
function dress(wall: Wall, year: RewindYear): void {
  const { col, row, now, next, chapters } = wall
  const seriesOf = (spot: number) =>
    spot < chapters ? year.pieces[spot].s : spot === chapters ? -1 : wall.fillers[spot - chapters - 1]
  const covered = (spot: number) => spot !== chapters && year.series[seriesOf(spot)].coverUrl !== null
  const lit = (spot: number) => now[spot] || next[spot]
  const grid = new Map<number, number>()
  col.forEach((c, spot) => grid.set(c * 1000 + row[spot], spot))
  const spare: number[] = []
  for (let i = 0; i < col.length; i++) if (!lit(i) && covered(i)) spare.push(i)
  spare.sort((a, b) => rnd(a) - rnd(b))
  for (let i = 0; i < col.length; i++) {
    if (!lit(i) || i === chapters || covered(i)) continue
    const near = new Set<number>()
    for (let a = -2; a <= 2; a++) {
      for (let b = -1; b <= 1; b++) {
        const spot = grid.get((col[i] + a) * 1000 + row[i] + b)
        if (spot !== undefined) near.add(seriesOf(spot))
      }
    }
    const found = spare.findIndex((j) => !near.has(seriesOf(j)))
    const j = spare.splice(Math.max(0, found), 1)[0]
    if (j === undefined) return
    for (const list of [col, row]) [list[i], list[j]] = [list[j], list[i]]
    for (const list of [now, next]) [list[i], list[j]] = [list[j], list[i]]
    grid.set(col[i] * 1000 + row[i], i)
    grid.set(col[j] * 1000 + row[j], j)
  }
}

/** How far along the four digits a column is, 0 at the first and 1 at the last. */
export const alongDigits = ({ left, wide }: Lettering, c: number): number => clamp((c - left) / wide, 0, 1)

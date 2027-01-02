import type { FileGroup, FileRun, SeriesMapFile } from '../api/health'

/** What a mark of the strip and a square of the map can show, the worst first. */
export const MAP_STATES = ['missing', 'damaged', 'twice', 'other', 'fine'] as const
export type MapState = (typeof MAP_STATES)[number]

export function mapState(group: FileGroup): MapState {
  if (group === 'fine' || group === 'missing' || group === 'damaged') return group
  return group === 'duplicate' ? 'twice' : 'other'
}

const worse = (a: MapState, b: MapState) => (MAP_STATES.indexOf(a) <= MAP_STATES.indexOf(b) ? a : b)

/** More files than this share marks. */
export const STRIP_MAX = 150

/** One mark per file in reading order. In a long series neighbours share one, which takes its worst state. */
export function stripMarks(runs: readonly FileRun[]): MapState[] {
  const files = runs.flatMap((run) => Array.from({ length: run.count }, () => mapState(run.group)))
  if (files.length <= STRIP_MAX) return files
  return Array.from({ length: STRIP_MAX }, (_, i) => {
    const from = Math.floor((i * files.length) / STRIP_MAX)
    const to = Math.floor(((i + 1) * files.length) / STRIP_MAX)
    return files.slice(from, to).reduce(worse)
  })
}

export const STRIP_HEIGHT = 20
const PITCH = 6
const GAP = 1
const SEPARATE_MAX = 100

/**
 * The strip as one path per state, for a viewBox `width` wide. Trouble stands the full height and fine files
 * are lower, so the two differ without their colours too.
 */
export function stripPaths(marks: readonly MapState[]): { width: number; paths: [MapState, string][] } {
  const paths = new Map<MapState, string>()
  for (let at = 0, count = 1; at < marks.length; at += count) {
    const state = marks[at]
    count = 1
    // The gaps of more marks than this would shimmer in a narrow row, so a run is one shape.
    if (marks.length > SEPARATE_MAX) while (marks[at + count] === state) count++
    const inset = state === 'fine' ? 4 : 0
    const across = count * PITCH - GAP
    const shape = `M${at * PITCH} ${inset}h${across}v${STRIP_HEIGHT - inset * 2}h${-across}z`
    paths.set(state, (paths.get(state) ?? '') + shape)
  }
  return { width: Math.max(1, marks.length * PITCH - GAP), paths: [...paths] }
}

/** Nothing to tell apart: every file is in one state, which the row says in words. */
export const isUniform = (runs: readonly FileRun[]) => runs.every((run) => run.group === runs[0].group)

/** How many files are in a group, and from where to where when they stand together. */
export interface GroupStretch {
  group: FileGroup
  count: number
  first?: string
  last?: string
}

/** What the strip says in words, in reading order of the first file of each group. */
export function stretches(runs: readonly FileRun[]): GroupStretch[] {
  const found = new Map<FileGroup, GroupStretch & { runs: number }>()
  for (const { group, count, first, last } of runs) {
    if (group === 'fine') continue
    const known = found.get(group)
    if (known) Object.assign(known, { count: known.count + count, runs: known.runs + 1 })
    else found.set(group, { group, count, first: first ?? undefined, last: last ?? undefined, runs: 1 })
  }
  return [...found.values()].map(({ runs: parts, first, last, ...rest }) =>
    parts === 1 && first !== undefined && last !== undefined ? { ...rest, first, last } : rest,
  )
}

/** A map with more squares than this folds its fine files. */
export const FOLD_ABOVE = 300

export type MapItem = { file: SeriesMapFile } | { fold: SeriesMapFile[] }

/** The squares of a map. In a long one, fine files that stand together become one square until they are opened. */
export function mapItems(files: readonly SeriesMapFile[], opened: ReadonlySet<number>): MapItem[] {
  if (files.length <= FOLD_ABOVE) return files.map((file) => ({ file }))
  const items: MapItem[] = []
  for (let at = 0; at < files.length; ) {
    let end = at
    while (end < files.length && files[end].group === 'fine') end++
    if (end - at > 1 && !opened.has(files[at].id)) {
      items.push({ fold: files.slice(at, end) })
      at = end
    } else {
      for (const file of files.slice(at, Math.max(end, at + 1))) items.push({ file })
      at = Math.max(end, at + 1)
    }
  }
  return items
}

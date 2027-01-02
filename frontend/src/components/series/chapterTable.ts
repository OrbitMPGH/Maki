import { t as staticT } from '@lingui/core/macro'
import type { ChapterProgressDto } from '../../api/reader'
import type { SourceInfo } from '../../api/hooks'
import type { ChapterDto, SourceMappingDto } from '../../api/types'
import { chapterLabel as houseChapterLabel } from '../../format'

export function chapterLabel(c: ChapterDto): string {
  // A volume entry: a volume file on disk standing in for chapters no source lists.
  if (!c.isOneShot && c.number === null && c.volume !== null) {
    const volume = c.volume
    return staticT`Vol. ${volume}`
  }
  if (c.isOneShot || c.number === null) return c.title ?? staticT`One-shot`
  // Prefer the volume the backing file actually is; fall back to metadata volume.
  const volNum = c.fileVolume ?? (c.volume !== null ? String(c.volume) : null)
  const chapterNumber = c.number
  return houseChapterLabel(chapterNumber, volNum)
}

export interface ReadState {
  read: boolean
  /** A resume position exists and the chapter isn't finished. */
  inProgress: boolean
  /** Read according to Kavita rather than read here, so no page position is known. */
  external: boolean
  /** Ticked off without being read. Counts as read everywhere, but never reached the stats log. */
  watched: boolean
}

/**
 * Read state of one chapter row, straight off its `ChapterProgress` row, the only source of truth
 * for read state. Nothing is inferred from the series' high-water mark: that mark is forward-only
 * and covers every chapter numbered below it, so one stale Kavita read made a whole run of never
 * opened chapters look read, with no way to correct it.
 *
 * `completed` is the sticky read flag; `pageIndex` is a resume position that may move backwards, so
 * a row with a position but no completion is in progress. A row carrying `unreadAt` is a tombstone
 * left by an explicit mark-unread and is plainly unread: its zero position is not progress.
 */
export function readStateOf(p: ChapterProgressDto | undefined): ReadState {
  if (!p || p.unreadAt !== null) {
    return { read: false, inProgress: false, external: false, watched: false }
  }

  return {
    read: p.completed,
    inProgress: !p.completed && p.pageIndex > 0,
    external: p.external,
    watched: p.watched,
  }
}

/**
 * The chapter languages a series' enabled mappings ask their sources for, lower-cased. Null when
 * nothing narrows it down (no mapping, or a source that files chapters under whatever it lists),
 * which `isSkipped` reads as every language.
 */
export function readLanguagesOf(
  mappings: readonly SourceMappingDto[] | undefined,
  sources: readonly SourceInfo[] | undefined,
): ReadonlySet<string> | null {
  const languages = new Set<string>()
  for (const m of mappings ?? []) {
    if (!m.enabled) continue
    const codes = (m.languageFilter ?? '').split(',').map((code) => code.trim().toLowerCase()).filter(Boolean)
    if (codes.length > 0) {
      codes.forEach((code) => languages.add(code))
    } else if (sources?.find((source) => source.name === m.sourceName)?.supportsLanguageFilter) {
      languages.add('en')
    } else {
      return null
    }
  }
  return languages.size > 0 ? languages : null
}

/**
 * Whether the numbers start over in each volume: chapter 1 is in two volumes of one language. The same
 * rule as `VolumeNumbering.Restarts` on the server, which then orders the list by volume first.
 */
export function numbersRestart(chapters: readonly ChapterDto[]): boolean {
  const first = new Map<string, number>()
  return chapters.some((c) => {
    if (c.number !== 1 || c.volume === null) return false
    const seen = first.get(c.language) ?? c.volume
    first.set(c.language, seen)
    return seen !== c.volume
  })
}

/**
 * What language copies of one chapter share, null without a number. A volume's chapter 0 repeats in every
 * series, so it always keeps its volume; the other numbers only where they start over (`byVolume`).
 */
export function slotOf(c: ChapterDto, byVolume: boolean): string | null {
  if (c.number === null) return null
  return c.number > 0 && !byVolume ? `${c.number}` : `${c.number}/${c.volume ?? ''}`
}

type Place = { volume: number; number: number }

const isBefore = (a: Place, b: Place) => a.volume < b.volume || (a.volume === b.volume && a.number < b.number)

/**
 * What `isSkipped` needs from the finished chapters: the furthest finished one per language
 * (lower-cased code), and every finished one in any language.
 */
export type FinishedHighWater = {
  byLanguage: ReadonlyMap<string, Place>
  finished: ReadonlySet<string>
  byVolume: boolean
}

/** Everything is in one volume unless the numbers start over in each; a chapter without one is then the newest, or a prologue. */
const placeOf = (volume: number | null, number: number, byVolume: boolean): Place => ({
  volume: byVolume ? (volume ?? (number < 1 ? -Infinity : Infinity)) : 0,
  number,
})

const placeKey = ({ volume, number }: Place) => `${volume}/${number}`

export function finishedHighWater(
  chapters: readonly ChapterDto[],
  progress: ReadonlyMap<number, ChapterProgressDto>,
): FinishedHighWater {
  const byVolume = numbersRestart(chapters)
  const byLanguage = new Map<string, Place>()
  const finished = new Set<string>()
  for (const c of chapters) {
    if (c.isOneShot || c.number === null || !readStateOf(progress.get(c.id)).read) continue
    const language = c.language.toLowerCase()
    const place = placeOf(c.volume, c.number, byVolume)
    finished.add(placeKey(place))
    const furthest = byLanguage.get(language)
    if (!furthest || isBefore(furthest, place)) byLanguage.set(language, place)
  }
  return { byLanguage, finished, byVolume }
}

/**
 * A chapter the reader walked past: numbered, wanted, unfinished, in a language they read, while a
 * later chapter in that same language is finished: a higher number, or a later volume where the numbers
 * start over in each. Volume entries and one-shots have no
 * number to be passed, and a chapter whose number was finished in another language was read, not
 * skipped. `readLanguages` of null means any language reads. The archived list's count applies the
 * same rule on the server (`LibraryListRows.SkippedCountsAsync`).
 */
export function isSkipped(
  chapter: ChapterDto,
  highWater: FinishedHighWater,
  progress: ReadonlyMap<number, ChapterProgressDto>,
  readLanguages: ReadonlySet<string> | null,
): boolean {
  if (chapter.isOneShot || chapter.number === null || !chapter.wanted) return false
  const language = chapter.language.toLowerCase()
  if (readLanguages !== null && !readLanguages.has(language)) return false
  if (readStateOf(progress.get(chapter.id)).read) return false
  const place = placeOf(chapter.volume, chapter.number, highWater.byVolume)
  const furthest = highWater.byLanguage.get(language)
  return furthest !== undefined && !highWater.finished.has(placeKey(place)) && isBefore(place, furthest)
}

/**
 * The chapter filters worth offering: one with nothing in it is left out, unless it is the one in
 * use. A count that isn't known yet keeps its filter. "All" isn't one of these: it always stands.
 */
export function offeredFilters<T extends { value: string; count?: number }>(filters: readonly T[], inUse: string): T[] {
  return filters.filter((f) => f.count !== 0 || f.value === inUse)
}

export type FileOrigin = { label: string; scraped: boolean; hint: string }

export const CHAPTER_SORTS = ['asc', 'desc', 'releasedAsc', 'releasedDesc'] as const
export type ChapterSort = (typeof CHAPTER_SORTS)[number]
export const CHAPTER_SORT_STORAGE_KEY = 'series-chapter-sort'

/** Volume headings: by `mostHaveVolumes`, always, or never. */
export const CHAPTER_GROUPINGS = ['auto', 'on', 'off'] as const
export const CHAPTER_GROUPING_STORAGE_KEY = 'series-chapter-grouping'

export const isReleaseSort = (sort: ChapterSort) => sort === 'releasedAsc' || sort === 'releasedDesc'
export const isDescendingSort = (sort: ChapterSort) => sort === 'desc' || sort === 'releasedDesc'

/**
 * The chapter list in the requested order. The API sends it in reading order, numbered chapters first with
 * unnumbered one-shots after them; descending by number flips only the numbered run, so a pile of
 * one-shots doesn't bury the latest chapter. Release date sorts keep chapters without a date at
 * the end in either direction, and break ties (a batch released the same day) by number in the
 * same direction as the date.
 */
export function sortChapters(chapters: readonly ChapterDto[], sort: ChapterSort): ChapterDto[] {
  if (sort === 'asc') return [...chapters]
  if (sort === 'desc') {
    return [...chapters.filter((c) => c.number !== null).reverse(), ...chapters.filter((c) => c.number === null)]
  }
  const sign = sort === 'releasedAsc' ? 1 : -1
  const stamp = (c: ChapterDto) => {
    const time = c.releaseDate ? Date.parse(c.releaseDate) : NaN
    return Number.isNaN(time) ? null : time
  }
  const order = new Map(chapters.map((c, i) => [c.id, i]))
  return [...chapters].sort((a, b) => {
    const ta = stamp(a)
    const tb = stamp(b)
    if (ta === null || tb === null) {
      if (ta === tb) return (order.get(a.id) ?? 0) - (order.get(b.id) ?? 0)
      return ta === null ? 1 : -1
    }
    if (ta !== tb) return sign * (ta - tb)
    if (a.number !== null && b.number !== null && a.number !== b.number) return sign * (a.number - b.number)
    return (order.get(a.id) ?? 0) - (order.get(b.id) ?? 0)
  })
}

/** The columns the table lets the reader hide. The chapter number, the switch and the row actions always show. */
export const HIDABLE_CHAPTER_COLUMNS = ['released', 'title', 'source', 'status'] as const
export type HidableChapterColumn = (typeof HIDABLE_CHAPTER_COLUMNS)[number]

export function parseHiddenColumns(raw: string | null): ReadonlySet<HidableChapterColumn> {
  const wanted = new Set((raw ?? '').split(','))
  return new Set(HIDABLE_CHAPTER_COLUMNS.filter((key) => wanted.has(key)))
}

export const serializeHiddenColumns = (hidden: ReadonlySet<HidableChapterColumn>) =>
  HIDABLE_CHAPTER_COLUMNS.filter((key) => hidden.has(key)).join(',')

/**
 * The volume a chapter belongs to: the metadata volume, else the first number of the volume or
 * compilation file backing it ("1-2" files under 1). Null when nothing names one.
 */
export function volumeOf(c: ChapterDto): number | null {
  if (c.volume !== null) return c.volume
  const fromFile = c.fileVolume?.match(/\d+(?:\.\d+)?/)?.[0]
  return fromFile === undefined ? null : Number(fromFile)
}

/** Names a chapter's volume, or the group of those without one. */
export function volumeKeyOf(c: ChapterDto): string {
  const volume = volumeOf(c)
  return volume === null ? 'none' : `v${volume}`
}

/**
 * How many chapters of a finished volume are done. In such a volume every chapter that can be read is, though
 * perhaps in another language or copy, so without a mark of its own. One with Wanted off and no file isn't counted.
 */
export function finishedChapterCount(
  chapters: readonly ChapterDto[],
  progress: ReadonlyMap<number, ChapterProgressDto>,
): number {
  return chapters.filter((c) => c.wanted || c.hasFile || readStateOf(progress.get(c.id)).read).length || chapters.length
}

/**
 * The volumes with nothing left to read: every chapter is read or watched, in one of its languages if
 * it is listed in several. A chapter with Wanted off and no file doesn't keep a volume open. Those
 * without a volume are no volume to finish.
 */
export function finishedVolumes(
  chapters: readonly ChapterDto[],
  progress: ReadonlyMap<number, ChapterProgressDto>,
): ReadonlySet<string> {
  const highWater = finishedHighWater(chapters, progress)
  const readElsewhere = (c: ChapterDto) =>
    c.number !== null && !c.isOneShot && highWater.finished.has(placeKey(placeOf(c.volume, c.number, highWater.byVolume)))
  const finished = new Set<string>()
  const open = new Set<string>()
  for (const c of chapters) {
    if (volumeOf(c) === null) continue
    const read = readStateOf(progress.get(c.id)).read || readElsewhere(c)
    if (read) finished.add(volumeKeyOf(c))
    else if (c.wanted || c.hasFile) open.add(volumeKeyOf(c))
  }
  for (const key of open) finished.delete(key)
  return finished
}

export type VolumeGroup = {
  key: string
  /** Null for the trailing "No volume" group. */
  volume: number | null
  chapters: ChapterDto[]
}

/**
 * Where a chapter stands in the download queue, as far as its volume's heading cares. Held is parked
 * (waiting for an early-access release) or waiting on the reader's import decision, which the
 * queue summary doesn't count as active either.
 */
export type VolumeQueueState = 'active' | 'failed' | 'held'

/** Finished and cancelled items no longer say anything about the chapter. */
export function volumeQueueState(status: string): VolumeQueueState | null {
  if (status === 'Failed') return 'failed'
  if (status === 'Waiting' || status === 'AwaitingImport') return 'held'
  if (status === 'Completed' || status === 'Cancelled') return null
  return 'active'
}

/** Grouping starts on by default only when most chapters name a volume. */
export function mostHaveVolumes(chapters: readonly ChapterDto[]): boolean {
  if (chapters.length === 0) return false
  return chapters.filter((c) => volumeOf(c) !== null).length * 2 > chapters.length
}

/**
 * Splits an already sorted list into volumes, keeping each chapter's place within its group.
 * Groups run in volume order (reversed when descending) with chapters that name no volume last.
 */
export function groupByVolume(chapters: readonly ChapterDto[], descending: boolean): VolumeGroup[] {
  const groups = new Map<string, VolumeGroup>()
  for (const c of chapters) {
    const key = volumeKeyOf(c)
    let group = groups.get(key)
    if (!group) groups.set(key, (group = { key, volume: volumeOf(c), chapters: [] }))
    group.chapters.push(c)
  }
  const sign = descending ? -1 : 1
  return [...groups.values()].sort((a, b) => {
    if (a.volume === null || b.volume === null) return a.volume === b.volume ? 0 : a.volume === null ? 1 : -1
    return sign * (a.volume - b.volume)
  })
}

import { t as staticT } from '@lingui/core/macro'
import type { ChapterProgressDto } from '../../api/reader'
import type { SourceInfo } from '../../api/hooks'
import type { ChapterDto, SourceMappingDto } from '../../api/types'
import { chapterLabel as houseChapterLabel } from '../../format'

export function chapterLabel(c: ChapterDto): string {
  if (!c.isOneShot && c.number === null && c.volume !== null) { const volume = c.volume; return staticT`Vol. ${volume}` }
  if (c.isOneShot || c.number === null) return c.title ?? staticT`One-shot`
  const volNum = c.fileVolume ?? (c.volume !== null ? String(c.volume) : null)
  const chapterNumber = c.number
  return houseChapterLabel(chapterNumber, volNum)
}
export interface ReadState { read: boolean; inProgress: boolean; external: boolean; watched: boolean }

export function readStateOf(p: ChapterProgressDto | undefined): ReadState {
  if (!p || p.unreadAt !== null) { return { read: false, inProgress: false, external: false, watched: false } }
  return { read: p.completed, inProgress: !p.completed && p.pageIndex > 0, external: p.external, watched: p.watched }
}

export function readLanguagesOf(
  mappings: readonly SourceMappingDto[] | undefined,
  sources: readonly SourceInfo[] | undefined,
): ReadonlySet<string> | null {
  const languages = new Set<string>()
  for (const m of mappings ?? []) {
    if (!m.enabled) continue
    const codes = (m.languageFilter ?? '').split(',').map((code) => code.trim().toLowerCase()).filter(Boolean)
    if (codes.length > 0) { codes.forEach((code) => languages.add(code)) } else if (sources?.find((source) => source.name === m.sourceName)?.supportsLanguageFilter) { languages.add('en') } else { return null }
  }
  return languages.size > 0 ? languages : null
}
export type FinishedHighWater =  { byLanguage: ReadonlyMap<string, number>; numbers: ReadonlySet<number> }

export function finishedHighWater(chapters: readonly ChapterDto[], progress: ReadonlyMap<number, ChapterProgressDto>): FinishedHighWater {
  const byLanguage = new Map<string, number>()
  const numbers = new Set<number>()
  for (const c of chapters) {
    if (c.isOneShot || c.number === null || !readStateOf(progress.get(c.id)).read) continue
    const language = c.language.toLowerCase()
    numbers.add(c.number)
    if (c.number > (byLanguage.get(language) ?? -Infinity)) byLanguage.set(language, c.number)
  }
  return { byLanguage, numbers }
}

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
  if (highWater.numbers.has(chapter.number)) return false
  return chapter.number < (highWater.byLanguage.get(language) ?? -Infinity)
}

export function countSkipped(
  chapters: readonly ChapterDto[],
  progress: ReadonlyMap<number, ChapterProgressDto>,
  readLanguages: ReadonlySet<string> | null,
): number { const highWater = finishedHighWater(chapters, progress); return chapters.filter((c) => isSkipped(c, highWater, progress, readLanguages)).length }
export type FileOrigin = { label: string; scraped: boolean; hint: string }
export const CHAPTER_SORTS = ['asc', 'desc', 'releasedAsc', 'releasedDesc'] as const
export type ChapterSort = (typeof CHAPTER_SORTS)[number]
export const isReleaseSort = (sort: ChapterSort) => sort === 'releasedAsc' || sort === 'releasedDesc'
export const isDescendingSort = (sort: ChapterSort) => sort === 'desc' || sort === 'releasedDesc'

export function sortChapters(chapters: readonly ChapterDto[], sort: ChapterSort): ChapterDto[] {
  if (sort === 'asc') return [...chapters]
  if (sort === 'desc') { return [...chapters.filter((c) => c.number !== null).reverse(), ...chapters.filter((c) => c.number === null)] }
  const sign = sort === 'releasedAsc' ? 1 : -1
  const stamp = (c: ChapterDto) => { const time = c.releaseDate ? Date.parse(c.releaseDate) : NaN; return Number.isNaN(time) ? null : time }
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
export const HIDABLE_CHAPTER_COLUMNS = ['released', 'title', 'source', 'status'] as const
export type HidableChapterColumn = (typeof HIDABLE_CHAPTER_COLUMNS)[number]

export function parseHiddenColumns(raw: string | null): ReadonlySet<HidableChapterColumn> {
  const wanted = new Set((raw ?? '').split(','))
  return new Set(HIDABLE_CHAPTER_COLUMNS.filter((key) => wanted.has(key)))
}
export const serializeHiddenColumns = (hidden: ReadonlySet<HidableChapterColumn>) => HIDABLE_CHAPTER_COLUMNS.filter((key) => hidden.has(key)).join(',')

export function volumeOf(c: ChapterDto): number | null {
  if (c.volume !== null) return c.volume
  const fromFile = c.fileVolume?.match(/\d+(?:\.\d+)?/)?.[0]
  return fromFile === undefined ? null : Number(fromFile)
}
export type VolumeGroup =  { key: string; volume: number | null; chapters: ChapterDto[] }
export type VolumeQueueState = 'active' | 'failed' | 'held'

export function volumeQueueState(status: string): VolumeQueueState | null {
  if (status === 'Failed') return 'failed'
  if (status === 'Waiting' || status === 'AwaitingImport') return 'held'
  if (status === 'Completed' || status === 'Cancelled') return null
  return 'active'
}

export function mostHaveVolumes(chapters: readonly ChapterDto[]): boolean {
  if (chapters.length === 0) return false
  return chapters.filter((c) => volumeOf(c) !== null).length * 2 > chapters.length
}

export function groupByVolume(chapters: readonly ChapterDto[], descending: boolean): VolumeGroup[] {
  const groups = new Map<string, VolumeGroup>()
  for (const c of chapters) {
    const volume = volumeOf(c)
    const key = volume === null ? 'none' : `v${volume}`
    let group = groups.get(key)
    if (!group) groups.set(key, (group = { key, volume, chapters: [] }))
    group.chapters.push(c)
  }
  const sign = descending ? -1 : 1
  return [...groups.values()].sort((a, b) => {
    if (a.volume === null || b.volume === null) return a.volume === b.volume ? 0 : a.volume === null ? 1 : -1
    return sign * (a.volume - b.volume)
  })
}

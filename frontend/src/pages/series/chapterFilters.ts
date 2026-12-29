import type { ChapterDto } from '../../api/types'

/** A special is a decimal-numbered chapter (10.5 omake etc.). */
export const isSpecial = (c: ChapterDto) => c.number !== null && c.number % 1 !== 0

/** Wanted is off and there is no file: what "Hide chapters you don't want" leaves out. */
export const isUnwanted = (c: ChapterDto) => !c.wanted && !c.hasFile

export const CHAPTER_FILTER_STORAGE_KEY = 'series-chapter-filter'
export const CHAPTER_FILTERS = [
  'all',
  'wanted',
  'missing',
  'fileMissing',
  'downloaded',
  'unread',
  'main',
  'specials',
  'cutoffUnmet',
  'skipped',
  'delisted',
] as const
export type ChapterFilter = (typeof CHAPTER_FILTERS)[number]

export const chapterFilters: Record<string, (c: ChapterDto) => boolean> = {
  all: () => true,
  wanted: (c) => c.wanted,
  missing: (c) => !c.hasFile && !c.fileRemovedAt,
  fileMissing: (c) => c.hasFile && c.fileMissing,
  downloaded: (c) => c.hasFile && !c.fileMissing,
  specials: isSpecial,
  // A one-shot has no number and counts as main, matching NewChapterMonitorMode.MainOnly.
  main: (c) => !isSpecial(c),
  // Matches `/upgrades/cutoff-unmet`, which excludes trusted files even when their cutoff isn't met.
  cutoffUnmet: (c) => c.fileQuality?.cutoffMet === false && !c.fileQuality?.trusted,
  delisted: (c) => c.delistedAt != null,
}

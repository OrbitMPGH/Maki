import type { ChapterProgressDto } from '../../api/reader'
import type { ChapterDto } from '../../api/types'
import {
  chapterLabel,
  type ChapterSort,
  groupByVolume,
  isDescendingSort,
  readStateOf,
  sortChapters,
  type VolumeQueueState,
} from '../../components/series/chapterTable'
import { displayChapterTitle, repeatsNumber } from '../../lib/chapterTitle'

/**
 * Where a chapter stands. The first three can be opened. `lost` has a file record whose file is gone
 * from disk, `missing` and `unwanted` have none.
 */
export type ChapterState = 'read' | 'reading' | 'unread' | 'coming' | 'lost' | 'missing' | 'unwanted'

export interface ChapterRow {
  kind: 'chapter'
  id: number
  number: number | null
  /** With its volume, unless the row stands under that volume's heading. */
  label: string
  title: string | null
  state: ChapterState
  /** Finished once, whatever became of its file. */
  read: boolean
  /** Where you stopped, counted from 1, for `reading`. */
  page: number
  pageCount: number
}

export interface VolumeHeading {
  kind: 'volume'
  key: string
  /** Null for the group of chapters that name no volume. */
  volume: number | null
}

export type ListItem = ChapterRow | VolumeHeading

export const canOpen = (row: ChapterRow) => row.state === 'read' || row.state === 'reading' || row.state === 'unread'

function stateOf(chapter: ChapterDto, progress: ChapterProgressDto | undefined, coming: boolean): ChapterState {
  if (chapter.hasFile && !chapter.fileMissing) {
    const { read, inProgress } = readStateOf(progress)
    return read ? 'read' : inProgress ? 'reading' : 'unread'
  }
  if (coming) return 'coming'
  if (chapter.hasFile) return 'lost'
  return chapter.wanted ? 'missing' : 'unwanted'
}

/** The series' chapters in the series page's order, with a heading per volume when `grouped`. */
export function chapterListItems(
  chapters: readonly ChapterDto[],
  {
    progress,
    queue,
    asked,
    sort,
    grouped,
  }: {
    progress: ReadonlyMap<number, ChapterProgressDto>
    queue: ReadonlyMap<number, VolumeQueueState>
    /** Asked for from the list, and not in the queue's answer yet. */
    asked: ReadonlySet<number>
    sort: ChapterSort
    grouped: boolean
  },
): ListItem[] {
  const rowOf = (chapter: ChapterDto): ChapterRow => {
    const saved = progress.get(chapter.id)
    const queued = queue.get(chapter.id)
    const label = chapterLabel(grouped ? { ...chapter, volume: chapter.number === null ? chapter.volume : null, fileVolume: null } : chapter)
    const title = displayChapterTitle(chapter)
    return {
      kind: 'chapter',
      id: chapter.id,
      number: chapter.isOneShot ? null : chapter.number,
      label,
      title: title === null || title === label || repeatsNumber(title, chapter.number) ? null : title,
      state: stateOf(chapter, saved, queued === undefined ? asked.has(chapter.id) : queued !== 'failed'),
      read: readStateOf(saved).read,
      page: (saved?.pageIndex ?? 0) + 1,
      pageCount: saved?.pageCount ?? 0,
    }
  }
  const sorted = sortChapters(chapters, sort)
  if (!grouped) return sorted.map(rowOf)
  return groupByVolume(sorted, isDescendingSort(sort)).flatMap(({ key, volume, chapters: inVolume }) => [
    { kind: 'volume' as const, key, volume },
    ...inVolume.map(rowOf),
  ])
}

const fold = (text: string) => text.normalize('NFKD').replace(/\p{M}+/gu, '').toLocaleLowerCase()

/**
 * The rows a search leaves, without volume headings. A number finds that chapter first, then every
 * other whose number holds it, lowest first, then titles. "Ch. 54" and "chapter 54" ask for a number too.
 */
export function searchRows(items: readonly ListItem[], search: string): ListItem[] {
  const query = fold(search.trim())
  if (query === '') return items as ListItem[]
  const rows = items.filter((item): item is ChapterRow => item.kind === 'chapter')
  const asked = query.match(/^(?:ch(?:apter)?\.?\s*)?(\d+(?:\.\d*)?)$/)?.[1]
  const inWords = (row: ChapterRow) => fold(row.title ?? '').includes(query) || (row.number === null && fold(row.label).includes(query))
  if (asked === undefined) return rows.filter((row) => inWords(row) || fold(row.label).includes(query))
  const numbered = rows
    .filter((row) => row.number !== null && (row.number === Number(asked) || String(row.number).includes(asked)))
    .sort((a, b) => Number(b.number === Number(asked)) - Number(a.number === Number(asked)) || a.number! - b.number!)
  const found = new Set(numbered)
  return [...numbered, ...rows.filter((row) => !found.has(row) && inWords(row))]
}

import { plural, t } from '@lingui/core/macro'
import { useQuery } from '@tanstack/react-query'
import type { HomeReadingItem } from '../../api/hooks'
import { continueReadingQuery } from '../../api/reader'
import type { SeriesDto } from '../../api/types'
import { serverChapterLabel } from '../../format'
import { obtainedCount } from '../../lib/chapterCounts'
import { prepareQuery, prepareTitle, scoreTitle } from '../../lib/fuzzySearch'
import { IconBook } from '../../lib/icons'
import { isArchived } from '../../lib/series'
import { nameFit } from './rank'
import type { Part, Row } from './rows'

const isToday = (at: string | null | undefined) =>
  at != null && new Date(at).toDateString() === new Date().toDateString()

/** "Ch. 40, page 5 of 18", with the page only once it was left partway. */
function chapterPlace(label: string, page: number, pageCount: number): string {
  const chapter = serverChapterLabel(label)
  if (page <= 0 || pageCount <= 0) return chapter
  const pageNumber = page + 1
  return t`${chapter}, page ${pageNumber} of ${pageCount}`
}

/** Where someone stands in a series they are reading. */
export function readingLine(item: HomeReadingItem): string {
  if (item.page > 0 && item.pageCount > 0) return chapterPlace(item.chapterLabel, item.page, item.pageCount)
  const chapter = serverChapterLabel(item.chapterLabel)
  // The day the file came in. The day it was published isn't known for every chapter.
  if (isToday(item.arrivedAt)) return t`${chapter}, new today`
  return plural(item.unreadChapters, { one: `${chapter}, # unread`, other: `${chapter}, # unread` })
}

/** Where someone stands in any series, from what the library list knows. */
export function seriesLine(series: SeriesDto, reading: HomeReadingItem | undefined): string {
  if (isArchived(series)) return t({ message: 'Archived', context: 'series' })
  if (reading) return readingLine(reading)
  const have = obtainedCount(series)
  if (have === 0) return t`Nothing on disk yet`
  const read = Math.min(series.readChapterCount ?? 0, have)
  if (read === 0) return plural(have, { one: '# chapter, not started', other: '# chapters, not started' })
  if (read === have) return plural(have, { one: '# chapter, read', other: '# chapters, all read' })
  return t`${read} of ${have} chapters read`
}

const chaptersPath = (seriesId: number) => `/series/${seriesId}?tab=chapters`

const openPart = (series: SeriesDto): Part => ({
  id: 'open',
  label: t`Open series`,
  does: 'series',
  press: { to: `/series/${series.id}` },
})

export const readLabel = (chapter: string | null) =>
  chapter ? t`Read ${chapter}` : t({ message: 'Read', context: 'open to read' })

/** Finds out what there is to read, then goes there. */
type ReadNext = (series: SeriesDto) => void

/** Something unread is on disk, as far as the library list knows. */
const hasUnread = (series: SeriesDto) => (series.readChapterCount ?? 0) < obtainedCount(series)

export function seriesRow(
  series: SeriesDto,
  reading: HomeReadingItem | undefined,
  alt: string | null,
  readNext: ReadNext,
): Row {
  return {
    look: 'series',
    key: `series-${series.id}`,
    section: null,
    series,
    alt,
    line: seriesLine(series, reading),
    parts: [{ ...openPart(series), label: series.displayTitle }],
    ctrl: reading
      ? { does: 'read', press: { to: `/read/${reading.chapterId}` } }
      : hasUnread(series)
        ? { does: 'read', press: { act: () => readNext(series) } }
        : undefined,
  }
}

/** The next chapter of one series: from Home's reading list where that has it, else asked for once the typing rests. */
export function useNextChapter(series: SeriesDto | undefined, reading: HomeReadingItem | undefined, rested: boolean) {
  const readable = series !== undefined && obtainedCount(series) > 0
  const { data } = useQuery({
    ...continueReadingQuery(series?.id ?? 0),
    enabled: readable && !reading && rested,
  })
  if (!readable) return null
  if (reading) return { chapterId: reading.chapterId, label: reading.chapterLabel, page: reading.page, pageCount: reading.pageCount }
  return data
}

type NextChapter = ReturnType<typeof useNextChapter>

/** The first series of the list, with its buttons. `next` is undefined while it is asked for and null when nothing is left. */
export function bestRow(
  series: SeriesDto,
  reading: HomeReadingItem | undefined,
  alt: string | null,
  next: NextChapter,
  readNext: ReadNext,
): Row {
  const chapters: Part = { id: 'chapters', label: t`Chapters`, does: 'open', press: { to: chaptersPath(series.id) } }
  const open = openPart(series)
  const read: Part | null =
    next === null
      ? null
      : {
          id: 'read',
          label: readLabel(next?.label ? serverChapterLabel(next.label) : null),
          icon: IconBook,
          does: 'read',
          press: next ? { to: `/read/${next.chapterId}` } : { act: () => readNext(series) },
        }
  const line =
    next?.label && !reading && !isArchived(series) && next.page > 0
      ? chapterPlace(next.label, next.page, next.pageCount ?? 0)
      : seriesLine(series, reading)
  return {
    look: 'best',
    key: `series-${series.id}`,
    section: null,
    series,
    alt,
    line,
    // The window is for getting around: Enter opens the series, and reading is one key further.
    parts: read ? [open, read, chapters] : [open, chapters],
    ctrl: read ?? undefined,
    reads: next?.chapterId,
  }
}

/** The other title that matched, the best one. Null when the shown title matches itself. */
export function otherTitle(series: SeriesDto, typed: string): string | null {
  const query = prepareQuery(typed)
  const shown = prepareTitle(series.displayTitle)
  if (nameFit(query, shown) !== null) return null
  const others = [
    series.title,
    series.originalTitle,
    ...(series.altTitleNames ?? series.altTitles?.map((a) => a.title) ?? []),
  ]
    .filter((title): title is string => !!title && title !== series.displayTitle)
    .map((title) => ({ title, prepared: prepareTitle(title) }))
  let found: string | null = null
  let best = Infinity
  for (const { title, prepared } of others) {
    const fit = nameFit(query, prepared)
    if (fit !== null && fit < best) {
      best = fit
      found = title
    }
  }
  if (found !== null || scoreTitle(query, shown) !== null) return found
  return others.find(({ prepared }) => scoreTitle(query, prepared) !== null)?.title ?? null
}

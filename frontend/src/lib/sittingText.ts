import { plural, t } from '@lingui/core/macro'
import { formatTimeSpent, serverChapterLabel } from '../format'
import type { SittingChapter } from './sitting'

/** Whole minutes, never none: a pace is a guess, so seconds would claim too much. */
export const minutesOf = (seconds: number) => Math.max(1, Math.round(seconds / 60))

/** "19 min", and from two hours on "3h 10m". */
export const lengthText = (minutes: number): string => (minutes < 120 ? t`${minutes} min` : formatTimeSpent(minutes * 60))

/** "Ch. 47 to 48" for the chapters of one series, and where the first one was left. */
export function chapterSpan(chapters: SittingChapter[]): string {
  const [first] = chapters
  if (!first) return ''
  const last = chapters[chapters.length - 1]
  const from = first.number
  const to = last.end ?? last.number
  const count = chapters.length
  const span =
    from !== null && to !== null && to !== from
      ? t`Ch. ${from} to ${to}`
      : count === 1
        ? serverChapterLabel(first.label, false)
        : plural(count, { one: '# chapter', other: '# chapters' })
  if (first.page <= 0) return span
  const page = first.page + 1
  return t`${span}, from page ${page}`
}

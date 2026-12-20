import { t } from '@lingui/core/macro'
import { chapterLabel } from '../format'

export const numberOrNull = (value: string | number): number | null => value === '' || Number.isNaN(Number(value)) ? null : Number(value)

/** What a chapter would be after a hand edit, in the terms the server matches chapters by. */
export interface ChapterTarget { number: number | null; volume: number | null; title: string | null; isOneShot: boolean; language: string }
export const oneShotFor = (number: number | null, volume: number | null, title: string | null) => number === null && (volume === null || !!title?.trim())
const isVolumeEntry = (c: ChapterTarget) => c.number === null && !c.isOneShot && c.volume !== null

export function sameChapter(a: ChapterTarget, b: ChapterTarget): boolean {
  if (a.language.toLowerCase() !== b.language.toLowerCase()) return false
  if (a.number !== null || b.number !== null) return a.number === b.number && (a.volume === null || b.volume === null || a.volume === b.volume)
  if (isVolumeEntry(a) || isVolumeEntry(b)) return isVolumeEntry(a) && isVolumeEntry(b) && a.volume === b.volume
  return (a.title ?? '').trim().toLowerCase() === (b.title ?? '').trim().toLowerCase()
}

export function enteredChapterLabel(number: number | null, volume: number | null, title: string | null): string {
  if (number !== null) return chapterLabel(number, volume)
  const named = title?.trim()
  if (named) return named
  if (volume === null) return ''
  const volumeNumber = volume
  return t`Vol. ${volumeNumber}`
}

import type { ChapterDto } from '../../api/types'
import { volumeOf } from './chapterTable'

/** Whether a number comes back in another volume of the same language, as when every volume starts again at 1. */
function numbersRepeat(chapters: readonly ChapterDto[]): boolean {
  const volumes = new Map<string, number>()
  return chapters.some((c) => {
    const volume = volumeOf(c)
    if (c.number === null || volume === null) return false
    const key = `${c.language.toLowerCase()}:${c.number}`
    const seen = volumes.get(key)
    volumes.set(key, volume)
    return seen !== undefined && seen !== volume
  })
}

/**
 * The numbered chapters up to and including this one. By number, and by volume first where the
 * numbers repeat; a chapter that names no volume can then still only be placed by its number.
 */
export function chaptersUpTo(chapters: readonly ChapterDto[], chapterId: number): ChapterDto[] {
  const last = chapters.find((c) => c.id === chapterId)
  if (last == null || last.number === null) return []
  const number = last.number
  const lastVolume = numbersRepeat(chapters) ? volumeOf(last) : null
  return chapters.filter((c) => {
    if (c.number === null) return false
    const volume = lastVolume === null ? null : volumeOf(c)
    return volume === null || lastVolume === null || volume === lastVolume ? c.number <= number : volume < lastVolume
  })
}

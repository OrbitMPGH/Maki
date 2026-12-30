import { useMemo } from 'react'
import type { ReaderEnding, ReaderManifest } from '../../api/reader'
import { skippedChapters } from './endScreen'

/** What the reader opens after the chapter on screen. */
export interface NextStop {
  chapterId: number
  /** As the server wrote it; `serverChapterLabel` turns it into the house form. */
  label: string | null
  number: number | null
  seriesId: number
  seriesTitle: string
  coverUrl: string | null
  /** The first and last whole chapter number the step passes over, which always goes through the end screen. */
  skips: [number, number] | null
  sameSeries: boolean
}

/**
 * The one place that says what comes after this chapter. `ending` is the end screen's live answer and
 * wins over the manifest, so pass it only while that screen is up: everything else (the page turn, the
 * warm-ups, the strip's label) follows the chapter's own manifest, and a chapter that lands meanwhile
 * must not start loading behind the page. The same object until the answer changes.
 */
export function useNextStop(manifest: ReaderManifest | undefined, ending?: ReaderEnding): NextStop | null {
  return useMemo(() => {
    const from = ending ?? manifest
    if (!manifest || from?.nextChapterId == null) return null
    return {
      chapterId: from.nextChapterId,
      label: from.nextChapterLabel,
      number: from.nextChapterNumber,
      seriesId: manifest.seriesId,
      seriesTitle: manifest.seriesTitle,
      coverUrl: manifest.seriesCoverUrl,
      skips: skippedChapters(manifest.number, from.nextChapterNumber, from.passedOverOnDisk),
      sameSeries: true,
    }
  }, [manifest, ending])
}

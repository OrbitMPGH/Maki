import { useMemo } from 'react'
import type { ReaderEnding, ReaderManifest } from '../../api/reader'
import { inSitting, nextInSitting, useSitting } from '../../lib/sitting'
import { useOpenable } from '../../pwa/useOpenable'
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
 * wins over the manifest, so pass it only while that screen is up, or once a continuous strip has asked
 * for the chapter it joins: everything else (the page turn, the warm-ups) follows the chapter's own
 * manifest, and a chapter that lands meanwhile must not start loading behind the page. The same object
 * until the answer changes.
 *
 * In a chapter of a sitting ("Catch up" on Home) the sitting answers instead, and may name a chapter of
 * another series. Null at its end, so that is where the reading stops, whatever the series still has.
 */
export function useNextStop(manifest: ReaderManifest | undefined, ending?: ReaderEnding): NextStop | null {
  const own = useOwnNextStop(manifest, ending)
  const state = useSitting()
  const usable = useOpenable()
  const sitting = manifest !== undefined && inSitting(state.sitting, manifest.chapterId)
  const stop = manifest && sitting ? nextInSitting(state, manifest.chapterId, usable) : null
  const chapter = stop?.chapter
  const series = stop?.series
  const seriesId = manifest?.seriesId
  const planned = useMemo<NextStop | null>(
    () =>
      chapter && series
        ? {
            chapterId: chapter.id,
            label: chapter.label,
            number: chapter.number,
            seriesId: series.id,
            seriesTitle: series.title,
            coverUrl: series.coverUrl,
            // The list ends a series' part at a missing number, so a step in it skips none.
            skips: null,
            sameSeries: series.id === seriesId,
          }
        : null,
    // The two change with every chapter finished; what they say does not.
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [chapter?.id, chapter?.label, chapter?.number, series?.id, series?.title, series?.coverUrl, seriesId],
  )
  return sitting ? planned : own
}

/** What comes after the chapter in its own series, sitting or not. */
export function useOwnNextStop(manifest: ReaderManifest | undefined, ending?: ReaderEnding): NextStop | null {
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

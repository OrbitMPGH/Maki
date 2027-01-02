import { useEffect } from 'react'
import { t as now } from '@lingui/core/macro'
import { useDismissRatingCheckpoint, useRatingCheckpoint, useSetProvisionalRating } from '../../api/hooks'
import { useRatingFormat } from '../../api/ratings'
import type { ReaderManifest } from '../../api/reader'
import { RatingCheckpointPrompt } from '../../components/series/RatingCheckpointPrompt'
import { notifications } from '../../lib/toast'
import ChapterEnd from './ChapterEnd'

/** End-of-chapter screen plus rating checkpoint prompt, loaded as the reader nears the last pages. */
export default function ReaderChapterEnd({
  manifest,
  chapterId,
  atEnd,
  incognito,
  readingCounted,
  rtl,
  leaving,
  early,
  onReady,
  onNext,
  onStay,
  onOpenNotes,
}: {
  manifest: ReaderManifest
  chapterId: number
  atEnd: boolean
  incognito: boolean
  readingCounted: boolean
  rtl: boolean
  leaving: boolean
  early: boolean
  onReady?: () => void
  onNext: (chapterId: number) => void
  onStay: () => void
  onOpenNotes: () => void
}) {
  useEffect(() => {
    if (atEnd) onReady?.()
  }, [atEnd, onReady])

  // Only on the end screen: the server arms a checkpoint from the completing write, so there is
  // nothing to ask while the chapter is still open. Incognito reading writes nothing to arm one.
  const { data: checkpoint } = useRatingCheckpoint(manifest.seriesId, chapterId, atEnd && !incognito)
  const setSoFar = useSetProvisionalRating()
  const { format: formatRating } = useRatingFormat()
  const dismissCheckpoint = useDismissRatingCheckpoint()

  return (
    <ChapterEnd
      manifest={manifest}
      readingCounted={readingCounted}
      rtl={rtl}
      leaving={leaving}
      onNext={onNext}
      early={early}
      onStay={onStay}
      onOpenNotes={onOpenNotes}
      ratingPrompt={
        checkpoint?.checkpoint && (
          <RatingCheckpointPrompt
            checkpoint={checkpoint.checkpoint}
            soFar={checkpoint.provisionalRating}
            onRate={(value) =>
              setSoFar.mutate(
                { seriesId: manifest.seriesId, rating: value },
                {
                  onSuccess: () => {
                    const rating = formatRating(value)
                    notifications.show({ color: 'var(--ok)', message: now`Rated ${rating}/10 so far` })
                  },
                },
              )
            }
            onDismiss={() => dismissCheckpoint.mutate(manifest.seriesId)}
          />
        )
      }
    />
  )
}

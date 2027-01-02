import { useRef } from 'react'
import { t as staticT } from '@lingui/core/macro'
import { useDismissRatingCheckpoint, useFinalizeRating, useRateSeries, useSetProvisionalRating } from '../../api/hooks'
import { useRatingFormat } from '../../api/ratings'
import { notifications } from '../../lib/toast'
import { notify } from './shared'
import type { SeriesPage } from './useSeriesPage'

/** Rating the series from the hero, the hints and the panel, with one toast between them. */
export function useSeriesRating(page: SeriesPage) {
  const { series, seriesId } = page
  const rateSeries = useRateSeries()
  const ratingToast = useRef<string | null>(null)
  const { format: formatRating } = useRatingFormat()
  const finalizeRating = useFinalizeRating()
  const setSoFar = useSetProvisionalRating()
  const dismissCheckpoint = useDismissRatingCheckpoint()

  const submitRating = (value: number | null) => {
    if (!series) return
    rateSeries.rate(series, value, (soFar, undo) => {
      const rating = value === null ? null : formatRating(value)
      const message =
          rating === null
              ? staticT`Rating cleared`
              : soFar ? staticT`Rated ${rating}/10 so far` : staticT`Rated ${rating}/10`
      // One rating toast at a time: an older one's Undo would put back a score from before the newer pick.
      if (ratingToast.current) notifications.hide(ratingToast.current)
      if (!undo) {
        ratingToast.current = null
        notify.ok(message)
        return
      }
      ratingToast.current = notifications.undo({
        name: series.displayTitle,
        cover: series.coverUrl,
        did: message,
        onUndo: () => {
          ratingToast.current = null
          return undo()
        },
      })
    })
  }

  const keepRating = () =>
      finalizeRating.mutate(
          { seriesId },
          {
            onSuccess: ({ rating: kept }) => {
              if (kept == null) return
              const rating = formatRating(kept)
              notify.ok(staticT`Rated ${rating}/10`)
            },
          },
      )

  return {
    formatRating,
    setSoFar,
    dismissCheckpoint,
    submitRating,
    keepRating,
  }
}

export type SeriesRating = ReturnType<typeof useSeriesRating>

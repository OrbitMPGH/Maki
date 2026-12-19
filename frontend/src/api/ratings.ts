import { useCallback } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { useLingui } from '@lingui/react/macro'
import { apiPut } from './client'
import { optimistic } from './optimistic'
import { useApiMutation, useApiQuery, useOptimisticMutation } from './queryHelpers'
import type { SeriesDto } from './types'
import { formatRating, type RatingCategory, type RatingPrecision } from '../lib/rating'
import { ratingWordFor } from '../lib/ratingWords'

export interface RatingSettings { precision: RatingPrecision; categories: RatingCategory[] }

export const MAX_ENABLED_CATEGORIES = 8
export const MAX_CUSTOM_CATEGORIES = 8
export const ENDING_KEY = 'ending'
export const RATING_SETTINGS_KEY = ['settings', 'ratings']

const BUILTIN_LABELS: Record<string, MessageDescriptor> = {
  story: msg`Story`,
  characters: msg`Characters`,
  art: msg`Art`,
  enjoyment: msg`Enjoyment`,
  pacing: msg`Pacing`,
  world: msg`World`,
  originality: msg`Originality`,
  ending: msg`Ending`,
}

const DEFAULT_SETTINGS: RatingSettings = {
  precision: 'whole',
  categories: Object.keys(BUILTIN_LABELS).map((key, i) => ({ key, name: null, enabled: i < 4, weight: 1 })),
}

export function useRatingSettings(enabled = true) {
  const query = useApiQuery<RatingSettings>(RATING_SETTINGS_KEY, '/settings/ratings', { staleTime: Infinity, enabled })
  return { ...query, settings: query.data ?? DEFAULT_SETTINGS }
}

export const useSaveRatingSettings = () =>
  useOptimisticMutation(
    (settings: RatingSettings) => apiPut<RatingSettings>('/settings/ratings', settings),
    RATING_SETTINGS_KEY,
    (settings) => settings,
    { seededBySave: true, setQuery: RATING_SETTINGS_KEY, invalidate: [['series']] },
  )

export function useRatingFormat(enabled = true) {
  const { precision } = useRatingSettings(enabled).settings
  const format = useCallback((value: number) => formatRating(value, precision), [precision])
  return { precision, format }
}

export function useRatingText() {
  const { t, i18n } = useLingui()
  const { precision } = useRatingSettings().settings
  return useCallback(
    (value: number, decimal = false) => {
      const word = i18n._(ratingWordFor(value).label)
      const score = formatRating(value, decimal ? 'decimal' : precision)
      return t({ message: `${word} ${score}`, comment: 'A rating word and its score, such as "Very good 7.8".' })
    },
    [t, i18n, precision],
  )
}

export function useCategoryLabel() {
  const { i18n } = useLingui()
  return useCallback(
    (category: Pick<RatingCategory, 'key' | 'name'>) =>
      category.name ?? (BUILTIN_LABELS[category.key] ? i18n._(BUILTIN_LABELS[category.key]) : category.key),
    [i18n],
  )
}

export function useSetRatingBreakdown() {
  const qc = useQueryClient()
  return useApiMutation(
    ({ seriesId, scores }: { seriesId: number; scores: Record<string, number> }) =>
      apiPut<{ ratingBreakdown: Record<string, number> | null }>(`/series/${seriesId}/rating/breakdown`, { scores }),
    {
      // Serialize saves because each replaces the entire breakdown map.
      scope: { id: 'rating-breakdown' },
      ...optimistic(qc, ({ seriesId, scores }: { seriesId: number; scores: Record<string, number> }) => [
        {
          key: ['series', seriesId],
          refetchOnSuccess: false,
          update: (old: SeriesDto) => ({ ...old, ratingBreakdown: Object.keys(scores).length ? scores : null }),
        },
      ]),
      onSuccess: ({ ratingBreakdown }, { seriesId }) => {
        qc.setQueryData<SeriesDto>(['series', seriesId], (old) => (old ? { ...old, ratingBreakdown } : old))
      },
    },
  )
}

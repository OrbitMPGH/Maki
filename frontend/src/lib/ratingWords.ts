import { useCallback } from 'react'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { useLingui } from '@lingui/react/macro'

export interface RatingWord { score: number; from: number; label: MessageDescriptor }
export const RATING_WORDS: readonly RatingWord[] = [
  { score: 10, from: 9.5, label: msg({ message: 'Masterpiece', context: 'rating' }) }, { score: 9, from: 8.5, label: msg({ message: 'Excellent', context: 'rating' }) },
  { score: 8, from: 7.5, label: msg({ message: 'Very good', context: 'rating' }) }, { score: 7, from: 6.5, label: msg({ message: 'Good', context: 'rating' }) },
  { score: 6, from: 5.5, label: msg({ message: 'Decent', context: 'rating' }) }, { score: 5, from: 4.5, label: msg({ message: 'Average', context: 'rating' }) },
  { score: 3, from: 1, label: msg({ message: 'Bad', context: 'rating' }) },
]

export function ratingWordFor(score: number): RatingWord { return RATING_WORDS.find((w) => score >= w.from) ?? RATING_WORDS[RATING_WORDS.length - 1] }

export function useRatingWord() { const { i18n } = useLingui(); return useCallback((score: number) => i18n._(ratingWordFor(score).label), [i18n]) }

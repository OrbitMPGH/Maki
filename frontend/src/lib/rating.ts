import type { SeriesDto } from '../api/types'
import { formatFixedDecimal, formatNumber } from '../format'

type RatingState = Pick<SeriesDto, 'rating' | 'provisionalRating'>
export const shownRating = (s: RatingState): number | null => s.rating ?? s.provisionalRating ?? null
export const isProvisional = (s: RatingState): boolean => s.rating == null && s.provisionalRating != null
export const ratesProvisionally = (s: RatingState & Pick<SeriesDto, 'finished' | 'readChapterCount'>): boolean => s.rating == null && !s.finished && (s.readChapterCount ?? 0) > 0
export type RatingPrecision = 'whole' | 'decimal'
export interface RatingCategory { key: string; name: string | null; enabled: boolean; weight: number }
export const RATING_STEP = 0.1
export const roundRating = (value: number): number => Math.round(Math.min(10, Math.max(1, value)) * 10) / 10

export function formatRating(value: number, precision: RatingPrecision): string { return precision === 'decimal' ? formatFixedDecimal(value, 1) : formatNumber(Math.round(value)) }

export function breakdownScore(scores: Record<string, number>, categories: RatingCategory[]): number | null {
  let total = 0
  let weights = 0
  let count = 0
  for (const c of categories) {
    const score = scores[c.key]
    if (!c.enabled || score == null) continue
    total += score * c.weight
    weights += c.weight
    count++
  }
  return count < 2 ? null : Math.round((total / weights) * 10) / 10
}

export function parseRating(text: string): number | null {
  const value = Number(text.trim().replace(',', '.'))
  return Number.isFinite(value) && value >= 1 && value <= 10 ? roundRating(value) : null
}

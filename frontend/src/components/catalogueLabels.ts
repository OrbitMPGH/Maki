import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import type { CatalogueCredit, CatalogueRule, RecommendationFilters } from '../api/hooks'

export const TYPE_OPTIONS = ['manga', 'manhwa', 'manhua', 'oel', 'other']
export const STATUS_OPTIONS = ['completed', 'releasing', 'hiatus', 'cancelled']

// Curated from the MangaBaka genre vocabulary (matching is case-insensitive, so casing variants
// like "Sci-Fi"/"Sci-fi" collapse to one option).
export const GENRE_OPTIONS = [
  'Action', 'Adventure', 'Comedy', 'Drama', 'Ecchi', 'Fantasy', 'Harem', 'Historical', 'Horror',
  'Isekai', 'Josei', 'Martial Arts', 'Mecha', 'Mystery', 'Psychological', 'Romance', 'School Life',
  'Sci-Fi', 'Seinen', 'Shoujo', 'Shounen', 'Slice of Life', 'Sports', 'Supernatural', 'Thriller',
  'Tragedy', 'Boys Love', 'Girls Love',
]

/**
 * Wire values stay in English; display labels hold message descriptors so language switches
 * update without reloading modules.
 */
export const TYPE_LABELS: Record<string, MessageDescriptor> = {
  manga: msg`Manga`,
  manhwa: msg`Manhwa`,
  manhua: msg`Manhua`,
  oel: msg`OEL`,
  other: msg`Other`,
}

export const STATUS_LABELS: Record<string, MessageDescriptor> = {
  completed: msg`Completed`,
  releasing: msg`Releasing`,
  hiatus: msg`Hiatus`,
  cancelled: msg`Cancelled`,
}

export const GENRE_LABELS: Record<string, MessageDescriptor> = {
  Action: msg`Action`,
  Adventure: msg`Adventure`,
  Comedy: msg`Comedy`,
  Drama: msg`Drama`,
  Ecchi: msg`Ecchi`,
  Fantasy: msg`Fantasy`,
  Harem: msg`Harem`,
  Historical: msg`Historical`,
  Horror: msg`Horror`,
  Isekai: msg`Isekai`,
  Josei: msg`Josei`,
  'Martial Arts': msg`Martial Arts`,
  Mecha: msg`Mecha`,
  Mystery: msg`Mystery`,
  Psychological: msg`Psychological`,
  Romance: msg`Romance`,
  'School Life': msg`School Life`,
  'Sci-Fi': msg`Sci-Fi`,
  Seinen: msg`Seinen`,
  Shoujo: msg`Shoujo`,
  Shounen: msg`Shounen`,
  'Slice of Life': msg`Slice of Life`,
  Sports: msg`Sports`,
  Supernatural: msg`Supernatural`,
  Thriller: msg`Thriller`,
  Tragedy: msg`Tragedy`,
  'Boys Love': msg`Boys Love`,
  'Girls Love': msg`Girls Love`,
}

/**
 * A stored spec's catalogue-filter fields, with every field optional and explicitly nullable
 * because the server round-trips unset constraints as null.
 */
export interface CatalogueFilterSpec {
  yearMin?: number | null
  yearMax?: number | null
  types?: string[] | null
  statuses?: string[] | null
  genres?: string[] | null
  tags?: string[] | null
  minChapters?: number | null
  maxChapters?: number | null
  /** The dump's 0-100 scale, not the slider's 0-10. */
  minRating?: number | null
  contentRatings?: string[] | null
  rules?: CatalogueRule[] | null
  credits?: CatalogueCredit[] | null
}

/** Converts a stored filter spec to wire filters, dropping null and empty entries. */
export function filtersFromSpec(spec: CatalogueFilterSpec): RecommendationFilters {
  const f: RecommendationFilters = {}
  if (spec.yearMin != null) f.yearMin = spec.yearMin
  if (spec.yearMax != null) f.yearMax = spec.yearMax
  if (spec.types?.length) f.types = spec.types
  if (spec.statuses?.length) f.statuses = spec.statuses
  if (spec.genres?.length) f.genres = spec.genres
  if (spec.tags?.length) f.tags = spec.tags
  if (spec.minChapters != null) f.minChapters = spec.minChapters
  if (spec.maxChapters != null) f.maxChapters = spec.maxChapters
  if (spec.minRating != null) f.minRating = spec.minRating
  if (spec.contentRatings?.length) f.contentRatings = spec.contentRatings
  if (spec.rules?.length) f.rules = spec.rules
  if (spec.credits?.length) f.credits = spec.credits
  return f
}

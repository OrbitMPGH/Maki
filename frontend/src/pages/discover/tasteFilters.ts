import type { RecommendationFilters, TasteProfile } from '../../api/hooks'

const OVER_INDEX_THRESHOLD = 1.3
const YEAR_PAD_BACK = 3
const MIN_YEARS = 2

export function buildFiltersFromProfile(profile: TasteProfile): RecommendationFilters {
  const filters: RecommendationFilters = {}
  const topGenre = profile.genres.find((g) => g.overIndexShelf !== null && g.overIndexShelf >= OVER_INDEX_THRESHOLD) ?? profile.genres[0]
  if (topGenre) { filters.genres = [topGenre.name] }
  const years = profile.years.map((y) => y.year)
  if (years.length >= MIN_YEARS) { filters.yearMin = Math.min(...years) - YEAR_PAD_BACK; filters.yearMax = Math.max(...years) }
  return filters
}

export function hasAnyFilter(filters: RecommendationFilters): boolean { return Object.values(filters).some((v) => (Array.isArray(v) ? v.length > 0 : v != null)) }

import { useCallback, useEffect, useMemo, type Dispatch, type SetStateAction } from 'react'
import { useLingui } from '@lingui/react/macro'
import { useLingui as useLinguiReact } from '@lingui/react'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { usePageState } from '../lib/pageState'
import { BROWSE_SORTS, CONTENT_RATING_LABELS, type CatalogueCredit, type CatalogueRule, type RecommendationFilters } from '../api/hooks'
import { normalizeTerms, useRuleChips, useTermFilters } from './CatalogueRules'
import { useLabel } from '../i18n-context'
import { formatFixedDecimal } from '../format'

export function useBrowseSortOptions() {
  const renderLabel = useLabel()
  return useMemo(
    () => BROWSE_SORTS.map((s) => ({ value: s.value, label: renderLabel(s.label), direction: s.value === 'oldest' ? ('asc' as const) : ('desc' as const) })),
    [renderLabel],
  )
}

export const YEAR_MIN = 1950
export const YEAR_MAX = new Date().getFullYear() + 1
export const CHAPTER_MIN = 0
export const CHAPTER_MAX = 500
export const normalizeStoredYears = ([min, max]: [number, number]): [number, number] => (max > YEAR_MAX ? [min, YEAR_MAX] : [min, max])

export const TYPE_OPTIONS = ['manga', 'manhwa', 'manhua', 'oel', 'other']
export const STATUS_OPTIONS = ['completed', 'releasing', 'hiatus', 'cancelled']
export const GENRE_OPTIONS = [
  'Action', 'Adventure', 'Comedy', 'Drama', 'Ecchi', 'Fantasy', 'Harem', 'Historical', 'Horror',
  'Isekai', 'Josei', 'Martial Arts', 'Mecha', 'Mystery', 'Psychological', 'Romance', 'School Life',
  'Sci-Fi', 'Seinen', 'Shoujo', 'Shounen', 'Slice of Life', 'Sports', 'Supernatural', 'Thriller',
  'Tragedy', 'Boys Love', 'Girls Love',
]

export const TYPE_LABELS: Record<string, MessageDescriptor> = {
  manga: msg`Manga`, manhwa: msg`Manhwa`, manhua: msg`Manhua`, oel: msg`OEL`, other: msg`Other`,
}

const STATUS_LABELS: Record<string, MessageDescriptor> = {
  completed: msg`Completed`, releasing: msg`Releasing`, hiatus: msg`Hiatus`, cancelled: msg`Cancelled`,
}

export const GENRE_LABELS: Record<string, MessageDescriptor> = {
  Action: msg`Action`, Adventure: msg`Adventure`, Comedy: msg`Comedy`, Drama: msg`Drama`,
  Ecchi: msg`Ecchi`, Fantasy: msg`Fantasy`, Harem: msg`Harem`, Historical: msg`Historical`,
  Horror: msg`Horror`, Isekai: msg`Isekai`, Josei: msg`Josei`, 'Martial Arts': msg`Martial Arts`,
  Mecha: msg`Mecha`, Mystery: msg`Mystery`, Psychological: msg`Psychological`, Romance: msg`Romance`,
  'School Life': msg`School Life`, 'Sci-Fi': msg`Sci-Fi`, Seinen: msg`Seinen`, Shoujo: msg`Shoujo`,
  Shounen: msg`Shounen`, 'Slice of Life': msg`Slice of Life`, Sports: msg`Sports`,
  Supernatural: msg`Supernatural`, Thriller: msg`Thriller`, Tragedy: msg`Tragedy`,
  'Boys Love': msg`Boys Love`, 'Girls Love': msg`Girls Love`,
}

function useSplitOptions(values: string[], labels: Record<string, MessageDescriptor>) {
  const { _, i18n } = useLinguiReact()
  return useMemo(() => values.map((value) => ({ value, label: labels[value] ? _(labels[value]) : value })), [values, labels, _, i18n.locale])
}

export const useTypeOptions = () => useSplitOptions(TYPE_OPTIONS, TYPE_LABELS)
export const useStatusOptions = () => useSplitOptions(STATUS_OPTIONS, STATUS_LABELS)
export const useGenreOptions = () => useSplitOptions(GENRE_OPTIONS, GENRE_LABELS)

export function useFilterSummary() {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const ruleChips = useRuleChips()
  const typeOptions = useTypeOptions()
  const statusOptions = useStatusOptions()
  return useCallback(
    (f: RecommendationFilters): string[] => {
      const label = (options: { value: string; label: string }[], values: string[]) => values.map((v) => options.find((o) => o.value === v)?.label ?? v).join(', ')
      const parts: string[] = []
      if (f.rules?.length) parts.push(...ruleChips(f.rules))
      if (f.credits?.length) parts.push(f.credits.map((c) => c.name).join(', '))
      if (f.types?.length) parts.push(label(typeOptions, f.types))
      if (f.statuses?.length) parts.push(label(statusOptions, f.statuses))
      if (f.contentRatings?.length) parts.push(f.contentRatings.map((v) => (CONTENT_RATING_LABELS[v] ? renderLabel(CONTENT_RATING_LABELS[v]) : v)).join(', '))
      if (f.minChapters != null || f.maxChapters != null) {
        const chaptersMin = f.minChapters ?? CHAPTER_MIN
        const chaptersMax = f.maxChapters ?? `${CHAPTER_MAX}+`
        parts.push(t`${chaptersMin}–${chaptersMax} chapters`)
      }
      if (f.yearMin != null || f.yearMax != null) parts.push(`${f.yearMin ?? YEAR_MIN}–${f.yearMax ?? YEAR_MAX}`)
      if (f.minRating != null && f.minRating > 0) {
        const ratingLabel = `★ ${formatFixedDecimal(f.minRating / 10, 1)}`
        parts.push(t`Rated ${ratingLabel} or more`)
      }
      return parts
    },
    [t, renderLabel, ruleChips, typeOptions, statusOptions],
  )
}

export interface CatalogueFilterSpec {
  yearMin?: number | null
  yearMax?: number | null
  types?: string[] | null
  statuses?: string[] | null
  genres?: string[] | null
  tags?: string[] | null
  minChapters?: number | null
  maxChapters?: number | null
  minRating?: number | null
  contentRatings?: string[] | null
  rules?: CatalogueRule[] | null
  credits?: CatalogueCredit[] | null
}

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

export function normalizeFilters(f: RecommendationFilters): RecommendationFilters {
  const out = normalizeTerms(f)
  if (out.yearMin != null && out.yearMin <= YEAR_MIN) delete out.yearMin
  if (out.yearMax != null && out.yearMax >= YEAR_MAX) delete out.yearMax
  if (out.minChapters != null && out.minChapters <= CHAPTER_MIN) delete out.minChapters
  if (out.maxChapters != null && out.maxChapters >= CHAPTER_MAX) delete out.maxChapters
  if (out.minRating != null && out.minRating <= 0) delete out.minRating
  if (out.types && !out.types.length) delete out.types
  if (out.statuses && !out.statuses.length) delete out.statuses
  if (out.contentRatings && !out.contentRatings.length) delete out.contentRatings
  if (out.credits && !out.credits.length) delete out.credits
  return out
}

export function useCatalogueFilters(initial?: RecommendationFilters, scope?: string) {
  const at = (field: string) => (scope ? `${scope}:${field}` : null)
  const terms = useTermFilters(at('terms'), initial)
  const [types, setTypes] = usePageState<string[]>(at('types'), initial?.types ?? [])
  const [statuses, setStatuses] = usePageState<string[]>(at('statuses'), initial?.statuses ?? [])
  const [yearsStored, setYears] = usePageState<[number, number]>(at('years'), [initial?.yearMin ?? YEAR_MIN, initial?.yearMax ?? YEAR_MAX])
  const years = normalizeStoredYears(yearsStored)
  const [chapters, setChapters] = usePageState<[number, number]>(at('chapters'), [initial?.minChapters ?? CHAPTER_MIN, initial?.maxChapters ?? CHAPTER_MAX])
  const [minRating, setMinRating] = usePageState(at('min-rating'), (initial?.minRating ?? 0) / 10)
  const [contentRatings, setContentRatings] = usePageState<string[]>(at('content-ratings'), initial?.contentRatings ?? [])
  const [credits, setCredits] = usePageState<CatalogueCredit[]>(at('credits'), initial?.credits ?? [])

  const isCustomized = terms.isCustomized || types.length > 0 || statuses.length > 0 || years[0] > YEAR_MIN || years[1] < YEAR_MAX || minRating > 0 || chapters[0] > CHAPTER_MIN || chapters[1] < CHAPTER_MAX || contentRatings.length > 0 || credits.length > 0

  const build = (): RecommendationFilters => {
    const f: RecommendationFilters = {}
    if (years[0] > YEAR_MIN) f.yearMin = years[0]
    if (years[1] < YEAR_MAX) f.yearMax = years[1]
    if (types.length) f.types = types
    if (statuses.length) f.statuses = statuses
    Object.assign(f, terms.build())
    if (chapters[0] > CHAPTER_MIN) f.minChapters = chapters[0]
    if (chapters[1] < CHAPTER_MAX) f.maxChapters = chapters[1]
    if (minRating > 0) f.minRating = minRating * 10
    if (contentRatings.length) f.contentRatings = contentRatings
    if (credits.length) f.credits = credits
    return f
  }

  const resetTerms = terms.reset
  const hydrateTerms = terms.hydrate
  const reset = useCallback(() => {
    resetTerms(); setTypes([]); setStatuses([]); setYears([YEAR_MIN, YEAR_MAX]); setChapters([CHAPTER_MIN, CHAPTER_MAX]); setMinRating(0); setContentRatings([]); setCredits([])
  }, [resetTerms, setTypes, setStatuses, setYears, setChapters, setMinRating, setContentRatings, setCredits])

  const hydrate = useCallback((f: RecommendationFilters) => {
    hydrateTerms(f); setTypes(f.types ?? []); setStatuses(f.statuses ?? []); setYears([f.yearMin ?? YEAR_MIN, f.yearMax ?? YEAR_MAX]); setChapters([f.minChapters ?? CHAPTER_MIN, f.maxChapters ?? CHAPTER_MAX]); setMinRating((f.minRating ?? 0) / 10); setContentRatings(f.contentRatings ?? []); setCredits(f.credits ?? [])
  }, [hydrateTerms, setTypes, setStatuses, setYears, setChapters, setMinRating, setContentRatings, setCredits])

  return {
    isCustomized, build, reset, hydrate,
    controls: { terms: { state: terms.state, setState: terms.setState }, types, setTypes, statuses, setStatuses, years, setYears, chapters, setChapters, minRating, setMinRating, contentRatings, setContentRatings, credits, setCredits },
  }
}

export type CatalogueFilterControls = ReturnType<typeof useCatalogueFilters>['controls']

const filterKey = (f: RecommendationFilters) => JSON.stringify(Object.fromEntries(Object.entries(f).sort(([a], [b]) => a.localeCompare(b))))

export function useLiveApply(build: () => RecommendationFilters, setApplied: Dispatch<SetStateAction<RecommendationFilters>>) {
  const key = filterKey(build())
  useEffect(() => {
    const id = window.setTimeout(() => setApplied((prev) => (filterKey(prev) === key ? prev : (JSON.parse(key) as RecommendationFilters))), 400)
    return () => window.clearTimeout(id)
  }, [key, setApplied])
}

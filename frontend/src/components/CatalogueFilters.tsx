import { useCallback, useEffect, useMemo, type Dispatch, type SetStateAction } from 'react'
import { useLingui } from '@lingui/react/macro'
import { useLingui as useLinguiReact } from '@lingui/react'
import type { MessageDescriptor } from '@lingui/core'
import { usePageState } from '../lib/pageState'
import {
  BROWSE_SORTS,
  CONTENT_RATING_LABELS,
  type CatalogueCredit,
  type RecommendationFilters,
} from '../api/hooks'
import { normalizeTerms, useRuleChips, useTermFilters } from './CatalogueRules'
import { useLabel } from '../i18n-context'
import { formatFixedDecimal } from '../format'
import {
  GENRE_LABELS,
  GENRE_OPTIONS,
  STATUS_LABELS,
  STATUS_OPTIONS,
  TYPE_LABELS,
  TYPE_OPTIONS,
  filtersFromSpec,
  type CatalogueFilterSpec,
} from './catalogueLabels'

export {
  GENRE_LABELS,
  GENRE_OPTIONS,
  STATUS_OPTIONS,
  TYPE_LABELS,
  TYPE_OPTIONS,
  filtersFromSpec,
  type CatalogueFilterSpec,
}

/** {@link BROWSE_SORTS} as sort options in the current language. Only Oldest runs ascending. */
export function useBrowseSortOptions() {
  const renderLabel = useLabel()
  return useMemo(
    () =>
      BROWSE_SORTS.map((s) => ({
        value: s.value,
        label: renderLabel(s.label),
        direction: s.value === 'oldest' ? ('asc' as const) : ('desc' as const),
      })),
    [renderLabel],
  )
}

export const YEAR_MIN = 1950
// +1 so a series announced for next year isn't clamped out of the "no constraint" upper end.
export const YEAR_MAX = new Date().getFullYear() + 1

/**
 * Clamps a stored range into the slider. Only values past the ceiling are pulled in: `YEAR_MAX - 1`
 * is the current year, a real bound someone picked, not a stale sentinel.
 */
export function normalizeStoredYears([min, max]: [number, number]): [number, number] {
  return max > YEAR_MAX ? [min, YEAR_MAX] : [min, max]
}
export const CHAPTER_MIN = 0
export const CHAPTER_MAX = 500 // upper handle here means "500+" (no maximum)

/**
 * `{ value, label }` for a `MultiSelect`, built per render so a language switch reaches the
 * dropdowns. `i18n.locale` is in the deps on purpose: `_` alone is stable across an activate, so a
 * memo keyed only on it keeps handing back the previous language with nothing to show for it.
 */
function useSplitOptions(values: string[], labels: Record<string, MessageDescriptor>) {
  const { _, i18n } = useLinguiReact()
  return useMemo(
    () => values.map((value) => ({ value, label: labels[value] ? _(labels[value]) : value })),
    [values, labels, _, i18n.locale],
  )
}

export function useTypeOptions() {
  return useSplitOptions(TYPE_OPTIONS, TYPE_LABELS)
}

export function useStatusOptions() {
  return useSplitOptions(STATUS_OPTIONS, STATUS_LABELS)
}

export function useGenreOptions() {
  return useSplitOptions(GENRE_OPTIONS, GENRE_LABELS)
}

/** Applied filters as short phrases, for saying what a results list is narrowed by. */
export function useFilterSummary() {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const ruleChips = useRuleChips()
  const typeOptions = useTypeOptions()
  const statusOptions = useStatusOptions()
  return useCallback(
    (f: RecommendationFilters): string[] => {
      const label = (options: { value: string; label: string }[], values: string[]) =>
        values.map((v) => options.find((o) => o.value === v)?.label ?? v).join(', ')
      const parts: string[] = []
      if (f.rules?.length) parts.push(...ruleChips(f.rules))
      if (f.credits?.length) parts.push(f.credits.map((c) => c.name).join(', '))
      if (f.types?.length) parts.push(label(typeOptions, f.types))
      if (f.statuses?.length) parts.push(label(statusOptions, f.statuses))
      if (f.contentRatings?.length) {
        parts.push(f.contentRatings.map((v) => (CONTENT_RATING_LABELS[v] ? renderLabel(CONTENT_RATING_LABELS[v]) : v)).join(', '))
      }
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

/**
 * A stored or carried filter in the exact shape a panel's `build()` would send for it: legacy
 * genre and tag lists as rules, bounds at the sliders' ends and empty lists dropped. Applying this
 * on hydration means live apply sees no change, so no second request goes out.
 */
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

/**
 * The catalogue constraints every Discover surface shares — genres, tags, creators, type, status,
 * chapter count, year and rating. Kept in a hook so the sliders' "no constraint" positions and the 0–10 to
 * 0–100 rating conversion are written once: a filter that says `minRating: 7` where the dump stores
 * 70 silently matches everything, and that is not a mistake worth being able to make twice.
 *
 * Deliberately not the Recommended tab's whole panel, which also owns seeds, obscurity and
 * diversity, and the saved-defaults round trip. Those are properties of the recommender, not of the
 * catalogue.
 */
/**
 * @param scope Names a place for the panel to be remembered under, so leaving the page and coming
 *   back finds the same filters. Omit it for a panel with no page of its own, such as the one in
 *   the rail modal, which is reset every time it opens anyway.
 */
export function useCatalogueFilters(initial?: RecommendationFilters, scope?: string) {
  // A null key is `usePageState` behaving as plain `useState`, which is what an unscoped panel
  // wants: the rail modal resets itself every time it opens, so remembering it would be noise.
  const at = (field: string) => (scope ? `${scope}:${field}` : null)

  const terms = useTermFilters(at('terms'), initial)
  const [types, setTypes] = usePageState<string[]>(at('types'), initial?.types ?? [])
  const [statuses, setStatuses] = usePageState<string[]>(at('statuses'), initial?.statuses ?? [])
  const [yearsStored, setYears] = usePageState<[number, number]>(at('years'), [
    initial?.yearMin ?? YEAR_MIN,
    initial?.yearMax ?? YEAR_MAX,
  ])
  const years = normalizeStoredYears(yearsStored)
  const [chapters, setChapters] = usePageState<[number, number]>(at('chapters'), [
    initial?.minChapters ?? CHAPTER_MIN,
    initial?.maxChapters ?? CHAPTER_MAX,
  ])
  const [minRating, setMinRating] = usePageState(at('min-rating'), (initial?.minRating ?? 0) / 10)
  const [contentRatings, setContentRatings] = usePageState<string[]>(
    at('content-ratings'),
    initial?.contentRatings ?? [],
  )
  const [credits, setCredits] = usePageState<CatalogueCredit[]>(at('credits'), initial?.credits ?? [])

  const isCustomized =
    terms.isCustomized ||
    types.length > 0 ||
    statuses.length > 0 ||
    years[0] > YEAR_MIN ||
    years[1] < YEAR_MAX ||
    minRating > 0 ||
    chapters[0] > CHAPTER_MIN ||
    chapters[1] < CHAPTER_MAX ||
    contentRatings.length > 0 ||
    credits.length > 0

  // Only constrained fields are sent: a slider parked at its end is "no constraint", not a bound,
  // and sending it would drop every row whose year or chapter count the dump doesn't know.
  const build = (): RecommendationFilters => {
    const f: RecommendationFilters = {}
    if (years[0] > YEAR_MIN) f.yearMin = years[0]
    if (years[1] < YEAR_MAX) f.yearMax = years[1]
    if (types.length) f.types = types
    if (statuses.length) f.statuses = statuses
    Object.assign(f, terms.build())
    if (chapters[0] > CHAPTER_MIN) f.minChapters = chapters[0]
    if (chapters[1] < CHAPTER_MAX) f.maxChapters = chapters[1]
    if (minRating > 0) f.minRating = minRating * 10 // slider is 0–10, the dump's rating is 0–100
    if (contentRatings.length) f.contentRatings = contentRatings
    if (credits.length) f.credits = credits
    return f
  }

  // Stable, because callers clear the panel from an effect keyed on what they're filtering (the
  // rail modal resets when a different rail opens). An identity that changed every render would
  // re-run that effect every render, which is a reset loop, not a reset.
  const resetTerms = terms.reset
  const hydrateTerms = terms.hydrate
  const reset = useCallback(() => {
    resetTerms()
    setTypes([])
    setStatuses([])
    setYears([YEAR_MIN, YEAR_MAX])
    setChapters([CHAPTER_MIN, CHAPTER_MAX])
    setMinRating(0)
    setContentRatings([])
    setCredits([])
    // Every setter here is a `useState` setter, page-backed or not, so this stays stable.
  }, [resetTerms, setTypes, setStatuses, setYears, setChapters, setMinRating, setContentRatings, setCredits])

  // Seeds the panel from a stored spec once it arrives. `initial` cannot do this: the saved
  // default is fetched, so it is undefined on the render that runs the state initializers. Stable
  // for the same reason `reset` is — callers hydrate from an effect.
  const hydrate = useCallback((f: RecommendationFilters) => {
    hydrateTerms(f)
    setTypes(f.types ?? [])
    setStatuses(f.statuses ?? [])
    setYears([f.yearMin ?? YEAR_MIN, f.yearMax ?? YEAR_MAX])
    setChapters([f.minChapters ?? CHAPTER_MIN, f.maxChapters ?? CHAPTER_MAX])
    setMinRating((f.minRating ?? 0) / 10) // stored on the dump's 0–100 scale, the slider is 0–10
    setContentRatings(f.contentRatings ?? [])
    setCredits(f.credits ?? [])
  }, [hydrateTerms, setTypes, setStatuses, setYears, setChapters, setMinRating, setContentRatings, setCredits])

  return {
    isCustomized,
    build,
    reset,
    hydrate,
    controls: {
      terms: { state: terms.state, setState: terms.setState },
      types, setTypes,
      statuses, setStatuses,
      years, setYears,
      chapters, setChapters,
      minRating, setMinRating,
      contentRatings, setContentRatings,
      credits, setCredits,
    },
  }
}

export type CatalogueFilterControls = ReturnType<typeof useCatalogueFilters>['controls']

/** Top-level keys sorted, so two builds of one filter compare equal whatever order set them. */
function filterKey(f: RecommendationFilters): string {
  return JSON.stringify(Object.fromEntries(Object.entries(f).sort(([a], [b]) => a.localeCompare(b))))
}

/**
 * Applies the panel a beat after it stops changing. A slider drag would otherwise be one
 * full-catalogue query per step. Reset, presets and the saved default still set `applied`
 * themselves, at once, so a restored filter never runs one stale query first.
 */
export function useLiveApply(
  build: () => RecommendationFilters,
  setApplied: Dispatch<SetStateAction<RecommendationFilters>>,
) {
  const key = filterKey(build())
  useEffect(() => {
    const id = window.setTimeout(
      () => setApplied((prev) => (filterKey(prev) === key ? prev : (JSON.parse(key) as RecommendationFilters))),
      400,
    )
    return () => window.clearTimeout(id)
  }, [key, setApplied])
}

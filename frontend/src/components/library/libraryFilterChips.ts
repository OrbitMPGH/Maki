import { useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { formatDecimal, formatFixedDecimal, formatNumber, formatPercent } from '../../format'
import { formatList } from '../../lib/listFormat'

/** A choice in one of the filter lists. `name` is the bare name when `label` carries a count. */
export interface FilterOption {
  value: string
  label: string
  name?: string
}

/** Every filter the drawer edits, as the Library page keeps them. */
export interface LibraryFilterValues {
  status: string[]
  types: string[]
  contentRatings: string[]
  readingStatuses: string[]
  chapterMode: string
  chapterMin: number | null
  chapterMax: number | null
  yearMin: number | null
  yearMax: number | null
  addedWithin: number | null
  credits: string[]
  publishers: string[]
  anime: string
  clash: string
  tags: string[]
  tagMatch: string
  excludeTags: string[]
  untaggedOnly: boolean
  genres: string[]
  genreMatch: string
  excludeGenres: string[]
  metaTags: string[]
  metaTagMatch: string
  ratingState: string
  ratingRange: [number, number]
  communityRange: [number, number]
  readRange: [number, number]
  monitored: string
  qualityProfile: string
  completeness: string
  sourceState: string
  sources: string[]
  sourceMatch: string
  fileSources: string[]
  fileSourceMatch: string
  rootFolders: string[]
  incognito: string
  muted: string
  overrides: string[]
}

export type LibraryFilterSetters = { [K in keyof LibraryFilterValues]: (value: LibraryFilterValues[K]) => void }

export interface LibraryFilterOptions {
  /** The statuses present, without "All statuses". */
  statuses: FilterOption[]
  types: FilterOption[]
  contentRatings: FilterOption[]
  readingStatuses: FilterOption[]
  credits: FilterOption[]
  publishers: FilterOption[]
  tags: FilterOption[]
  genres: FilterOption[]
  metaTags: FilterOption[]
  sources: FilterOption[]
  fileSources: FilterOption[]
  rootFolders: FilterOption[]
  overrides: FilterOption[]
  /** Starting with Any and Instance default. */
  qualityProfiles: FilterOption[]
  /** Starting with Any. */
  sourceStates: FilterOption[]
  chapterModes: FilterOption[]
  ratingStates: FilterOption[]
  matchModes: FilterOption[]
}

export interface LibraryFilterPanelProps {
  opened: boolean
  onClose: () => void
  values: LibraryFilterValues
  set: LibraryFilterSetters
  options: LibraryFilterOptions
  /** Some series carries a community score, or a saved filter narrowed it anyway. */
  hasCommunityRatings: boolean
  readTracking: boolean
  showRootFolder: boolean
  shownCount: number
  activeCount: number
  onReset: () => void
  /** Closes the drawer and opens the tag manager. */
  /** Absent for a user who may not edit tags. */
  onManageTags?: () => void
}

export function nameOf(options: FilterOption[], value: string) {
  const o = options.find((x) => x.value === value)
  return o ? (o.name ?? o.label) : value
}

/**
 * What each filter is set to, as the drawer's rows and the toolbar's chips word it. Null for a
 * filter that is not narrowing anything.
 */
export function useFilterText(v: LibraryFilterValues, options: LibraryFilterOptions) {
  const { t } = useLingui()
  const formatRatingBound = (n: number) => (Number.isInteger(n) ? formatNumber(n) : formatFixedDecimal(n, 1))
  const any = t`Any`
  const selected = (count: number) => plural(count, { one: '# selected', other: '# selected' })
  const listValue = (opts: FilterOption[], picked: string[]) =>
    picked.length === 0 ? null : picked.length <= 2 ? formatList(picked.map((x) => nameOf(opts, x))) : selected(picked.length)
  const triValue = (opts: FilterOption[], inc: string[], exc: string[]) => {
    if (inc.length === 0 && exc.length === 0) return null
    if (inc.length + exc.length <= 2) {
      const included = formatList(inc.map((x) => nameOf(opts, x)))
      const excluded = formatList(exc.map((x) => nameOf(opts, x)))
      if (exc.length === 0) return included
      if (inc.length === 0) return t`Not ${excluded}`
      return t`${included}, not ${excluded}`
    }
    if (exc.length === 0) return selected(inc.length)
    const inCount = inc.length
    const outCount = exc.length
    return t`${inCount} in, ${outCount} out`
  }
  const boundsValue = (lo: number | null, hi: number | null, fmt: (n: number) => string = formatNumber) => {
    if (lo != null && hi != null) {
      const from = fmt(lo)
      const to = fmt(hi)
      return t`${from} to ${to}`
    }
    if (lo != null) {
      const from = fmt(lo)
      return t`From ${from}`
    }
    if (hi != null) {
      const to = fmt(hi)
      return t`Up to ${to}`
    }
    return null
  }
  const sliderValue = ([lo, hi]: [number, number], min: number, max: number, fmt: (n: number) => string) =>
    lo > min || hi < max ? boundsValue(lo, hi, fmt) : null
  const choiceValue = (opts: FilterOption[], value: string) => (value === 'all' ? null : nameOf(opts, value))

  const percent = (n: number) => formatPercent(n / 100)

  const animeOptions: FilterOption[] = [
    { value: 'all', label: any },
    { value: 'has', label: t`Has anime` },
    { value: 'none', label: t`No anime` },
  ]
  const clashOptions: FilterOption[] = [
    { value: 'all', label: any },
    { value: 'clash', label: t`Numbering clash` },
    { value: 'none', label: t`No numbering clash` },
  ]
  const monitoredOptions: FilterOption[] = [
    { value: 'all', label: any },
    { value: 'monitored', label: t`Monitored` },
    { value: 'unmonitored', label: t`Unmonitored` },
  ]
  const completenessOptions: FilterOption[] = [
    { value: 'all', label: any },
    { value: 'behind', label: t`Behind (missing chapters)` },
    { value: 'complete', label: t`Complete` },
  ]
  const incognitoOptions: FilterOption[] = [
    { value: 'all', label: any },
    { value: 'on', label: t`Incognito` },
    { value: 'off', label: t`Not incognito` },
  ]
  const mutedOptions: FilterOption[] = [
    { value: 'all', label: any },
    { value: 'muted', label: t`Muted` },
    { value: 'unmuted', label: t`Not muted` },
  ]

  const myRatingValue =
    v.ratingState === 'rated'
      ? v.ratingRange[0] > 1 || v.ratingRange[1] < 10
        ? boundsValue(v.ratingRange[0], v.ratingRange[1], formatRatingBound)
        : nameOf(options.ratingStates, 'rated')
      : choiceValue(options.ratingStates, v.ratingState)
  const { addedWithin } = v
  const tagsValue = v.untaggedOnly ? t`Untagged only` : triValue(options.tags, v.tags, v.excludeTags)

  const text: Record<string, string | null> = {
    myRating: myRatingValue,
    read: sliderValue(v.readRange, 0, 100, percent),
    contentRating: listValue(options.contentRatings, v.contentRatings),
    chapters: boundsValue(v.chapterMin, v.chapterMax),
    year: boundsValue(v.yearMin, v.yearMax, String),
    community: sliderValue(v.communityRange, 0, 10, formatDecimal),
    anime: choiceValue(animeOptions, v.anime),
    credits: listValue(options.credits, v.credits),
    publishers: listValue(options.publishers, v.publishers),
    genres: triValue(options.genres, v.genres, v.excludeGenres),
    tags: tagsValue,
    metaTags: listValue(options.metaTags, v.metaTags),
    addedWithin: addedWithin == null ? null : plural(addedWithin, { one: '# day', other: '# days' }),
    monitored: choiceValue(monitoredOptions, v.monitored),
    completeness: choiceValue(completenessOptions, v.completeness),
    qualityProfile: choiceValue(options.qualityProfiles, v.qualityProfile),
    incognito: choiceValue(incognitoOptions, v.incognito),
    muted: choiceValue(mutedOptions, v.muted),
    overrides: listValue(options.overrides, v.overrides),
    rootFolders: listValue(options.rootFolders, v.rootFolders),
    sourceState: choiceValue(options.sourceStates, v.sourceState),
    clash: choiceValue(clashOptions, v.clash),
    sources: listValue(options.sources, v.sources),
    fileSources: listValue(options.fileSources, v.fileSources),
  }
  return {
    any,
    formatRatingBound,
    percent,
    animeOptions,
    clashOptions,
    monitoredOptions,
    completenessOptions,
    incognitoOptions,
    mutedOptions,
    text,
  }
}

export interface ActiveFilterChip {
  key: string
  label: string
  onRemove: () => void
}

/**
 * Every filter that is narrowing the Library, one chip each, worded as the drawer words it. The
 * chip-row filters (status, reading status, type) get a chip per value; the rest one per filter,
 * named unless the value names itself.
 */
export function useActiveFilterChips(
  v: LibraryFilterValues,
  set: LibraryFilterSetters,
  options: LibraryFilterOptions,
): ActiveFilterChip[] {
  const { t } = useLingui()
  const { text } = useFilterText(v, options)
  const chips: ActiveFilterChip[] = []
  const named = (key: string, name: string, onRemove: () => void) => {
    const value = text[key]
    if (value == null) return
    chips.push({ key, label: t`${name}: ${value}`, onRemove })
  }
  const bare = (key: string, onRemove: () => void) => {
    const value = text[key]
    if (value != null) chips.push({ key, label: value, onRemove })
  }

  // Both can read "Completed", so these two say which filter they belong to.
  for (const status of v.status) {
    const name = t`Status`
    const value = nameOf(options.statuses, status)
    chips.push({
      key: `status:${status}`,
      label: t`${name}: ${value}`,
      onRemove: () => set.status(v.status.filter((x) => x !== status)),
    })
  }
  for (const status of v.readingStatuses) {
    const name = t`Reading status`
    const value = nameOf(options.readingStatuses, status)
    chips.push({
      key: `reading:${status}`,
      label: t`${name}: ${value}`,
      onRemove: () => set.readingStatuses(v.readingStatuses.filter((x) => x !== status)),
    })
  }
  for (const value of v.types) {
    chips.push({ key: `type:${value}`, label: nameOf(options.types, value), onRemove: () => set.types(v.types.filter((x) => x !== value)) })
  }
  named('genres', t`Genres`, () => {
    set.genres([])
    set.excludeGenres([])
  })
  named('tags', t`Your tags`, () => {
    set.tags([])
    set.excludeTags([])
    set.untaggedOnly(false)
  })
  named('metaTags', t`Tags`, () => set.metaTags([]))
  named('myRating', t`My rating`, () => {
    set.ratingState('all')
    set.ratingRange([1, 10])
  })
  named('read', t`Read`, () => set.readRange([0, 100]))
  named('contentRating', t`Content rating`, () => set.contentRatings([]))
  named('chapters', t`Chapters`, () => {
    set.chapterMin(null)
    set.chapterMax(null)
  })
  named('year', t`Year`, () => {
    set.yearMin(null)
    set.yearMax(null)
  })
  named('community', t({ message: 'Rating', context: 'MangaBaka score filter' }), () => set.communityRange([0, 10]))
  bare('anime', () => set.anime('all'))
  named('credits', t`Author or artist`, () => set.credits([]))
  named('publishers', t`Publisher`, () => set.publishers([]))
  named('addedWithin', t`Added within`, () => set.addedWithin(null))
  bare('monitored', () => set.monitored('all'))
  bare('completeness', () => set.completeness('all'))
  named('qualityProfile', t`Quality profile`, () => set.qualityProfile('all'))
  bare('incognito', () => set.incognito('all'))
  bare('muted', () => set.muted('all'))
  named('overrides', t`Own settings`, () => set.overrides([]))
  named('rootFolders', t`Root folder`, () => set.rootFolders([]))
  named('sourceState', t`Source state`, () => set.sourceState('all'))
  bare('clash', () => set.clash('all'))
  named('sources', t`Sources`, () => set.sources([]))
  named('fileSources', t`Downloaded from`, () => set.fileSources([]))
  return chips
}

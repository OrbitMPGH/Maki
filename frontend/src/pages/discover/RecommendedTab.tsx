import { errorText } from '../../api/errorText'
import { smallCoverUrl } from '../../lib/coverSrcSet'
import { useEffect, useId, useMemo, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { useLocation, useNavigate } from 'react-router-dom'
import { ActionIcon, Button, SimpleGrid, Skeleton, Stack } from '@mantine/core'
import {
  IconAdjustmentsHorizontal,
  IconAffiliate,
  IconCompass,
  IconPlant,
  IconRefresh,
} from '../../lib/icons'
import type { MessageDescriptor } from '@lingui/core'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { msg, t as now } from '@lingui/core/macro'
import { formatNumber } from '../../format'
import { useLabel } from '../../i18n-context'
import { pageScroller } from '../../lib/pageScroll'
import { onRovingKeyDown } from '../../lib/rovingFocus'
import { notifications } from '../../lib/toast'
import {
  useRecommendationDefaults,
  useRecommendations,
  useRootFolders,
  useSaveRecommendationDefaults,
  type CatalogueCredit,
  type RecommendationDefaults,
  type RecommendationFilters,
  type RecommendationItem,
  type RecommendationRequest,
  type RecommendationApplyState,
} from '../../api/hooks'
import { useLibraryCoverLookup, useSeriesLookup } from '../../api/seriesLookup'
import {
  CHAPTER_MAX,
  CHAPTER_MIN,
  filtersFromSpec,
  normalizeFilters,
  normalizeStoredYears,
  YEAR_MAX,
  YEAR_MIN,
} from '../../components/CatalogueFilters'
import {
  CatalogueFilterBar,
  SeedPicker,
  SeedThumb,
  useCatalogueFilterSlots,
  type FilterSlot,
} from '../../components/CatalogueFilterBar'
import { RecommenderDials } from '../../components/discover/RecommenderDials'
import { useLeads } from '../../components/discover/useLeads'
import { LazyDiscoverDetailModal } from '../../components/discover/LazyDiscoverDetailModal'
import { LuckyButton } from '../../components/LuckyButton'
import { pickRandom } from '../../lib/lucky'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { EngineCard, engineReason, rowReason, useSeedCover, RecommendationRow } from '../../components/ui/DiscoverRail'
import { NextPageSkeleton, PosterSkeletons } from '../../components/PosterSkeletons'
import { useTermFilters } from '../../components/CatalogueRules'
import { PresetMenu } from '../../components/DiscoverPresets'
import { WindowedItems } from '../../components/library/LibraryGroupHeader'
import { EmptyState } from '../../components/ui/EmptyState'
import { usePageState } from '../../lib/pageState'
import { DensityMenu, POSTER_COLS_BY_DENSITY, ViewModeToggle, type ViewPrefs } from '../../components/ui/viewPrefs'
import { useTabState } from '../../lib/tabStage'
import { Callout } from '../../components/ui/Callout'
import { ListError } from '../../components/ui/ListState'
import { useShownInline } from '../../lib/inlineErrors'
import { useRowFold } from '../../components/series/useRowFold'
import { Tooltip } from '../../components/ui/Tooltip'

const RELATION_KIND_ORDER = ['Sequel', 'Prequel', 'Spin-off', 'Side story', 'Main story'] as const
const RELATION_KIND_LABELS: Record<string, MessageDescriptor> = {
  Sequel: msg`Sequels`,
  Prequel: msg`Prequels`,
  'Spin-off': msg`Spin-offs`,
  'Side story': msg`Side stories`,
  'Main story': msg`Main stories`,
}
const OTHER_RELATION_LABEL = msg`Other`

type RecommendedSection = 'similar' | 'related'

/**
 * Where the Recommended panel is remembered between visits. Its own key rather than the route,
 * because the tab is reached at one path and nothing else on Discover shares its controls.
 */
const MEM = 'discover-recommended'

/** Longer than the catalogue's 400 ms: a recommendation rebuild costs seconds on a whole library. */
const LIVE_APPLY_MS = 600

/**
 * Picks at which the Recommended grid starts windowing. Lower than `WINDOW_MIN_ITEMS` outside Safari: the
 * feed auto-loads up to 1,000 cards and stays mounted in KeptPages. Past it, find-in-page only
 * sees the rows near the viewport.
 */
const RECOMMENDED_WINDOW_MIN = 120

/** JSON with object keys sorted at every level, so two builds of one request compare equal. */
function canonicalJson(value: unknown): string {
  return JSON.stringify(value, (_key, v: unknown) =>
    v && typeof v === 'object' && !Array.isArray(v)
      ? Object.fromEntries(Object.entries(v as Record<string, unknown>).sort(([a], [b]) => a.localeCompare(b)))
      : v,
  )
}

/** Whether a saved default constrains anything. An empty spec is how "no default" reads back. */
function hasAnyDefault(d: RecommendationDefaults | undefined): boolean {
  if (!d) return false
  return (
    (d.seeds?.length ?? 0) > 0 ||
    d.obscurity !== 0 ||
    d.diversity !== 0 ||
    Object.keys(filtersFromSpec(d)).length > 0
  )
}

/**
 * The recommendation engine: Maki's library-driven "more like what you own" picks. Its toolbar
 * portals into `toolsTarget`, a slot in the page header; on a phone it is the first row of the tab.
 */
export function RecommendedTab({ prefs, toolsTarget }: { prefs: ViewPrefs; toolsTarget: HTMLElement | null }) {
  const { t, i18n } = useLingui()
  const phone = usePhoneWidth()
  // On a phone the tools have one row, and Refresh keeps its word only where that has room.
  const toolsRow = useRef<HTMLDivElement>(null)
  const refreshFolded = useRowFold(toolsRow, 1, i18n.locale, phone) > 0
  const renderLabel = useLabel()
  const tabsId = useId()
  const tabState = useTabState()
  const { data: library } = useSeriesLookup()
  const coverFor = useLibraryCoverLookup()
  const { data: rootFolders } = useRootFolders()
  const { viewMode, density } = prefs
  const [section, setSection] = usePageState<RecommendedSection | null>(`${MEM}:section`, null)
  const [relationKind, setRelationKind] = useState('all')

  // --- customization controls ---
  // Remembered for the tab session (see usePageState): the bar is a dozen controls, and losing
  // them because you opened one of its own results and came back is losing real work.
  const [seedIds, setSeedIds] = usePageState<string[]>(`${MEM}:seeds`, [])
  const [yearsStored, setYears] = usePageState<[number, number]>(`${MEM}:years`, [YEAR_MIN, YEAR_MAX])
  const years = normalizeStoredYears(yearsStored)
  const [types, setTypes] = usePageState<string[]>(`${MEM}:types`, [])
  const [statuses, setStatuses] = usePageState<string[]>(`${MEM}:statuses`, [])
  const terms = useTermFilters(`${MEM}:terms`)
  const { hydrate: hydrateTerms, reset: resetTerms } = terms
  const [chapters, setChapters] = usePageState<[number, number]>(`${MEM}:chapters`, [CHAPTER_MIN, CHAPTER_MAX])
  const [minRating, setMinRating] = usePageState(`${MEM}:min-rating`, 0)
  const [obscurity, setObscurity] = usePageState(`${MEM}:obscurity`, 0)
  const [diversity, setDiversity] = usePageState(`${MEM}:diversity`, 0)
  const [contentRatings, setContentRatings] = usePageState<string[]>(`${MEM}:content-ratings`, [])
  const [credits, setCredits] = usePageState<CatalogueCredit[]>(`${MEM}:credits`, [])

  // MangaBaka id → title for picked seeds, kept small in sessionStorage so restored seeds don't
  // show as bare ids before the library query lands. Library titles stay in memory rather than
  // serializing the entire library into sessionStorage on every mount/update.
  const [labelCache, setLabelCache] = usePageState<Record<string, string>>(`${MEM}:seed-labels`, {})
  const [coverCache, setCoverCache] = usePageState<Record<string, string | null>>(`${MEM}:seed-covers`, {})
  const seedLabels = useMemo(() => {
    if (!library || library.length === 0) return labelCache
    const merged: Record<string, string> = {}
    for (const s of library) {
      if (s.mangaBakaId != null && s.displayTitle) merged[String(s.mangaBakaId)] = s.displayTitle
    }
    return Object.assign(merged, labelCache)
  }, [library, labelCache])

  // The request actually driving the query; `nonce` forces a refetch on Apply/Refresh.
  const [applied, setApplied] = usePageState<RecommendationRequest & { nonce: number }>(
    `${MEM}:applied`,
    { nonce: 0 },
  )

  // --- saved defaults ---
  // The panel is seeded from the user's saved default exactly once, and the query stays disabled
  // until that has happened: enabling it earlier would fire an unfiltered request that the
  // hydration then immediately replaces with the filtered one. An error hydrates too, so a failed
  // read of the defaults degrades to "no default" rather than to a tab that never loads.
  const { data: savedDefaults, isSuccess: defaultsLoaded, isError: defaultsFailed } =
    useRecommendationDefaults()
  const saveDefaults = useSaveRecommendationDefaults()
  // Remembered with the panel: a restored panel is already seeded, and letting the saved default
  // run over it would throw away exactly what the restore is for.
  const [hydrated, setHydrated] = usePageState(`${MEM}:hydrated`, false)

  // Filters carried over from the taste profile. Router state, so nothing is written back to the
  // saved default and a reload falls through to it as normal.
  const location = useLocation()
  const navigate = useNavigate()
  // Memoized on the state itself: without it this is a fresh object every render and the hydration
  // effect below re-runs on each one until it manages to latch.
  const carried = useMemo(() => {
    const state = location.state as RecommendationApplyState | null
    return state?.source === 'taste-profile' || state?.source === 'custom-rail'
      ? {
          filters: state.recommendationFilters,
          seeds: state.seeds,
          source: state.source,
          obscurity: state.obscurity ?? 0,
          diversity: state.diversity ?? 0,
        }
      : null
  }, [location.state])

  useEffect(() => {
    // Carried filters are checked before `hydrated`, not after: they are router state the Taste tab
    // has only just set, and the panel can already be hydrated from a remembered visit. Taken
    // before the saved default is consulted too, so a slow /defaults response cannot race in and
    // overwrite what the user just chose to apply.
    if (carried) {
      const { filters: carriedFilters, seeds: carriedSeeds } = carried
      setYears([carriedFilters.yearMin ?? YEAR_MIN, carriedFilters.yearMax ?? YEAR_MAX])
      setTypes(carriedFilters.types ?? [])
      setStatuses(carriedFilters.statuses ?? [])
      hydrateTerms(carriedFilters)
      setChapters([carriedFilters.minChapters ?? CHAPTER_MIN, carriedFilters.maxChapters ?? CHAPTER_MAX])
      setMinRating((carriedFilters.minRating ?? 0) / 10)
      setContentRatings(carriedFilters.contentRatings ?? [])
      setCredits(carriedFilters.credits ?? [])
      setObscurity(carried.obscurity)
      setDiversity(carried.diversity)
      // Seeds arrive when the caller asked for one taste group rather than the whole library. Only
      // some carry titles, so the label cache is filled from what there is and the rest resolve
      // once the library query lands.
      setSeedIds((carriedSeeds ?? []).map((seed) => String(seed.id)))
      if (carriedSeeds?.length) {
        setLabelCache((prev) => {
          const next = { ...prev }
          for (const seed of carriedSeeds) {
            if (seed.title) next[String(seed.id)] = seed.title
          }
          return next
        })
      }
      setApplied({
        seedIds: carriedSeeds?.length ? carriedSeeds.map((seed) => seed.id) : undefined,
        filters: Object.keys(carriedFilters).length ? normalizeFilters(carriedFilters) : undefined,
        obscurity: carried.obscurity !== 0 ? carried.obscurity : undefined,
        diversity: carried.diversity !== 0 ? carried.diversity : undefined,
        nonce: 0,
      })
      setHydrated(true)
      // Drop it once used, or a reload or a back/forward would silently re-apply it.
      navigate(location.pathname, { replace: true, state: null })
      return
    }
    if (hydrated) return
    if (defaultsFailed) {
      setHydrated(true)
      return
    }
    if (!defaultsLoaded || !savedDefaults) return

    const d = savedDefaults
    const seeds = d.seeds ?? []
    setSeedIds(seeds.map((s) => String(s.id)))
    setLabelCache((prev) => {
      const next = { ...prev }
      for (const s of seeds) {
        if (s.title) next[String(s.id)] = s.title
      }
      return next
    })
    setYears([d.yearMin ?? YEAR_MIN, d.yearMax ?? YEAR_MAX])
    setTypes(d.types ?? [])
    setStatuses(d.statuses ?? [])
    hydrateTerms(filtersFromSpec(d))
    setChapters([d.minChapters ?? CHAPTER_MIN, d.maxChapters ?? CHAPTER_MAX])
    setMinRating((d.minRating ?? 0) / 10) // stored on the dump's 0–100 scale, slider is 0–10
    setObscurity(d.obscurity)
    setDiversity(d.diversity)
    setContentRatings(d.contentRatings ?? [])
    setCredits([])

    const filters = normalizeFilters(filtersFromSpec(d))
    setApplied({
      seedIds: seeds.length ? seeds.map((s) => s.id) : undefined,
      filters: Object.keys(filters).length ? filters : undefined,
      obscurity: d.obscurity !== 0 ? d.obscurity : undefined,
      diversity: d.diversity !== 0 ? d.diversity : undefined,
      nonce: 0,
    })
    setHydrated(true)
  }, [
    hydrated, defaultsLoaded, defaultsFailed, savedDefaults, carried, location.pathname, navigate,
    setSeedIds, setLabelCache, setYears, setTypes, setStatuses, hydrateTerms, setChapters,
    setMinRating, setObscurity, setDiversity, setContentRatings, setCredits, setApplied,
    setHydrated,
  ])

  const {
    data,
    isFetching,
    isPlaceholderData,
    error,
    fetchNextPage,
    hasNextPage,
    isFetchingNextPage,
    isFetchNextPageError,
    refetch,
  } = useRecommendations(applied, hydrated, true)
  useShownInline(error)
  // The headings describe the picks on screen, which trail the bar while a live change loads.
  const appliedSeeded = (applied.seedIds?.length ?? 0) > 0
  const appliedCustomized =
    appliedSeeded || applied.filters != null || applied.obscurity != null || applied.diversity != null
  const related = useMemo(() => data?.pages[0]?.related ?? [], [data])
  const similar = useMemo(() => data?.pages.flatMap((p) => p.similar) ?? [], [data])
  const similarCount = similar.length
  const totalSimilar = hasNextPage
    ? Math.max(data?.pages[0]?.totalSimilar ?? 0, similarCount)
    : similarCount
  const showSubTabs = related.length > 0
  const activeSection: RecommendedSection =
    section === 'related' && related.length === 0
      ? 'similar'
      : section != null
        ? section
        : !appliedCustomized && similarCount === 0 && related.length > 0
          ? 'related'
          : 'similar'
  const similarTabId = `${tabsId}-tab-similar`
  const relatedTabId = `${tabsId}-tab-related`
  const similarPanelId = `${tabsId}-panel-similar`
  const relatedPanelId = `${tabsId}-panel-related`

  const relationKinds = useMemo(() => {
    const counts = new Map<string, number>()
    for (const item of related) {
      const kind = item.relationKind ?? ''
      counts.set(kind, (counts.get(kind) ?? 0) + 1)
    }
    const ordered: { value: string; count: number }[] = []
    for (const kind of RELATION_KIND_ORDER) {
      const count = counts.get(kind)
      if (count) {
        ordered.push({ value: kind, count })
        counts.delete(kind)
      }
    }
    for (const [value, count] of counts) {
      ordered.push({ value, count })
    }
    return ordered
  }, [related])

  const activeRelationKind =
    relationKind !== 'all' && relationKinds.some((k) => k.value === relationKind) ? relationKind : 'all'
  const visibleRelated = useMemo(
    () =>
      activeRelationKind === 'all'
        ? related
        : related.filter((item) => (item.relationKind ?? '') === activeRelationKind),
    [related, activeRelationKind],
  )

  const [sentinel, setSentinel] = useState<HTMLDivElement | null>(null)
  useEffect(() => {
    if (
      activeSection !== 'similar' ||
      !sentinel ||
      !hasNextPage ||
      isFetching ||
      isFetchingNextPage ||
      isFetchNextPageError ||
      isPlaceholderData
    ) {
      return
    }
    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some((e) => e.isIntersecting)) {
          void fetchNextPage()
        }
      },
      { root: pageScroller(), rootMargin: '0px 0px 600px 0px' },
    )
    observer.observe(sentinel)
    return () => observer.disconnect()
  }, [
    activeSection,
    sentinel,
    hasNextPage,
    isFetching,
    isFetchingNextPage,
    isFetchNextPageError,
    isPlaceholderData,
    fetchNextPage,
    similarCount,
  ])

  const currentFilters = () => {
    const filters: RecommendationFilters = {}
    if (years[0] > YEAR_MIN) filters.yearMin = years[0]
    if (years[1] < YEAR_MAX) filters.yearMax = years[1]
    if (types.length) filters.types = types
    if (statuses.length) filters.statuses = statuses
    Object.assign(filters, terms.build())
    if (chapters[0] > CHAPTER_MIN) filters.minChapters = chapters[0]
    if (chapters[1] < CHAPTER_MAX) filters.maxChapters = chapters[1]
    if (minRating > 0) filters.minRating = minRating * 10 // slider is 0–10, dump rating is 0–100
    if (contentRatings.length) filters.contentRatings = contentRatings
    if (credits.length) filters.credits = credits
    return filters
  }

  /** A saved catalogue filter into the panel. Seeds and the two dials are not part of one. */
  const loadCatalogueFilters = (f: RecommendationFilters) => {
    setYears([f.yearMin ?? YEAR_MIN, f.yearMax ?? YEAR_MAX])
    setTypes(f.types ?? [])
    setStatuses(f.statuses ?? [])
    hydrateTerms(f)
    setChapters([f.minChapters ?? CHAPTER_MIN, f.maxChapters ?? CHAPTER_MAX])
    setMinRating((f.minRating ?? 0) / 10)
    setContentRatings(f.contentRatings ?? [])
    setCredits(f.credits ?? [])
  }

  const apply = (refresh = false) => {
    const filters = currentFilters()
    setApplied((prev) => ({
      seedIds: seedIds.length ? seedIds.map(Number) : undefined,
      filters: Object.keys(filters).length ? filters : undefined,
      obscurity: obscurity !== 0 ? obscurity : undefined,
      diversity: diversity !== 0 ? diversity : undefined,
      refresh,
      nonce: prev.nonce + 1,
    }))
  }

  // Live apply: the request follows the bar a beat after it stops changing. The nonce is kept, so
  // stepping back to an earlier set of filters is a cache hit rather than a rebuild.
  const liveFilters = currentFilters()
  const liveKey = canonicalJson({
    seedIds: seedIds.length ? seedIds.map(Number) : undefined,
    filters: Object.keys(liveFilters).length ? liveFilters : undefined,
    obscurity: obscurity !== 0 ? obscurity : undefined,
    diversity: diversity !== 0 ? diversity : undefined,
  })
  useEffect(() => {
    if (!hydrated) return
    const id = window.setTimeout(() => {
      setApplied((prev) => {
        // eslint-disable-next-line @typescript-eslint/no-unused-vars
        const { nonce, refresh, ...identity } = prev
        return canonicalJson(identity) === liveKey ? prev : { ...JSON.parse(liveKey), nonce }
      })
    }, LIVE_APPLY_MS)
    return () => window.clearTimeout(id)
  }, [liveKey, hydrated, setApplied])

  /**
   * Stores the panel as this user's default, so the next visit opens with it already applied.
   * Saving an untouched panel clears the stored default: the server treats an empty spec as
   * "unset", which is what makes the one button both set and clear.
   */
  const saveAsDefault = () => {
    const spec: RecommendationDefaults = {
      ...currentFilters(),
      seeds: seedIds.map((id) => ({ id: Number(id), title: seedLabels[id] ?? null })),
      obscurity,
      diversity,
    }
    saveDefaults.mutate(spec, {
      onSuccess: () =>
        notifications.show({
          color: 'var(--ok)',
          message: isCustomized ? now`Saved as your default` : now`Default cleared`,
        }),
      onError: (err) => {
        const detail = err instanceof Error ? err.message : String(err)
        notifications.show({ color: 'var(--danger)', message: now`Failed to save default: ${detail}` })
      },
    })
  }

  const reset = () => {
    setSeedIds([])
    setYears([YEAR_MIN, YEAR_MAX])
    setTypes([])
    setStatuses([])
    resetTerms()
    setChapters([CHAPTER_MIN, CHAPTER_MAX])
    setMinRating(0)
    setObscurity(0)
    setDiversity(0)
    setContentRatings([])
    setCredits([])
    setApplied((prev) => ({ nonce: prev.nonce }))
  }

  const hasCatalogueFilters =
    years[0] > YEAR_MIN ||
    years[1] < YEAR_MAX ||
    types.length > 0 ||
    statuses.length > 0 ||
    terms.isCustomized ||
    chapters[0] > CHAPTER_MIN ||
    chapters[1] < CHAPTER_MAX ||
    minRating > 0 ||
    obscurity !== 0 ||
    diversity !== 0 ||
    contentRatings.length > 0 ||
    credits.length > 0

  const isCustomized = seedIds.length > 0 || hasCatalogueFilters

  // --- detail modal ---
  const [detailItem, setDetailItem] = useState<RecommendationItem | null>(null)

  // MangaBaka id → library series id, for "in library" detection and navigation.
  const seriesIdByMangaBaka = useMemo(() => {
    const map = new Map<number, number>()
    for (const s of library ?? []) {
      if (s.mangaBakaId != null) map.set(s.mangaBakaId, s.id)
    }
    return map
  }, [library])
  const seriesIdFor = (item: RecommendationItem) =>
    seriesIdByMangaBaka.get(Number(item.providerId)) ?? null
  const seedCover = useSeedCover()
  // The picks on screen are still the last request's while the next one loads.
  const [seededOnScreen, setSeededOnScreen] = useState(appliedSeeded)
  if (!isPlaceholderData && seededOnScreen !== appliedSeeded) setSeededOnScreen(appliedSeeded)
  const leadOf = useLeads(similar, !seededOnScreen)
  // Stays on just below the limit: passing on one title must not mount the whole grid.
  const [windowed, setWindowed] = useState(false)
  if (!windowed && similarCount >= RECOMMENDED_WINDOW_MIN) setWindowed(true)
  else if (windowed && similarCount < RECOMMENDED_WINDOW_MIN / 2) setWindowed(false)

  const luckyItems = useMemo(() => {
    const source = activeSection === 'related' ? visibleRelated : similar
    const seen = new Set<string>()
    return source.filter((item) => {
      if (seen.has(item.providerId)) return false
      seen.add(item.providerId)
      return true
    })
  }, [activeSection, visibleRelated, similar])
  const luckyPool = useMemo(
    () =>
      luckyItems.map((item) => ({
        key: item.providerId,
        title: item.title,
        coverUrl: smallCoverUrl(item.thumbUrl ?? item.thumbUrlHiDpi ?? item.coverUrl) ?? null,
      })),
    [luckyItems],
  )
  const rerollDetail = () => {
    const next = pickRandom(luckyItems, (item) => item.providerId === detailItem?.providerId)
    if (next) setDetailItem(next)
  }

  const catalogueSlots = useCatalogueFilterSlots({
    terms: { state: terms.state, setState: terms.setState },
    types, setTypes,
    statuses, setStatuses,
    years, setYears,
    chapters, setChapters,
    minRating, setMinRating,
    contentRatings, setContentRatings,
    credits, setCredits,
  }, { creators: true })
  const firstSeed = seedIds[0]
  const firstSeedTitle = firstSeed == null ? null : (seedLabels[firstSeed] ?? firstSeed)
  const firstSeedCover = firstSeed == null ? null : (coverFor(firstSeed) ?? coverCache[firstSeed] ?? null)
  const extraSeeds = seedIds.length - 1
  const tuningParts = [
    obscurity > 0 ? t`Hidden gems` : obscurity < 0 ? t`Mainstream` : null,
    diversity > 0 ? t`Varied` : null,
  ].filter((part): part is string => part != null)
  const filterSlots: FilterSlot[] = [
    {
      id: 'seeds',
      icon: IconPlant,
      label: t`Seeds`,
      value:
        firstSeedTitle == null ? null : extraSeeds > 0 ? t`${firstSeedTitle} +${extraSeeds}` : firstSeedTitle,
      thumb: firstSeedCover ? <SeedThumb url={firstSeedCover} /> : undefined,
      width: 360,
      onClear: () => setSeedIds([]),
      editor: (
        <SeedPicker
          value={seedIds}
          labels={seedLabels}
          covers={coverCache}
          onPick={(pick) => {
            setLabelCache((prev) => ({ ...prev, [pick.id]: pick.title }))
            setCoverCache((prev) => ({ ...prev, [pick.id]: pick.cover }))
            setSeedIds((prev) => (prev.includes(pick.id) ? prev : [...prev, pick.id]))
          }}
          onRemove={(id) => setSeedIds((prev) => prev.filter((s) => s !== id))}
        />
      ),
    },
    ...catalogueSlots,
    {
      id: 'tuning',
      icon: IconAdjustmentsHorizontal,
      label: t`Tuning`,
      value: tuningParts.length > 0 ? tuningParts.join(', ') : null,
      width: 380,
      onClear: () => {
        setObscurity(0)
        setDiversity(0)
      },
      editor: (
        <RecommenderDials
          obscurity={obscurity}
          setObscurity={setObscurity}
          diversity={diversity}
          setDiversity={setDiversity}
        />
      ),
    },
  ]

  const tools = (
    <>
      <ViewModeToggle value={prefs.viewMode} onChange={prefs.setViewMode} />
      <LuckyButton
        candidates={luckyPool}
        onPick={(key) => setDetailItem(luckyItems.find((item) => item.providerId === key) ?? null)}
      />
      {refreshFolded ? (
        <Tooltip label={t`Refresh picks`}>
          <ActionIcon
            variant="default"
            size="input-sm"
            loading={isFetching}
            onClick={() => apply(true)}
            aria-label={t`Refresh picks`}
          >
            <IconRefresh size={18} />
          </ActionIcon>
        </Tooltip>
      ) : (
        <Button
          variant="default"
          leftSection={<IconRefresh size={16} />}
          loading={isFetching}
          onClick={() => apply(true)}
        >
          <Trans>Refresh picks</Trans>
        </Button>
      )}
    </>
  )

  return (
    <div className="discover-tab-body">
      {phone ? (
        <div className="discover-phone-tools">
          <div ref={toolsRow} className="discover-tab-tools">
            {tools}
          </div>
          <DensityMenu value={prefs.density} onChange={prefs.setDensity} />
        </div>
      ) : (
        toolsTarget && tabState !== 'gone' && createPortal(tools, toolsTarget)
      )}

      {/* The views strip arrives with the first page; until then its place is held, since a library
          almost always has related titles. */}
      {!data && !error && (
        <div className="series-tabs sub-tabs recommended-sub-tabs" aria-hidden>
          {[190, 170].map((w) => (
            <span key={w} className="series-tab">
              <Skeleton h={12} w={w} />
            </span>
          ))}
        </div>
      )}
      {showSubTabs && (
        <div
          className="series-tabs sub-tabs recommended-sub-tabs"
          role="tablist"
          aria-label={t`Recommendation views`}
          onKeyDown={onRovingKeyDown}
        >
          <button
            type="button"
            role="tab"
            id={similarTabId}
            aria-controls={similarPanelId}
            aria-selected={activeSection === 'similar'}
            tabIndex={activeSection === 'similar' ? 0 : -1}
            data-active={activeSection === 'similar' || undefined}
            className="series-tab"
            onClick={() => setSection('similar')}
          >
            <IconCompass size={16} aria-hidden />
            <span>{appliedSeeded ? <Trans>Feels like your seeds</Trans> : <Trans>Because of what you collect</Trans>}</span>
            <span className="recommended-tab-count tnum">{formatNumber(totalSimilar)}</span>
          </button>
          <button
            type="button"
            role="tab"
            id={relatedTabId}
            aria-controls={relatedPanelId}
            aria-selected={activeSection === 'related'}
            tabIndex={activeSection === 'related' ? 0 : -1}
            data-active={activeSection === 'related' || undefined}
            className="series-tab"
            onClick={() => setSection('related')}
          >
            <IconAffiliate size={16} aria-hidden />
            <span>{appliedSeeded ? <Trans>Related to your seeds</Trans> : <Trans>Related to your library</Trans>}</span>
            <span className="recommended-tab-count tnum">{formatNumber(related.length)}</span>
          </button>
        </div>
      )}

      <div
        role={showSubTabs ? 'tabpanel' : undefined}
        id={showSubTabs ? (activeSection === 'related' ? relatedPanelId : similarPanelId) : undefined}
        aria-labelledby={showSubTabs ? (activeSection === 'related' ? relatedTabId : similarTabId) : undefined}
      >
      {activeSection === 'similar' ? (
        <CatalogueFilterBar
          pending={!hydrated}
          slots={filterSlots}
          isCustomized={isCustomized}
          onReset={reset}
          saved={
            <PresetMenu
              compact
              current={currentFilters}
              onLoad={loadCatalogueFilters}
              railDraft={() => ({
                source: 'recommendations',
                filters: currentFilters(),
                seeds: seedIds.map((id) => ({ id: Number(id), title: seedLabels[id] ?? null })),
                obscurity,
                diversity,
              })}
            />
          }
          onSaveAsDefault={!isCustomized && !hasAnyDefault(savedDefaults) ? undefined : saveAsDefault}
          savingDefault={saveDefaults.isPending}
        />
      ) : (relationKinds.length > 1 || hasCatalogueFilters) && (
        <div className="recommended-related-bar">
          {relationKinds.length > 1 && (
            <div className="tag-chips" role="group" aria-label={t`Relation type`}>
              <button
                type="button"
                className="tag-chip filter-chip"
                data-interactive
                data-on={activeRelationKind === 'all' || undefined}
                aria-pressed={activeRelationKind === 'all'}
                onClick={() => setRelationKind('all')}
              >
                <span className="tag-chip-body">
                  <Trans>All</Trans>
                  <span className="recommended-related-count">{formatNumber(related.length)}</span>
                </span>
              </button>
              {relationKinds.map((kind) => {
                const on = activeRelationKind === kind.value
                const kindLabel = renderLabel(RELATION_KIND_LABELS[kind.value] ?? OTHER_RELATION_LABEL)
                return (
                  <button
                    key={kind.value || '__other'}
                    type="button"
                    className="tag-chip filter-chip"
                    data-interactive
                    data-on={on || undefined}
                    aria-pressed={on}
                    onClick={() => setRelationKind(kind.value)}
                  >
                    <span className="tag-chip-body">
                      {kindLabel}
                      <span className="recommended-related-count">{formatNumber(kind.count)}</span>
                    </span>
                  </button>
                )
              })}
            </div>
          )}
          {hasCatalogueFilters && (
            <span className="recommended-related-note">
              <Trans>Catalogue filters apply to recommendations, not direct relations.</Trans>
            </span>
          )}
        </div>
      )}

      {/* A failed first load is a failure with Retry; a failed refresh over shown picks only warns. */}
      {error && !data && (
        <ListError title={t`Couldn't load recommendations`} error={error} onRetry={refetch} retrying={isFetching} />
      )}
      {error && data && (
        <Callout tone="warn" role="alert">
          {errorText(error)}
        </Callout>
      )}
      {isFetching && !data && !error && (
        <PosterSkeletons density={density} viewMode={viewMode} />
      )}

      <div className="filter-results" data-stale={isPlaceholderData || undefined} aria-busy={isPlaceholderData || undefined}>
        {data && related.length === 0 && similarCount === 0 && (
          <EmptyState
            title={appliedCustomized ? t`No matches` : t`Nothing to recommend yet`}
            description={appliedCustomized ? undefined : t`Add some series to your library first and Maki will suggest more like them.`}
            actionLabel={appliedCustomized ? undefined : t`Go to library`}
            actionTo={appliedCustomized ? undefined : '/library'}
          />
        )}

        {activeSection === 'similar' && data && similarCount === 0 && related.length > 0 && (
          <EmptyState title={t`No matches`} />
        )}

        {activeSection === 'similar' && similarCount > 0 && (
          <>
            {viewMode === 'grid' ? (
              <WindowedItems items={similar} enabled={windowed}>
                {(slice, innerRef) => (
                  <SimpleGrid ref={innerRef} cols={POSTER_COLS_BY_DENSITY[density]} spacing="md">
                    {slice.map((item) => (
                      <EngineCard
                        key={item.providerId}
                        item={item}
                        inLibrarySeriesId={seriesIdFor(item)}
                        onOpen={setDetailItem}
                        seedCoverUrl={seedCover(item)}
                        lead={leadOf(item)}
                        reflow
                      />
                    ))}
                  </SimpleGrid>
                )}
              </WindowedItems>
            ) : (
              <WindowedItems items={similar} enabled={windowed} reflow="row">
                {(slice, innerRef) => (
                  <Stack ref={innerRef} gap="xs">
                    {slice.map((item) => (
                      <RecommendationRow
                        key={item.providerId}
                        item={item}
                        inLibrarySeriesId={seriesIdFor(item)}
                        density={density}
                        onOpen={setDetailItem}
                        reasonOverride={rowReason(item, leadOf(item))}
                        reflow
                      />
                    ))}
                  </Stack>
                )}
              </WindowedItems>
            )}
            {isFetchingNextPage && <NextPageSkeleton density={density} viewMode={viewMode} />}
            {isFetchNextPageError && (
              <div className="recommended-stream-end" role="alert">
                <span><Trans>Could not load more recommendations.</Trans></span>
                <Button variant="default" size="xs" onClick={() => void fetchNextPage()}>
                  <Trans>Try again</Trans>
                </Button>
              </div>
            )}
            {hasNextPage && !isFetchNextPageError && (
              <div ref={setSentinel} className="recommended-stream-sentinel" aria-hidden />
            )}
            {!hasNextPage && !isFetchingNextPage && (
              <div className="recommended-stream-end">
                <span>
                  <Plural value={similarCount} one="All # pick shown" other="All # picks shown" />
                </span>
                <Button
                  variant="subtle"
                  size="xs"
                  leftSection={<IconRefresh size={16} />}
                  loading={isFetching}
                  onClick={() => apply(true)}
                >
                  <Trans>Refresh</Trans>
                </Button>
              </div>
            )}
          </>
        )}

        {activeSection === 'related' && visibleRelated.length > 0 && (
          viewMode === 'grid' ? (
            <WindowedItems items={visibleRelated} enabled={visibleRelated.length >= RECOMMENDED_WINDOW_MIN}>
              {(slice, innerRef) => (
                <SimpleGrid ref={innerRef} cols={POSTER_COLS_BY_DENSITY[density]} spacing="md">
                  {slice.map((item) => (
                    <EngineCard
                      key={item.providerId}
                      item={item}
                      inLibrarySeriesId={seriesIdFor(item)}
                      onOpen={setDetailItem}
                      seedCoverUrl={seedCover(item)}
                      reflow
                    />
                  ))}
                </SimpleGrid>
              )}
            </WindowedItems>
          ) : (
            <WindowedItems items={visibleRelated} enabled={visibleRelated.length >= RECOMMENDED_WINDOW_MIN} reflow="row">
              {(slice, innerRef) => (
                <Stack ref={innerRef} gap="xs">
                  {slice.map((item) => (
                    <RecommendationRow
                      key={item.providerId}
                      item={item}
                      inLibrarySeriesId={seriesIdFor(item)}
                      density={density}
                      onOpen={setDetailItem}
                      reasonOverride={engineReason(item)?.text}
                      reflow
                    />
                  ))}
                </Stack>
              )}
            </WindowedItems>
          )
        )}
      </div>
      </div>

      <LazyDiscoverDetailModal
        item={detailItem}
        feedbackContext={{ surface: 'recommended' }}
        inLibrarySeriesId={detailItem ? seriesIdFor(detailItem) : null}
        rootFolders={rootFolders}
        onClose={() => setDetailItem(null)}
        onReroll={luckyItems.length > 1 ? rerollDetail : undefined}
      />
    </div>
  )
}

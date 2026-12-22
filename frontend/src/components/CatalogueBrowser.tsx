import { errorText } from '../api/errorText'
import { useEffect, useMemo, useState, type ReactNode } from 'react'
import { Link, useLocation } from 'react-router-dom'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import { usePageState, useUnchangedSinceMount } from '../lib/pageState'
import { Anchor, Button, Group, Loader, SimpleGrid, Stack, Text } from '@mantine/core'
import { useDebouncedValue } from '@mantine/hooks'
import { notifications } from '../lib/toast'
import { useQueryClient } from '@tanstack/react-query'
import { useAuth } from '../auth/AuthProvider'
import { CatalogueSearchField, type SearchMode } from './CatalogueSearchField'
import { IconMinus, IconPlus, IconRefresh, IconTrendingDown, IconUser } from '../lib/icons'
import { TagChip, TagChips } from './ui/TagChip'
import {
  useDiscoverFeed,
  useDiscoverSearch,
  useDiscoverSearchDefaults,
  useDownloadPrebuiltIndex,
  useRecommendationIndex,
  useRootFolders,
  useSaveDiscoverSearchDefaults,
  useSearchStillWarming,
  useSeriesIdLookup,
  type BrowseSort,
  type InferredTrope,
  type RecommendationFilters,
  type RecommendationItem,
  type ResolvedCredit,
  type SearchFallback,
} from '../api/hooks'
import { CatalogueFilterBar, useCatalogueFilterSlots } from './CatalogueFilterBar'
import { SortControl } from './ListControls'
import {
  filtersFromSpec,
  normalizeFilters,
  useBrowseSortOptions,
  useCatalogueFilters,
  useFilterSummary,
  useLiveApply,
} from './CatalogueFilters'
import { MetaList } from './ui/MetaList'
import { FilterMatchCount, type TermFilterState } from './CatalogueRules'
import { PresetMenu } from './DiscoverPresets'
import { LazyDiscoverDetailModal } from './discover/LazyDiscoverDetailModal'
import { NextPageSkeleton, PosterSkeletons } from './PosterSkeletons'
import { EmptyState } from './ui/EmptyState'
import { RecommendationCard, RecommendationRow, type OpenItem } from './ui/DiscoverRail'
import { CATALOGUE_SOURCE, SEARCH_SOURCE, type ShortlistSource } from '../api/shortlist'
import { useWindowedRows, WINDOW_MIN_ITEMS } from './ui/useWindowedRows'
import {
  ViewPrefsControls,
  readStored,
  useViewPrefs,
  writeStored,
  type ViewPrefs,
} from './ui/viewPrefs'
import { ErrorMessage } from './ErrorMessage'
import { Callout } from './ui/Callout'
import { pageScroller } from '../lib/pageScroll'
import { formatNumber } from '../format'

/**
 * Smart matches on meaning and falls back to the title index; Title is the plain FTS5 title search.
 * The stored value is the user's choice, not the engine that answered: the response says which one
 * did, and on an instance with no embedding index Smart quietly resolves to the same title search.
 */
export type { SearchMode }

const SEARCH_MODES: readonly SearchMode[] = ['smart', 'describe', 'title']

/** One page of browse results. Scrolling near the end asks for this many again. */
const PAGE_SIZE = 60

/** Ceiling on how far scrolling will page, matching the server's own clamp. */
const MAX_BROWSE = 600
/** The most the search endpoint returns for one query. */
const MAX_SEARCH = 200

/** A browse to open on instead of whatever was there last, e.g. a Discover feed's Show more. */
export interface CatalogueSeed {
  sort: BrowseSort
  filters: RecommendationFilters
}

/**
 * The catalogue, searchable and browsable, shared by Add series and the creator page.
 *
 * <p>
 * It renders browse results when the box is empty and search results when it is not, which is what
 * makes the filters mean the same thing either way: pick Romance plus Isekai and you get isekai
 * romance, then type into the box to narrow it further. The Add page relies on that, since the
 * point of opening it is often to see what exists rather than to look something up.
 * </p>
 *
 * <p>
 * A host can pass its own rails as `idle` and keep them; otherwise the empty box shows the filtered
 * catalogue by popularity.
 * </p>
 */
export function CatalogueBrowser({
  scope,
  seededQuery,
  seededBrowse,
  placeholder,
  idle,
  showSaveDefault = true,
  onSearchingChange,
  hideSearch = false,
}: {
  /** localStorage scope for the view, density and search-mode preferences. */
  scope: string
  /** Starting query, e.g. the `?q=` the command palette sends to the Add page. */
  seededQuery?: string | null
  /** Replaces the query, sort and filters once, when it changes. The saved default is skipped. */
  seededBrowse?: CatalogueSeed | null
  placeholder?: string
  /** Shown instead of browse results while the box is empty. Discover passes its rails. */
  idle?: ReactNode
  showSaveDefault?: boolean
  /** Lets a host page react to the box taking over, e.g. to hide a header. */
  onSearchingChange?: (searching: boolean) => void
  /** Hides the search box, mode toggle, and filters panel, showing only `idle`. */
  hideSearch?: boolean
}) {
  // Keyed on the route, not on `scope`: Discover and the Add page deliberately share one `scope`
  // for the view, density and search-mode preferences, but they are two pages, and what you had
  // typed and filtered on one is not what should come back on the other.
  const { pathname } = useLocation()
  const memory = (field: string) => `catalogue@${pathname}:${field}`
  const { t } = useLingui()
  const sortOptions = useBrowseSortOptions()

  const [query, setQuery] = usePageState(memory('query'), seededQuery ?? '')
  const [submittedDescribe, setSubmittedDescribe] = usePageState(memory('describe-submitted'), '')
  const [debounced] = useDebouncedValue(query, 400)
  const [mode, setMode] = useState<SearchMode>(() =>
    readStored(`${scope}-search-mode`, SEARCH_MODES, 'smart'),
  )
  const prefs = useViewPrefs(scope)

  // Seeded rather than controlled: the param is a starting point, and typing over it must not
  // fight the URL. Synced on change too, since arriving from the palette while already here
  // re-renders instead of remounting.
  useEffect(() => {
    if (seededQuery != null) {
      setQuery(seededQuery)
      setSubmittedDescribe(seededQuery)
    }
  }, [seededQuery, setQuery, setSubmittedDescribe])

  // Title matching is useful from two characters; Smart matches as you type from three characters;
  // Describe waits for explicit submission so long prompts do not fire partial requests mid-sentence.
  const minChars = mode === 'title' ? 2 : 3
  const trimmed = mode === 'describe' ? submittedDescribe.trim() : debounced.trim()
  const searching = trimmed.length >= minChars

  const submitDescribe = (next?: string) => {
    const value = (next ?? query).trim()
    if (next !== undefined) setQuery(next)
    setSubmittedDescribe(value)
  }

  // Switching into Describe runs what is in the box, so the results always match the text shown.
  const changeMode = (next: SearchMode) => {
    setMode(next)
    writeStored(`${scope}-search-mode`, next)
    if (next === 'describe') setSubmittedDescribe(query.trim().length >= 3 ? query.trim() : '')
  }

  useEffect(() => {
    onSearchingChange?.(searching)
  }, [searching, onSearchingChange])

  // `applied` trails the live controls by a beat (see useLiveApply), so a slider drag is one
  // query when it settles rather than one per step.
  const [applied, setApplied] = usePageState<RecommendationFilters>(memory('applied'), {})
  const [sort, setSort] = usePageState<BrowseSort>(memory('sort'), 'popular')
  const [pages, setPages] = usePageState(memory('pages'), 1)
  const catalogue = useCatalogueFilters(undefined, memory('filters'))
  const filterSlots = useCatalogueFilterSlots(catalogue.controls, { creators: true })
  useLiveApply(catalogue.build, setApplied)

  // Seeded from the saved default exactly once, and nothing queries until that has happened:
  // searching earlier fires an unfiltered request that the hydration then immediately replaces,
  // which reads as the page flashing the wrong answer. An error hydrates too, so a failed read
  // degrades to "no default" rather than to a dead box.
  const {
    data: savedDefaults,
    isSuccess: defaultsLoaded,
    isError: defaultsFailed,
  } = useDiscoverSearchDefaults()
  const saveDefaults = useSaveDiscoverSearchDefaults()
  // Remembered along with the rest: a restored panel is already seeded, and running the saved
  // default over it would throw away the filters the visit is here to bring back.
  const [hydrated, setHydrated] = usePageState(memory('hydrated'), false)
  const hydrateFilters = catalogue.hydrate
  useEffect(() => {
    if (hydrated) return
    if (defaultsFailed) {
      setHydrated(true)
      return
    }
    if (!defaultsLoaded || !savedDefaults) return

    const filters = normalizeFilters(filtersFromSpec(savedDefaults))
    hydrateFilters(filters)
    setApplied(filters)
    setHydrated(true)
  }, [hydrated, defaultsLoaded, defaultsFailed, savedDefaults, hydrateFilters, setApplied, setHydrated])

  // After the default above, so a default landing in the same commit is overwritten, not the seed.
  useEffect(() => {
    if (!seededBrowse) return
    setQuery('')
    setSubmittedDescribe('')
    hydrateFilters(seededBrowse.filters)
    setApplied(normalizeFilters(seededBrowse.filters))
    setSort(seededBrowse.sort)
    setPages(1)
    setHydrated(true)
  }, [seededBrowse, setQuery, setSubmittedDescribe, hydrateFilters, setApplied, setSort, setPages, setHydrated])

  const appliedCount = Object.keys(applied).length
  const summarizeFilters = useFilterSummary()
  const filterSummary = useMemo(() => summarizeFilters(applied), [summarizeFilters, applied])
  const filters = appliedCount > 0 ? applied : undefined

  // A new query or a new filter set starts the browse list over. Not on mount, though: restored
  // filters arrive looking like a change, and resetting there would drop the pages someone had
  // already loaded before opening one of the results.
  const filtersAsMounted = useUnchangedSinceMount([applied, sort, trimmed])
  useEffect(() => {
    if (filtersAsMounted) return
    setPages(1)
  }, [filtersAsMounted, applied, sort, trimmed, setPages])

  const searchRequest = useMemo(
    () =>
      searching
        ? {
            query: trimmed,
            filters,
            limit: Math.min(MAX_SEARCH, PAGE_SIZE * pages),
            engine:
              mode === 'title'
                ? ('title' as const)
                : mode === 'describe'
                  ? ('describe' as const)
                  : ('auto' as const),
          }
        : null,
    [searching, trimmed, filters, mode, pages],
  )

  const browseRequest = useMemo(
    () =>
      !searching && !idle && hydrated
        ? {
            feed: 'Popular',
            filters,
            sort,
            limit: Math.min(MAX_BROWSE, PAGE_SIZE * pages),
          }
        : null,
    [searching, idle, hydrated, filters, sort, pages],
  )

  const search = useDiscoverSearch(searchRequest, hydrated, minChars)
  const stillWarming = useSearchStillWarming(searchRequest)
  // Paged by raising `limit`, so the previous page stays on screen while the wider one loads.
  // Dropping back to skeletons would shorten the document and bounce the reader to the top.
  const browse = useDiscoverFeed(browseRequest, true, true)

  const { data: rootFolders } = useRootFolders()
  const seriesIdFor = useSeriesIdLookup()
  const [detailItem, setDetailItem] = useState<RecommendationItem | null>(null)
  const savedFrom = searching ? SEARCH_SOURCE : CATALOGUE_SOURCE

  const items = searching ? (search.data?.items ?? []) : (browse.data ?? [])
  // An empty title answer while the index warms up is not "no matches": the meaning search is seconds away.
  const warmingEmpty = stillWarming && items.length === 0
  const loading =
    !hydrated ||
    (searching ? (search.isFetching && !search.data) || warmingEmpty : browse.isFetching && !browse.data)
  const matchCount = items.length
  const error = searching ? search.error : browse.error
  const credits = search.data?.credits ?? []
  const corrected = search.data?.correctedQuery ?? null
  const inferredTropes = mode === 'describe' ? (search.data?.tropes ?? []) : []
  const excludedTerms = mode === 'describe' ? (search.data?.excludedTerms ?? []) : []

  const tropeStateOf = (name: string): 'include' | 'exclude' | 'none' =>
    tropeState(catalogue.controls.terms.state, name)

  // Edits whichever editor is showing, so a click never throws away rules the simple view can't hold.
  const cycleTropeChip = (name: string) => {
    catalogue.controls.terms.setState((prev) => {
      const current = tropeState(prev, name)
      const same = (term: { kind: string; name: string }) => term.kind === 'tag' && term.name.toLowerCase() === name.toLowerCase()
      const term = { kind: 'tag' as const, name }
      if (prev.view === 'rules') {
        const rules = prev.rules
          .map((rule) => ({ ...rule, terms: rule.terms.filter((t) => !same(t)) }))
          .filter((rule) => rule.terms.length > 0)
        if (current === 'none') rules.push({ mode: 'all', terms: [term] })
        if (current === 'include') rules.push({ mode: 'none', terms: [term] })
        return { ...prev, rules }
      }
      const tagsIn = prev.tagsIn.filter((t) => !same(t))
      const tagsOut = prev.tagsOut.filter((t) => !same(t))
      if (current === 'none') return { ...prev, tagsIn: [...tagsIn, term], tagsOut }
      if (current === 'include') return { ...prev, tagsIn, tagsOut: [...tagsOut, term] }
      return { ...prev, tagsIn, tagsOut }
    })
  }

  const describeExamples = useMemo(
    () => [
      t`An ordinary guy works on himself and surprises everyone when he comes back fit`,
      t`Depressed underdog rebuilds his life through boxing and discipline, no fantasy or superpowers`,
      t`Dark psychological thriller with a morally grey mastermind and cat-and-mouse mind games`,
    ],
    [t],
  )

  /**
   * Stores the panel as this user's default, so the next visit opens already constrained. Saves the
   * live controls rather than `applied`, which can trail them by a beat.
   */
  const saveAsDefault = () => {
    saveDefaults.mutate(catalogue.build(), {
      onSuccess: () =>
        notifications.show({
          color: 'var(--ok)',
          message: catalogue.isCustomized ? now`Saved as your default` : now`Default cleared`,
        }),
      onError: (err) => {
        const detail = errorText(err)
        notifications.show({ color: 'var(--danger)', message: now`Failed to save default: ${detail}` })
      },
    })
  }

  // `pages` advances before the wider request is in flight, so while the previous page is still on
  // screen the shown count is short of `PAGE_SIZE * pages`: that gap is what "loading more" means.
  const feedLimit = searching ? MAX_SEARCH : MAX_BROWSE
  const fetching = searching ? search.isFetching : browse.isFetching
  const requested = searching ? searchRequest != null : browseRequest != null
  const loadingMore = requested && fetching && items.length > 0 && items.length < PAGE_SIZE * pages
  const stale =
    !loading &&
    !loadingMore &&
    items.length > 0 &&
    (searching ? search.isPlaceholderData : browse.isPlaceholderData)
  const hasMore =
    requested && !error && items.length > 0 && items.length < feedLimit && items.length >= PAGE_SIZE * pages

  const [sentinel, setSentinel] = useState<HTMLDivElement | null>(null)
  useEffect(() => {
    if (!sentinel || !hasMore || fetching) return
    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some((e) => e.isIntersecting)) setPages((p) => p + 1)
      },
      { root: pageScroller(), rootMargin: '0px 0px 600px 0px' },
    )
    observer.observe(sentinel)
    return () => observer.disconnect()
  }, [sentinel, hasMore, fetching, setPages, items.length])

  return (
    <>
      {!hideSearch && (
        <>
          <CatalogueSearchField
            mode={mode}
            onModeChange={changeMode}
            value={query}
            onChange={setQuery}
            onClear={() => {
              setQuery('')
              setSubmittedDescribe('')
            }}
            showClear={query.length > 0 || (mode === 'describe' && submittedDescribe.length > 0)}
            onSubmit={() => submitDescribe()}
            canSubmit={query.trim().length >= 3}
            pending={mode === 'describe' && searching && search.isFetching && !loadingMore}
            placeholder={placeholder}
          />

          {mode === 'describe' && !searching && (
            <div className="describe-examples">
              <span className="describe-examples-label">
                <Trans>Try</Trans>
              </span>
              {describeExamples.map((example) => (
                <button key={example} type="button" className="describe-example" onClick={() => submitDescribe(example)}>
                  {example}
                </button>
              ))}
            </div>
          )}

          <CatalogueFilterBar
            pending={!hydrated}
            slots={filterSlots}
            isCustomized={catalogue.isCustomized || appliedCount > 0}
            onReset={() => {
              catalogue.reset()
              setApplied({})
            }}
            count={appliedCount > 0 && !searching ? <FilterMatchCount filters={catalogue.build()} /> : undefined}
            saved={
              <PresetMenu
                compact
                current={catalogue.build}
                onLoad={(f) => {
                  catalogue.hydrate(f)
                  setApplied(f)
                }}
              />
            }
            onSaveAsDefault={showSaveDefault ? saveAsDefault : undefined}
            savingDefault={saveDefaults.isPending}
          />
        </>
      )}

      {!searching && idle ? (
        idle
      ) : (
        <>
          <Group gap="xs" mb="sm" justify="space-between" wrap="wrap">
            <Group gap="xs">
              {searching && !loading && (
                <Text c="var(--ink-3)" size="sm" className="catalogue-results-count">
                  {stale ? (
                    <>
                      <Loader size={12} color="currentColor" />
                      <Trans>Updating</Trans>
                    </>
                  ) : items.length >= PAGE_SIZE ? (
                    <Trans>{matchCount}+ matches</Trans>
                  ) : (
                    <Plural value={items.length} one="# match" other="# matches" />
                  )}
                </Text>
              )}
              {searching && excludedTerms.length > 0 && (
                <Text c="var(--ink-3)" size="sm" className="catalogue-ranked-lower">
                  <IconTrendingDown size={16} aria-hidden />
                  <span>
                    <Trans>
                      Ranked lower: <strong>{excludedTerms.join(', ')}</strong>
                    </Trans>
                  </span>
                </Text>
              )}
              {hideSearch && filterSummary.length > 0 && (
                <Text c="var(--ink-3)" size="sm" className="catalogue-filter-summary">
                  <MetaList inline items={filterSummary} />
                </Text>
              )}
              {corrected && (
                <Text size="sm" c="var(--ink-3)">
                  <Trans>
                    Showing results for <strong>{corrected}</strong>
                  </Trans>
                </Text>
              )}
              {credits.map((credit) => (
                <CreditChip key={`${credit.name}-${credit.roles.join()}`} credit={credit} />
              ))}
              {search.data?.mode === 'title' && (mode === 'smart' || mode === 'describe') && (
                <SmartSearchFallback fallback={search.data.fallback ?? 'unavailable'} />
              )}
            </Group>
            <Group gap="xs">
              {!searching && <SortControl value={sort} options={sortOptions} onChange={setSort} />}
              <ViewPrefsControls prefs={prefs} />
            </Group>
          </Group>

          {mode === 'describe' && searching && inferredTropes.length > 0 && (
            <TagChips className="describe-tropes">
              <span className="describe-tropes-label">
                <Trans>Require or exclude a trope:</Trans>
              </span>
              {inferredTropes.map((trope) => (
                <TropeFilterChip
                  key={trope.tagId}
                  trope={trope}
                  state={tropeStateOf(trope.name)}
                  onClick={() => cycleTropeChip(trope.name)}
                />
              ))}
            </TagChips>
          )}

          {error && (
            <Callout
              tone="danger"
              role="alert"
              mb="md"
              actions={
                <Button
                  size="xs"
                  variant="default"
                  leftSection={<IconRefresh size={16} />}
                  onClick={() => void (searching ? search.refetch() : browse.refetch())}
                >
                  <Trans>Retry</Trans>
                </Button>
              }
            >
              <ErrorMessage error={error} />
            </Callout>
          )}

          {loading && (
            <PosterSkeletons density={prefs.density} viewMode={prefs.viewMode} />
          )}

          {!loading && !error && items.length === 0 && (
            <EmptyState
              title={searching ? t`No matches` : t`Nothing here`}
              description={
                appliedCount > 0
                  ? undefined
                  : searching
                    ? t`Nothing close enough. Try describing it differently, or use fewer words.`
                    : t`The catalogue needs the local MangaBaka database (Settings, then Metadata).`
              }
            />
          )}

          {items.length > 0 && (
            <div className="filter-results" data-stale={stale || undefined}>
              <Results items={items} prefs={prefs} seriesIdFor={seriesIdFor} onOpen={setDetailItem} savedFrom={savedFrom} />
            </div>
          )}

          {loadingMore && <NextPageSkeleton density={prefs.density} viewMode={prefs.viewMode} />}
          {hasMore && !fetching && <div ref={setSentinel} className="recommended-stream-sentinel" aria-hidden />}
        </>
      )}

      <LazyDiscoverDetailModal
        item={detailItem}
        inLibrarySeriesId={detailItem ? seriesIdFor(detailItem) : null}
        rootFolders={rootFolders}
        onClose={() => setDetailItem(null)}
        savedFrom={savedFrom}
      />
    </>
  )
}

/** A creator the query resolved to, linking through to everything they made. */
function CreditChip({ credit }: { credit: ResolvedCredit }) {
  return (
    <TagChip href={`/creator/${encodeURIComponent(credit.name)}`} size="sm">
      <IconUser size={11} />
      {credit.name} ({credit.workCount})
    </TagChip>
  )
}

/** A trope's state in the genre and tag filter, read from whichever editor holds it. */
function tropeState(terms: TermFilterState, name: string): 'include' | 'exclude' | 'none' {
  const key = name.toLowerCase()
  const same = (term: { kind: string; name: string }) => term.kind === 'tag' && term.name.toLowerCase() === key
  if (terms.view === 'rules') {
    if (terms.rules.some((rule) => rule.mode === 'none' && rule.terms.some(same))) return 'exclude'
    if (terms.rules.some((rule) => rule.mode !== 'none' && rule.terms.some(same))) return 'include'
    return 'none'
  }
  if (terms.tagsIn.some(same)) return 'include'
  if (terms.tagsOut.some(same)) return 'exclude'
  return 'none'
}

/** An inferred trope chip in the tag rule grammar: a click requires it, a second excludes it, a third clears. */
function TropeFilterChip({
  trope,
  state,
  onClick,
}: {
  trope: InferredTrope
  state: 'include' | 'exclude' | 'none'
  onClick: () => void
}) {
  const { t } = useLingui()
  const name = trope.name
  const set = state !== 'none'
  return (
    <button
      type="button"
      className={set ? 'tag-chip term-chip' : 'tag-chip'}
      data-size="sm"
      data-interactive
      data-state={set ? state : undefined}
      aria-label={state === 'include' ? t`${name}: required` : state === 'exclude' ? t`${name}: excluded` : name}
      onClick={onClick}
    >
      <span className="tag-chip-body">
        {state === 'include' && <IconPlus size={11} />}
        {state === 'exclude' && <IconMinus size={11} />}
        {name}
        <span className="tag-chip-count tnum">{formatNumber(trope.seriesCount)}</span>
      </span>
    </button>
  )
}

const SEMANTIC_SETTINGS = '/settings?tab=library&s=recommendations'

/**
 * Says why titles answered a meaning search and what happens next. A cold index and one being
 * downloaded fix themselves (the search re-asks on its own); a missing one gets a one-click
 * download for admins, since the prebuilt index takes a minute where a local build takes an hour.
 */
function SmartSearchFallback({ fallback }: { fallback: SearchFallback }) {
  const { can } = useAuth()
  const isAdmin = can('Admin')
  const queryClient = useQueryClient()
  const { data: status } = useRecommendationIndex(isAdmin && fallback === 'unavailable')
  const download = useDownloadPrebuiltIndex()

  const settingsLink = (label: ReactNode) => (
    <Anchor component={Link} to={SEMANTIC_SETTINGS} size="sm">
      {label}
    </Anchor>
  )

  const downloadIndex = () =>
    download.mutate(undefined, {
      onSuccess: (r) => {
        notifications.show({
          message: r.installed ? now`Search by meaning is ready` : r.reason,
          color: r.installed ? 'var(--ok)' : 'var(--warn)',
        })
        if (r.installed) queryClient.invalidateQueries({ queryKey: ['discover-search'] })
      },
      onError: (err) => {
        const detail = errorText(err)
        notifications.show({ color: 'var(--danger)', message: now`Download failed: ${detail}` })
      },
    })

  if (fallback === 'warming') {
    return (
      <TagChip size="sm" dot="var(--info)">
        <Group gap={6} wrap="nowrap">
          <Loader size={10} color="var(--ink-3)" />
          <Trans>Loading search by meaning, title matches for now</Trans>
        </Group>
      </TagChip>
    )
  }

  if (fallback === 'preparing') {
    return (
      <Group gap="xs" wrap="nowrap">
        <TagChip size="sm" dot="var(--info)">
          <Trans>Search by meaning is being set up, title matches for now</Trans>
        </TagChip>
        {isAdmin && settingsLink(<Trans>See progress</Trans>)}
      </Group>
    )
  }

  if (fallback === 'off') {
    return (
      <Group gap="xs" wrap="nowrap">
        <TagChip size="sm" dot="var(--neutral)">
          <Trans>Title match only, search by meaning is off</Trans>
        </TagChip>
        {isAdmin && settingsLink(<Trans>Turn on</Trans>)}
      </Group>
    )
  }

  if (!isAdmin) {
    return (
      <TagChip size="sm" dot="var(--warn)">
        <Trans>Title match only, an admin can set up search by meaning</Trans>
      </TagChip>
    )
  }

  return (
    <Group gap="xs" wrap="nowrap">
      <TagChip size="sm" dot="var(--warn)">
        <Trans>Title match only, search by meaning needs its index</Trans>
      </TagChip>
      {status?.prebuiltEnabled ? (
        // Quiet, like the links the other states put here: a tinted pill read as one more filter.
        <Button size="compact-sm" variant="subtle" loading={download.isPending} onClick={downloadIndex}>
          <Trans>Download index</Trans>
        </Button>
      ) : (
        settingsLink(<Trans>Open settings</Trans>)
      )}
    </Group>
  )
}

export function Results({
  items,
  prefs,
  seriesIdFor,
  onOpen,
  savedFrom,
}: {
  items: RecommendationItem[]
  prefs: ViewPrefs
  seriesIdFor: (item: RecommendationItem) => number | null
  onOpen: OpenItem
  savedFrom?: ShortlistSource
}) {
  // Same windowing as Library; all three callers page up to the 600-item ceiling in the window scroll.
  const windowed = useWindowedRows(items.length, items.length >= WINDOW_MIN_ITEMS)
  const slice = items.slice(windowed.start, windowed.end)

  return prefs.viewMode === 'grid' ? (
    <div ref={windowed.outerRef} style={{ paddingTop: windowed.padTop, paddingBottom: windowed.padBottom }}>
      <SimpleGrid ref={windowed.innerRef} cols={prefs.cols} spacing="md">
        {slice.map((item) => (
          <RecommendationCard
            key={item.providerId}
            item={item}
            inLibrarySeriesId={seriesIdFor(item)}
            onOpen={onOpen}
            reasonOverride={null}
            savedFrom={savedFrom}
          />
        ))}
      </SimpleGrid>
    </div>
  ) : (
    <div ref={windowed.outerRef} style={{ paddingTop: windowed.padTop, paddingBottom: windowed.padBottom }}>
      <Stack ref={windowed.innerRef} gap="xs">
        {slice.map((item) => (
          <RecommendationRow
            key={item.providerId}
            item={item}
            inLibrarySeriesId={seriesIdFor(item)}
            density={prefs.density}
            onOpen={onOpen}
            reasonOverride={null}
            savedFrom={savedFrom}
          />
        ))}
      </Stack>
    </div>
  )
}

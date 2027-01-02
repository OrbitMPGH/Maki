import { errorText } from '../api/errorText'
import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { Link, useLocation } from 'react-router-dom'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import { usePageState, useUnchangedSinceMount } from '../lib/pageState'
import { Anchor, Button, Group, Loader, SimpleGrid, Stack, Text, VisuallyHidden } from '@mantine/core'
import { useDebouncedValue } from '@mantine/hooks'
import { notifications } from '../lib/toast'
import { useQueryClient } from '@tanstack/react-query'
import { useAuth } from '../auth/AuthProvider'
import { LinkSuggestionNote, LinkWithoutMatch } from './CatalogueLinkAnswer'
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
import { ListToolbar } from './ui/ListToolbar'
import { MetaList } from './ui/MetaList'
import { FilterMatchCount, type TermFilterState } from './CatalogueRules'
import { PresetMenu } from './DiscoverPresets'
import { LazyDiscoverDetailModal } from './discover/LazyDiscoverDetailModal'
import { NextPageSkeleton, PosterSkeletons } from './PosterSkeletons'
import { EmptyState } from './ui/EmptyState'
import { RecommendationCard, RecommendationRow, type OpenItem } from './ui/DiscoverRail'
import { CATALOGUE_SOURCE, SEARCH_SOURCE, type ShortlistSource } from '../api/shortlist'
import { Reflow } from './ui/Reflow'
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
import { usePhoneWidth } from '../lib/phoneWidth'
import { formatNumber } from '../format'

/**
 * Smart takes a title, a creator or a description and works out which; Title is the plain FTS5 title search.
 * The stored value is the user's choice, not the engine that answered: the response says which one
 * did, and on an instance with no embedding index Smart quietly resolves to the same title search.
 */
export type { SearchMode }

const SEARCH_MODES: readonly SearchMode[] = ['smart', 'title']

/** How long the text must rest before a description's best matches are re-read, which costs seconds of CPU. */
const REFINE_AFTER = 700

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
  /** Search for this rather than browse. */
  query?: string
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
  const [debounced] = useDebouncedValue(query, 400)
  // Enter searches what is typed without waiting for the pause.
  const [entered, setEntered] = useState<string | null>(null)
  const [refined, setRefined] = usePageState(memory('refined'), '')
  const [refineFailed, setRefineFailed] = useState('')
  const [mode, setMode] = useState<SearchMode>(() =>
    readStored(`${scope}-search-mode`, SEARCH_MODES, 'smart'),
  )
  const prefs = useViewPrefs(scope)

  // Seeded rather than controlled: the param is a starting point, and typing over it must not
  // fight the URL. Synced on change too, since arriving from the palette while already here
  // re-renders instead of remounting.
  useEffect(() => {
    if (seededQuery == null) return
    setQuery(seededQuery)
    // Searched at once: the popular titles would stand there until the typing pause is over.
    setEntered(seededQuery)
  }, [seededQuery, setQuery])

  // Title matching is useful from two characters, Smart from three.
  const minChars = mode === 'title' ? 2 : 3
  const trimmed = (entered === query ? query : debounced).trim()
  const [rested] = useDebouncedValue(trimmed, REFINE_AFTER)
  const settled = rested === trimmed || entered?.trim() === trimmed
  const searching = trimmed.length >= minChars

  const changeMode = (next: SearchMode) => {
    setMode(next)
    writeStored(`${scope}-search-mode`, next)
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
    setQuery(seededBrowse.query ?? '')
    setEntered(seededBrowse.query ?? '')
    hydrateFilters(seededBrowse.filters)
    setApplied(normalizeFilters(seededBrowse.filters))
    setSort(seededBrowse.sort)
    setPages(1)
    setHydrated(true)
  }, [seededBrowse, setQuery, hydrateFilters, setApplied, setSort, setPages, setHydrated])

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

  const refining = mode === 'smart' && refined === trimmed
  const searchRequest = useMemo(
    () =>
      searching
        ? {
            query: trimmed,
            filters,
            limit: Math.min(MAX_SEARCH, PAGE_SIZE * pages),
            engine: mode === 'title' ? ('title' as const) : ('auto' as const),
            refine: refining || undefined,
          }
        : null,
    [searching, trimmed, filters, mode, pages, refining],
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
  // A description is answered at once and shown, then asked for again with its best matches re-read.
  const canRefine = search.data?.canRefine === true && settled && refineFailed !== trimmed
  useEffect(() => {
    if (canRefine) setRefined(trimmed)
  }, [canRefine, trimmed, setRefined])
  // The quick answer is still a good one, so a failed second pass goes back to it.
  useEffect(() => {
    if (!refining || !search.error) return
    setRefineFailed(trimmed)
    setRefined('')
  }, [refining, search.error, trimmed, setRefined])
  // Another filter is another request, so it gets its own second pass.
  useEffect(() => setRefineFailed(''), [filters])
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
  const link = searching ? (search.data?.link ?? null) : null
  const describing = searching && search.data?.mode === 'describe'
  const inferredTropes = describing ? (search.data?.tropes ?? []) : []
  const excludedTerms = describing ? (search.data?.excludedTerms ?? []) : []

  const tropeStateOf = (name: string): 'include' | 'exclude' | 'none' =>
    tropeState(catalogue.controls.terms.state, name)

  // Edits whichever editor is showing, so a click never throws away rules the simple view can't hold. In the
  // rule editor a chip only owns rules holding nothing but its trope: "A or B" stays as the reader wrote it.
  const cycleTropeChip = (name: string) => {
    catalogue.controls.terms.setState((prev) => {
      const current = tropeState(prev, name)
      const same = (term: { kind: string; name: string }) => term.kind === 'tag' && term.name.toLowerCase() === name.toLowerCase()
      const term = { kind: 'tag' as const, name }
      if (prev.view === 'rules') {
        const rules = prev.rules.filter((rule) => !(rule.terms.length === 1 && same(rule.terms[0])))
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
  // The quick answer is on screen and only its order may still change, so it is not dimmed as out of date.
  const reordering = searching && refining && search.isPlaceholderData && search.data?.canRefine === true && !loadingMore
  const stale =
    !loading &&
    !reordering &&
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

  // Searching, relevance is the order.
  const sortControl = !searching && <SortControl value={sort} options={sortOptions} onChange={setSort} />

  // On a phone it shares a line with the view buttons, or the first results start lower.
  const countInBar = usePhoneWidth() && !hideSearch
  const resultsCount = searching && !loading && !(items.length === 0 && (link || search.error)) && (
    <Text c="var(--ink-3)" size="sm" className="catalogue-results-count">
      {reordering ? (
        <>
          <Loader size={12} color="currentColor" />
          <Trans>Sorting the closest matches</Trans>
        </>
      ) : stale ? (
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
  )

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
              setEntered('')
            }}
            onSubmit={() => {
              setEntered(query)
              setRefineFailed('')
            }}
            pending={reordering}
            placeholder={placeholder}
          />

          <CatalogueFilterBar
            pending={!hydrated}
            slots={filterSlots}
            isCustomized={catalogue.isCustomized || appliedCount > 0}
            onReset={() => {
              catalogue.reset()
              setApplied({})
            }}
            count={
              searching ? (
                (countInBar && resultsCount) || undefined
              ) : appliedCount > 0 ? (
                <FilterMatchCount filters={catalogue.build()} />
              ) : undefined
            }
            end={
              !searching && idle ? undefined : (
                <>
                  {sortControl}
                  <ViewPrefsControls prefs={prefs} />
                </>
              )
            }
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
          {hideSearch && (
            <ListToolbar
              label={t`Sort and view`}
              className="list-toolbar-spaced"
              count={filterSummary.length > 0 && <MetaList inline items={filterSummary} />}
              sort={sortControl}
              view={<ViewPrefsControls prefs={prefs} />}
            />
          )}
          {/* What there is to say about the results. Empty, it takes no line. */}
          <VisuallyHidden role="status">{reordering ? t`Sorting the closest matches` : ''}</VisuallyHidden>
          <Group gap="xs" className="catalogue-results-line">
            {!countInBar && resultsCount}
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
            {corrected && (
              <Text size="sm" c="var(--ink-3)">
                <Trans>
                  Showing results for <strong>{corrected}</strong>
                </Trans>
              </Text>
            )}
            {link?.status === 'found' && link.title && (
              <Text size="sm" c="var(--ink-3)">
                <Trans>
                  Found from <strong>{link.title}</strong> on {link.site}
                </Trans>
              </Text>
            )}
            {credits.map((credit) => (
              <CreditChip key={`${credit.name}-${credit.roles.join()}`} credit={credit} />
            ))}
            {search.data?.mode === 'title' && mode === 'smart' && (
              <SmartSearchFallback fallback={search.data.fallback ?? 'unavailable'} />
            )}
            {link && items.length > 0 && appliedCount > 0 && (
              <Text size="sm" c="var(--ink-3)">
                <Trans>Filters do not apply to a link</Trans>
              </Text>
            )}
          </Group>

          {link?.status === 'suggested' && !loading && <LinkSuggestionNote link={link} byCreators={credits.length > 0} />}

          {inferredTropes.length > 0 && (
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

          {!loading && !error && link && items.length === 0 && (
            <LinkWithoutMatch link={link} url={trimmed} retrying={search.isFetching} onRetry={() => void search.refetch()} />
          )}

          {!loading && !error && !link && items.length === 0 && (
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
    const alone = (rule: { terms: { kind: string; name: string }[] }) => rule.terms.length === 1 && same(rule.terms[0])
    if (terms.rules.some((rule) => rule.mode === 'none' && alone(rule))) return 'exclude'
    if (terms.rules.some((rule) => rule.mode !== 'none' && alone(rule))) return 'include'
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
  const label = {
    none: t`${name}: press to require`,
    include: t`${name}: required, press to exclude`,
    exclude: t`${name}: excluded, press to clear`,
  }[state]
  return (
    <button
      type="button"
      className={set ? 'tag-chip term-chip' : 'tag-chip'}
      data-size="sm"
      data-interactive
      data-state={set ? state : undefined}
      aria-label={label}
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
  suggested = false,
}: {
  items: RecommendationItem[]
  prefs: ViewPrefs
  seriesIdFor: (item: RecommendationItem) => number | null
  onOpen: OpenItem
  savedFrom?: ShortlistSource
  /** Maki chose these, so each can be passed on. Results the reader asked for can only be saved. */
  suggested?: boolean
}) {
  const inner = useRef<HTMLDivElement | null>(null)
  // Same windowing as Library; all three callers page up to the 600-item ceiling in the window scroll.
  const windowed = useWindowedRows(items.length, items.length >= WINDOW_MIN_ITEMS)
  const slice = items.slice(windowed.start, windowed.end)
  const { innerRef } = windowed
  const setInner = useCallback(
    (el: HTMLDivElement | null) => {
      inner.current = el
      innerRef(el)
    },
    [innerRef],
  )

  return prefs.viewMode === 'grid' ? (
    <div ref={windowed.outerRef} style={{ paddingTop: windowed.padTop, paddingBottom: windowed.padBottom }}>
      <SimpleGrid ref={setInner} cols={prefs.cols} spacing="md">
        <Reflow within={inner} kind="card">
          {slice.map((item) => (
            <RecommendationCard
              key={item.providerId}
              item={item}
              inLibrarySeriesId={seriesIdFor(item)}
              onOpen={onOpen}
              reasonOverride={null}
              savedFrom={savedFrom}
              saveOnly={!suggested}
              reflow
            />
          ))}
        </Reflow>
      </SimpleGrid>
    </div>
  ) : (
    <div ref={windowed.outerRef} style={{ paddingTop: windowed.padTop, paddingBottom: windowed.padBottom }}>
      <Stack ref={setInner} gap="xs">
        <Reflow within={inner} kind="row">
          {slice.map((item) => (
            <RecommendationRow
              key={item.providerId}
              item={item}
              inLibrarySeriesId={seriesIdFor(item)}
              density={prefs.density}
              onOpen={onOpen}
              reasonOverride={null}
              savedFrom={savedFrom}
              saveOnly={!suggested}
              reflow
            />
          ))}
        </Reflow>
      </Stack>
    </div>
  )
}

import { useCallback, useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { Button, SimpleGrid, Stack, Text } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { IconArrowLeft } from '../../lib/icons'
import { errorText } from '../../api/errorText'
import {
  READER_COHORT_FEED,
  useDiscoverCohort,
  useDiscoverFeed,
  useRecommendations,
  type DiscoverRail,
  type RecommendationFilters,
  type RecommendationItem,
  type RecommendationRequest,
} from '../../api/hooks'
import { CUSTOM_RAIL_PREFIX } from '../../api/customRails'
import { FOLLOWING_RAIL_KEY } from '../../api/following'
import { OTHER_SOURCE, railSource } from '../../api/shortlist'
import { normalizeFilters, useCatalogueFilters, useLiveApply } from '../CatalogueFilters'
import { CatalogueFilterBar, useCatalogueFilterSlots } from '../CatalogueFilterBar'
import { FilterMatchCount } from '../CatalogueRules'
import { PresetMenu } from '../DiscoverPresets'
import { Results } from '../CatalogueBrowser'
import { NextPageSkeleton, PosterSkeletons } from '../PosterSkeletons'
import { EngineCard, RecommendationRow, rowReason, useSeedCover, type OpenItem } from '../ui/DiscoverRail'
import { PageHeader } from '../ui/PageHeader'
import { EmptyState } from '../ui/EmptyState'
import { Reflow } from '../ui/Reflow'
import { Callout } from '../ui/Callout'
import { ListError } from '../ui/ListState'
import { ViewPrefsControls, useViewPrefs } from '../ui/viewPrefs'
import { DiscoverSeedStrip, useSeeds } from './DiscoverSeedStrip'
import { useBriefWhy } from './useBriefWhy'
import { cohortGenres, useCohortName } from './discoverBrowse'
import { useLeads } from './useLeads'
import { onRovingKeyDown } from '../../lib/rovingFocus'
import { pageScroller, pageScrollTop, scrollPageTo } from '../../lib/pageScroll'
import { useModalHistory } from '../../lib/useModalHistory'
import { useShownInline } from '../../lib/inlineErrors'
import { useStuckMark } from '../../lib/useStuckMark'

/** Rows asked for per step of the catalogue and cohort feeds, which answer a growing limit. */
const PAGE_SIZE = 60
/** The server's own ceilings: the catalogue feed answers up to 600, the cohort endpoint 120. */
const FEED_MAX = 600
const COHORT_MAX = 120
const NOTHING: RecommendationItem[] = []

const NO_SEEDS: number[] = []

/**
 * "Show all" on a Discover rail: the same feed as a page of its own, drawn in place of Discover's
 * sections so the sidebar and top bar stay put. Filterable (genre / status / type / year / rating /
 * chapters, like the Recommended panel), with the filters pinned under the top bar, and loading
 * further results as the end comes into view.
 *
 * <p>
 * A rail made from several of the reader's series keeps them: their covers stand under the heading,
 * over one list of everything they led to. Pressing one leaves its titles only, and Back leads from
 * there to the whole list and then to Discover.
 * </p>
 *
 * <p>
 * Not a route: the rail it expands is built on Discover from several queries (seeds, cohorts, a
 * custom rail's filter), so it lives in Discover's state, with a history entry of its own so Back
 * returns to the sections, scrolled where they were. Card clicks bubble up to Discover's detail
 * modal via {@link onOpenItem}.
 * </p>
 */
export function RailExpandView({
  rail,
  cohortGroup = null,
  seriesIdFor,
  onOpenItem,
  onClose,
}: {
  rail: DiscoverRail
  /** On the reader-cohort rail: the group of readers to open on, or null for every group. */
  cohortGroup?: number | null
  seriesIdFor: (item: RecommendationItem) => number | null
  onOpenItem: OpenItem
  onClose: () => void
}) {
  const { t } = useLingui()
  const catalogue = useCatalogueFilters()
  const filterSlots = useCatalogueFilterSlots(catalogue.controls, { creators: true })
  // Starts on a custom or follow rail's filter, so the first request is already the filtered one.
  const [applied, setApplied] = useState<RecommendationFilters>(() =>
    (rail.key.startsWith(CUSTOM_RAIL_PREFIX) || rail.key === FOLLOWING_RAIL_KEY) && rail.filters
      ? normalizeFilters(rail.filters)
      : {},
  )
  useLiveApply(catalogue.build, setApplied)
  useModalHistory(true, onClose)
  // Its own scope: the rails behind it are fixed-size rows, so this density is nobody else's.
  const prefs = useViewPrefs('discover-expand')
  const seedCover = useSeedCover()
  const headingId = useId()
  const seedLabel = rail.feed === 'SideInterest' ? t`From your library` : t`Because you read`

  // Focus lands on the view so a screen reader announces it. Discover hands it back to the Show all
  // that opened it on the way out.
  const rootRef = useRef<HTMLElement>(null)
  // Discover is kept behind other pages, so every effect here runs again on the way back to it. What
  // opens the view or starts it over therefore acts on a change only.
  const announced = useRef(false)
  useEffect(() => {
    if (announced.current) return
    announced.current = true
    rootRef.current?.focus({ preventScroll: true })
  }, [])

  const barRef = useRef<HTMLDivElement>(null)
  useStuckMark(barRef)

  // A custom rail opens with its filter loaded, since the filter is the whole point of the rail,
  // and so does the follow rail, whose filter is the people followed.
  const railKey = rail.key
  const expandSource = useMemo(
    () => (railKey ? railSource({ key: railKey, title: rail.title, genre: rail.genre ?? null }) : OTHER_SOURCE),
    [railKey, rail.title, rail.genre],
  )
  const presetFilters =
    railKey.startsWith(CUSTOM_RAIL_PREFIX) || railKey === FOLLOWING_RAIL_KEY ? rail.filters : null
  const resetAll = catalogue.reset
  const hydrateAll = catalogue.hydrate
  const filledFrom = useRef<{ railKey: string; presetFilters: typeof presetFilters } | null>(null)
  useEffect(() => {
    if (filledFrom.current?.railKey === railKey && filledFrom.current.presetFilters === presetFilters) return
    filledFrom.current = { railKey, presetFilters }
    if (presetFilters) {
      hydrateAll(presetFilters)
      setApplied(normalizeFilters(presetFilters))
    } else {
      resetAll()
      setApplied({})
    }
  }, [railKey, presetFilters, resetAll, hydrateAll])

  // The personalised rail carries seeds instead of a browse feed, and `GetFeedAsync` has no
  // ordering for it, so it pages the recommender with those seeds instead. The cohort rail carries
  // neither: its ordering is "what your cohorts finished that you have not", which lives in neither
  // the catalogue nor the recommender, so it pages its own endpoint. All three queries are declared
  // unconditionally (hooks rules) and the two this rail isn't sit disabled.
  const seedIds = rail.seedIds ?? null
  const personalised = (seedIds?.length ?? 0) > 0
  const sideInterest = rail.feed === 'SideInterest'
  const cohort = rail.feed === READER_COHORT_FEED

  // The series the rail was made from. One alone is what the whole list goes by, so there is nothing to choose.
  const seeds = useSeeds(seedIds ?? NO_SEEDS, rail.items)
  const several = personalised && (seeds?.length ?? 0) > 1
  const [seed, setSeed] = useState<number | null>(rail.openSeed ?? null)
  // Where the whole list was scrolled to when a series was pressed.
  const allTop = useRef(0)
  const lastSeed = useRef(seed)
  const pickSeed = useCallback((next: number | null) => {
    if (lastSeed.current === null) allTop.current = pageScrollTop()
    setSeed(next)
  }, [])
  useLayoutEffect(() => {
    if (lastSeed.current === seed) return
    lastSeed.current = seed
    scrollPageTo(seed === null ? allTop.current : 0)
  }, [seed])
  useModalHistory(seed !== null, () => pickSeed(null))

  // The catalogue and cohort feeds answer one list up to a limit, so further results are a wider
  // request; the previous answer stays up while it loads. New filters or another group start over.
  const [pages, setPages] = useState(1)
  const [group, setGroup] = useState<number | null>(cohortGroup)
  const groupFrom = useRef({ railKey, cohortGroup })
  useEffect(() => {
    if (groupFrom.current.railKey === railKey && groupFrom.current.cohortGroup === cohortGroup) return
    groupFrom.current = { railKey, cohortGroup }
    setGroup(cohortGroup)
  }, [railKey, cohortGroup])
  const pagedFrom = useRef({ railKey, applied, group })
  useEffect(() => {
    const from = pagedFrom.current
    if (from.railKey === railKey && from.applied === applied && from.group === group) return
    pagedFrom.current = { railKey, applied, group }
    setPages(1)
  }, [railKey, applied, group])

  const feedRequest =
    !personalised && !cohort
      ? {
          feed: rail.feed,
          genre: rail.genre,
          filters: applied,
          limit: Math.min(FEED_MAX, PAGE_SIZE * pages),
          sort: rail.sort,
          excludeOwned: rail.excludeOwned,
          excludeInteracted: rail.excludeInteracted,
          releasedWithinMonths: rail.releasedWithinMonths,
        }
      : null
  const feedQuery = useDiscoverFeed(feedRequest, true)

  // A tab per group of readers. The rail on the page fixes the groups and their names, so the tabs
  // stay put while a filter narrows what each one holds.
  const cohortName = useCohortName()
  const groupTabs = useMemo(() => {
    const groups = cohort ? (rail.groups ?? []) : []
    if (groups.length < 2) return []
    const byId = new Map(rail.items.map((i) => [i.providerId, i]))
    const names = cohortGenres(groups, byId)
    return groups.map((g, i) => ({ key: g.key, name: cohortName(names[i]), seedIds: g.seedIds }))
  }, [cohort, rail, cohortName])
  const cohortRequest = useMemo(
    () => (cohort ? { filters: applied, limit: Math.min(COHORT_MAX, PAGE_SIZE * pages), cohort: group } : null),
    [cohort, applied, group, pages],
  )
  const cohortQuery = useDiscoverCohort(cohortRequest, cohort, true)

  const recRow: RecommendationRequest['row'] =
    rail.feed === 'RecentActivity' ? 'Recent' : rail.feed === 'SideInterest' ? 'SideInterest' : undefined
  const recRequest = useMemo(() => {
    const base = rail.filters
    const filters: RecommendationFilters = { ...base, ...applied }
    // A side-interest's tag or genre is its identity. Extra filters narrow that theme rather than
    // replacing it, while content ratings and scalar ranges can safely take the user's value.
    if (base?.genres?.length) {
      filters.genres = [...new Set([...base.genres, ...(applied.genres ?? [])])]
    }
    if (base?.tags?.length) {
      filters.tags = [...new Set([...base.tags, ...(applied.tags ?? [])])]
    }
    return { seedIds: seed !== null ? [seed] : (seedIds ?? undefined), row: recRow, filters }
  }, [seed, seedIds, recRow, rail.filters, applied])
  const recQuery = useRecommendations(recRequest, personalised, true)
  // Relations lead here for the same reason they lead the rail itself: a sequel to something just
  // finished is the most actionable pick. They come from page 0 only, since the pager walks `similar`.
  const recItems = useMemo(
    () =>
      recQuery.data
        ? [
            ...(sideInterest ? [] : (recQuery.data.pages[0]?.related ?? [])),
            ...recQuery.data.pages.flatMap((p) => p.similar),
          ]
        : undefined,
    [recQuery.data, sideInterest],
  )

  // A cohort rail whose filters exclude everything answers null rather than an empty rail, and the
  // two have to stay distinguishable from "not loaded yet": undefined holds the skeletons, [] shows
  // the empty state. Keyed on isSuccess because `data` is undefined in both the loading and the
  // never-ran cases.
  const cohortItems = cohortQuery.isSuccess ? (cohortQuery.data?.items ?? []) : undefined
  const answered = personalised ? recItems : cohort ? cohortItems : feedQuery.data
  const isFetching = personalised ? recQuery.isFetching : cohort ? cohortQuery.isFetching : feedQuery.isFetching
  const error = personalised ? recQuery.error : cohort ? cohortQuery.error : feedQuery.error
  // A wider request that fails has no placeholder, so the list it was extending stays up under the error.
  const settled = !personalised && answered != null && !error &&
    !(cohort ? cohortQuery.isPlaceholderData : feedQuery.isPlaceholderData)
  const [lastShown, setLastShown] = useState<{ pages: number; items: RecommendationItem[] } | null>(null)
  useEffect(() => {
    if (settled && answered) setLastShown({ pages, items: answered })
  }, [settled, pages, answered])
  const briefWhy = useBriefWhy()
  const items = answered ?? (error && lastShown && lastShown.pages < pages ? lastShown.items : undefined)
  const moreFailed = answered == null && items != null
  const retry = personalised ? recQuery.refetch : cohort ? cohortQuery.refetch : feedQuery.refetch
  useShownInline(error, true)

  // `pages` advances before the wider request is in flight, so while the shorter answer is still on
  // screen the count is short of `PAGE_SIZE * pages`: that gap is what "loading more" means. A
  // placeholder answer that fills the old limit is instead the previous filters' list, shown dimmed.
  const shown = items?.length ?? 0
  const placeholder = personalised
    ? recQuery.isPlaceholderData
    : cohort
      ? cohortQuery.isPlaceholderData
      : feedQuery.isPlaceholderData
  // Passing on a title leaves the list one short of what was asked for, which is not its end.
  const asked = JSON.stringify([railKey, group, pages, applied])
  const [most, setMost] = useState({ asked: '', count: 0 })
  if (settled && answered && (most.asked !== asked || most.count < answered.length)) {
    setMost({ asked, count: answered.length })
  }
  const reached = most.asked === asked ? most.count : shown
  const ceiling = cohort ? COHORT_MAX : FEED_MAX
  const loadingMore = personalised ? recQuery.isFetchingNextPage : isFetching && shown > 0 && reached < PAGE_SIZE * pages
  const stale = placeholder && !loadingMore
  const hasMore = personalised
    ? !placeholder && recQuery.hasNextPage && !recQuery.isFetchNextPageError
    : !error && !placeholder && reached >= PAGE_SIZE * pages && reached < ceiling
  const complete = items != null && shown > 0 && !isFetching && !error && !hasMore && (personalised || reached < ceiling)

  // One seed is a title the reader chose; several are their own latest reading.
  const leadOf = useLeads(items ?? NOTHING, rail.feed === 'RecentActivity' && seed === null && (seedIds?.length ?? 0) > 1)
  const listRef = useRef<HTMLDivElement>(null)

  const loadMore = personalised ? recQuery.fetchNextPage : null
  const [sentinel, setSentinel] = useState<HTMLDivElement | null>(null)
  const next = useCallback(() => {
    if (loadMore) void loadMore()
    else setPages((p) => p + 1)
  }, [loadMore])
  useEffect(() => {
    if (!sentinel || !hasMore || isFetching) return
    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some((e) => e.isIntersecting)) next()
      },
      { root: pageScroller(), rootMargin: '0px 0px 600px 0px' },
    )
    observer.observe(sentinel)
    return () => observer.disconnect()
  }, [sentinel, hasMore, isFetching, next, shown])

  return (
    <section ref={rootRef} className="rail-expand" aria-labelledby={headingId} tabIndex={-1}>
      <Text component="button" type="button" onClick={onClose} className="page-back-link" mb="sm" size="sm" fw={600}>
        <IconArrowLeft size={16} />
        <Trans>Discover</Trans>
      </Text>
      <PageHeader title={<span id={headingId}>{rail.title}</span>} />
      {(several || seed !== null) && (
        <DiscoverSeedStrip
          seedIds={seedIds ?? NO_SEEDS}
          label={seedLabel}
          selected={seed}
          onSelect={pickSeed}
          all
          picks={rail.items}
        />
      )}

      <div ref={barRef} className="rail-expand-bar">
        {groupTabs.length > 0 && (
          <div className="series-tabs sub-tabs discover-cohort-tabs" role="tablist" aria-label={t`Groups of readers`} onKeyDown={onRovingKeyDown}>
            {[{ key: null as number | null, name: t`All` }, ...groupTabs].map((tab) => (
              <button
                key={tab.key ?? 'all'}
                type="button"
                role="tab"
                aria-selected={group === tab.key}
                tabIndex={group === tab.key ? 0 : -1}
                data-active={group === tab.key || undefined}
                className="series-tab"
                onClick={() => setGroup(tab.key)}
              >
                {tab.name}
              </button>
            ))}
          </div>
        )}
        <CatalogueFilterBar
          slots={filterSlots}
          isCustomized={catalogue.isCustomized || Object.keys(applied).length > 0}
          onReset={() => {
            catalogue.reset()
            setApplied({})
          }}
          count={
            !personalised && !cohort ? (
              <FilterMatchCount filters={catalogue.build()} feed={rail.feed} genre={rail.genre} />
            ) : undefined
          }
          end={<ViewPrefsControls prefs={prefs} />}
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
        />
      </div>

      {error && !items && <ListError title={t`Couldn't load these picks`} error={error} onRetry={retry} retrying={isFetching} />}
      {error && items && !moreFailed && (
        <Callout tone="warn" role="alert" mb="md">
          {errorText(error)}
        </Callout>
      )}

      {isFetching && !items && !error && <PosterSkeletons density={prefs.density} viewMode={prefs.viewMode} />}

      {items && items.length === 0 && <EmptyState title={t`No matches`} />}

      {items && items.length > 0 && (
        <div className="filter-results" data-stale={stale || undefined} aria-busy={stale || undefined}>
          {/* The personalised rails are recommender output, so they keep the engine card and its
              reason footer, as on the rail and the Recommended tab. Catalogue and cohort rails
              share the Add page's results. */}
          {personalised ? (
            prefs.viewMode === 'grid' ? (
              <SimpleGrid ref={listRef} cols={prefs.cols} spacing="md">
                <Reflow within={listRef} kind="card">
                  {items.map((item) => (
                    <EngineCard
                      key={item.providerId}
                      item={item}
                      inLibrarySeriesId={seriesIdFor(item)}
                      onOpen={onOpenItem}
                      seedCoverUrl={seedCover(item)}
                      savedFrom={expandSource}
                      why={seed !== null ? briefWhy(item) : undefined}
                      lead={leadOf(item)}
                      reflow
                    />
                  ))}
                </Reflow>
              </SimpleGrid>
            ) : (
              <Stack ref={listRef} gap="xs">
                <Reflow within={listRef} kind="row">
                  {items.map((item) => (
                    <RecommendationRow
                      key={item.providerId}
                      item={item}
                      inLibrarySeriesId={seriesIdFor(item)}
                      density={prefs.density}
                      onOpen={onOpenItem}
                      savedFrom={expandSource}
                      reasonOverride={rowReason(item, leadOf(item))}
                      reflow
                    />
                  ))}
                </Reflow>
              </Stack>
            )
          ) : (
            <Results items={items} prefs={prefs} seriesIdFor={seriesIdFor} onOpen={onOpenItem} savedFrom={expandSource} suggested />
          )}
        </div>
      )}

      {loadingMore && <NextPageSkeleton density={prefs.density} viewMode={prefs.viewMode} />}
      {personalised && recQuery.isFetchNextPageError && (
        <div className="recommended-stream-end" role="alert">
          <span>
            <Trans>Could not load more recommendations.</Trans>
          </span>
          <Button variant="default" size="xs" onClick={() => void recQuery.fetchNextPage()}>
            <Trans>Try again</Trans>
          </Button>
        </div>
      )}
      {moreFailed && (
        <div className="recommended-stream-end" role="alert">
          <span>
            <Trans>Could not load more titles.</Trans>
          </span>
          <Button variant="default" size="xs" loading={isFetching} onClick={() => void retry()}>
            <Trans>Try again</Trans>
          </Button>
        </div>
      )}
      {hasMore && !isFetching && <div ref={setSentinel} className="recommended-stream-sentinel" aria-hidden />}
      {complete && (
        <div className="recommended-stream-end">
          <span>
            <Plural value={shown} one="All # title shown" other="All # titles shown" />
          </span>
        </div>
      )}
    </section>
  )
}

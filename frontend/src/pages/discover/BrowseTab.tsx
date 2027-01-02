import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { useLocation, useNavigate, useSearchParams } from 'react-router-dom'
import { useQueryClient } from '@tanstack/react-query'
import { Group } from '@mantine/core'
import { plural } from '@lingui/core/macro'
import {
  useDiscover,
  useDiscoverGenres,
  useDiscoverCohort,
  useDiscoverRecentActivity,
  useDiscoverSideInterests,
  useRootFolders,
  useSeriesIdLookup,
  useUiSettings,
  isRailKey,
  railIdOf,
  type DiscoverRail,
  type DiscoverSectionKey,
  type RecommendationItem,
  recommendationStub,
} from '../../api/hooks'
import { useDiscoverBrowseBundle } from '../../api/bundles'
import { customRailAsDiscoverRail, useCustomRails } from '../../api/customRails'
import { OTHER_SOURCE, type ShortlistSource } from '../../api/shortlist'
import { LazyDiscoverDetailModal } from '../../components/discover/LazyDiscoverDetailModal'
import { DiscoverWeeklySection, useWeeklyPreviewCovers } from '../../components/discover/DiscoverWeekly'
import { RailExpandView } from '../../components/discover/RailExpandView'
import { FollowingRail, useFollowingHeld } from '../../components/discover/FollowingRail'
import { DISCOVER_LAYOUT_CONFIG, DISCOVER_SECTION_DEFS } from '../../components/discover/discoverSectionDefs'
import { AddRailButton, customRailHeld, CustomRailSection } from '../../components/rails/CustomRailSection'
import { LayoutEditLoading, LayoutEditSurface } from '../../components/layout/LayoutEditSurface'
import { useLayoutDraft } from '../../components/layout/useLayoutDraft'
import { reconcileLayout } from '../../components/layout/pageLayout'
import type { OpenItem } from '../../components/ui/DiscoverRail'
import type { HeldBySection } from '../../components/ui/railPairs'
import type { DensityPref } from '../../components/ui/viewPrefs'
import { useShownInline } from '../../lib/inlineErrors'
import {
  CatalogueSection,
  GenresSection,
  ReaderGroupsSection,
  RecentSection,
  ThemesSection,
  TrendingSection,
} from './browseSections'
import { catalogueSeedFor } from './catalogueSeed'
import type { ExpandedRail } from './useExpandedRail'
import { useRecentPicks } from './useRecentPicks'

/** How many titles a rail on this tab asks for. */
const RAIL_LIMIT = 40

/** Catalogue browse: Popular / New / Trending / … rails, independent of the library. */
export function BrowseTab({
  refreshNonce,
  onRefresh,
  density,
  editing,
  onExitEditing,
  expanded,
  onExpand,
  onCloseExpanded,
}: {
  /** Bumped by the page header's refresh action; busts the server-side rail cache. */
  refreshNonce: number
  onRefresh: () => void
  /** The page's Compact / Default / Comfortable, owned by the shell so its control can sit in the
      page header. Every card below sizes from it: the rails through CSS variables on the wrapper,
      the catalogue grid through the shared column counts. */
  density: DensityPref
  /** Layout edit mode: the sections stay on the page, framed and inert, in the draft's order. */
  editing: boolean
  onExitEditing: () => void
  /** The rail whose Show all view is open, and on the cohort rail the group it opened on. */
  expanded: ExpandedRail | null
  onExpand: (rail: DiscoverRail, cohort: number | null) => void
  onCloseExpanded: () => void
}) {
  const { data: ui, isError: uiFailed } = useUiSettings()
  const { data: customRails, isError: railsFailed } = useCustomRails()
  const discoverRails = useMemo(
    () => customRails?.filter((r) => r.placement === 'discover'),
    [customRails],
  )

  // Shipping order while the setting loads, so the page doesn't reflow once it arrives. While the
  // layout is being edited the page draws the draft instead.
  const railIds = useMemo(() => (discoverRails ?? []).map((r) => r.id), [discoverRails])
  const saved = useMemo(
    () => ui?.discoverLayout?.sections ?? reconcileLayout([], DISCOVER_LAYOUT_CONFIG, railIds),
    [ui, railIds],
  )
  const draft = useLayoutDraft({
    editing,
    saved: ui && discoverRails ? saved : undefined,
    config: DISCOVER_LAYOUT_CONFIG,
    railIds,
  })
  const layout = draft?.sections ?? saved
  const on = (key: DiscoverSectionKey) => layout.find((s) => s.key === key)?.enabled ?? false

  // Fetch the Browse tab rails in one bundle when cache is cold; individual hooks read from the
  // cache keys seeded by the bundle (or fall back to their own endpoints if the bundle fails).
  const browseBundlePending = useDiscoverBrowseBundle(refreshNonce, true)
  const ready = !browseBundlePending

  // Every query is gated on the section that shows it, so a switched-off section costs nothing.
  const recent = useDiscoverRecentActivity(refreshNonce, ready && on('recent'))
  const { data: recentRail, isFetching: recentQueryFetching } = recent
  const recentFetching = recentQueryFetching || browseBundlePending
  const { data: sideInterests, isFetching: sideInterestsQueryFetching } = useDiscoverSideInterests(
    refreshNonce,
    ready && on('sideinterests'),
  )
  const sideInterestsFetching = sideInterestsQueryFetching || browseBundlePending
  const cohortRequest = useMemo(() => ({}), [])
  const { data: cohortRail, isFetching: cohortQueryFetching, refetch: refetchCohort } = useDiscoverCohort(
    cohortRequest,
    ready && on('cohort'),
  )
  const cohortFetching = cohortQueryFetching || browseBundlePending
  const weeklyCovers = useWeeklyPreviewCovers(ready && on('weekly'))
  const followingHeld = useFollowingHeld(ready && on('following'), RAIL_LIMIT)
  const { data: genreRails, isFetching: genresQueryFetching } = useDiscoverGenres(
    refreshNonce,
    ready && on('genres'),
  )
  const genresFetching = genresQueryFetching || browseBundlePending
  const { data: rails, isFetching: railsQueryFetching, error } = useDiscover(
    refreshNonce,
    ready && (on('trending') || on('catalogue')),
  )
  const isFetching = railsQueryFetching || browseBundlePending
  // The cohort rail has no per-user server cache to bust, and its request body never changes
  // shape, so its query key never changes and bumping refreshNonce wouldn't refetch it the way it
  // does for the rails above. Refetch it directly instead; skip the nonce it already has so this
  // doesn't double-fetch on mount or on each return to the kept page.
  const fetchedNonce = useRef(refreshNonce)
  useEffect(() => {
    if (fetchedNonce.current === refreshNonce) return
    fetchedNonce.current = refreshNonce
    if (on('cohort')) void refetchCohort()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [refreshNonce])

  const { data: rootFolders } = useRootFolders()
  const navigate = useNavigate()
  const [detailItem, setDetailItem] = useState<RecommendationItem | null>(null)
  const [detailSource, setDetailSource] = useState<ShortlistSource>(OTHER_SOURCE)
  const openDetail = useCallback<OpenItem>((item, source) => {
    setDetailItem(item)
    setDetailSource(source ?? OTHER_SOURCE)
  }, [])
  // A sequel or spin-off notification links here with the new work's MangaBaka id.
  const [searchParams, setSearchParams] = useSearchParams()
  const openId = searchParams.get('open')
  useEffect(() => {
    if (!openId || !/^\d+$/.test(openId)) return
    setDetailItem(recommendationStub(openId))
    setDetailSource(OTHER_SOURCE)
  }, [openId])
  const closeDetail = () => {
    setDetailItem(null)
    if (openId) {
      const next = new URLSearchParams(searchParams)
      next.delete('open')
      setSearchParams(next, { replace: true })
    }
  }
  const setExpandedRail = useCallback((rail: DiscoverRail) => onExpand(rail, null), [onExpand])
  const seriesIdFor = useSeriesIdLookup()

  // A catalogue rail on Home expands here, since this is where the expand view lives.
  const location = useLocation()
  const expandRailId = (location.state as { expandRailId?: number } | null)?.expandRailId
  useEffect(() => {
    if (expandRailId == null || !customRails) return
    const rail = customRails.find((r) => r.id === expandRailId)
    if (rail) setExpandedRail(customRailAsDiscoverRail(rail, []))
    navigate(location.pathname, { replace: true, state: null })
  }, [expandRailId, customRails, navigate, location.pathname, setExpandedRail])

  // Home's follow rail hands over the same way.
  const expandFollowing = (location.state as { expandFollowing?: DiscoverRail } | null)?.expandFollowing
  useEffect(() => {
    if (!expandFollowing) return
    setExpandedRail(expandFollowing)
    navigate(location.pathname, { replace: true, state: null })
  }, [expandFollowing, navigate, location.pathname, setExpandedRail])

  const showMore = useCallback(
    (rail: DiscoverRail) => {
      const seed = catalogueSeedFor(rail)
      if (seed) navigate('/add', { state: { catalogueSeed: seed } })
      else setExpandedRail(rail)
    },
    [navigate, setExpandedRail],
  )

  const recentPicks = useRecentPicks(recentRail, on('recent'))
  const themeRails = useMemo(
    () => (sideInterests ?? []).filter((r) => r.items.length > 0),
    [sideInterests],
  )

  // Trending keeps a rail of its own; the rest of the catalogue feeds become one switchable grid.
  const trendingRail = rails?.find((r) => r.feed === 'Trending')
  const catalogueRails = useMemo(
    () => (rails ?? []).filter((r) => r.feed !== 'Trending'),
    [rails],
  )

  // The catalogue query's failure is said in the catalogue section, or in Trending with that one off, since
  // the personalised rows come from other endpoints and survive this one being down.
  useShownInline(error, on('catalogue') || on('trending'))

  const sections: Record<DiscoverSectionKey, ReactNode> = {
    weekly: <DiscoverWeeklySection enabled={on('weekly')} seriesIdFor={seriesIdFor} onOpen={openDetail} />,
    recent: (
      <RecentSection
        rail={recentRail}
        loading={recentFetching}
        items={recentPicks.items}
        itemsPending={recentPicks.pending}
        seed={recentPicks.seed}
        onSeed={recentPicks.setSeed}
        seriesIdFor={seriesIdFor}
        onOpen={openDetail}
        onShowAll={setExpandedRail}
      />
    ),
    following: (
      <FollowingRail
        enabled={ready && on('following')}
        limit={RAIL_LIMIT}
        seriesIdFor={seriesIdFor}
        onOpen={openDetail}
        onShowMore={setExpandedRail}
      />
    ),
    sideinterests: (
      <ThemesSection
        rails={themeRails}
        loading={!sideInterests && sideInterestsFetching}
        seriesIdFor={seriesIdFor}
        onOpen={openDetail}
        onShowAll={setExpandedRail}
      />
    ),
    cohort: (
      <ReaderGroupsSection
        rail={cohortRail}
        loading={cohortFetching}
        seriesIdFor={seriesIdFor}
        onOpen={openDetail}
        onShowAll={onExpand}
      />
    ),
    trending: (
      <TrendingSection
        rail={trendingRail}
        loading={isFetching && !rails}
        failure={on('catalogue') ? null : error}
        retrying={isFetching}
        onRetry={onRefresh}
        seriesIdFor={seriesIdFor}
        onOpen={openDetail}
        onShowAll={setExpandedRail}
      />
    ),
    catalogue: (
      <CatalogueSection
        rails={catalogueRails}
        loading={isFetching && !rails}
        failure={error}
        retrying={isFetching}
        onRetry={onRefresh}
        density={density.density}
        cols={density.cols}
        seriesIdFor={seriesIdFor}
        onOpen={openDetail}
        onShowAll={showMore}
      />
    ),
    genres: <GenresSection rails={genreRails} loading={genresFetching} onOpen={showMore} />,
  }

  const renderSection = (key: string) => {
    if (!isRailKey(key)) return sections[key as DiscoverSectionKey]
    const rail = discoverRails?.find((r) => r.id === railIdOf(key))
    return rail ? (
      <CustomRailSection rail={rail} limit={RAIL_LIMIT} onOpen={openDetail} onShowMoreCatalogue={setExpandedRail} />
    ) : null
  }

  // What each rail holds, so that two short ones share a row.
  const client = useQueryClient()
  const held: HeldBySection | undefined =
    ready && ui && discoverRails
      ? {
          following: followingHeld,
          // Its own seeds stand over it, so it never leads a row.
          recent: { count: recentRail === undefined ? null : (recentRail?.items.length ?? 0), only: 'second' },
          ...Object.fromEntries(discoverRails.map((r) => [`rail:${r.id}`, customRailHeld(client, r, RAIL_LIMIT)])),
        }
      : undefined

  // Asked for edit mode, but the saved layout or the rails are still loading.
  if (editing && !(draft && discoverRails)) {
    return <LayoutEditLoading failed={uiFailed || railsFailed} onExit={onExitEditing} />
  }

  // The sections are drawn in the same frames in and out of edit mode, so entering it never
  // rebuilds them; edit mode only adds the frames' own chrome and shrinks the sections.
  // Show all draws its view in place of the sections, which stay mounted underneath, hidden, so
  // they come back as they were.
  return (
    <>
      {expanded && (
        <RailExpandView
          key={expanded.rail.key}
          rail={expanded.rail}
          cohortGroup={expanded.cohort}
          seriesIdFor={seriesIdFor}
          onOpenItem={openDetail}
          onClose={onCloseExpanded}
        />
      )}
      <div className="discover-density" data-density={density.density} hidden={expanded != null}>
        <LayoutEditSurface
          page="discover"
          placement="discover"
          registry={DISCOVER_SECTION_DEFS}
          editing={editing}
          draft={draft}
          sections={saved.filter((s) => s.enabled)}
          rails={discoverRails ?? []}
          railLimit={RAIL_LIMIT}
          render={renderSection}
          held={held}
          summary={(key) =>
            key === 'sideinterests' && sideInterests
              ? plural(sideInterests.length, { one: '# theme right now', other: '# themes right now' })
              : null
          }
          preview={(key) => {
            if (key === 'weekly') return weeklyCovers
            const items =
              key === 'recent'
                  ? recentRail?.items
                  : key === 'cohort'
                    ? cohortRail?.items
                    : key === 'trending'
                      ? trendingRail?.items
                      : key === 'catalogue'
                        ? catalogueRails[0]?.items
                        : key === 'sideinterests'
                          ? sideInterests?.[0]?.items
                          : undefined
            return (items ?? []).map((i) => i.thumbUrl ?? i.coverUrl)
          }}
          onExit={onExitEditing}
        />

        {!editing && (
          <Group justify="center" mt="xl">
            <AddRailButton placement="discover" />
          </Group>
        )}

        <LazyDiscoverDetailModal
          item={detailItem}
          feedbackContext={{ surface: 'browse' }}
          inLibrarySeriesId={detailItem ? seriesIdFor(detailItem) : null}
          rootFolders={rootFolders}
          onClose={closeDetail}
          savedFrom={detailSource}
        />
      </div>
    </>
  )
}

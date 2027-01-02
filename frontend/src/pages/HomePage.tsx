import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Link, useNavigate } from 'react-router-dom'
import { useQueryClient } from '@tanstack/react-query'
import { Box, Button, Group, Title, VisuallyHidden } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { msg } from '@lingui/core/macro'
import { useLabel } from '../i18n-context'
import {
  IconBookmarks,
  IconDeviceTv,
  IconFlame,
  IconFolderDown,
  IconLayoutDashboard,
  IconBook,
  IconPlus,
  IconCompass,
} from '../lib/icons'
import { useHomeFromAnime } from '../api/animeResume'
import { useHomeBundle } from '../api/bundles'
import { isOfflineUnavailable } from '../api/client'
import { useAuth } from '../auth/AuthProvider'
import { useHomePopular } from '../api/home'
import {
  HOME_HERO_DEFAULTS,
  HOME_SECTION_OPTIONS,
  useProgressSummary,
  useHomeReading,
  useHomeRecentlyAdded,
  useMetadataSettings,
  useReadingHeatmap,
  useRecommendations,
  useRootFolders,
  useHasLibrary,
  useSeriesIdLookup,
  useUiSettings,
  isRailKey,
  railIdOf,
  type HomeLayoutKey,
  type HomeSection,
  type HomeSectionKey,
  type RecommendationItem,
} from '../api/hooks'
import { useCustomRails } from '../api/customRails'
import { AddRailButton, customRailHeld, CustomRailSection } from '../components/rails/CustomRailSection'
import type { CatalogueSeed } from '../components/CatalogueBrowser'
import { LazyWindow } from '../components/LazyOverlay'
import { useLayoutDraft } from '../components/layout/useLayoutDraft'
import { LayoutEditLoading, LayoutEditSurface } from '../components/layout/LayoutEditSurface'
import { useLayoutEditMode } from '../components/layout/useLayoutEditMode'
import { reconcileLayout, sectionVisible } from '../components/layout/pageLayout'
import { HOME_LAYOUT_CONFIG, HOME_SECTION_DEFS } from '../components/home/homeSectionDefs'
import { useReadTracking } from '../api/reader'
import { LazyDiscoverDetailModal } from '../components/discover/LazyDiscoverDetailModal'
import { warmDiscoverDetailModal } from '../components/discover/discoverDetailModalChunk'
import { FollowingRail, useFollowingHeld } from '../components/discover/FollowingRail'
import { ContinueHero, ContinueHeroEmpty, ContinueHeroSkeleton, type HeroQueue } from '../components/home/ContinueHero'
import { CatchUp } from '../components/home/CatchUp'
import { ContinueRail } from '../components/home/ContinueRail'
import { DiscoverZone, type HomeSeparation } from '../components/home/HomeZones'
import { OfflineHome } from '../components/home/OfflineHome'
import { AnimeResumeExpandModal, AnimeResumeRail, AnimeTicketsSkeleton } from '../components/home/AnimeResumeRail'
import { ReadingWeeks, ReadingWeeksPlaceholder, rollingWeeks } from '../components/home/ReadingWeeks'
import { RECENT_FULL_LIST, RecentlyAddedRail } from '../components/home/RecentlyAddedRail'
import { RewindCard } from '../components/home/RewindCard'
import type { OpenItem } from '../components/ui/DiscoverRail'
import { ANIME_SOURCE, OTHER_SOURCE, homeSectionSource, type ShortlistSource } from '../api/shortlist'
import { EmptyState } from '../components/ui/EmptyState'
import { ListError } from '../components/ui/ListState'
import { Note } from '../components/ui/Note'
import { RailEndCard } from '../components/ui/RailEndCard'
import type { HeldBySection } from '../components/ui/railPairs'
import { RailSkeleton } from '../components/ui/RailSkeleton'
import { SectionHeader, SectionTagContext } from '../components/ui/SectionHeader'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { CatalogueRail } from '../components/ui/WideCard'
import { SectionErrorBoundary } from '../components/SectionErrorBoundary'
import { useConnectivity } from '../lib/connectivity'
import { useLastExit } from '../lib/reflow'
import { pwaSupported, workerControlsPage } from '../lib/pwa/serviceWorker'
import { useOfflineChapters } from '../pwa/offlineChapters'

/** How many catalogue picks each borrowed Discover rail shows before "Show all". */
const RAIL_SIZE = 20
const POPULAR_FULL_LIST: { catalogueSeed: CatalogueSeed } = { catalogueSeed: { sort: 'popular', filters: {} } }
/** Fewer popular titles than this don't fill a row, so the section goes. */
const POPULAR_LEAST = 4

/** Opens the rail's own longer list, the same place Discover's "Show all" for that rail goes. */
function ShowAllLink({ to, state }: { to: string; state?: { catalogueSeed: CatalogueSeed } }) {
  return (
    <Button component={Link} to={to} state={state} variant="subtle" size="xs">
      <Trans>Show all</Trans>
    </Button>
  )
}

/** Sections that only ever show series already in the library. Everything else draws on the catalogue. */
const LIBRARY_SECTIONS: HomeSectionKey[] = ['continue', 'recent']

export default function HomePage({ separation = 'none' }: { separation?: HomeSeparation }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const {
    data: libraryKnown,
    error: seriesError,
    isLoading: seriesLoading,
    isError: seriesFailed,
    refetch: refetchSeries,
  } = useHasLibrary()
  const connectivity = useConnectivity()
  const { records: offlineRecords } = useOfflineChapters()
  const { data: metadata } = useMetadataSettings()
  const { data: rootFolders } = useRootFolders()
  const { data: ui, isLoading: uiLoading, isError: uiFailed, error: uiError, refetch: refetchUi } = useUiSettings()
  // A layout that failed to load falls back to the default one rather than hiding every section.
  const layoutKnown = Boolean(ui) || uiFailed
  const readTracking = useReadTracking()
  const { editing, enter: enterEditing, exit: exitEditing } = useLayoutEditMode()
  const { can } = useAuth()

  // Opposite default to the nav's in App.tsx on purpose: there, assuming "available" while the
  // settings load stops the Discover tab flickering in and out. Here it would fire two requests
  // that 400 on an install with no local MangaBaka database, and both surface as error toasts.
  const discoverAvailable = Boolean(metadata?.dumpPresent)
  const hasLibrary = libraryKnown ?? false

  const { data: homeRails, isError: railsFailed } = useCustomRails('home')

  // Default to the shipping order while the setting loads, so the page doesn't reflow once it
  // arrives. `on` is what every query below gates on: a section the user turned off must not
  // cost a request, which is most of the point of being able to turn one off. While the layout is
  // being edited the page draws the draft, so a section switched on there fetches to show itself.
  const railIds = useMemo(() => (homeRails ?? []).map((r) => r.id), [homeRails])
  const saved = useMemo(
    () => ui?.homeLayout.sections ?? (reconcileLayout([], HOME_LAYOUT_CONFIG, railIds) as HomeSection[]),
    [ui, railIds],
  )
  const draft = useLayoutDraft({
    editing,
    saved: ui && homeRails ? ui.homeLayout.sections : undefined,
    config: HOME_LAYOUT_CONFIG,
    railIds,
  })
  const layout = (draft?.sections as HomeSection[] | undefined) ?? saved
  const sectionOf = (key: HomeSectionKey) => layout.find((s) => s.key === key)
  // Before `ui` has loaded, `layout` is the reconciled fallback, which enables every canonical
  // section (see `reconcileLayout`). A disabled rail must not fetch just because the setting that
  // disables it has not arrived yet.
  const on = (key: HomeSectionKey) => layoutKnown && (sectionOf(key)?.enabled ?? false)
  const heroOn = (key: HomeSectionKey) => sectionOf(key)?.hero ?? HOME_HERO_DEFAULTS[key] ?? false
  const optionOn = (key: HomeSectionKey, option: string) =>
    sectionOf(key)?.options?.[option] ?? HOME_SECTION_OPTIONS[key]?.[option] ?? false
  const queueOf = (key: HomeSectionKey): HeroQueue => (optionOn(key, 'nextUpBeside') ? 'beside' : 'tray')
  // The glance is Continue reading's own switch, so it costs no request while that section is off.
  const glanceOn = on('continue') && optionOn('continue', 'glance')

  const needsReading = on('continue')
  const needsDiscover = discoverAvailable && hasLibrary
  const homeBundlePending = useHomeBundle(layoutKnown && hasLibrary)

  const {
    data: reading,
    isLoading: readingQueryLoading,
    isError: readingFailed,
    refetch: refetchReading,
  } = useHomeReading(undefined, needsReading && !homeBundlePending)
  const readingLoading = readingQueryLoading || (needsReading && homeBundlePending)
  // A failed background refetch keeps the list it had: only a first load that failed shows the error.
  // list-state: the section hides when empty or failed, and a first-load failure toasts
  const { data: recent, isLoading: recentQueryLoading } = useHomeRecentlyAdded(undefined, on('recent') && !homeBundlePending)
  const recentLoading = recentQueryLoading || (on('recent') && homeBundlePending)
  // list-state: the section hides when empty or failed, and a first-load failure toasts
  const { data: fromAnime, isLoading: fromAnimeQueryLoading } = useHomeFromAnime(on('fromanime') && !homeBundlePending)
  const showFromAnime = useLastExit(fromAnime?.items.length ?? 0)
  const fromAnimeLoading = fromAnimeQueryLoading || (on('fromanime') && homeBundlePending)
  // list-state: the section hides when empty or failed, and a first-load failure toasts
  const { data: rails, isLoading: railsQueryLoading } = useHomePopular(needsDiscover && on('popular') && !homeBundlePending)
  const railsLoading = railsQueryLoading || (needsDiscover && on('popular') && homeBundlePending)
  // An empty request object is deliberate: it hits the same server-side cache slot as Discover's
  // default Recommended tab, so this rail can never thrash that shared pool with different seeds.
  const recommendations = useRecommendations({}, needsDiscover && on('recommended') && !homeBundlePending)
  // Fetched in the layout editor too, which says why the glance would be hidden.
  // list-state: the glance hides without progress data; it never draws an empty state
  const { data: progress, isLoading: progressLoading } = useProgressSummary(undefined, glanceOn || editing)
  // list-state: the glance hides without heatmap data; it never draws an empty state
  const { data: heatmap, isLoading: heatmapQueryLoading } = useReadingHeatmap(undefined, glanceOn && Boolean(progress?.enabled) && !homeBundlePending, 42)
  const heatmapLoading = heatmapQueryLoading || (glanceOn && Boolean(progress?.enabled) && homeBundlePending)

  const seriesIdFor = useSeriesIdLookup()
  const [detailItem, setDetailItem] = useState<RecommendationItem | null>(null)
  const [detailSource, setDetailSource] = useState<ShortlistSource>(OTHER_SOURCE)
  const openDetail = useCallback<OpenItem>((item, source) => {
    setDetailItem(item)
    setDetailSource(source ?? OTHER_SOURCE)
  }, [])
  const openFromAnime = useCallback((item: RecommendationItem) => openDetail(item, ANIME_SOURCE), [openDetail])
  const [fromAnimeExpanded, setFromAnimeExpanded] = useState(false)
  const navigate = useNavigate()

  // The library list is what every section hangs off, so it is the one to retry when the server is back.
  const wasOffline = useRef(false)
  useEffect(() => {
    if (connectivity === 'offline') wasOffline.current = true
    else if (wasOffline.current) {
      wasOffline.current = false
      void refetchSeries()
    }
  }, [connectivity, refetchSeries])

  const continueReading = reading?.continueReading ?? []
  const followingHeld = useFollowingHeld(needsDiscover && on('following') && !homeBundlePending, RAIL_SIZE)
  const queryClient = useQueryClient()

  // The server left out what the library held; what was added since goes here.
  const popularFresh = (rails?.find((r) => r.key === 'popular')?.items ?? []).filter((i) => seriesIdFor(i) === null)
  const popular = popularFresh.length < POPULAR_LEAST ? [] : popularFresh.slice(0, RAIL_SIZE)
  // Memoized so the rail's memo holds when something unrelated re-renders the page.
  const similar = recommendations.data?.pages[0]?.similar
  const youMightLike = useMemo(() => similar?.slice(0, RAIL_SIZE) ?? [], [similar])

  // The glance belongs to Continue reading: in its hero card, or a strip above the rail when
  // the hero is switched off. Without read tracking every day would read as missed, so it waits for that.
  // Memoized because the hero card is: a fresh element each render would re-render it every time.
  const leadId = continueReading[0]?.seriesId
  const glanceHosted = heroOn('continue') || continueReading.length === 0
  const glanceLoading = glanceOn && readTracking && (progressLoading || (progress?.enabled === true && heatmapLoading))
  // A brand-new reader would get a card of zeros, so the glance waits for the first day read.
  const glanceNode = useMemo(
    () =>
      glanceOn && readTracking && progress?.enabled && heatmap && rollingWeeks(heatmap).daysRead > 0 ? (
        <ReadingWeeks days={heatmap} summary={progress} hosted={glanceHosted} lead={leadId} />
      ) : glanceLoading ? (
        <ReadingWeeksPlaceholder hosted={glanceHosted} />
      ) : null,
    [glanceOn, readTracking, progress, heatmap, glanceHosted, glanceLoading, leadId],
  )

  // Home has no visible title row: the sidebar says where you are and the hero says what you are
  // reading. The h1 stays for screen readers, in edit mode too, where the edit bar says the rest.
  const homeTitle = (
    <VisuallyHidden>
      <Title order={1}>{t`Home`}</Title>
    </VisuallyHidden>
  )
  // A refetch that failed while the list is still in memory is not a failure to load: draw from it.
  const libraryMissing = !seriesLoading && seriesFailed && libraryKnown === undefined

  // In edit mode the editor draws instead, with its own way out, so a link to it never lands on a
  // page that cannot leave edit mode.
  if (!editing && libraryMissing && (isOfflineUnavailable(seriesError) || connectivity === 'offline')) {
    return (
      <SurfaceFrame width="full" pageStyle="editorial">
        {homeTitle}
        <OfflineHome
          supported={pwaSupported()}
          controlled={workerControlsPage()}
          records={offlineRecords}
          onRetry={() => void refetchSeries()}
        />
      </SurfaceFrame>
    )
  }

  if (!editing && libraryMissing) {
    return (
      <SurfaceFrame width="full" pageStyle="editorial">
        {homeTitle}
        <ListError title={t`Couldn't load your library`} error={seriesError} onRetry={refetchSeries} />
      </SurfaceFrame>
    )
  }

  if (!editing && !seriesLoading && !hasLibrary) {
    return (
      <SurfaceFrame width="full" pageStyle="editorial">
        {homeTitle}
        <EmptyState
          art="shelf"
          title={t`Nothing in your library yet`}
          description={t`Add a series and Maki starts tracking its chapters.`}
          actionLabel={can('AddSeries') ? t`Add series` : t`Request series`}
          actionTo="/add"
          actionIcon={<IconPlus size={16} />}
          secondaryActionLabel={can('ImportLibrary') ? t`Import a folder` : undefined}
          secondaryActionTo="/import"
          secondaryActionIcon={<IconFolderDown size={16} />}
        />
      </SurfaceFrame>
    )
  }

  // Keep a skeleton up rather than let the per-section fallbacks (`ContinueHeroEmpty` and the
  // like) flash empty while `ui` is still loading and every gated query above is held off by `on`.
  if (uiLoading) {
    return (
      <SurfaceFrame width="full" pageStyle="editorial">
        {homeTitle}
        {/* Home ships opening on the Continue reading hero, so that is the likeliest first shape. */}
        <ContinueHeroSkeleton />
        <RailSkeleton title />
      </SurfaceFrame>
    )
  }

  const visible = saved.filter(sectionVisible)

  // One node per section key. Rendered in the user's order below; a section with nothing to show
  // yields null and takes up no space, exactly as when it is switched off.
  const sections: Record<HomeSectionKey, React.ReactNode> = {
    continue: readingLoading ? (
      heroOn('continue') ? <ContinueHeroSkeleton queue={queueOf('continue')} /> : <RailSkeleton title titleWidth={165} />
    ) : readingFailed && reading === undefined ? (
      <ReadingErrorPrompt onRetry={() => void refetchReading()} />
    ) : continueReading.length > 0 ? (
      <>
        {/* Without a hero to ride in, the glance is a strip above the rail. */}
        {!heroOn('continue') && glanceNode}
        {!heroOn('continue') && (
          <SectionHeader
            icon={IconBook}
            title={t`Continue reading`}
            count={continueReading.length}
            action={<CatchUp catchUp={reading?.catchUp} />}
          />
        )}
        {heroOn('continue') ? (
          <ContinueHero items={continueReading} catchUp={reading?.catchUp} glance={glanceNode} queue={queueOf('continue')} />
        ) : (
          <ContinueRail items={continueReading} />
        )}
      </>
    ) : (
      <ContinueHeroEmpty tracking={readTracking} glance={glanceNode} />
    ),

    recent: recentLoading ? (
      <RailSkeleton title titleWidth={155} />
    ) : (
      recent && recent.length > 0 && (
        <>
          <SectionHeader
            icon={IconBookmarks}
            title={t`Recently added`}
            count={recent.length}
            action={<ShowAllLink to={RECENT_FULL_LIST} />}
            chevron
          />
          <RecentlyAddedRail items={recent} />
        </>
      )
    ),

    fromanime: fromAnimeLoading ? (
      <AnimeTicketsSkeleton />
    ) : (
      fromAnime && showFromAnime && (
        <>
          <SectionHeader
            icon={IconDeviceTv}
            title={t`Continue from the anime`}
            count={fromAnime.total}
            action={
              <Button variant="subtle" size="xs" onClick={() => setFromAnimeExpanded(true)}>
                <Trans>Show all</Trans>
              </Button>
            }
            chevron
          />
          <AnimeResumeRail items={fromAnime.items} onOpen={openFromAnime} />
          <LazyWindow>
            {fromAnimeExpanded && (
              <AnimeResumeExpandModal
                opened
                onClose={() => setFromAnimeExpanded(false)}
                onOpen={openFromAnime}
              />
            )}
          </LazyWindow>
        </>
      )
    ),

    following: (
      <FollowingRail
        enabled={needsDiscover && on('following') && !homeBundlePending}
        limit={RAIL_SIZE}
        seriesIdFor={seriesIdFor}
        onOpen={openDetail}
        onShowMore={(rail) => navigate('/discover', { state: { expandFollowing: rail } })}
      />
    ),

    recommended: recommendations.isLoading || (needsDiscover && on('recommended') && homeBundlePending) ? (
      <RailSkeleton engine title titleWidth={150} />
    ) : (
      youMightLike.length > 0 && (
        <>
          <SectionHeader icon={IconCompass} title={t`You might like`} action={<ShowAllLink to="/discover/recommended" />} chevron />
          <CatalogueRail
            engine
            items={youMightLike}
            seriesIdFor={seriesIdFor}
            onOpen={openDetail}
            savedFrom={homeSectionSource('recommended')}
            fromShelf
            end={
              <RailEndCard
                of={t`You might like`}
                items={youMightLike}
                next={similar?.slice(RAIL_SIZE)}
                to="/discover/recommended"
              />
            }
          />
        </>
      )
    ),

    popular: railsLoading ? (
      <RailSkeleton title titleWidth={250} />
    ) : (
      popular.length > 0 && (
        <>
          <SectionHeader icon={IconFlame} title={t`Popular and not on your shelf`}
            action={<ShowAllLink to="/add" state={POPULAR_FULL_LIST} />}
            chevron
          />
          <CatalogueRail
            items={popular}
            seriesIdFor={seriesIdFor}
            onOpen={openDetail}
            savedFrom={homeSectionSource('popular')}
            end={
              <RailEndCard
                of={t`Popular and not on your shelf`}
                items={popular}
                next={popularFresh.slice(RAIL_SIZE)}
                order={t`Most popular`}
                to="/add"
                state={POPULAR_FULL_LIST}
              />
            }
          />
        </>
      )
    ),
  }


  // A custom rail's key only names it; the rail itself comes from the rails list. One whose source
  // is the catalogue waits on the local database like the borrowed Discover rails above.
  const renderSection = (key: HomeLayoutKey) => {
    if (!isRailKey(key)) return sections[key]
    const rail = homeRails?.find((r) => r.id === railIdOf(key))
    if (!rail || (rail.spec.source !== 'library' && !discoverAvailable)) return null
    return <CustomRailSection rail={rail} limit={RAIL_SIZE} onOpen={openDetail} />
  }

  // Asked for edit mode, but the saved layout or the rails are still loading.
  if (editing && !(draft && homeRails)) {
    return (
      <SurfaceFrame width="full" pageStyle="editorial">
        {homeTitle}
        <LayoutEditLoading failed={uiFailed || railsFailed} onExit={exitEditing} />
      </SurfaceFrame>
    )
  }

  // What each rail holds, so that two short ones share a row. The reading hero is no rail.
  const countOf = (items: readonly unknown[] | undefined, loading: boolean) => ({ count: items?.length ?? (loading ? null : 0) })
  const held: HeldBySection | undefined =
    uiLoading || seriesLoading || homeBundlePending
      ? undefined
      : {
          recent: countOf(recent, recentLoading),
          fromanime: { ...countOf(fromAnime?.items, fromAnimeLoading), only: 'first' },
          following: followingHeld,
          recommended: countOf(youMightLike, recommendations.isLoading),
          popular: countOf(rails && popular, railsLoading),
          ...Object.fromEntries((homeRails ?? []).map((r) => [`rail:${r.id}`, customRailHeld(queryClient, r, RAIL_SIZE)])),
        }

  const covers = (items: { coverUrl?: string | null; thumbUrl?: string | null }[] | undefined) =>
    (items ?? []).map((i) => i.thumbUrl ?? i.coverUrl ?? null)
  // Keep the sections in the same LayoutEditSurface frames in and out of edit mode (matching
  // DiscoverPage), so entering and exiting edit mode shrinks/grows in place with zero remount or
  // rail scroll loss.
  const surface = (
    <LayoutEditSurface
      page="home"
      placement="home"
      registry={HOME_SECTION_DEFS}
      editing={editing}
      draft={draft}
      sections={visible}
      rails={homeRails ?? []}
      railLimit={RAIL_SIZE}
      render={(key) => renderSection(key as HomeLayoutKey)}
      held={held}
      preview={(key) =>
        key === 'continue'
          ? covers(continueReading)
          : key === 'recent'
            ? covers(recent)
            : key === 'recommended'
              ? covers(youMightLike)
              : key === 'popular'
                ? covers(popular)
                : key === 'fromanime'
                  ? covers(fromAnime?.items)
                  : []
      }
      unavailable={(key) =>
        !discoverAvailable &&
        (key === 'recommended' ||
          key === 'popular' ||
          key === 'following' ||
          (isRailKey(key) && homeRails?.find((r) => r.id === railIdOf(key))?.spec.source !== 'library'))
          ? msg`Needs the local MangaBaka database`
          : null
      }
      optionHint={(key, option) =>
        key === 'continue' && option === 'glance'
          ? !readTracking
            ? msg`Needs read tracking: use the reader or connect Kavita.`
            : progress && !progress.enabled
              ? msg`Hidden while progression is switched off.`
              : null
          : null
      }
      onExit={exitEditing}
    />
  )

  const inLibraryZone = (key: HomeLayoutKey) =>
    isRailKey(key)
      ? homeRails?.find((r) => r.id === railIdOf(key))?.spec.source === 'library'
      : LIBRARY_SECTIONS.includes(key)

  const separatedBody = (() => {
    if (separation === 'none') return null
    const labelOf = (key: HomeLayoutKey) =>
      isRailKey(key)
        ? homeRails?.find((r) => r.id === railIdOf(key))?.name
        : HOME_SECTION_DEFS[key]
          ? renderLabel(HOME_SECTION_DEFS[key].label)
          : undefined
    const rendered = visible.map((s) => ({
      key: s.key,
      label: labelOf(s.key),
      node: renderSection(s.key),
      library: inLibraryZone(s.key),
    }))
    const plain = (r: (typeof rendered)[number]) => (
      <SectionErrorBoundary key={r.key} label={r.label}>
        {r.node}
      </SectionErrorBoundary>
    )
    const catalogue = rendered.filter((r) => !r.library)
    return separation === 'tagged' ? (
      rendered.map((r) =>
        r.library ? (
          plain(r)
        ) : (
          <SectionTagContext.Provider key={r.key} value={t`Not in your library`}>
            <SectionErrorBoundary label={r.label}>{r.node}</SectionErrorBoundary>
          </SectionTagContext.Provider>
        ),
      )
    ) : (
      <>
        {rendered.filter((r) => r.library).map(plain)}
        {catalogue.some((r) => r.node) && (
          <DiscoverZone variant={separation} discoverLink={discoverAvailable}>
            {catalogue.map(plain)}
          </DiscoverZone>
        )}
      </>
    )
  })()

  return (
    <SurfaceFrame
      width="full"
      pageStyle="editorial"
      onPointerOver={warmDiscoverDetailModal}
      onFocus={warmDiscoverDetailModal}
      onTouchStart={warmDiscoverDetailModal}
    >
      {homeTitle}
      {!editing && uiFailed && !ui && !isOfflineUnavailable(uiError) && (
        <Note
          role="alert"
          mb
          action={
            <Button size="xs" variant="subtle" onClick={() => void refetchUi()}>
              <Trans>Retry</Trans>
            </Button>
          }
        >
          <Trans>Couldn't load your Home layout. Showing the default one.</Trans>
        </Note>
      )}
      {!editing && <RewindCard enabled={!homeBundlePending} />}
      {visible.length === 0 && !editing ? (
        <EmptyState
          title={t`Every section is switched off`}
          actionLabel={t`Edit layout`}
          onAction={enterEditing}
        />
      ) : !editing && separatedBody ? (
        separatedBody
      ) : (
        surface
      )}

      {!editing && (
        <Group justify="center" gap="xs" mt="xl">
          <AddRailButton placement="home" />
          <Button
            variant="subtle"
            color="var(--neutral)"
            leftSection={<IconLayoutDashboard size={16} />}
            onClick={enterEditing}
          >
            <Trans>Edit layout</Trans>
          </Button>
        </Group>
      )}

      <LazyDiscoverDetailModal
        item={detailItem}
        feedbackContext={{ surface: 'home' }}
        inLibrarySeriesId={detailItem ? seriesIdFor(detailItem) : null}
        rootFolders={rootFolders}
        onClose={() => setDetailItem(null)}
        savedFrom={detailSource}
      />
    </SurfaceFrame>
  )
}

/** Shown in place of the reading list when `/home/reading` itself failed, rather than the start-reading nudge. */
function ReadingErrorPrompt({ onRetry }: { onRetry: () => void }) {
  const { t } = useLingui()
  return (
    <Box mt="xl">
      <EmptyState title={t`Couldn't load your reading progress`} actionLabel={t`Retry`} onAction={onRetry} />
    </Box>
  )
}

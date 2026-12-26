import { useEffect, useMemo, useRef, useState } from 'react'
import { Link, useParams, useSearchParams } from 'react-router-dom'
import {
  Text,
  VisuallyHidden,
} from '@mantine/core'
import { IconArrowLeft, IconBell, IconBellCheck } from '../lib/icons'
import { Plural, useLingui } from '@lingui/react/macro'
import { msg, plural } from '@lingui/core/macro'
import {
  useCreator,
  useRootFolders,
  useSeriesIdLookup,
  type BrowseSort,
  type CatalogueCredit,
  type RecommendationFilters,
  type RecommendationItem,
  recommendationStub,
} from '../api/hooks'
import { ApiError } from '../api/client'
import { useFollowToggle } from '../api/following'
import { CatalogueFilterBar, useCatalogueFilterSlots } from '../components/CatalogueFilterBar'
import {
  useBrowseSortOptions,
  useCatalogueFilters,
  useLiveApply,
} from '../components/CatalogueFilters'
import { Results } from '../components/CatalogueBrowser'
import { NextPageSkeleton, PosterSkeletons } from '../components/PosterSkeletons'
import type { ShortlistSource } from '../api/shortlist'
import { CREDIT_ROLE_LABELS } from '../components/CreditPicker'
import { PresetMenu } from '../components/DiscoverPresets'
import { SortControl } from '../components/ListControls'
import { LazyDiscoverDetailModal } from '../components/discover/LazyDiscoverDetailModal'
import { EmptyState } from '../components/ui/EmptyState'
import { PageBar } from '../components/ui/PageBar'
import { HeaderActionButton, PageHeader, type HeaderAction } from '../components/ui/PageHeader'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { TagChip } from '../components/ui/TagChip'
import { useViewPrefs, ViewPrefsControls } from '../components/ui/viewPrefs'
import { useDocumentTitle } from '../lib/documentTitle'
import { useBackTarget, usePageLabel } from '../lib/navHistory'
import { usePageState, useUnchangedSinceMount } from '../lib/pageState'
import { useLabel } from '../i18n-context'
import { ErrorMessage } from '../components/ErrorMessage'
import { FigureStrip, type Figure } from '../components/ui/FigureStrip'
import { ListToolbar } from '../components/ui/ListToolbar'
import { formatFixedDecimal } from '../format'
import { Callout } from '../components/ui/Callout'
import { pageScroller } from '../lib/pageScroll'

const PAGE_SIZE = 60
// Creator links come from Discover's detail card, so a page opened cold walks back there.
const DISCOVER_FALLBACK = { to: '/discover', label: msg`Discover` }
const MAX_WORKS = 600
/** Fewer works than this fit on a screen or two, so there is nothing for filters to narrow. */
const MIN_WORKS_TO_FILTER = 12

/**
 * One author, artist or publisher and everything they are credited on.
 *
 * A route rather than a modal. Junji Ito has around eighty works and Shueisha has twelve thousand,
 * which needs a grid, filters and paging; and it is reached from inside `DiscoverDetailModal`,
 * which is itself already opened from behind another modal on Discover. Navigating instead of
 * stacking keeps that at two layers, and makes the page linkable.
 */
export default function CreatorPage() {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const sortOptions = useBrowseSortOptions()
  const { name = '' } = useParams()
  const [searchParams, setSearchParams] = useSearchParams()
  const role = searchParams.get('role')
  // The API matches roles case-insensitively, so ?role=Author scopes the grid too.
  const roleKey = role?.trim().toLowerCase() || null
  // A follow notification links here with the new series' MangaBaka id. It may be too new to be
  // rated, and unrated series are not in the searchable part of the catalogue this page lists, so
  // it opens as the detail card rather than waiting for a card on the grid to click.
  const openId = searchParams.get('open')
  // React Router already decodes path params, so this is the name as typed. Decoding it again
  // throws URIError on a name carrying a literal '%' ("100% Orange"), which blanks the page, and
  // silently rewrites one where the '%' happens to be followed by two hex digits.
  // Trimmed once here: a whitespace-only name (`/creator/%20`) is not a real creator and every
  // other use below (scope key, request, page title) reads this same trimmed value.
  const decoded = name.trim()

  // Named for the back link on any series opened from this page.
  usePageLabel(decoded)
  useDocumentTitle(decoded)
  const header = useRef<HTMLDivElement>(null)
  const back = useBackTarget(DISCOVER_FALLBACK)
  const backLink = (
    <Text component={Link} to={back.to} onClick={back.onClick} className="page-back-link" mb="sm" size="sm" fw={600}>
      <IconArrowLeft size={16} />
      {renderLabel(back.label)}
    </Text>
  )

  const prefs = useViewPrefs('discover')
  // Scoped per creator, so coming back to Junji Ito restores his filters and not the ones left on
  // the last publisher looked at.
  const scope = `creator:${decoded}:${role ?? ''}`
  const catalogue = useCatalogueFilters(undefined, scope)
  const [applied, setApplied] = usePageState<RecommendationFilters>(`${scope}:applied`, {})
  const [sort, setSort] = usePageState<BrowseSort | null>(`${scope}:sort`, null)
  const [pages, setPages] = usePageState(`${scope}:pages`, 1)
  useLiveApply(catalogue.build, setApplied)
  const filterSlots = useCatalogueFilterSlots(catalogue.controls)

  // New filters start the list over, but not on mount: restored filters arrive looking like a
  // change, and resetting there would drop pages loaded before opening one of the results.
  const filtersAsMounted = useUnchangedSinceMount([applied])
  useEffect(() => {
    if (filtersAsMounted) return
    setPages(1)
  }, [filtersAsMounted, applied, setPages])
  const [detailItem, setDetailItem] = useState<RecommendationItem | null>(null)
  const savedFrom = useMemo<ShortlistSource>(() => ({ savedFrom: 'creator', savedFromDetail: decoded }), [decoded])

  // Clicking a credit on this page navigates to the same route with a different name, so React
  // Router re-renders rather than unmounting and the previous creator's modal would otherwise
  // survive over the new page. The filters, sort and paging are keyed on `scope`, so
  // usePageState swaps them for the new creator's remembered ones (or the defaults) by itself.
  //
  // Only on an actual change of creator: on mount this holds whatever the last visit left.
  const sameCreator = useUnchangedSinceMount([decoded, role])
  useEffect(() => {
    if (sameCreator) return
    setDetailItem(null)
  }, [sameCreator, decoded, role])

  const appliedCount = Object.keys(applied).length

  const request = useMemo(
    () => ({
      name: decoded,
      role,
      filters: appliedCount > 0 ? applied : undefined,
      sort: sort ?? undefined,
      limit: Math.min(MAX_WORKS, PAGE_SIZE * pages),
    }),
    [decoded, role, applied, appliedCount, sort, pages],
  )

  const { data, isFetching, isPlaceholderData, error, refetch } = useCreator(decoded.length > 0 ? request : null)
  // Followed under the catalogue's own spelling, and the role the page was opened for: following
  // Shueisha from its publisher page must not also follow a person who happens to share the name.
  const followRole = roleKey === 'author' || roleKey === 'artist' || roleKey === 'studio' ? roleKey : null
  const followCredit: CatalogueCredit | null = data ? { name: data.name, role: followRole } : null
  const follow = useFollowToggle(followCredit)
  const { data: rootFolders } = useRootFolders()
  const seriesIdFor = useSeriesIdLookup()

  useEffect(() => {
    if (!openId || !/^\d+$/.test(openId)) return
    setDetailItem(recommendationStub(openId))
  }, [openId])

  const closeDetail = () => {
    setDetailItem(null)
    if (openId) {
      const next = new URLSearchParams(searchParams)
      next.delete('open')
      setSearchParams(next, { replace: true })
    }
  }

  const figures = useMemo((): Figure[] => {
    const since = data?.activeSince
    const score = data?.averageScore
    return [
      { label: t`Titles`, value: data?.workCount ?? '' },
      {
        label: t`In library`,
        value: data?.inLibrary ?? '',
        share: { value: data?.inLibrary ?? 0, total: data?.workCount ?? 0 },
      },
      { label: t`Active since`, value: since != null ? String(since) : '-', zero: since == null },
      { label: t`Average score`, value: score != null ? formatFixedDecimal(score / 10, 1) : '-', zero: score == null },
    ]
  }, [data, t])

  const items = data?.items ?? []
  const canLoadMore =
    items.length >= PAGE_SIZE * (isPlaceholderData ? pages - 1 : pages) && items.length < MAX_WORKS
  const loadingMore = canLoadMore && isFetching && items.length < PAGE_SIZE * pages
  const hasMore = canLoadMore && !isFetching && !isPlaceholderData

  const [sentinel, setSentinel] = useState<HTMLDivElement | null>(null)
  useEffect(() => {
    if (!sentinel || !hasMore) return
    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some((e) => e.isIntersecting)) setPages((p) => p + 1)
      },
      { root: pageScroller(), rootMargin: '0px 0px 600px 0px' },
    )
    observer.observe(sentinel)
    return () => observer.disconnect()
  }, [sentinel, hasMore, setPages, items.length])

  if (decoded.length === 0) {
    return (
      <SurfaceFrame width="full" pageStyle="editorial">
        {backLink}
        <PageHeader title={t`Creator`} />
        <EmptyState
          art="missing"
          title={t`Not a valid creator name`}
          description={t`This link is missing the creator's name.`}
          actionLabel={t`Back to Discover`}
          actionTo="/discover"
        />
      </SurfaceFrame>
    )
  }

  if (error) {
    const notFound = error instanceof ApiError && error.status === 404
    return (
      <SurfaceFrame width="full" pageStyle="editorial">
        {backLink}
        <PageHeader title={decoded} />
        {notFound ? (
          <EmptyState
            art="missing"
            title={t`No such creator`}
            description={t`Nobody by that name is credited in the local MangaBaka database.`}
            actionLabel={t`Back to Discover`}
            actionTo="/discover"
          />
        ) : (
          <EmptyState
            title={t`Failed to load this creator`}
            description={<ErrorMessage error={error} />}
            actionLabel={t`Retry`}
            onAction={() => void refetch()}
          />
        )}
      </SurfaceFrame>
    )
  }

  // Named for Lingui: a member access would extract as an unlabelled {0}.
  const workCount = data?.workCount ?? 0
  const shownCount = items.length
  // Applied filters keep their bar, or there would be no way to take them off.
  // Until the count is here, a publisher is taken to have many works and a person few.
  const isPublisher = roleKey === 'studio' || roleKey === 'publisher'
  const showFilters =
    (data ? data.workCount >= MIN_WORKS_TO_FILTER : isPublisher) || appliedCount > 0 || catalogue.isCustomized
  // What the list is in, which is not always what was asked for: without the index it stays by popularity.
  const shownSort = (isPlaceholderData ? undefined : data?.sort) ?? sort ?? data?.sort ?? (isPublisher ? 'newest' : 'popular')

  const followAction: HeaderAction = {
    id: 'follow',
    label: follow.following ? t`Following` : t`Follow`,
    icon: follow.following ? IconBellCheck : IconBell,
    phone: 'button',
    variant: follow.following ? 'light' : 'default',
    loading: follow.pending,
    disabled: !data || !follow.ready,
    onClick: follow.toggle,
    title: !data
      ? undefined
      : follow.following
        ? t`Stop showing their new titles on Home and Discover`
        : t`Show their newest titles in a rail on Home and Discover`,
  }

  return (
    <SurfaceFrame width="full" pageStyle="editorial" data-page-bar="wide">
      <PageBar
        title={data?.name ?? decoded}
        watch={header}
        meta={data && <Plural value={workCount} one="# work" other="# works" />}
        actions={<HeaderActionButton action={followAction} size="xs" />}
      />
      {backLink}
      <PageHeader
        ref={header}
        title={data?.name ?? decoded}
        // The roles sit with the name they describe; beside Follow they read as more buttons.
        description={
          data ? (
            <span className="creator-header-meta">
              {data.roles.map((r) => {
                // Opened for one of several roles, the grid lists only that role's works.
                const scoped = r === roleKey && data.roles.length > 1
                return (
                  <TagChip key={r} size="sm" active={scoped || undefined} aria-current={scoped || undefined}>
                    {renderLabel(CREDIT_ROLE_LABELS[r] ?? r)}
                    {scoped && ' '}
                    {scoped && <VisuallyHidden>{t`(works listed below)`}</VisuallyHidden>}
                  </TagChip>
                )
              })}
            </span>
          ) : (
            // An unseen chip keeps the roles' line, so the figures below do not drop when they land.
            <span className="creator-header-meta" aria-hidden style={{ visibility: 'hidden' }}>
              <TagChip size="sm">{'\u00a0'}</TagChip>
            </span>
          )
        }
        items={[followAction]}
      />

      <FigureStrip className="creator-figures" figures={figures} loading={!data} />

      {showFilters ? (
        <CatalogueFilterBar
          slots={filterSlots}
          isCustomized={catalogue.isCustomized || appliedCount > 0}
          onReset={() => {
            catalogue.reset()
            setApplied({})
          }}
          saved={
            <PresetMenu
              compact
              current={catalogue.build}
              onLoad={(f) => {
                catalogue.hydrate(f)
                setApplied(f)
                setPages(1)
              }}
            />
          }
          end={
            <>
              <SortControl value={shownSort} options={sortOptions} onChange={setSort} />
              <ViewPrefsControls prefs={prefs} />
            </>
          }
        />
      ) : (
        <ListToolbar
          label={t`Sort and view`}
          className="list-toolbar-spaced"
          sort={<SortControl value={shownSort} options={sortOptions} onChange={setSort} />}
          view={<ViewPrefsControls prefs={prefs} />}
        />
      )}

      {isFetching && !data && (
        <PosterSkeletons density={prefs.density} viewMode={prefs.viewMode} />
      )}

      {data && items.length === 0 && (
        <EmptyState
          title={appliedCount > 0 ? t`No matches` : t`Nothing to show`}
          description={
            appliedCount > 0
              ? undefined
              : t`Nothing of theirs is in the searchable part of the catalogue.`
          }
        />
      )}

      {items.length > 0 && (
        <div
          className="filter-results"
          data-stale={(!loadingMore && isPlaceholderData) || undefined}
        >
          <Results items={items} prefs={prefs} seriesIdFor={seriesIdFor} onOpen={setDetailItem} savedFrom={savedFrom} />
          {loadingMore && <NextPageSkeleton density={prefs.density} viewMode={prefs.viewMode} />}
          {hasMore && <div ref={setSentinel} className="recommended-stream-sentinel" aria-hidden />}
        </div>
      )}

      {appliedCount > 0 && data && items.length > 0 && items.length < data.workCount && !canLoadMore && (
        <Callout tone="neutral" mt="md">
          <Text size="sm">
            {plural(workCount, {
              one: `Showing ${shownCount} of # title. Filters and the catalogue's own coverage both narrow this: only rated, non-novel entries are searchable.`,
              other: `Showing ${shownCount} of # titles. Filters and the catalogue's own coverage both narrow this: only rated, non-novel entries are searchable.`,
            })}
          </Text>
        </Callout>
      )}

      <LazyDiscoverDetailModal
        item={detailItem}
        inLibrarySeriesId={detailItem ? seriesIdFor(detailItem) : null}
        rootFolders={rootFolders}
        onClose={closeDetail}
        savedFrom={savedFrom}
      />
    </SurfaceFrame>
  )
}

import { useEffect, useMemo, useState } from 'react'
import { Link, useParams, useSearchParams } from 'react-router-dom'
import { Button, Group, Text, VisuallyHidden } from '@mantine/core'
import { IconArrowLeft, IconBell, IconBellCheck } from '../lib/icons'
import { useLingui } from '@lingui/react/macro'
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
import { useBrowseSortOptions, useCatalogueFilters, useLiveApply } from '../components/CatalogueFilters'
import { Results } from '../components/CatalogueBrowser'
import { NextPageSkeleton, PosterSkeletons } from '../components/PosterSkeletons'
import type { ShortlistSource } from '../api/shortlist'
import { CREDIT_ROLE_LABELS } from '../components/CreditPicker'
import { PresetMenu } from '../components/DiscoverPresets'
import { SortControl } from '../components/ListControls'
import { LazyDiscoverDetailModal } from '../components/discover/LazyDiscoverDetailModal'
import { EmptyState } from '../components/ui/EmptyState'
import { PageHeader } from '../components/ui/PageHeader'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { TagChip } from '../components/ui/TagChip'
import { useViewPrefs, ViewPrefsControls } from '../components/ui/viewPrefs'
import { useDocumentTitle } from '../lib/documentTitle'
import { useBackTarget, usePageLabel } from '../lib/navHistory'
import { usePageState, useUnchangedSinceMount } from '../lib/pageState'
import { useLabel } from '../i18n-context'
import { ErrorMessage } from '../components/ErrorMessage'
import { FigureStrip, type Figure } from '../components/ui/FigureStrip'
import { formatFixedDecimal } from '../format'
import { Callout } from '../components/ui/Callout'
import { pageScroller } from '../lib/pageScroll'

const PAGE_SIZE = 60
const DISCOVER_FALLBACK = { to: '/discover', label: msg`Discover` }
const MAX_WORKS = 600

export default function CreatorPage() {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const sortOptions = useBrowseSortOptions()
  const { name = '' } = useParams()
  const [searchParams, setSearchParams] = useSearchParams()
  const role = searchParams.get('role')
  const roleKey = role?.trim().toLowerCase() || null
  const openId = searchParams.get('open')
  // React Router already decodes path params; re-decoding throws on names with literal '%'.
  const decoded = name.trim()

  usePageLabel(decoded)
  useDocumentTitle(decoded)
  const back = useBackTarget(DISCOVER_FALLBACK)
  const backLink = (
    <Text component={Link} to={back.to} onClick={back.onClick} className="page-back-link" mb="sm" size="sm" fw={600}>
      <IconArrowLeft size={16} />
      {renderLabel(back.label)}
    </Text>
  )

  const prefs = useViewPrefs('discover')
  const scope = `creator:${decoded}:${role ?? ''}`
  const catalogue = useCatalogueFilters(undefined, scope)
  const [applied, setApplied] = usePageState<RecommendationFilters>(`${scope}:applied`, {})
  const [sort, setSort] = usePageState<BrowseSort>(`${scope}:sort`, 'popular')
  const [pages, setPages] = usePageState(`${scope}:pages`, 1)
  useLiveApply(catalogue.build, setApplied)
  const filterSlots = useCatalogueFilterSlots(catalogue.controls, { creators: true })

  const filtersAsMounted = useUnchangedSinceMount([applied])
  useEffect(() => {
    if (!filtersAsMounted) setPages(1)
  }, [filtersAsMounted, applied, setPages])

  const [detailItem, setDetailItem] = useState<RecommendationItem | null>(null)
  const savedFrom = useMemo<ShortlistSource>(() => ({ savedFrom: 'creator', savedFromDetail: decoded }), [decoded])

  // Navigating between creators reuses this route instance; clear any open modal from the previous creator.
  const sameCreator = useUnchangedSinceMount([decoded, role])
  useEffect(() => {
    if (!sameCreator) setDetailItem(null)
  }, [sameCreator, decoded, role])

  const appliedCount = Object.keys(applied).length
  const request = useMemo(
    () => ({
      name: decoded,
      role,
      filters: appliedCount > 0 ? applied : undefined,
      sort,
      limit: Math.min(MAX_WORKS, PAGE_SIZE * pages),
    }),
    [decoded, role, applied, appliedCount, sort, pages],
  )

  const { data, isFetching, isPlaceholderData, error, refetch } = useCreator(decoded.length > 0 ? request : null)
  const followRole = roleKey === 'author' || roleKey === 'artist' || roleKey === 'studio' ? roleKey : null
  const followCredit: CatalogueCredit | null = data ? { name: data.name, role: followRole } : null
  const follow = useFollowToggle(followCredit)
  const { data: rootFolders } = useRootFolders()
  const seriesIdFor = useSeriesIdLookup()

  useEffect(() => {
    if (openId && /^\d+$/.test(openId)) setDetailItem(recommendationStub(openId))
  }, [openId])

  const closeDetail = () => {
    setDetailItem(null)
    if (!openId) return
    const next = new URLSearchParams(searchParams)
    next.delete('open')
    setSearchParams(next, { replace: true })
  }

  // Header figures need all works; reuse the page response if unfiltered & complete, else fetch an unfiltered overview.
  const pageCoversAll = appliedCount === 0 && data != null && !isPlaceholderData && data.items.length < request.limit
  const overviewRequest = useMemo(
    () => (decoded.length > 0 ? { name: decoded, role, sort: 'popular' as BrowseSort, limit: MAX_WORKS } : null),
    [decoded, role],
  )
  const { data: overview, isError: overviewFailed } = useCreator(pageCoversAll || data == null ? null : overviewRequest)
  const works = pageCoversAll ? data.items : overview && overview.items.length < MAX_WORKS ? overview.items : null
  const figuresLoading = !data || (!pageCoversAll && overviewRequest != null && overview === undefined && !overviewFailed)
  const figures = useMemo(() => {
    if (!data || figuresLoading) {
      const labels = [t`Titles`]
      if (!data || data.workCount < MAX_WORKS) labels.push(t`In library`)
      if (!data || data.items.some((w) => w.year != null && w.year > 0)) labels.push(t`Active since`)
      if (!data || data.items.some((w) => w.rating != null)) labels.push(t`Average score`)
      if (data && data.workCount >= MAX_WORKS) labels.splice(1)
      return labels.map((label): Figure => ({ label, value: '' }))
    }
    const list: Figure[] = [{ label: t`Titles`, value: data.workCount }]
    if (!works) return list
    list.push({ label: t`In library`, value: works.filter((w) => seriesIdFor(w) != null).length })
    const years = works.map((w) => w.year).filter((y): y is number => y != null && y > 0)
    if (years.length > 0) list.push({ label: t`Active since`, value: String(Math.min(...years)) })
    const ratings = works.map((w) => w.rating).filter((r): r is number => r != null)
    if (ratings.length > 0) {
      const mean = ratings.reduce((a, b) => a + b, 0) / ratings.length
      list.push({ label: t`Average score`, value: formatFixedDecimal(mean / 10, 1) })
    }
    return list
  }, [data, works, figuresLoading, seriesIdFor, t])

  const items = data?.items ?? []
  const canLoadMore = items.length >= PAGE_SIZE * (isPlaceholderData ? pages - 1 : pages) && items.length < MAX_WORKS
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

  if (decoded.length === 0 || error) {
    const notFound = error instanceof ApiError && error.status === 404
    return (
      <SurfaceFrame width="full" pageStyle="editorial">
        {backLink}
        <PageHeader title={decoded || t`Creator`} />
        {decoded.length === 0 ? (
          <EmptyState
            art="missing"
            title={t`Not a valid creator name`}
            description={t`This link is missing the creator's name.`}
            actionLabel={t`Back to Discover`}
            actionTo="/discover"
          />
        ) : notFound ? (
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

  // Named for Lingui so plural() extracts named placeholders instead of {0}.
  const workCount = data?.workCount ?? 0
  const shownCount = items.length
  const following = Boolean(data && follow.following)

  return (
    <SurfaceFrame width="full" pageStyle="editorial">
      {backLink}
      <PageHeader
        title={data?.name ?? decoded}
        description={
          data ? (
            <span className="creator-header-meta">
              {data.roles.map((r) => {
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
            <span className="creator-header-meta" aria-hidden style={{ visibility: 'hidden' }}>
              <TagChip size="sm">{'\u00a0'}</TagChip>
            </span>
          )
        }
        actions={
          <Button
            variant={following ? 'light' : 'default'}
            leftSection={following ? <IconBellCheck size={16} /> : <IconBell size={16} />}
            loading={Boolean(data && follow.pending)}
            disabled={!data || !follow.ready}
            onClick={data ? follow.toggle : undefined}
            title={
              data
                ? follow.following
                  ? t`Stop showing their new titles on Home and Discover`
                  : t`Show their newest titles in a rail on Home and Discover`
                : undefined
            }
          >
            {following ? t`Following` : t`Follow`}
          </Button>
        }
      />

      <FigureStrip className="creator-figures" figures={figures} loading={figuresLoading} />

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
      />
      <Group gap="xs" mb="md" justify="flex-end">
        <SortControl value={sort} options={sortOptions} onChange={setSort} />
        <ViewPrefsControls prefs={prefs} />
      </Group>

      {isFetching && !data && <PosterSkeletons density={prefs.density} viewMode={prefs.viewMode} />}

      {data && items.length === 0 && (
        <EmptyState
          title={appliedCount > 0 ? t`No matches` : t`Nothing to show`}
          description={appliedCount > 0 ? undefined : t`Nothing of theirs is in the searchable part of the catalogue.`}
        />
      )}

      {items.length > 0 && (
        <div className="filter-results" data-stale={(!loadingMore && isPlaceholderData) || undefined}>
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

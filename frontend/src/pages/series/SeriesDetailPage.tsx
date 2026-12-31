import { startTransition, useEffect, useMemo, useRef, useState } from 'react'
import { Link, useParams } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import { Button, Tabs, VisuallyHidden } from '@mantine/core'
import { useSeriesPageBundle } from '../../api/bundles'
import { ApiError, isOfflineUnavailable } from '../../api/client'
import { ErrorMessage } from '../../components/ErrorMessage'
import type { HandedCover } from '../../components/series/HeroPoster'
import { ReadBar, SwapText } from '../../components/series/ReadMove'
import { SeriesHeroSkeleton } from '../../components/series/SeriesHero'
import { EmptyState } from '../../components/ui/EmptyState'
import { PageBar } from '../../components/ui/PageBar'
import { SurfaceFrame } from '../../components/ui/SurfaceFrame'
import { TabStage } from '../../components/ui/TabStage'
import { Thumb } from '../../components/ui/Thumb'
import { IconArrowLeft, IconBook, IconSearch } from '../../lib/icons'
import { useShownInline } from '../../lib/inlineErrors'
import { useCoverTint } from '../../lib/coverTint'
import { coverInAir, handedCover } from '../../lib/pageTransition'
import { ChaptersTab } from './ChaptersTab'
import { DetailsTab } from './DetailsTab'
import { FilesTab } from './FilesTab'
import { SeriesAfterThis, SeriesHeader, SeriesNotices } from './SeriesHeader'
import { SeriesWindows } from './SeriesWindows'
import { useArrival } from './useArrival'
import { useChaptersTab } from './useChaptersTab'
import { useDetails } from './useDetails'
import { useLucky } from './useLucky'
import { useSeriesActions } from './useSeriesActions'
import { useSeriesPaletteActions } from './useSeriesPaletteActions'
import { useSeriesPage } from './useSeriesPage'
import { useSeriesRating } from './useSeriesRating'
import { useSeriesWindows } from './useSeriesWindows'

// The route is not keyed by id, so everything below (scan watcher, selection, filters, the sources
// card's seen-scout marker) would otherwise carry over when navigating from one series to another.
export default function SeriesDetailPage() {
  const { id } = useParams()
  return <SeriesArrival key={id} id={id} />
}

/**
 * Opened from a cover, the page is first drawn as its skeleton with that cover and title in it, which
 * takes a slow device a tenth of the whole page's time and gives the flying cover its place to land.
 * Both are drawn in one element, which the page change is still fading in when the page replaces the skeleton.
 */
function SeriesArrival({ id }: { id: string | undefined }) {
  const [handed] = useState(() => handedCover(id))
  const [whole, setWhole] = useState(!handed)
  const [flying] = useState(() => coverInAir(id))
  useCoverTint(handed?.src, flying)
  // Asked here already, so the first draw doesn't hold the data back.
  useSeriesPageBundle(Number(id))
  useEffect(() => {
    if (handed) startTransition(() => setWhole(true))
  }, [handed])
  return <div>{whole ? <SeriesDetailBody handed={handed} /> : <SeriesWaiting handed={handed} />}</div>
}

function SeriesWaiting({ handed }: { handed: HandedCover | null }) {
  const box = useRef<HTMLDivElement>(null)
  const tabRow = useMemo(
    () => ({
      get current() {
        return box.current?.querySelector<HTMLElement>('.series-hero-tabs') ?? null
      },
    }),
    [],
  )
  return (
    <SurfaceFrame width="full" pageStyle="editorial" className="series-page" data-page-bar>
      <div ref={box}>
        <SeriesHeroSkeleton handed={handed} />
      </div>
      {handed?.title && (
        <PageBar title={handed.title} cover={<Thumb src={handed.src} size="sm" />} watch={tabRow} />
      )}
    </SurfaceFrame>
  )
}

function SeriesDetailBody({ handed }: { handed: HandedCover | null }) {
  const { t } = useLingui()
  const page = useSeriesPage()
  const windows = useSeriesWindows()
  const rating = useSeriesRating(page)
  const actions = useSeriesActions(page, windows)
  useSeriesPaletteActions(page.series, page.canEditMetadata)
  const details = useDetails(page)
  const chapters = useChaptersTab(page, windows)
  const {
    seriesId,
    isLoading,
    series,
    seriesError,
    refetchSeries,
    id,
    can,
    tab,
    changeTab,
    filesSummary,
    reading,
  } = page
  const { lucky, luckyPill } = useLucky(seriesId)
  const tabRow = useRef<HTMLDivElement>(null)
  const tabStage = useRef<HTMLDivElement>(null)
  const surface = useArrival(handed !== null, !isLoading && series !== undefined)
  // Anything but a clear no from the server says nothing about whether the series is there.
  const loadFailed = !series && seriesError !== null && !(seriesError instanceof ApiError && seriesError.status < 500)
  useShownInline(seriesError, loadFailed)

  if (isLoading) {
    return (
        <>
          <SeriesWaiting handed={handed} />
          {luckyPill}
        </>
    )
  }

  // Offline the series is not gone, this device just holds no copy of its page.
  if (!series && isOfflineUnavailable(seriesError)) {
    return (
        <SurfaceFrame width="full" pageStyle="editorial">
          <EmptyState
              art="offline"
              headingOrder={1}
              title={t`Not available offline`}
              description={t`This series isn't saved on this device. It opens again as soon as Maki can reach the server.`}
              actionLabel={t`Back to library`}
              actionTo="/library"
              actionIcon={<IconArrowLeft size={16} />}
          />
        </SurfaceFrame>
    )
  }

  if (loadFailed) {
    return (
        <SurfaceFrame width="full" pageStyle="editorial">
          <EmptyState
              art="offline"
              headingOrder={1}
              title={t`Couldn't load this series`}
              description={<ErrorMessage error={seriesError} />}
              actionLabel={t`Retry`}
              onAction={() => void refetchSeries()}
              secondaryActionLabel={t`Back to library`}
              secondaryActionTo="/library"
              secondaryActionIcon={<IconArrowLeft size={16} />}
          />
        </SurfaceFrame>
    )
  }

  if (!series) {
    return (
        <SurfaceFrame width="full" pageStyle="editorial">
          <EmptyState
              art="missing"
              headingOrder={1}
              code={`#${id}`}
              title={t`Series not found`}
              actionLabel={t`Back to library`}
              actionTo="/library"
              actionIcon={<IconArrowLeft size={16} />}
              secondaryActionLabel={can('AddSeries') ? t`Search MangaBaka` : undefined}
              secondaryActionTo="/add"
              secondaryActionIcon={<IconSearch size={16} />}
          />
        </SurfaceFrame>
    )
  }

  return (
    <SurfaceFrame width="full" pageStyle="editorial" className="series-page" data-page-bar>
      <Tabs
          ref={surface}
          className="series-detail-surface"
          data-tab={tab}
          value={tab}
          onChange={changeTab}
          variant="unstyled"
          classNames={{ list: 'series-tabs page-tabs', tab: 'series-tab' }}
      >
        <SeriesHeader
            page={page}
            series={series}
            windows={windows}
            actions={actions}
            rating={rating}
            handed={handed}
            tabRow={tabRow}
            onShowChapter={chapters.place.showChapterInTable}
            onShowMissing={chapters.place.showFilteredInTable}
        />

        <PageBar
          title={series.displayTitle}
          cover={<Thumb src={series.coverUrl} size="sm" />}
          tabs={[
            { value: 'details', label: t`Details` },
            { value: 'chapters', label: t`Chapters`, count: series.knownChapterCount },
            { value: 'files', label: t`Files`, count: filesSummary?.count },
          ]}
          value={tab}
          onChange={changeTab}
          watch={tabRow}
          content={tabStage}
          meta={
            reading.read !== null && (
              <>
                <VisuallyHidden>
                  <Trans>Read</Trans>
                </VisuallyHidden>
                <SwapText old={reading.from === null ? null : `${reading.from} / ${reading.readable}`}>
                  <span>
                    {reading.read} / {reading.readable}
                  </span>
                </SwapText>
                <ReadBar value={reading.read} max={reading.readable} from={reading.from} className="page-bar-progress" />
              </>
            )
          }
          actions={
            reading.ending?.state === 'finished' && reading.stage >= 2 ? (
              series.chapterFileCount > 0 && (
                <Button size="xs" leftSection={<IconBook size={16} />} loading={actions.startingAgain} onClick={actions.readAgain}>
                  <Trans>Read again</Trans>
                </Button>
              )
            ) : reading.continueAt && (
              <Button
                component={Link}
                to={`/read/${reading.continueAt.chapterId}`}
                onClick={actions.openNext}
                size="xs"
                leftSection={<IconBook size={16} />}
                aria-label={reading.readName}
              >
                <span className="page-bar-full">
                  <SwapText old={reading.was && reading.was.readName !== reading.readName ? reading.was.readName : null} late>
                    {reading.readName}
                  </SwapText>
                </span>
                <span className="page-bar-short">
                  <SwapText old={reading.was && reading.was.readName !== reading.readName ? reading.was.nextChapter : null} late>
                    {reading.nextChapter ?? reading.readName}
                  </SwapText>
                </span>
              </Button>
            )
          }
        />

        <div className="series-tab-stage" ref={tabStage}>
          <SeriesNotices page={page} series={series} windows={windows} actions={actions} rating={rating} />

          <TabStage panel value={tab} bodyClassName="series-body">
            {tab === 'details' ? (
              <>
                <SeriesAfterThis page={page} series={series} actions={actions} />
                <DetailsTab
                    page={page}
                    series={series}
                    windows={windows}
                    details={details}
                    setChapterFilterPreference={chapters.list.setChapterFilterPreference}
                />
              </>
            ) : tab === 'chapters' ? (
              <ChaptersTab
                  page={page}
                  series={series}
                  windows={windows}
                  seriesActions={actions}
                  chapters={chapters}
                  lucky={lucky}
              />
            ) : (
              <FilesTab page={page} windows={windows} />
            )}
          </TabStage>
        </div>

        <SeriesWindows page={page} series={series} windows={windows} actions={actions} />
      </Tabs>
      {luckyPill}
    </SurfaceFrame>
  )
}

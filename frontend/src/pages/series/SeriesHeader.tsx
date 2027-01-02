import { type RefObject, Suspense, useLayoutEffect, useRef, useState } from 'react'
import { Link } from 'react-router-dom'
import type { MessageDescriptor } from '@lingui/core'
import { msg, plural, t as staticT } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { Box, Button, Skeleton, Tabs } from '@mantine/core'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'
import { useMediaQuery } from '@mantine/hooks'
import { useQueryClient } from '@tanstack/react-query'
import { api, ApiError } from '../../api/client'
import {
  useDismissArchiveHint,
  useDismissCompleteHint,
  useDismissRateHint,
  useRefreshMetadata,
  useRescanSeries,
  useSetIncognito,
  useSetMonitorMode,
  useSetReadFileCleanup,
  useSetSeriesNotificationMode,
  useSetSeriesPageConversion,
  useSetSeriesPrepareAhead,
  useSetUpgradeProfile,
} from '../../api/hooks'
import { noteCountsKey } from '../../api/notes'
import type { ChapterDto, SeriesDto } from '../../api/types'
import { isVolumeSearchStarted, useRunUpgradeScan, useVolumeSearch, volumeSearchResultText } from '../../api/upgrades'
import { LazyBoundary, notifyLazyLoadFailed } from '../../components/LazyOverlay'
import { AfterThisPanel } from '../../components/series/AfterThisPanel'
import { ArchivedBanner } from '../../components/series/ArchivedBanner'
import { ArchiveHint } from '../../components/series/ArchiveHint'
import { CompleteHint } from '../../components/series/CompleteHint'
import { HoverTooltip } from '../../components/series/HoverTooltip'
import { RateHint } from '../../components/series/RateHint'
import { RatingCheckpointPrompt } from '../../components/series/RatingCheckpointPrompt'
import { RatingPanelOpener } from '../../components/series/RatingPanelOpener'
import { SwapText } from '../../components/series/ReadMove'
import type { SeriesActionsMenuProps } from '../../components/series/SeriesActionsMenu'
import type { HandedCover } from '../../components/series/HeroPoster'
import { SeriesHero } from '../../components/series/SeriesHero'
import { LastPagesPanel, LastPagesSegment } from '../../components/series/SeriesLastPages'
import { SeriesPausedButton, SeriesPauseMenuItem } from '../../components/series/SeriesQueuePause'
import { ReadingFootLine } from '../../components/series/SeriesReadingPanel'
import { SeriesTorrentDownloads } from '../../components/series/SeriesTorrentDownloads'
import { useRowFold } from '../../components/series/useRowFold'
import { useIncognitoOptions } from '../../components/ui/incognito'
import { Menu } from '../../components/ui/Menu'
import { OverflowButton } from '../../components/ui/OverflowButton'
import { useSeriesNotificationOptions } from '../../components/ui/seriesNotifications'
import { useLabel } from '../../i18n-context'
import { isProvisional, ratesProvisionally, shownRating } from '../../lib/rating'
import { retryableLazy, useLoaded } from '../../lib/retryableLazy'
import { IconBook, IconChevronDown, IconDownload, IconSearch, IconSend, IconStar } from '../../lib/icons'
import { saveUnreadOffline } from '../../pwa/offlineChapters'
import { LazySeriesFilesSection, notify, TOOLTIP_EVENTS } from './shared'
import type { SeriesActions } from './useSeriesActions'
import type { SeriesPage } from './useSeriesPage'
import type { SeriesRating } from './useSeriesRating'
import type { SeriesWindowsState } from './useSeriesWindows'

const LazySeriesActionsMenuContent = retryableLazy(() =>
  import('../../components/series/SeriesActionsMenu').then((m) => ({ default: m.SeriesActionsMenuContent })),
)

/** Keeps the menu target and dropdown mounted for ARIA and focus return, loading the items on first open. */
export function SeriesActionsMenuButton(props: SeriesActionsMenuProps) {
  const [wanted, setWanted] = useState(false)
  const [loaded, failed] = useLoaded(LazySeriesActionsMenuContent, wanted)
  const [attempt, setAttempt] = useState(0)
  const opened = wanted && loaded

  return (
    <Menu
      sheetTitle={props.title}
      position="bottom-end"
      width={304}
      withinPortal
      shadow="md"
      opened={opened}
      onChange={(next) => {
        if (next) LazySeriesActionsMenuContent.preload()
        setWanted(next)
      }}
      middlewares={{ flip: { fallbackStrategy: 'bestFit' }, shift: true, size: { padding: 8 } }}
      classNames={{ dropdown: 'series-actions menu-dropdown-scroll' }}
    >
      <Menu.Target>
        <OverflowButton
          size={42}
          radius="md"
          style={{
            background: 'color-mix(in srgb, var(--app-bg) 45%, transparent)',
            border: '1px solid var(--border-strong)',
          }}
          onPointerEnter={LazySeriesActionsMenuContent.preload}
          onFocus={LazySeriesActionsMenuContent.preload}
          onKeyDown={(event) => {
            if (event.key === 'Escape' && wanted && !loaded) {
              event.preventDefault()
              event.stopPropagation()
              setWanted(false)
            }
          }}
        />
      </Menu.Target>

      <Menu.Dropdown>
        {loaded && (
          <LazyBoundary
            key={attempt}
            onError={() => {
              failed()
              setWanted(false)
              setAttempt((n) => n + 1)
              notifyLazyLoadFailed()
            }}
          >
            <Suspense fallback={null}>
              <LazySeriesActionsMenuContent {...props} opened={opened} onClose={() => setWanted(false)} />
            </Suspense>
          </LazyBoundary>
        )}
      </Menu.Dropdown>
    </Menu>
  )
}

/**
 * Mirrors the monitor-mode Select's own labels, for the toast after a change.
 *
 * Descriptors, not strings: this table is built once when the module loads, so a rendered string
 * here would be stuck in whichever language was active at that moment. Render with `useLabel()`.
 */
const MONITOR_MODE_LABELS: Record<string, MessageDescriptor> = {
  All: msg`all chapters`,
  MainOnly: msg`main (no specials)`,
  Smart: msg`smart`,
  None: msg`none`,
}

/** The hero with every action on the series, and the tabs at its foot. */
export function SeriesHeader({
  page,
  series,
  windows,
  actions,
  rating,
  handed,
  tabRow,
  onShowChapter,
  onShowMissing,
}: {
  page: SeriesPage
  series: SeriesDto
  windows: SeriesWindowsState
  actions: SeriesActions
  rating: SeriesRating
  /** What the page before this one showed of the series, until the real cover is there. */
  handed: HandedCover | null
  tabRow: RefObject<HTMLDivElement | null>
  onShowChapter: (chapterId: number | null) => void
  onShowMissing: (filter: 'missing' | 'fileMissing') => void
}) {
  const renderLabel = useLabel()
  const incognitoOptions = useIncognitoOptions()
  const notificationOptions = useSeriesNotificationOptions()
  const { t, i18n } = useLingui()
  const queryClient = useQueryClient()
  const {
    missingWanted,
    reading,
    allWantedOnDisk,
    lastPages,
    seriesId,
    pageBundlePending,
    highestReadChapter,
    tab,
    fileMissingFilterCount,
    readingStats,
    bundleReady,
    settled,
    canDownload,
    archivedReason,
    archived,
    upgradeProfiles,
    can,
    conversionHistory,
    canEditMetadata,
    canDelete,
    scanning,
    canArchive,
    hasGroupSource,
    canSaveOffline,
    offlineSaved,
    filesSummary,
  } = page
  const {
    changeReadingStatus,
    searchMissing,
    downloadNext,
    requestQueueAllWanted,
    queueNext,
    refresh,
    openArchiveDialog,
    restoreFromMenu,
    readAgain,
    startingAgain,
    stopReadingAgain,
    openNext,
  } = actions
  const { submitRating, keepRating } = rating
  const { continueAt, nextChapter, readName, was } = reading
  // The buttons of a finished series come with the panel's rows.
  const finished = reading.ending?.state === 'finished' && reading.stage >= 2
  const refreshMetadata = useRefreshMetadata()
  const rescan = useRescanSeries()
  const setMonitorMode = useSetMonitorMode()
  const setUpgradeProfile = useSetUpgradeProfile()
  const setReadFileCleanup = useSetReadFileCleanup()
  const setSeriesPageConversion = useSetSeriesPageConversion()
  const runUpgradeScan = useRunUpgradeScan()
  const runVolumeSearch = useVolumeSearch()
  const setIncognito = useSetIncognito()
  const setNotificationMode = useSetSeriesNotificationMode()
  const setPrepareAhead = useSetSeriesPrepareAhead()
  // The action row folds its labels to stay on one line. A phone has a layout of its own for it.
  const foldsActions = useMediaQuery('(min-width: 48em)') ?? false
  // Folds in this order until the row fits: Search releases to its icon, "Download 9 wanted" to
  // "9 wanted", the Read button to its chapter, then the download count alone. Each folded label
  // keeps its full name as a tooltip and accessible name.
  const actionRow = useRef<HTMLDivElement>(null)
  const downloadName = missingWanted > 0 ? t`Download ${missingWanted} wanted` : t`Download all wanted`
  const fold = useRowFold(
    actionRow,
    4,
    `${nextChapter}|${continueAt?.page ?? -1}|${missingWanted}|${allWantedOnDisk}|${lastPages.available}|${finished}|${settled}|${i18n.locale}`,
    foldsActions,
  )
  // The buttons come in over the placeholders that held their row.
  const waited = useRef(!settled)
  useLayoutEffect(() => {
    if (!settled) return
    if (waited.current) actionRow.current?.animate([{ opacity: 0 }, { opacity: 1 }], { duration: pacedMs(DUR.base), easing: EASE_MOVE_CSS })
    waited.current = false
  }, [settled])

  const scanSeriesForUpgrades = () =>
    runUpgradeScan.mutate(seriesId, {
      onSuccess: () => {
        notify.ok(staticT`Scan started`)
      },
      onError: (error) => {
        notify.err(
            error instanceof ApiError && error.status === 409
                ? staticT`A scan is already running`
                : staticT`Couldn't start the scan`,
        )
      },
    })
  const searchSeriesVolumes = () =>
    runVolumeSearch.mutate(seriesId, {
      onSuccess: (result) => {
        notify.ok(isVolumeSearchStarted(result) ? staticT`Volume search started` : volumeSearchResultText(renderLabel, result))
      },
      onError: (error) => {
        notify.err(
            error instanceof ApiError && error.status === 409
                ? staticT`A scan is already running`
                : staticT`Couldn't start the volume search`,
        )
      },
    })

  const prefetchChaptersTab = () => {
    void queryClient.prefetchQuery({
      queryKey: ['chapters', seriesId],
      queryFn: () => api<ChapterDto[]>(`/chapter?seriesId=${seriesId}`),
      staleTime: 60_000,
    })
    void queryClient.prefetchQuery({
      queryKey: ['reader-progress', seriesId],
      queryFn: () => api(`/reader/series/${seriesId}/progress`),
      staleTime: 60_000,
    })
    void queryClient.prefetchQuery({
      queryKey: noteCountsKey(seriesId),
      queryFn: () => api(`/series/${seriesId}/notes/counts`),
      staleTime: 60_000,
    })
  }

  return (
    <SeriesHero
        series={series}
        handed={handed}
        actionsRef={actionRow}
        bundlePending={pageBundlePending}
        reading={reading}
        map={{ continueAt, onShowChapter }}
        onShowMissing={onShowMissing}
        strip={
          lastPages.available && continueAt
            ? {
                id: lastPages.stripId,
                open: lastPages.open,
                onClose: lastPages.close,
                content: <LastPagesPanel state={lastPages} seriesId={seriesId} next={nextChapter} />,
              }
            : undefined
        }
        onRate={submitRating}
        onSetReadingStatus={(status) => changeReadingStatus(seriesId, status)}
        onFinalize={keepRating}
        readUpTo={highestReadChapter}
        nextChapter={nextChapter}
        noFileCount={tab === 'chapters' ? 0 : fileMissingFilterCount}
        progressFoot={
          <ReadingFootLine
              firstReadAt={readingStats?.firstReadAt ?? null}
              finishedAt={reading.foot.finishedAt}
              estimate={reading.foot.estimate}
          />
        }
        actions={!settled ? (
          <>
            <Skeleton className="hero-read" h={42} w={foldsActions ? 236 : undefined} radius="var(--radius-control)" />
            <Skeleton h={42} w={foldsActions ? 214 : undefined} radius="var(--radius-control)" />
          </>
        ) : (
          <>
            {finished ? (
              <>
                {series.chapterFileCount > 0 && (
                  <Button size="md" radius="md" className="hero-read" leftSection={<IconBook size={18} />} loading={startingAgain} onClick={readAgain}>
                    <Trans>Read again</Trans>
                  </Button>
                )}
                <RatingPanelOpener
                  panel={{
                    seriesId: series.id,
                    value: shownRating(series),
                    soFar: shownRating(series) == null ? ratesProvisionally(series) : isProvisional(series),
                    finished: true,
                    breakdown: series.ratingBreakdown ?? null,
                    onChange: submitRating,
                    onClear: () => submitRating(null),
                    canEditCategories: true,
                  }}
                  target={(toggle, opened) => {
                    const label = shownRating(series) == null ? t`Rate it` : t`Break down your rating`
                    return (
                      <Button
                        variant="default"
                        size="md"
                        radius="md"
                        leftSection={<IconStar size={17} />}
                        className="hero-search-btn"
                        aria-label={label}
                        aria-expanded={opened}
                        data-tip={fold >= 1 ? label : undefined}
                        data-tip-delay={300}
                        data-folded={fold >= 1 || undefined}
                        onClick={toggle}
                      >
                        {label}
                      </Button>
                    )
                  }}
                />
              </>
            ) : continueAt && (() => {
              const readFolded = fold >= 3 && nextChapter !== null
              const read = (
                <Button
                    className={lastPages.available ? undefined : 'hero-read'}
                    component={Link}
                    to={`/read/${continueAt.chapterId}`}
                    onClick={openNext}
                    size="md"
                    radius="md"
                    leftSection={<IconBook size={18} />}
                    aria-label={readFolded ? readName : undefined}
                    data-tip={readFolded ? readName : undefined}
                    data-tip-delay={300}
                >
                  <SwapText old={was && was.readName !== readName ? (readFolded ? was.nextChapter : was.readName) : null} late>
                    {readFolded ? nextChapter : readName}
                  </SwapText>
                </Button>
              )
              // Joined to the button it belongs to only once something has been read.
              return lastPages.available ? (
                <Button.Group className="hero-read hero-read-split">
                  {read}
                  <LastPagesSegment state={lastPages} />
                </Button.Group>
              ) : (
                read
              )
            })()}
            {bundleReady && <SeriesPausedButton seriesId={seriesId} />}
            {canDownload ? (
                <>
                  {/* Unticking chapters used to be the only way to download a series a bit at a time,
                which is what made the wanted switch double as a deferral tool and wrecked every
                chapter count. This is the replacement: "all wanted" is the old Search missing,
                "next N" queues in chapter-number order using the same selector Smart top-ups use. */}
                  {!allWantedOnDisk && (
                    <Button.Group>
                    {/* data-disabled rather than disabled: a disabled button gets no hover, so the
                        tooltip saying why an archived series cannot download would never show. */}
                    <HoverTooltip label={archivedReason} disabled={!archived} events={TOOLTIP_EVENTS}>
                    <Button
                        variant="default"
                        size="md"
                        radius="md"
                        leftSection={<IconDownload size={17} />}
                        loading={searchMissing.isPending || downloadNext.isPending}
                        data-disabled={archived || undefined}
                        aria-disabled={archived || undefined}
                        aria-label={downloadName}
                        data-tip={fold >= 2 && !archived ? downloadName : undefined}
                        data-tip-delay={300}
                        onClick={() => {
                          if (!archived) requestQueueAllWanted()
                        }}
                    >
                      {/* The count is the point of the label: it says what the click will actually
                    queue, so nobody has to open the Chapters tab to find out. Folded, the count
                    is what stays. */}
                      {fold >= 4 ? (
                          missingWanted > 0 ? missingWanted : <Trans>All</Trans>
                      ) : fold >= 2 ? (
                          missingWanted > 0 ? <Trans>{missingWanted} wanted</Trans> : <Trans>All wanted</Trans>
                      ) : (
                          <>
                            <Box component="span" hiddenFrom="sm">
                              {missingWanted > 0 ? <Trans>Download {missingWanted}</Trans> : <Trans>Download all</Trans>}
                            </Box>
                            <Box component="span" visibleFrom="sm">{downloadName}</Box>
                          </>
                      )}
                    </Button>
                    </HoverTooltip>
                    {archived ? (
                    <HoverTooltip label={archivedReason} events={TOOLTIP_EVENTS}>
                      <Button
                          variant="default"
                          size="md"
                          radius="md"
                          px={10}
                          aria-label={t`More download options`}
                          data-disabled
                          aria-disabled
                      >
                        <IconChevronDown size={16} />
                      </Button>
                    </HoverTooltip>
                    ) : (
                    <Menu position="bottom-end" withinPortal>
                      <Menu.Target>
                        <Button
                            variant="default"
                            size="md"
                            radius="md"
                            px={10}
                            aria-label={t`More download options`}
                            disabled={searchMissing.isPending || downloadNext.isPending}
                        >
                          <IconChevronDown size={16} />
                        </Button>
                      </Menu.Target>
                      <Menu.Dropdown>
                        <Menu.Label><Trans>Download the next</Trans></Menu.Label>
                        {[10, 25].map((n) => (
                            <Menu.Item key={n} onClick={() => queueNext(n)}>
                              <Plural value={n} one="Next # chapter" other="Next # chapters" />
                            </Menu.Item>
                        ))}
                        <Menu.Item onClick={() => windows.open('nextCount')}><Trans>Next...</Trans></Menu.Item>
                        <SeriesPauseMenuItem seriesId={seriesId} />
                      </Menu.Dropdown>
                    </Menu>
                    )}
                    </Button.Group>
                  )}
                  {!finished && <HoverTooltip label={archivedReason} disabled={!archived} events={TOOLTIP_EVENTS}>
                  <Button
                      variant="default"
                      size="md"
                      radius="md"
                      leftSection={<IconSearch size={17} />}
                      className="hero-search-btn"
                      aria-label={t`Search releases`}
                      data-tip={fold >= 1 && !archived ? t`Search releases` : undefined}
                      data-folded={fold >= 1 || undefined}
                      data-tip-delay={300}
                      data-disabled={archived || undefined}
                      aria-disabled={archived || undefined}
                      onClick={() => {
                        if (!archived) windows.open('releases')
                      }}
                  >
                    <Box component="span" hiddenFrom="sm"><Trans>Search</Trans></Box>
                    <Box component="span" visibleFrom="sm"><Trans>Search releases</Trans></Box>
                  </Button>
                  </HoverTooltip>}
                </>
            ) : !finished && (
                <HoverTooltip label={archivedReason} disabled={!archived} events={TOOLTIP_EVENTS}>
                <Button
                    variant="default"
                    size="md"
                    radius="md"
                    leftSection={<IconSend size={17} />}
                    data-disabled={archived || undefined}
                    aria-disabled={archived || undefined}
                    onClick={() => {
                      if (archived) return
                      windows.open('request')
                    }}
                >
                  <Trans>Request chapters</Trans>
                </Button>
                </HoverTooltip>
            )}
            <SeriesActionsMenuButton
                title={series.displayTitle}
                onStopReread={reading.ending?.state === 'again' ? stopReadingAgain : undefined}
                onSearchReleases={finished && canDownload ? () => windows.open('releases') : undefined}
                onRequestChapters={finished && !canDownload ? () => windows.open('request') : undefined}
                monitorMode={series.monitorNewItems}
                incognito={series.incognito}
                notificationMode={series.notificationMode}
                prepareAhead={series.prepareAhead}
                onSetPrepareAhead={(chapters) =>
                    setPrepareAhead.mutate(
                        { seriesId, chapters },
                        {
                          onSuccess: () =>
                            notify.ok(
                              chapters === null
                                ? staticT`Prepare ahead follows Settings`
                                : chapters === 0
                                  ? staticT`Prepare ahead is off for this series`
                                  : plural(chapters, {
                                      one: 'Prepare ahead: # chapter',
                                      other: 'Prepare ahead: # chapters',
                                    }),
                            ),
                        },
                    )
                }
                upgradeProfileId={series.upgradeProfileId}
                upgradeProfiles={upgradeProfiles ?? []}
                readFileCleanup={series.readFileCleanup}
                readFileCleanupActive={series.readFileCleanupActive}
                onSetReadFileCleanup={(mode) =>
                    setReadFileCleanup.mutate({ seriesId, mode }, { onSuccess: () => notify.ok(staticT`Saved`) })
                }
                pageConversion={series.pageConversion}
                canSetPageConversion={can('Admin')}
                onSetPageConversion={(mode) =>
                    setSeriesPageConversion.mutate({ seriesId, mode }, { onSuccess: () => notify.ok(staticT`Saved`) })
                }
                onUndoConversion={
                    conversionHistory && conversionHistory.restorableFiles > 0
                        ? () => windows.open('undoConversion')
                        : undefined
                }
                canEdit={canEditMetadata}
                canCleanUpReadFiles={canDelete}
                canScanUpgrades={canDownload}
                scanningUpgrades={runUpgradeScan.isPending || scanning}
                refreshingChapters={refresh.isPending}
                refreshingMetadata={refreshMetadata.isPending}
                rescanning={rescan.isPending}
                onRefreshChapters={() =>
                    refresh.mutate(seriesId, {
                      onSuccess: (r) =>
                          notify.ok(
                              plural(r.newChapters, {
                                one: 'Refreshed, # new chapter',
                                other: 'Refreshed, # new chapters',
                              }),
                          ),
                    })
                }
                onRefreshMetadata={() =>
                    refreshMetadata.mutate(seriesId, {
                      onSuccess: () => notify.ok(staticT`Metadata and poster refreshed`),
                    })
                }
                onRescan={() =>
                    rescan.mutate(seriesId, {
                      onSuccess: (r) => {
                        const { newFiles, relinked, removed } = r
                        notify.ok(staticT`Rescanned: ${newFiles} new, ${relinked} relinked, ${removed} removed`)
                      },
                    })
                }
                onMove={() => {
                  windows.open('move')
                }}
                onRename={() => windows.open('rename')}
                onUpdateComicInfo={() => {
                  windows.open('comicInfo')
                }}
                onEditMetadata={() => windows.open('editMetadata')}
                onLinkMetadata={series.mangaBakaId === null ? () => windows.open('linkMetadata') : undefined}
                onSetMonitor={(mode) =>
                    setMonitorMode.mutate(
                        { seriesId, mode },
                        {
                          onSuccess: (r) => {
                            const modeLabel = renderLabel(MONITOR_MODE_LABELS[r.mode] ?? r.mode)
                            notify.ok(staticT`Monitoring: ${modeLabel}`)
                          },
                        },
                    )
                }
                onSetUpgradeProfile={(upgradeProfileId) =>
                    setUpgradeProfile.mutate(
                        { seriesId, upgradeProfileId },
                        {
                          onSuccess: () => {
                            const profileName = upgradeProfiles?.find((p) => p.id === upgradeProfileId)?.name
                            notify.ok(
                                profileName
                                    ? staticT`Quality profile: ${profileName}`
                                    : staticT`Quality profile: Instance default`,
                            )
                          },
                        },
                    )
                }
                onSetIncognito={(mode) =>
                    setIncognito.mutate(
                        { seriesId, mode },
                        {
                          onSuccess: (r) => {
                            const incognito = incognitoOptions.find((o) => o.value === r.incognito)?.label ?? r.incognito
                            notify.ok(staticT`Incognito: ${incognito}`)
                          },
                        },
                    )
                }
                onSetNotify={(mode) =>
                    setNotificationMode.mutate(
                        { seriesId, mode },
                        {
                          onSuccess: (r) => {
                            const notificationMode =
                                notificationOptions.find((o) => o.value === r.notificationMode)?.label ?? r.notificationMode
                            notify.ok(staticT`Notifications: ${notificationMode}`)
                          },
                        },
                    )
                }
                onScanUpgrades={scanSeriesForUpgrades}
                searchingVolumes={runVolumeSearch.isPending}
                onSearchVolumes={searchSeriesVolumes}
                canArchive={canArchive}
                archived={archived}
                sourceToolsDisabledReason={archivedReason}
                onArchive={openArchiveDialog}
                onRestore={restoreFromMenu}
                canRemove={can('DeleteSeries')}
                onRemove={() => {
                  windows.open('removeSeries')
                }}
                onScanlationGroups={hasGroupSource && !archived ? () => windows.open('scanlationGroups') : undefined}
                offlineSaved={canSaveOffline ? offlineSaved : undefined}
                onSaveUnreadOffline={() =>
                    void saveUnreadOffline(seriesId).then(
                        (count) =>
                            count > 0
                                ? notify.ok(
                                    plural(count, {
                                      one: 'Saving # chapter for offline',
                                      other: 'Saving # chapters for offline',
                                    }),
                                )
                                : notify.info(staticT`Every unread chapter is already on this device`),
                        (error: unknown) => notify.err(error instanceof Error ? error.message : String(error)),
                    )
                }
                onRemoveOffline={() => windows.open('removeOffline')}
            />
          </>
        )}
        tabs={
          <Tabs.List ref={tabRow}>
            <Tabs.Tab value="details"><Trans>Details</Trans></Tabs.Tab>
            <Tabs.Tab value="chapters" onPointerEnter={prefetchChaptersTab} onFocus={prefetchChaptersTab}>
              <Trans>Chapters</Trans>
              <span className="series-tab-count">{series.knownChapterCount}</span>
            </Tabs.Tab>
            <Tabs.Tab value="files" onPointerEnter={LazySeriesFilesSection.preload} onFocus={LazySeriesFilesSection.preload}>
              <Trans>Files</Trans>
              <span className="series-tab-count" style={{ visibility: settled ? undefined : 'hidden' }}>{filesSummary ? filesSummary.count : "?"}</span>
            </Tabs.Tab>
          </Tabs.List>
        }
    />
  )
}

/** Above every tab: one hint at a time, the archived banner, and volume downloads on their way. */
export function SeriesNotices({
  page,
  series,
  windows,
  actions,
  rating,
}: {
  page: SeriesPage
  series: SeriesDto
  windows: SeriesWindowsState
  actions: SeriesActions
  rating: SeriesRating
}) {
  const { archived, singleUser, me, canArchive, canDelete, torrentDownloads, can, reading, after } = page
  const { changeReadingStatus, openArchiveDialog, restoreFromMenu, restoreSeries } = actions
  const { submitRating, keepRating, setSoFar, formatRating, dismissCheckpoint } = rating
  const dismissArchiveHint = useDismissArchiveHint()
  const dismissCompleteHint = useDismissCompleteHint()
  const dismissRateHint = useDismissRateHint()
  const archivedBy =
    archived && !singleUser && me != null && series.archivedByUserId === me.id ? (me.displayName ?? me.userName) : null

  // Coming back from the last chapter, the question waits for its place in that moment.
  const waiting = series.ending?.state === 'finished' && (reading.ending?.state !== 'finished' || reading.stage < 3)

  return (
    <>
      {/* One hint at a time: rating comes first, then "done with it?", then the archive offer. A finished
          series says what comes after it instead of those two (SeriesAfterThis). */}
      {waiting ? null : series.rateHintEligible ? (
        <RateHint
          soFar={series.provisionalRating ?? null}
          rising={reading.finishing}
          onRate={submitRating}
          onKeep={keepRating}
          onDismiss={() => dismissRateHint.mutate(series.id)}
          panel={{
            seriesId: series.id,
            value: series.rating,
            finished: true,
            breakdown: series.ratingBreakdown ?? null,
            onChange: submitRating,
          }}
        />
      ) : series.ratingCheckpoint ? (
        <RatingCheckpointPrompt
          checkpoint={series.ratingCheckpoint}
          soFar={series.provisionalRating ?? null}
          onRate={(value) =>
            setSoFar.mutate(
              { seriesId: series.id, rating: value },
              {
                onSuccess: () => {
                  const rating = formatRating(value)
                  notify.ok(staticT`Rated ${rating}/10 so far`)
                },
              },
            )
          }
          onDismiss={() => dismissCheckpoint.mutate(series.id)}
        />
      ) : series.completeHintLeftOut != null && !series.ending ? (
        <CompleteHint
          leftOut={series.completeHintLeftOut}
          onComplete={() => changeReadingStatus(series.id, 'Completed')}
          onDismiss={() => dismissCompleteHint.mutate(series.id)}
        />
      ) : series.archiveHintEligible && series.archivedAt == null && canArchive && !(series.ending && (series.ending.state === 'again' || after !== null)) && (
        <ArchiveHint
          onArchive={openArchiveDialog}
          onDismiss={() => dismissArchiveHint.mutate(series.id)}
        />
      )}

      {series.archivedAt != null && (
        <ArchivedBanner
          archivedAt={series.archivedAt}
          archivedBy={archivedBy}
          onRestore={canArchive ? restoreFromMenu : undefined}
          restoring={restoreSeries.isPending}
          onRemoveFiles={
            canDelete && series.chapterFileCount > 0
              ? () => {
                      windows.open('removeFiles')
                }
              : undefined
          }
        />
      )}

      <SeriesTorrentDownloads items={torrentDownloads} canReview={can('ManageDownloadQueue')} />
    </>
  )
}

/** On a finished series, first on the Details tab: what to read next, once the rating question is out of the way. */
export function SeriesAfterThis({
  page,
  series,
  actions,
}: {
  page: SeriesPage
  series: SeriesDto
  actions: SeriesActions
}) {
  const { after, reading, archived, canArchive } = page
  const dismissArchiveHint = useDismissArchiveHint()
  if (!after || archived || reading.ending?.state !== 'finished' || reading.stage < 3) return null
  if (series.rateHintEligible || series.ratingCheckpoint) return null
  return (
    <AfterThisPanel
      picks={after.picks}
      rising={reading.finishing}
      onArchive={after.canArchive && canArchive ? actions.openArchiveDialog : undefined}
      onDismiss={() => dismissArchiveHint.mutateAsync(series.id)}
    />
  )
}

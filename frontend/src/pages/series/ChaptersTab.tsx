import { type ComponentProps, memo, useCallback, useMemo } from 'react'
import { plural } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import {
  ActionIcon,
  Box,
  Button,
  Paper,
  Skeleton,
  Stack,
  Table,
  Text,
  UnstyledButton,
  VisuallyHidden,
} from '@mantine/core'
import { isOfflineUnavailable } from '../../api/client'
import type { ChapterDto, SeriesDto } from '../../api/types'
import { FilterMenuButton } from '../../components/ListControls'
import { rangeScale, RANGE_MIN_CHAPTERS } from '../../components/series/chapterRange'
import { ChapterRangeBar, ChapterRangePlaceholder } from '../../components/series/ChapterRangeBar'
import { chapterLabel, type FileOrigin, offeredFilters } from '../../components/series/chapterTable'
import { ChapterTableBody } from '../../components/series/ChapterTableBody'
import { ChapterName } from '../../components/series/ChapterTableRows'
import { ChapterViewMenu } from '../../components/series/ChapterViewMenu'
import { HoverTooltip } from '../../components/series/HoverTooltip'
import { NextChapterButton } from '../../components/series/NextChapterButton'
import { rowOfChapter } from '../../components/series/nextChapterRow'
import { LightBadge } from '../../components/series/lightMantine'
import { VolumeShelf, VolumeShelfSkeleton } from '../../components/series/VolumeShelf'
import { Callout } from '../../components/ui/Callout'
import { EmptyState } from '../../components/ui/EmptyState'
import { HintLabel } from '../../components/ui/FigureStrip'
import { ListError } from '../../components/ui/ListState'
import { ListToolbar } from '../../components/ui/ListToolbar'
import { MetaList } from '../../components/ui/MetaList'
import { SectionHeader } from '../../components/ui/SectionHeader'
import { SelectionBar } from '../../components/ui/SelectionBar'
import { TorrentProposalCard } from '../../components/upgrades/TorrentProposalCard'
import { formatDecimal, formatNumber } from '../../format'
import { useLabel } from '../../i18n-context'
import type { AnimeMarker } from '../../lib/animeCoverage'
import {
  IconBook,
  IconFileUnknown,
  IconFilter,
  IconHourglass,
  IconLink,
  IconListCheck,
  IconSortAscending,
  IconSortAscendingNumbers,
  IconSortDescending,
  IconSortDescendingNumbers,
  IconStar,
  IconWand,
  IconX,
} from '../../lib/icons'
import { addShown, removeShown } from '../../lib/selection'
import { isUnwanted } from './chapterFilters'
import { ChapterWindows } from './ChapterWindows'
import { CHAPTER_ACTIONS_COLUMN_WIDTH, CHAPTER_TITLE_MIN_WIDTH, CHAPTER_WANTED_COLUMN_WIDTH } from './columns'
import { useSpanLines } from './useAnimeSpans'
import type { ChaptersTabState } from './useChaptersTab'
import { useSelectionActions } from './useSelectionActions'
import type { SeriesActions } from './useSeriesActions'
import type { SeriesPage } from './useSeriesPage'
import type { SeriesWindowsState } from './useSeriesWindows'

export function ChaptersTab({
  page,
  series,
  windows,
  seriesActions,
  chapters: state,
  lucky,
}: {
  page: SeriesPage
  series: SeriesDto
  windows: SeriesWindowsState
  seriesActions: SeriesActions
  chapters: ChaptersTabState
  /** Arrived by a dice roll: its pill has the place of the button to the next chapter. */
  lucky: boolean
}) {
  const renderLabel = useLabel()
  const { t } = useLingui()
  const { picks, list, table, place, selection, actions } = state
  const {
    sources,
    filterCounts,
    fileMissingFilterCount,
    readTracking,
    progress,
    progressRows,
    hasSpecials,
    chapters,
    chaptersFailed,
    continueAt,
    isMobile,
    tab,
    canEditMetadata,
    unlinkedFilesOnDisk,
    changeTab,
    canDownload,
    pendingProposal,
    volumeHold,
    missingWanted,
    holdUntil,
    holdThrough,
    chaptersError,
    refetchChapters,
    readProgress,
    volumeQueueStates,
    archived,
    noteCounts,
    queueByChapterId,
    enabledMappings,
    archivedReason,
    canDelete,
    canSaveOffline,
    offlineRecords,
    offlineProgress,
    readingStarted,
  } = page
  const {
    selectMode,
    exitSelectMode,
    setSelectMode,
    picksShown,
    selectAnchor,
    setSelected,
    closeSelection,
    selected,
  } = picks
  const {
    visibleChapters,
    chapterFilter,
    deferredChapterSearch,
    chapterSortedByRelease,
    chapterSortDescending,
    chooseChapterSortKey,
    groupingChosen,
    hasVolumes,
    shelfOffered,
    shelfShown,
    shelfLeft,
    chooseShowAs,
    groupingBlockedBy,
    setChapterGrouping,
    groupingActive,
    collapseVolumes,
    expandVolumes,
    view,
    setView,
    setHideUnwanted,
    unwantedCount,
    showUnwanted,
    setShowUnwanted,
    renderedRows,
    chapterSearch,
    setChapterSearch,
    setChapterFilter,
    toggleChapterSort,
    volumeProgressMaps,
    volumeQueueMaps,
  } = list
  const {
    hiddenChapterColumns,
    toggleChapterColumn,
    setChapterHead,
    chapterScope,
    chapterLayout,
    setChapterTable,
    stickyStyleRef,
    markerSlot,
    chapterRowsAsList,
    chapterTableMinWidth,
    chapterColumnWidths,
    chapterColumnNeeds,
    chapterColumnHandle,
    chapterTbody,
    setChapterTbody,
    layoutResetKey,
    chapterColumnCount,
    placesRef,
    onTableWindowChange,
    volumeNameSpan,
    volumeProgressSpan,
    chapterTable,
    chapterHead,
  } = table
  const { holdPlace, toggleShowPicks, chapterRowsLoading, shownRows, showChapterInTable, showVolumeInTable, listTop, goToRow } = place
  const {
    selectedCount,
    hiddenCount,
    pickableIds,
    pickableFolded,
    selectedFolded,
    allPicked,
    mainCount,
    specialsCount,
    pickChapters,
    pickableMain,
    pickableSpecials,
  } = selection
  const {
    setChaptersWanted,
    downloadChapters,
    volumeRowActions,
    spanRowActions,
    downloadingChapterIds,
    upgradeChapterNow,
    chapterRowActions,
  } = actions
  const { searchMissing, requestQueueAllWanted } = seriesActions
  const { animeMarkers, animeRanges, foldedSpans, hasAnimeMarkers, spanForMarker } = list.seasons
  const { chapterPrimaryActions, chapterMoreGroups, chapterDangerActions, selectionBusy } =
    useSelectionActions(page, windows, picks, actions)
  /**
   * ChapterFile.SourceName is a scrape source's name, the sentinel "import" for a file the user
   * brought in from disk, "torrent:{indexer}", or "direct:{source}" for a volume a source hosts. Only a scraped file can be re-fetched from a
   * different source, so the badge says which kind it is.
   */
  const fileOrigin = useCallback((name: string, releaseName: string | null): FileOrigin => {
    const source = sources?.find((x) => x.name === name)
    if (source) {
      return { label: source.displayName, scraped: true, hint: '' }
    }
    if (name === 'import') {
      return { label: t`Imported`, scraped: false, hint: t`Brought in from disk, not downloaded by Maki` }
    }
    if (name.startsWith('torrent:')) {
      const indexer = name.slice('torrent:'.length)
      const hint = releaseName
          ? t`Grabbed from ${indexer}: ${releaseName}`
          : t`Grabbed from ${indexer}`
      return { label: t`Torrent`, scraped: false, hint }
    }
    if (name.startsWith('direct:')) {
      const key = name.slice('direct:'.length)
      const label = sources?.find((x) => x.name === key)?.displayName ?? key
      return { label, scraped: false, hint: releaseName ? t`Grabbed from ${label}: ${releaseName}` : t`Grabbed from ${label}` }
    }
    return { label: name, scraped: false, hint: '' }
  }, [sources, t])
  const wantedFilterCount = filterCounts.wanted
  const missingFilterCount = filterCounts.missing
  const downloadedFilterCount = filterCounts.downloaded
  const unreadFilterCount = filterCounts.unread
  const specialsFilterCount = filterCounts.specials
  const mainFilterCount = filterCounts.main
  const readFilterCount = filterCounts.read
  const cutoffUnmetFilterCount = filterCounts.cutoffUnmet
  const skippedFilterCount = filterCounts.skipped
  const delistedFilterCount = filterCounts.delisted
  const visibleAllCount = visibleChapters.length
  const chapterFilterTips: Record<string, string> = {
    wanted: t`Chapters with Wanted switched on, downloaded or not.`,
    missing: t`Chapters with no file on disk, leaving out files that were deleted on purpose.`,
    fileMissing: t`Chapters whose file the last health scan couldn't find on disk.`,
  }
  const chapterFilterData = offeredFilters(
      [
        { value: 'wanted', label: t`Wanted`, count: wantedFilterCount },
        { value: 'missing', label: t`Not downloaded`, count: missingFilterCount },
        { value: 'fileMissing', label: t`File missing`, count: fileMissingFilterCount },
        { value: 'delisted', label: t`Delisted`, count: delistedFilterCount },
        { value: 'downloaded', label: t`Downloaded`, count: downloadedFilterCount },
        // Read state comes from its own query; until it lands every chapter would count as unread.
        ...(readTracking
            ? [{ value: 'unread', label: t`Unread`, count: progress.obtained > 0 && !progressRows ? undefined : unreadFilterCount }]
            : []),
        ...(hasSpecials ? [{ value: 'main', label: t({ message: 'Main', context: 'chapters' }), count: mainFilterCount }] : []),
        { value: 'specials', label: t`Specials`, count: specialsFilterCount },
        { value: 'cutoffUnmet', label: t`Cutoff unmet`, count: cutoffUnmetFilterCount },
        ...(readTracking ? [{ value: 'skipped', label: t`Skipped`, count: skippedFilterCount }] : []),
      ],
      chapterFilter,
  ).map((o) => ({ ...o, tip: chapterFilterTips[o.value] }))
  const chaptersNarrowed = chapterFilter !== 'all' || deferredChapterSearch.trim() !== ''
  // The shelf stands in volume order either way.
  const releaseOrder = chapterSortedByRelease && !shelfShown
  const chapterSortLabel = releaseOrder
      ? chapterSortDescending ? t`Newest release first` : t`Oldest release first`
      : chapterSortDescending ? t`Newest first` : t`Oldest first`
  const { total: chaptersCounted } = progress
  // The tab counts every listed chapter and this the ones wanted or already here, so where they
  // differ the heading says both. As on the hero's bar, "wanted" only when every one of them is.
  const countedText = formatNumber(chaptersCounted)
  const listedText = formatNumber(series.knownChapterCount)
  const chaptersHeading =
      series.knownChapterCount <= chaptersCounted
        ? chaptersCounted
        : wantedFilterCount >= chaptersCounted
          ? t`${countedText} of ${listedText} wanted`
          : t`${countedText} of ${listedText}`
  // The server counts a chapter whose file vanished from disk as obtained; the heading sits next to
  // the "no file on disk" count, so it leaves those out.
  const chaptersHave = Math.max(0, progress.have - fileMissingFilterCount)
  const readInTotal = readFilterCount
  const wantedColumnTip = t`Switch on for chapters you want. They count toward the series total and can be downloaded. Chapters you already have count either way.`
  const chapterView: ComponentProps<typeof ChapterViewMenu> = {
    showAs: shelfOffered ? { value: shelfShown ? 'shelf' : 'list', onChange: chooseShowAs } : undefined,
    order: {
      key: chapterSortedByRelease ? 'released' : 'number',
      onKey: chooseChapterSortKey,
      descending: chapterSortDescending,
      onDescending: (descending) => {
        if (descending !== chapterSortDescending) toggleChapterSort()
      },
    },
    hidden: hiddenChapterColumns,
    onToggleColumn: toggleChapterColumn,
    foldFinished: readTracking
        ? { checked: view.foldFinished, onChange: (foldFinished) => setView({ foldFinished }) }
        : undefined,
    hideUnwanted: { checked: view.hideUnwanted, onChange: setHideUnwanted },
    grouping: {
      checked: groupingChosen && hasVolumes,
      blockedBy: hasVolumes ? groupingBlockedBy : 'none',
      onChange: setChapterGrouping,
      active: groupingActive,
      onCollapseAll: collapseVolumes,
      onExpandAll: expandVolumes,
    },
  }
  const toggleSelectMode = () => (selectMode ? exitSelectMode() : setSelectMode(true))
  // Whether its chapters name volumes is only known with them, so the published count stands in until then.
  const shelfLoading = !chapters && view.showAs === 'shelf' && series.totalVolumes !== null
  const chaptersAwaited = !chapters && !chaptersFailed && (series?.knownChapterCount ?? 0) > 0
  const pickableCount = pickableIds.length
  const shownChaptersText = formatNumber(visibleAllCount)
  const allChaptersText = formatNumber(chapters?.length ?? 0)
  const nextRow = chapters?.find((c) => c.id === continueAt?.chapterId)
  const nextIndex = useMemo(() => rowOfChapter(renderedRows.rows, nextRow?.id), [renderedRows.rows, nextRow?.id])
  const nextNumber = nextRow && !nextRow.isOneShot && nextRow.number !== null ? formatDecimal(nextRow.number) : null
  const nextLabel = nextRow ? chapterLabel(nextRow) : ''
  // In release order the numbers are mixed, and a bar of them would lead nowhere in particular.
  // Hidden chapters are out of the list for good, unlike filtered ones, so the bar runs without them.
  const leavesOut = view.hideUnwanted && !showUnwanted
  const chapterScale = useMemo(
      () => (chapters ? rangeScale(leavesOut ? chapters.filter((c) => !isUnwanted(c)) : chapters) : null),
      [chapters, leavesOut],
  )
  // Until the chapters are here, the series' own counts say how long their list will be.
  const listedAhead = series.knownChapterCount - (leavesOut ? (series.progressSkipped ?? 0) : 0)
  const rangeShown = chapterScale !== null && !chapterSortedByRelease && !shelfShown

  return (
      <Stack
          className="series-detail-chapters"
          gap="lg"
          onPointerDownCapture={holdPlace}
          onKeyDownCapture={holdPlace}
          onWheelCapture={holdPlace}
      >
        <Stack className="series-detail-chapter-intro" gap="sm">
          <SectionHeader
              icon={IconBook}
              title={t`Chapters`}
              count={chapters ? chaptersHeading : undefined}
          />
          {/* The counts line and the toolbar hold their place while the chapters load, so the
              notes and table below do not drop when they land. */}
          {chaptersAwaited && <Skeleton h={12} w={160} my={5} aria-hidden />}
          {chapters && (
              <Text component="div" size="sm" c="var(--ink-3)">
                <MetaList
                    items={[
                      <Trans key="have">{chaptersHave}/{chaptersCounted} downloaded</Trans>,
                      readTracking && progress.obtained > 0 && progressRows && <Trans key="read">{readInTotal} read</Trans>,
                      unwantedCount > 0 && (
                          <UnstyledButton
                              key="unwanted"
                              className="chapter-hidden-count"
                              aria-pressed={showUnwanted}
                              data-tip={showUnwanted ? t`Hide chapters you don't want` : t`Show chapters with Wanted off and no file`}
                              onClick={() => setShowUnwanted(!showUnwanted)}
                          >
                            {showUnwanted
                                ? <Trans>Hide {unwantedCount} again</Trans>
                                : <Plural value={unwantedCount} one="# hidden" other="# hidden" />}
                          </UnstyledButton>
                      ),
                      shelfLeft && (
                          <UnstyledButton key="shelf" className="chapter-hidden-count" onClick={() => chooseShowAs('shelf')}>
                            <Trans>Back to the shelf</Trans>
                          </UnstyledButton>
                      ),
                    ]}
                />
              </Text>
          )}
        </Stack>
        {(chaptersAwaited || (chapters && chapters.length > 0)) && (
            <div
                className="series-detail-chapter-head"
                data-sticky
                data-grouped={groupingActive || undefined}
                ref={setChapterHead}
            >
              <Stack className="series-detail-chapter-toolbar" gap="sm">
                {chaptersAwaited && <Skeleton h={36} radius="sm" aria-hidden />}
                {chapters && (
                    <ListToolbar
                        label={t`Search, filter and sort chapters`}
                        search={{
                          value: chapterSearch,
                          onChange: setChapterSearch,
                          onClear: () => setChapterSearch(''),
                          placeholder: isMobile ? t`Number or title` : t`Search by chapter number or title`,
                          label: isMobile ? t`Search by chapter number or title` : t`Search chapters`,
                          pending: deferredChapterSearch !== chapterSearch,
                        }}
                        filters={
                          <FilterMenuButton
                              icon={IconFilter}
                              label={t`Show`}
                              anyLabel={t`All`}
                              options={chapterFilterData}
                              value={chapterFilter === 'all' ? null : chapterFilter}
                              onChange={(value) => setChapterFilter(value ?? 'all')}
                          />
                        }
                        filterCount={chapterFilter === 'all' ? 0 : 1}
                        count={chaptersNarrowed && <Trans>{shownChaptersText} of {allChaptersText}</Trans>}
                        shown={visibleAllCount}
                        // On a phone the direction is in View, under Order.
                        sort={!isMobile && (
                          <HoverTooltip label={chapterSortLabel}>
                            <ActionIcon
                                size="input-sm"
                                variant="default"
                                aria-label={
                                  releaseOrder
                                      ? chapterSortDescending ? t`Sort oldest release first` : t`Sort newest release first`
                                      : chapterSortDescending ? t`Sort oldest first` : t`Sort newest first`
                                }
                                onClick={toggleChapterSort}
                            >
                              {releaseOrder
                                  ? chapterSortDescending ? <IconSortDescending size={16} /> : <IconSortAscending size={16} />
                                  : chapterSortDescending
                                      ? <IconSortDescendingNumbers size={16} />
                                      : <IconSortAscendingNumbers size={16} />}
                            </ActionIcon>
                          </HoverTooltip>
                        )}
                        view={<ChapterViewMenu {...chapterView} />}
                        tools={
                          isMobile ? (
                              <ActionIcon
                                  size="input-sm"
                                  variant={selectMode ? 'light' : 'default'}
                                  aria-label={t`Select`}
                                  data-select-button
                                  aria-pressed={selectMode}
                                  onClick={toggleSelectMode}
                              >
                                <IconListCheck size={16} />
                              </ActionIcon>
                          ) : (
                              <Button
                                  size="xs"
                                  variant={selectMode ? 'light' : 'default'}
                                  leftSection={<IconListCheck size={16} />}
                                  data-select-button
                                  aria-pressed={selectMode}
                                  onClick={toggleSelectMode}
                              >
                                <Trans>Select</Trans>
                              </Button>
                          )
                        }
                    />
                )}
                {chaptersAwaited && !chapterSortedByRelease && !shelfLoading && listedAhead >= RANGE_MIN_CHAPTERS && (
                    <ChapterRangePlaceholder />
                )}
                {rangeShown && (
                    <ChapterRangeBar
                        scale={chapterScale}
                        chapters={visibleChapters}
                        progress={readProgress}
                        rows={shownRows}
                        descending={chapterSortDescending}
                        phone={isMobile === true}
                        places={placesRef}
                        tbody={chapterTbody}
                        listTop={listTop}
                        onGo={goToRow}
                    />
                )}
              </Stack>
            </div>
        )}
        <SelectionBar
            open={selectMode && tab === 'chapters'}
            label={t`Selected chapters`}
            count={selectedCount}
            countNote={
              selectedFolded === 0 || (allPicked && !isMobile)
                ? undefined
                : isMobile
                  ? plural(selectedFolded, { one: '# folded', other: '# folded' })
                  : plural(selectedFolded, { one: '# in a folded volume', other: '# in folded volumes' })
            }
            hidden={hiddenCount}
            showingPicks={picksShown}
            onShowPicks={toggleShowPicks}
            all={{
              // A phone's bar has no room for it, so there it stands under the count once they are picked.
              label: pickableFolded > 0 && !isMobile
                  ? plural(pickableFolded, {
                    one: `All ${pickableCount}, # of them in a folded volume`,
                    other: `All ${pickableCount}, # of them in folded volumes`,
                  })
                  : plural(pickableIds.length, { one: 'All #', other: 'All #' }),
              pressed: allPicked,
              onToggle: () => {
                selectAnchor.current = null
                setSelected((s) => (allPicked ? removeShown(s, pickableIds) : addShown(s, pickableIds)))
              },
              menu: [
                ...(mainCount > 0 && specialsCount > 0
                    ? [
                        { key: 'main', label: t`Main (${mainCount})`, icon: IconBook, onRun: () => pickChapters(pickableMain) },
                        {
                          key: 'specials',
                          label: t`Specials (${specialsCount})`,
                          icon: IconStar,
                          onRun: () => pickChapters(pickableSpecials),
                        },
                      ]
                    : []),
                {
                  key: 'clear',
                  label: t`Clear`,
                  icon: IconX,
                  onRun: () => {
                    selectAnchor.current = null
                    setSelected(new Set())
                  },
                },
              ],
            }}
            actions={chapterPrimaryActions}
            more={chapterMoreGroups}
            danger={chapterDangerActions}
            busy={selectionBusy}
            onClose={closeSelection}
        />

        {fileMissingFilterCount > 0 && (
            <Callout
                icon={IconFileUnknown}
                role="status"
                actions={canEditMetadata && (
                    <Button size="xs" variant="default" leftSection={<IconWand size={16} />} onClick={() => windows.open('relink')}>
                      <Trans>Relink files</Trans>
                    </Button>
                )}
            >
              <Text size="sm" c="var(--ink-2)">
                <Plural
                    value={fileMissingFilterCount}
                    one="# chapter has no file on disk."
                    other="# chapters have no file on disk."
                />{' '}
                {canEditMetadata && (
                    <Trans>If they are in the folder under other names, Relink files finds them.</Trans>
                )}
              </Text>
            </Callout>
        )}

        {/* Two closed issues came from people who had a file on disk and could not find how to
            tell Maki which chapters it holds. Point at it from the tab they were looking at. */}
        {canEditMetadata && unlinkedFilesOnDisk > 0 && (
            <Callout
                icon={IconLink}
                actions={
                  <>
                    <Button size="xs" variant="default" leftSection={<IconWand size={16} />} onClick={() => windows.open('relink')}>
                      <Trans>Relink files</Trans>
                    </Button>
                    <Button size="xs" variant="subtle" color="var(--ink-3)" onClick={() => changeTab('files')}>
                      <Trans>Link by hand</Trans>
                    </Button>
                  </>
                }
            >
              <Text size="sm" c="var(--ink-2)">
                <Plural
                    value={unlinkedFilesOnDisk}
                    one="# file in the series folder isn't linked to any chapter."
                    other="# files in the series folder aren't linked to any chapter."
                />{' '}
                <Text span inherit c="var(--ink-3)">
                  <Trans>Anything Relink can't place you can link by hand.</Trans>
                </Text>
              </Text>
            </Callout>
        )}

        {canDownload && pendingProposal && (
            <TorrentProposalCard proposal={pendingProposal} banner />
        )}

        {canDownload && volumeHold && missingWanted > 0 && (
            <Callout
                icon={IconHourglass}
                actions={
                  <Button size="compact-sm" variant="subtle" loading={searchMissing.isPending} onClick={requestQueueAllWanted}>
                    <Trans>Download from sources now</Trans>
                  </Button>
                }
            >
              <Text size="sm" c="var(--ink-2)">
                {volumeHold.reason === 'searching'
                    ? <Trans>Looking for a volume release before downloading from sources.</Trans>
                    : volumeHold.reason === 'proposal'
                        ? <Trans>A volume release is waiting for your answer.</Trans>
                        : <Trans>A volume release is downloading.</Trans>}{' '}
                <Text span inherit c="var(--ink-3)">
                  {holdUntil == null
                      ? null
                      : holdThrough == null
                          ? <Trans>Automatic downloads from sources wait for it until {holdUntil}.</Trans>
                          : <Trans>Chapters up to {holdThrough} wait for it until {holdUntil}. Later ones download as usual.</Trans>}
                </Text>
              </Text>
            </Callout>
        )}

          <ChapterWindows page={page} windows={windows} picks={picks} selection={selection} actions={actions} />

        {chapters === undefined && chaptersFailed ? (
            isOfflineUnavailable(chaptersError) ? (
                <EmptyState compact framed title={t`Not available offline`} />
            ) : (
                <ListError
                    title={t`Couldn't load the chapters`}
                    error={chaptersError}
                    onRetry={refetchChapters}
                />
            )
        ) : chapters?.length === 0 ? (
            <EmptyState
                compact
                framed
                mood="asking"
                title={t`No chapters known.`}
                description={t`Link a source and refresh.`}
            />
        ) : chapters !== undefined && renderedRows.rows.length === 0 && unwantedCount > 0 && !showUnwanted ? (
            <EmptyState
                compact
                framed
                title={t`Only chapters you don't want are left, and they are hidden.`}
                actionLabel={t`Show them`}
                onAction={() => setShowUnwanted(true)}
            />
        ) : chapters !== undefined && renderedRows.rows.length === 0 ? (
            <EmptyState
                compact
                framed
                mood="asleep"
                title={t`No chapters match this search and filter.`}
                actionLabel={t`Clear filters`}
                onAction={() => {
                  setChapterFilter('all')
                  setChapterSearch('')
                }}
            />
        ) : shelfLoading ? (
            <VolumeShelfSkeleton />
        ) : shelfShown ? (
            <VolumeShelf
                series={series}
                chapters={visibleChapters}
                descending={chapterSortDescending}
                progress={readProgress}
                queue={volumeQueueStates}
                readTracking={readTracking}
                nextChapterId={continueAt?.chapterId}
                canEditMetadata={canEditMetadata}
                canDownload={canDownload && !archived}
                selected={selectMode ? selected : null}
                actions={volumeRowActions}
                onOpen={showVolumeInTable}
            />
        ) : (
              <Paper
                  className={[
                    'series-detail-chapter-table',
                    chapterScope,
                    `chapter-rows-${chapterLayout}`,
                    ...[...hiddenChapterColumns].map((column) => `chapter-hide-${column}`),
                  ].join(' ')}
                  withBorder
                  radius="lg"
                  // Clip rather than hidden: a hidden overflow makes the panel a scroll container,
                  // and the volume headings could then never stick to the page.
                  style={{ overflow: 'clip' } as React.CSSProperties}
              >
                <Box
                    pos="relative"
                    ref={setChapterTable}
                >
                  <style ref={stickyStyleRef} />
                  <style>{`.${chapterScope} .chapter-cell{--chapter-marker-slot:${markerSlot}px}`}</style>
                  {/* The layout is picked so the table fits the panel. Grouped, the container must not
                      scroll, or the volume headings couldn't stick to the page; flat, it keeps
                      sideways scrolling as the fallback for a table that still comes out wider. */}
                  <Table.ScrollContainer
                      type="native"
                      minWidth={chapterRowsAsList ? 0 : chapterTableMinWidth}
                      style={groupingActive ? { overflow: 'clip' } : { overflowX: 'auto' }}
                  >
                    <Table
                        className="chapter-table"
                        highlightOnHover
                        // 6px around the 32px row buttons lands a one-line row on the cells' 48px floor.
                        verticalSpacing={6}
                        aria-busy={chapterRowsLoading || undefined}
                    >
                      <Table.Thead>
                        <Table.Tr>
                          <Table.Th w={CHAPTER_WANTED_COLUMN_WIDTH}>
                            {selectMode ? <Trans>Select</Trans> : <HintLabel tip={wantedColumnTip} maw={280}><Trans>Wanted</Trans></HintLabel>}
                          </Table.Th>
                          <Table.Th w={chapterColumnWidths.chapter}>
                            {/* Less the cell's padding. */}
                            <Box miw={Math.max(0, chapterColumnNeeds - 32)}><Trans>Chapter</Trans></Box>
                            {!chapterRowsAsList && (
                                <div {...chapterColumnHandle('chapter')} aria-label={t`Resize Chapter column`} />
                            )}
                          </Table.Th>
                          <Table.Th w={chapterColumnWidths.released} className="chapter-released">
                            <Trans>Released</Trans>
                            {!chapterRowsAsList && (
                                <div {...chapterColumnHandle('released')} aria-label={t`Resize Released column`} />
                            )}
                          </Table.Th>
                          <Table.Th>
                            {/* Less the cell's padding. The table's min-width alone doesn't stop the
                                browser squeezing Title when the other columns grow. */}
                            <Box miw={CHAPTER_TITLE_MIN_WIDTH - 32}><Trans>Title</Trans></Box>
                          </Table.Th>
                          <Table.Th w={chapterColumnWidths.source}>
                            <Trans>Source</Trans>
                            {!chapterRowsAsList && (
                                <div {...chapterColumnHandle('source', 'start')} aria-label={t`Resize Source column`} />
                            )}
                          </Table.Th>
                          <Table.Th w={chapterColumnWidths.status}>
                            <Trans>Status</Trans>
                            {!chapterRowsAsList && (
                                <div {...chapterColumnHandle('status', 'start')} aria-label={t`Resize Status column`} />
                            )}
                          </Table.Th>
                          <Table.Th w={CHAPTER_ACTIONS_COLUMN_WIDTH}><VisuallyHidden><Trans>Actions</Trans></VisuallyHidden></Table.Th>
                        </Table.Tr>
                      </Table.Thead>
                      <ChapterTableBody
                          shownRows={shownRows}
                          chapterTbody={chapterTbody}
                          setChapterTbody={setChapterTbody}
                          groupingActive={groupingActive}
                          chapterRowsAsList={chapterRowsAsList}
                          layoutResetKey={layoutResetKey}
                          chapterColumnCount={chapterColumnCount}
                          chapterRowsLoading={chapterRowsLoading}
                          placesRef={placesRef}
                          onWindowChange={onTableWindowChange}
                          readProgress={readProgress}
                          volumeProgressMaps={volumeProgressMaps}
                          volumeQueueMaps={volumeQueueMaps}
                          volumeQueueStates={volumeQueueStates}
                          animeRanges={animeRanges}
                          readTracking={readTracking}
                          volumeNameSpan={volumeNameSpan}
                          volumeProgressSpan={volumeProgressSpan}
                          canEditMetadata={canEditMetadata}
                          canDownload={canDownload}
                          archived={archived}
                          wantedPending={setChaptersWanted.isPending}
                          downloadPending={downloadChapters.isPending}
                          volumeRowActions={volumeRowActions}
                          hasAnimeMarkers={hasAnimeMarkers}
                          spanRowActions={spanRowActions}
                          animeMarkers={animeMarkers}
                          noteCounts={noteCounts}
                          queueByChapterId={queueByChapterId}
                          selectMode={selectMode}
                          selected={selected}
                          foldedSpans={foldedSpans}
                          spanForMarker={spanForMarker}
                          enabledMappings={enabledMappings}
                          archivedReason={archivedReason}
                          canDelete={canDelete}
                          canSaveOffline={canSaveOffline}
                          offlineRecords={offlineRecords}
                          offlineProgress={offlineProgress}
                          downloadingChapterIds={downloadingChapterIds}
                          upgradePending={upgradeChapterNow.isPending}
                          upgradingChapterId={upgradeChapterNow.variables}
                          fileOrigin={fileOrigin}
                          renderLabel={renderLabel}
                          chapterRowActions={chapterRowActions}
                          nextChapterId={continueAt?.chapterId}
                      />
                    </Table>
                  </Table.ScrollContainer>

                  <SpanLines list={list} table={table} shownRows={shownRows} nextChapterId={continueAt?.chapterId} />
                </Box>
                {!selectMode && !lucky && readingStarted && continueAt && nextIndex !== null && (
                    <NextChapterButton
                        label={nextNumber === null ? t`Go to ${nextLabel}` : t`Go to ch. ${nextNumber}`}
                        table={chapterTable}
                        head={chapterHead}
                        index={nextIndex}
                        onGo={() => showChapterInTable(continueAt.chapterId)}
                    />
                )}
              </Paper>
        )}
      </Stack>
  )
}

/**
 * Drawn over the table, never inside it: the layer ignores pointer events so rows stay clickable
 * through it, and only the lines themselves take clicks back. Apart from the tab, because scrolling a
 * long list measures the lines again each time other rows mount.
 */
const SpanLines = memo(function SpanLines({ list, table, shownRows, nextChapterId }: Pick<ChaptersTabState, 'list' | 'table'> & Pick<ChaptersTabState['place'], 'shownRows'> & { nextChapterId?: number }) {
  const { t } = useLingui()
  const { groupingActive, chapterSortDescending } = list
  const { animeMarkers, animeSpans, foldedSpans, markerRefs, toggleSpanFold } = list.seasons
  const spanLines = useSpanLines({
    ...table,
    animeSpans,
    foldedSpans,
    markerRefs,
    groupingActive,
    shownRows,
    chapterSortDescending,
  })
  // The widest names and pills of the whole list, drawn unseen for useSpanLines to measure. Else the
  // Chapter column would widen, and Released go, when they first scroll into view.
  const widest = useMemo(() => {
    const names: ChapterDto[] = []
    let pills: AnimeMarker[] = []
    let longestName = 0
    let longestPills = 0
    for (const row of shownRows) {
      if (row.kind !== 'chapter' || row.chapter.number === null) continue
      const name = chapterLabel(row.chapter).length
      if (name > longestName) [names[0], longestName] = [row.chapter, name]
      if (row.chapter.id === nextChapterId) names[1] = row.chapter
      const markers = animeMarkers.get(row.chapter.number)
      const letters = markers?.reduce((sum, marker) => sum + marker.label.length + 4, 0) ?? 0
      if (markers && letters > longestPills) [pills, longestPills] = [markers, letters]
    }
    return { names, pills }
  }, [shownRows, animeMarkers, nextChapterId])
  return (
      <div className="chapter-span-overlay" aria-hidden={spanLines.length === 0}>
        {widest.pills.length > 0 && (
            <div className="chapter-widest" aria-hidden>
              <div className="chapter-widest-names">
                {widest.names.map((chapter) => (
                    <ChapterName key={chapter.id} chapter={chapter} next={chapter.id === nextChapterId} />
                ))}
              </div>
              <div className="chapter-span-markers">
                {widest.pills.map((marker, i) => (
                    <LightBadge key={i} color="var(--anime)" className="chapter-span-marker">{marker.label}</LightBadge>
                ))}
              </div>
            </div>
        )}
        {spanLines.map((line) => {
          const { label: lineLabel } = line
          // Grouped by volume, seasons don't fold, so the line is only a marker.
          if (groupingActive) {
            return (
                <span
                    key={line.key}
                    className="chapter-span-line"
                    data-static=""
                    style={{ top: line.top, height: line.height, left: line.left }}
                    data-open-start={line.openStart ? '' : undefined}
                    data-open-ended={line.openEnded ? '' : undefined}
                />
            )
          }
          return (
              <button
                  key={line.key}
                  type="button"
                  className="chapter-span-line"
                  style={{ top: line.top, height: line.height, left: line.left }}
                  data-open-start={line.openStart ? '' : undefined}
                  data-open-ended={line.openEnded ? '' : undefined}
                  title={t`${lineLabel}. Click to collapse.`}
                  aria-label={t`Collapse ${lineLabel}`}
                  onClick={() => toggleSpanFold(line.spanKey)}
              />
          )
        })}
      </div>
  )
})

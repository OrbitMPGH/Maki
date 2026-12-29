import { memo, useEffect, useLayoutEffect, useRef, type ComponentProps, type RefObject } from 'react'
import { Table } from '@mantine/core'
import type { MessageDescriptor } from '@lingui/core'
import type { ChapterProgressDto } from '../../api/reader'
import type { ChapterDto, QueueItemDto } from '../../api/types'
import type { NoteCountDto } from '../../api/notes'
import type { OfflineChapter } from '../../pwa/contract'
import type { SaveProgress } from '../../pwa/offlineChapters'
import type { AnimeMarker, AnimeRange, AnimeSpan } from '../../lib/animeCoverage'
import {
  ChapterRow,
  ChapterRowSkeletons,
  ChapterSpanRow,
  ChapterVolumeRow,
  type ChapterRowActions,
  type ChapterSpanRowActions,
  type ChapterVolumeRowActions,
  type PickedState,
} from './ChapterTableRows'
import type { FileOrigin, VolumeGroup } from './chapterTable'
import { moveNextTag } from './markMovement'
import { hasVolumeGap, useChapterTableWindow, type ChapterRowPlaces } from './useChapterTableWindow'

export type RenderedRow =
  | { kind: 'chapter'; key: string; chapter: ChapterDto }
  | { kind: 'span'; key: string; span: AnimeSpan; rows: ChapterDto[] }
  /** `done`: folded because all of it is read, so it is one line. */
  | { kind: 'volume'; key: string; group: VolumeGroup; collapsed: boolean; done?: boolean }

export interface ChapterTableBodyProps {
  shownRows: RenderedRow[]
  chapterTbody: HTMLTableSectionElement | null
  setChapterTbody: (el: HTMLTableSectionElement | null) => void
  groupingActive: boolean
  chapterRowsAsList: boolean
  layoutResetKey: string
  chapterColumnCount: number
  chapterRowsLoading: boolean
  placesRef: RefObject<ChapterRowPlaces>
  onWindowChange: () => void
  readProgress: ReadonlyMap<number, ChapterProgressDto>
  volumeProgressMaps: ReadonlyMap<string, ReadonlyMap<number, ChapterProgressDto>>
  volumeQueueMaps: ReadonlyMap<string, ComponentProps<typeof ChapterVolumeRow>['queueStates']>
  volumeQueueStates: ComponentProps<typeof ChapterVolumeRow>['queueStates']
  animeRanges: AnimeRange[]
  readTracking: boolean
  volumeNameSpan: number
  volumeProgressSpan: number
  canEditMetadata: boolean
  canDownload: boolean
  archived: boolean
  wantedPending: boolean
  downloadPending: boolean
  volumeRowActions: ChapterVolumeRowActions
  hasAnimeMarkers: boolean
  spanRowActions: ChapterSpanRowActions
  animeMarkers: ReadonlyMap<number, AnimeMarker[]>
  noteCounts: ReadonlyMap<number, NoteCountDto>
  queueByChapterId: ReadonlyMap<number | null, QueueItemDto>
  selectMode: boolean
  selected: ReadonlySet<number>
  foldedSpans: ReadonlySet<string>
  spanForMarker: (num: number, kind: 'start' | 'end', label: string) => AnimeSpan | undefined
  enabledMappings: number
  archivedReason: string | null | undefined
  canDelete: boolean
  canSaveOffline: boolean
  offlineRecords: ReadonlyMap<number, OfflineChapter>
  offlineProgress: ReadonlyMap<number, SaveProgress>
  downloadingChapterIds: ReadonlySet<number>
  upgradePending: boolean
  upgradingChapterId: number | undefined
  fileOrigin: (name: string, releaseName: string | null) => FileOrigin
  renderLabel: (label: string | MessageDescriptor) => string
  chapterRowActions: ChapterRowActions
  /** The chapter Read opens, marked in its row. */
  nextChapterId: number | undefined
}

/**
 * Isolates `useChapterTableWindow` inside the table body so scroll-driven window slice updates
 * only re-render the visible rows rather than the entire series page.
 */
export const ChapterTableBody = memo(function ChapterTableBody({
  shownRows,
  chapterTbody,
  setChapterTbody,
  groupingActive,
  chapterRowsAsList,
  layoutResetKey,
  chapterColumnCount,
  chapterRowsLoading,
  placesRef,
  onWindowChange,
  readProgress,
  volumeProgressMaps,
  volumeQueueMaps,
  volumeQueueStates,
  animeRanges,
  readTracking,
  volumeNameSpan,
  volumeProgressSpan,
  canEditMetadata,
  canDownload,
  archived,
  wantedPending,
  downloadPending,
  volumeRowActions,
  hasAnimeMarkers,
  spanRowActions,
  animeMarkers,
  noteCounts,
  queueByChapterId,
  selectMode,
  selected,
  foldedSpans,
  spanForMarker,
  enabledMappings,
  archivedReason,
  canDelete,
  canSaveOffline,
  offlineRecords,
  offlineProgress,
  downloadingChapterIds,
  upgradePending,
  upgradingChapterId,
  fileOrigin,
  renderLabel,
  chapterRowActions,
  nextChapterId,
}: ChapterTableBodyProps) {
  const tableWindow = useChapterTableWindow(
    shownRows,
    chapterTbody,
    groupingActive,
    chapterRowsAsList,
    layoutResetKey,
  )

  useLayoutEffect(() => {
    placesRef.current = tableWindow.places
  }, [placesRef, tableWindow.places])

  // Only when it moves on, not when the page first learns which one is next.
  const wasNext = useRef(nextChapterId)
  useLayoutEffect(() => {
    const before = wasNext.current
    wasNext.current = nextChapterId
    if (before !== undefined && before !== nextChapterId && chapterTbody) moveNextTag(chapterTbody)
  }, [nextChapterId, chapterTbody])

  useEffect(() => {
    onWindowChange()
  }, [onWindowChange, tableWindow.start, tableWindow.end, tableWindow.pinnedVolumeIndex])

  const pickedOf = (chapters: ChapterDto[]): PickedState | undefined => {
    if (!selectMode) return undefined
    const count = chapters.reduce((n, c) => (selected.has(c.id) ? n + 1 : n), 0)
    return count === 0 ? 'none' : count === chapters.length ? 'all' : 'some'
  }

  const renderRow = (row: RenderedRow, index: number, pinned = false) => {
    if (row.kind === 'volume') {
      return (
        <ChapterVolumeRow
          key={`volume:${row.group.key}`}
          group={row.group}
          collapsed={row.collapsed}
          done={row.done}
          asList={chapterRowsAsList}
          readProgress={volumeProgressMaps.get(row.group.key) ?? readProgress}
          queueStates={volumeQueueMaps.get(row.group.key) ?? volumeQueueStates}
          seasons={animeRanges}
          readTracking={readTracking}
          nameSpan={volumeNameSpan}
          progressSpan={volumeProgressSpan}
          columnCount={chapterColumnCount}
          gapBefore={!pinned && hasVolumeGap(shownRows, index)}
          canEditMetadata={canEditMetadata}
          canDownload={canDownload}
          downloadDisabled={archived}
          wantedPending={wantedPending}
          downloadPending={downloadPending}
          picked={pickedOf(row.group.chapters)}
          actions={volumeRowActions}
          rowIndex={index}
          pinned={pinned}
        />
      )
    }
    if (row.kind === 'span') {
      return (
        <ChapterSpanRow
          key={`span:${row.span.key}`}
          span={row.span}
          rows={row.rows}
          readProgress={readProgress}
          hasAnimeMarkers={hasAnimeMarkers}
          readTracking={readTracking}
          canEditMetadata={canEditMetadata}
          wantedPending={wantedPending}
          picked={pickedOf(row.rows)}
          actions={spanRowActions}
          rowIndex={index}
        />
      )
    }
    const c = row.chapter
    const markers = c.number === null ? undefined : animeMarkers.get(c.number)
    return (
      <ChapterRow
        key={c.id}
        chapter={c}
        next={c.id === nextChapterId}
        progress={readProgress.get(c.id)}
        noteCounts={noteCounts.get(c.id)}
        queueItem={queueByChapterId.get(c.id)}
        selectMode={selectMode}
        selected={selectMode && selected.has(c.id)}
        hasAnimeMarkers={hasAnimeMarkers}
        markers={markers}
        foldedSpans={markers ? foldedSpans : undefined}
        spanForMarker={spanForMarker}
        spanFoldable={!groupingActive}
        canEditMetadata={canEditMetadata}
        canDownload={canDownload}
        canDelete={canDelete}
        canFindBetterCopy={enabledMappings > 1}
        sourceToolsDisabledReason={archivedReason}
        canSaveOffline={canSaveOffline}
        offline={offlineRecords.get(c.id)}
        offlineSaving={offlineProgress.get(c.id)}
        wantedPending={false}
        readPending={false}
        downloadPending={downloadingChapterIds.has(c.id)}
        upgradePending={upgradePending}
        upgradingThis={upgradePending && upgradingChapterId === c.id}
        fileOrigin={fileOrigin}
        renderLabel={renderLabel}
        actions={chapterRowActions}
        rowIndex={index}
      />
    )
  }

  const pinnedRow =
    tableWindow.pinnedVolumeIndex !== null
      ? shownRows[tableWindow.pinnedVolumeIndex]
      : null
  const visibleSlice = shownRows.slice(tableWindow.start, tableWindow.end)

  return (
    <Table.Tbody ref={setChapterTbody}>
      {chapterRowsLoading ? (
        <ChapterRowSkeletons count={8} />
      ) : (
        <>
          {pinnedRow && renderRow(pinnedRow, tableWindow.pinnedVolumeIndex!, true)}
          {tableWindow.padTop > 0 && (
            <tr
              key="virtual-pad-top"
              className="chapter-virtual-spacer"
              aria-hidden
              style={{ height: tableWindow.padTop }}
            >
              <td colSpan={chapterColumnCount} />
            </tr>
          )}
          {visibleSlice.map((row, offset) => renderRow(row, tableWindow.start + offset))}
          {tableWindow.padBottom > 0 && (
            <tr
              key="virtual-pad-bottom"
              className="chapter-virtual-spacer"
              aria-hidden
              style={{ height: tableWindow.padBottom }}
            >
              <td colSpan={chapterColumnCount} />
            </tr>
          )}
        </>
      )}
    </Table.Tbody>
  )
})

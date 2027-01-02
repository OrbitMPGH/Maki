import { useMemo, useState } from 'react'
import { plural, t as staticT } from '@lingui/core/macro'
import { ApiError } from '../../api/client'
import {
  useClearDelisted,
  useDeleteChapterFiles,
  useDeleteChapters,
  useDownloadChapters,
  useSearchChapter,
  useSetChaptersWanted,
  useToggleChapterWanted,
  useUnlinkChapters,
} from '../../api/hooks'
import {
  type ChapterReadState,
  useRestoreChaptersState,
  useSetChapterRead,
  useSetChaptersState,
} from '../../api/reader'
import { offersPermanentDelete } from '../../api/recycleBin'
import { useSetFileTrusted, useUpgradeChapterNow } from '../../api/upgrades'
import { useRemoveOfflineChapter } from '../../components/OfflineRemoval'
import { chapterLabel } from '../../components/series/chapterTable'
import { chaptersUpTo } from '../../components/series/readUpTo'
import type {
  ChapterRowActions,
  ChapterSpanRowActions,
  ChapterVolumeRowActions,
} from '../../components/series/ChapterTableRows'
import { dropGone } from '../../lib/selection'
import { notifications } from '../../lib/toast'
import { useStableActions } from '../../lib/useStableActions'
import { saveChaptersOffline } from '../../pwa/offlineChapters'
import { notify } from './shared'
import type { ChapterList } from './useChapterList'
import type { ChapterPicks, ChapterSelection } from './useChapterPicks'
import type { ChapterPlace } from './useChapterPlace'
import type { SeriesPage } from './useSeriesPage'
import type { SeriesWindowsState } from './useSeriesWindows'

/** Everything a chapter row, a volume heading, a folded season and the selection bar can do. */
export function useChapterActions(page: SeriesPage, windows: SeriesWindowsState, picks: ChapterPicks, list: ChapterList, place: ChapterPlace, selection: ChapterSelection) {
  const { seriesId, chapters, series, readStateFor, archived, refetchChapters } = page
  const { exitSelectMode, selected, selectMode, setSelected } = picks
  const { toggleVolumeInPlace } = place
  const { clickChapterRow, selectChapters, togglePicks } = selection
  const { toggleSpanFold, setMarkerRef } = list.seasons
  const setRead = useSetChapterRead(seriesId)
  const removeOfflineChapter = useRemoveOfflineChapter()
  const search = useSearchChapter()
  const [downloadingChapterIds, setDownloadingChapterIds] = useState<Set<number>>(() => new Set())
  const toggleWanted = useToggleChapterWanted()
  const downloadChapters = useDownloadChapters()
  const setFileTrusted = useSetFileTrusted()
  const upgradeChapterNow = useUpgradeChapterNow()
  const unlinkChapters = useUnlinkChapters()
  const setChaptersWanted = useSetChaptersWanted()
  const clearDelisted = useClearDelisted()
  const deleteChapters = useDeleteChapters()
  const deleteChapterFiles = useDeleteChapterFiles()
  // Which delete dialog the server answered with "the recycle bin cannot take these".
  const [binRefused, setBinRefused] = useState<'chapters' | 'files' | null>(null)
  const onBinRefused = (dialog: 'chapters' | 'files') => (error: unknown) => {
    if (offersPermanentDelete(error)) setBinRefused(dialog)
  }
  const deleteFileIds = windows.shown('deleteFiles')
  const removing = windows.isOpen('removeChapters')

  const keepDelisted = (chapterIds: number[]) =>
    clearDelisted.mutate(chapterIds, {
      onSuccess: (r) => {
        notify.ok(plural(r.cleared, { one: 'Kept # chapter', other: 'Kept # chapters' }))
        exitSelectMode()
      },
    })

  // What "Delete files" will actually touch: a volume file backs several chapters, and the server
  // removes it from all of them, so the dialog has to say so before anyone confirms.
  const deleteFilesPlan = useMemo(() => {
    if (!deleteFileIds || !chapters) return null
    const named = new Set(deleteFileIds)
    const paths = new Set(
        chapters.filter((c) => named.has(c.id) && c.hasFile && c.filePath).map((c) => c.filePath!),
    )
    const affected = chapters.filter((c) => c.hasFile && c.filePath && paths.has(c.filePath))
    return { files: paths.size, others: affected.filter((c) => !named.has(c.id)).length }
  }, [deleteFileIds, chapters])

  // Files "Remove chapters" takes along: the server keeps one that a chapter outside the selection still uses.
  const removedChapterFiles = useMemo(() => {
    if (!removing) return 0
    const paths = new Set<string>()
    const kept = new Set<string>()
    for (const c of chapters ?? []) {
      if (c.hasFile && c.filePath) (selected.has(c.id) ? paths : kept).add(c.filePath)
    }
    return [...paths].filter((path) => !kept.has(path)).length
  }, [removing, chapters, selected])
  const setChaptersState = useSetChaptersState(seriesId)
  const restoreChaptersState = useRestoreChaptersState(seriesId)

  /**
   * Applies a read state to a set of chapters and reports what happened. Shared by the selection bar
   * and the row menus so they can't drift on which queries get invalidated. On more than one chapter
   * the toast offers Undo, which puts back the rows as the server found them.
   */
  const applyReadState = (chapterIds: number[], state: ChapterReadState) => {
    if (chapterIds.length === 0) return
    // `mutate` only answers for the last of two calls, and the first one's Undo would never show.
    setChaptersState.mutateAsync({ chapterIds, state }).then(
        ({ updated, before }) => {
          const message =
              state === 'watched'
                  ? plural(updated, { one: 'Marked watched: # chapter', other: 'Marked watched: # chapters' })
                  : state === 'read'
                      ? plural(updated, { one: 'Marked read: # chapter', other: 'Marked read: # chapters' })
                      : plural(updated, { one: 'Marked unread: # chapter', other: 'Marked unread: # chapters' })
          if (chapterIds.length > 1 && before.length > 0) {
            notifications.undo({
              autoClose: 8000,
              name: series?.displayTitle,
              cover: series?.coverUrl,
              did: message,
              onUndo: () => restoreChaptersState.mutateAsync(before),
            })
          } else notify.ok(message)
        },
        () => {}, // the global handler has said why
    )
  }

  /**
   * Sets Wanted across a set of chapters. Shared by the select-mode toolbar's Want/Don't want and
   * the folded-span switch, so the two can't drift on wording or on what gets invalidated.
   */
  const applyWanted = (chapterIds: number[], wanted: boolean) => {
    if (chapterIds.length === 0) return
    setChaptersWanted.mutate(
        { chapterIds, wanted },
        {
          onSuccess: (r) =>
              notify.ok(
                  wanted
                      ? plural(r.updated, { one: 'Want # chapter', other: 'Want # chapters' })
                      : plural(r.updated, { one: 'No longer want # chapter', other: 'No longer want # chapters' }),
              ),
        },
    )
  }

  // The rows are memoized, so everything they call goes through these stable objects: a handler
  // that changed identity every render would re-render all of them on any state change at all.
  const chapterRowActions = useStableActions<ChapterRowActions>({
    clickRow: clickChapterRow,
    toggleWanted: (chapterId, wanted) => toggleWanted.mutate({ chapterId, wanted }),
    setRead: (chapterId, read) => setRead.mutate({ chapterId, read }),
    link: (chapterId) => windows.open('linkChapters', [chapterId]),
    download: (chapterId, chapterLbl) => {
      if (downloadingChapterIds.has(chapterId)) return
      setDownloadingChapterIds((prev) => {
        const next = new Set(prev)
        next.add(chapterId)
        return next
      })
      // `mutateAsync` resolves per call so overlapping single-chapter downloads each fire their
      // own toast and clear their own spinner (TanStack Query only runs `mutate` callbacks for the latest).
      void search
        .mutateAsync(chapterId)
        .then(() => notify.ok(staticT`Queued ${chapterLbl}`))
        .catch(() => {})
        .finally(() => {
          setDownloadingChapterIds((prev) => {
            if (!prev.has(chapterId)) return prev
            const next = new Set(prev)
            next.delete(chapterId)
            return next
          })
        })
    },
    pickChapter: (chapter) => windows.open('pickSource', chapter),
    upgradeNow: (chapterId) =>
      upgradeChapterNow.mutate(chapterId, {
        onSuccess: (result) => {
          windows.open('upgradeResult', result)
        },
        onError: (error) => {
          notify.err(
              error instanceof ApiError && error.status === 409
                  ? staticT`A scan is already running`
                  : staticT`Couldn't run the scan`,
          )
        },
      }),
    setTrusted: (fileId, trusted) => setFileTrusted.mutate({ fileId, trusted }),
    deleteFile: (chapterId) => windows.open('deleteFiles', [chapterId]),
    saveOffline: (chapterId) => void saveChaptersOffline([{ chapterId, seriesId }]),
    removeOffline: (chapterId) => {
      const chapter = chapters?.find((c) => c.id === chapterId)
      const label = chapter ? chapterLabel(chapter) : staticT`Chapter ${chapterId}`
      removeOfflineChapter(chapterId, label, series?.displayTitle ?? '')
    },
    openNotes: (chapterId) => windows.open('notes', chapterId),
    unreadUpTo: (chapterId) =>
      chaptersUpTo(chapters ?? [], chapterId)
        .filter((c) => c.hasFile && !readStateFor(c).read)
        .map((c) => c.id),
    markRead: (chapterIds) => applyReadState(chapterIds, 'read'),
    toggleSpanFold,
    setMarkerRef,
  })
  const spanRowActions = useStableActions<ChapterSpanRowActions>({
    applyWanted,
    applyReadState,
    selectChapters,
    togglePicks,
    toggleSpanFold,
  })

  const volumeRowActions = useStableActions<ChapterVolumeRowActions>({
    applyWanted,
    applyReadState,
    download: (chapterIds) => {
      if (archived || chapterIds.length === 0) return
      downloadChapters.mutate(chapterIds, {
        onSuccess: (r) =>
          r.queued > 0
            ? notify.ok(plural(r.queued, { one: 'Queued # chapter', other: 'Queued # chapters' }))
            : notify.info(r.error ?? staticT`Nothing to queue, those chapters are already on disk`),
      })
    },
    selectChapters,
    togglePicks,
    toggleVolume: toggleVolumeInPlace,
  })

  const closeRemoveChapters = () => {
    windows.close('removeChapters')
    setBinRefused(null)
  }

  const removeChapters = (permanent = false) =>
    deleteChapters.mutate(
      { chapterIds: [...selected], permanent },
      {
        onSuccess: (r) => {
          notify.ok(plural(r.deleted, { one: 'Removed # chapter', other: 'Removed # chapters' }))
          closeRemoveChapters()
          exitSelectMode()
        },
        onError: onBinRefused('chapters'),
      },
    )

  /** Whether a window that is done acted on the picks. One opened from a single row leaves them alone. */
  const wasOnPicks = (ids: number[] | null) =>
    selectMode && ids?.length === selected.size && ids.every((id) => selected.has(id))

  const closeDeleteFiles = () => {
    windows.close('deleteFiles')
    setBinRefused(null)
  }

  const deleteFilesOf = (permanent = false) =>
    deleteChapterFiles.mutate(
      { chapterIds: deleteFileIds ?? [], permanent },
      {
        onSuccess: (r) => {
          const gone = r.deleted + r.kept
          if (gone > 0) {
            notify.ok(
              permanent
                ? plural(gone, { one: 'Deleted # file', other: 'Deleted # files' })
                : plural(gone, { one: 'Moved # file to the recycle bin', other: 'Moved # files to the recycle bin' }),
            )
          }
          if (r.failed > 0) {
            notify.err(
              plural(r.failed, {
                one: "Couldn't delete # file, check the log",
                other: "Couldn't delete # files, check the log",
              }),
            )
          }
          closeDeleteFiles()
          if (!wasOnPicks(deleteFileIds)) return
          if (r.failed === 0) exitSelectMode()
          else {
            // The server says how many it refused, not which: those are the picks that still have a file.
            void refetchChapters().then(({ data }) => {
              if (!data) return
              const onDisk = new Set(data.filter((c) => c.hasFile).map((c) => c.id))
              setSelected((s) => dropGone(s, onDisk))
            })
          }
        },
        onError: onBinRefused('files'),
      },
    )

  return {
    downloadingChapterIds,
    downloadChapters,
    upgradeChapterNow,
    unlinkChapters,
    setChaptersWanted,
    clearDelisted,
    deleteChapters,
    deleteChapterFiles,
    binRefused,
    keepDelisted,
    deleteFilesPlan,
    removedChapterFiles,
    setChaptersState,
    applyReadState,
    applyWanted,
    chapterRowActions,
    spanRowActions,
    volumeRowActions,
    closeRemoveChapters,
    removeChapters,
    wasOnPicks,
    closeDeleteFiles,
    deleteFilesOf,
  }
}

export type ChapterActions = ReturnType<typeof useChapterActions>

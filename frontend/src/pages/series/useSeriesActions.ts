import type { MouseEvent } from 'react'
import { plural, t as staticT } from '@lingui/core/macro'
import { useQueryClient } from '@tanstack/react-query'
import { useNavigate } from 'react-router-dom'
import {
  type QueuedDownloads,
  seriesDetailKey,
  useDownloadNext,
  useRefreshSeries,
  useRestoreSeries,
  useSearchMissing,
  useStartReread,
  useStopReread,
} from '../../api/hooks'
import { continueAfterReader } from '../../api/reader'
import type { SeriesDto } from '../../api/types'
import { useChangeReadingStatus } from '../../components/series/ReadingStatus'
import { showRestoreResult } from '../../components/series/restoreToast'
import { rememberShown } from '../../lib/shownProgress'
import { notifications } from '../../lib/toast'
import { notify } from './shared'
import type { SeriesPage } from './useSeriesPage'
import type { SeriesWindowsState } from './useSeriesWindows'

const LARGE_WANTED_DOWNLOAD_THRESHOLD = 50

/** What more than one part of the page can start: downloads, archiving and restoring, a refresh. */
export function useSeriesActions(page: SeriesPage, windows: SeriesWindowsState) {
  const { seriesId, missingWanted, canDownload, pendingProposal, series } = page
  const restoreSeries = useRestoreSeries()
  const refresh = useRefreshSeries()
  const searchMissing = useSearchMissing()
  const downloadNext = useDownloadNext()
  const changeReadingStatus = useChangeReadingStatus()
  const queryClient = useQueryClient()
  const navigate = useNavigate()
  const startReread = useStartReread()
  const stopReread = useStopReread()

  const queuedWithVolumes = ({ queued, volumes }: QueuedDownloads) =>
      queued > 0
          ? staticT`Queued ${plural(volumes, { one: '# volume', other: '# volumes' })} and ${plural(queued, { one: '# chapter', other: '# chapters' })}`
          : plural(volumes, { one: 'Queued # volume', other: 'Queued # volumes' })

  const queueNext = (count: number) => {
    downloadNext.mutate(
        { seriesId, count },
        {
          onSuccess: (r) => {
            windows.close('nextCount')
            if (r.volumes > 0) notify.ok(queuedWithVolumes(r))
            else if (r.queued > 0) notify.ok(plural(r.queued, { one: 'Queued # chapter', other: 'Queued # chapters' }))
            else notify.info(staticT`Nothing left to queue. Every wanted chapter is on disk or already queued.`)
          },
        },
    )
  }

  const queueAllWanted = () =>
      searchMissing.mutate(seriesId, {
        onSuccess: (r) =>
            notify.ok(
                r.volumes > 0
                    ? queuedWithVolumes(r)
                    : plural(r.queued, { one: 'Queued # missing chapter', other: 'Queued # missing chapters' }),
            ),
      })

  const requestQueueAllWanted = () => {
    // A pending volume release may bring these chapters in one download, so say so before the sources go.
    if (missingWanted >= LARGE_WANTED_DOWNLOAD_THRESHOLD || (canDownload && pendingProposal)) {
      windows.open('downloadAll')
      return
    }
    queueAllWanted()
  }

  const openArchiveDialog = () => windows.open('archive')

  const restoreArchived = (redownloadRemoved: boolean) =>
    restoreSeries.mutate(
      { id: seriesId, redownloadRemoved },
      {
        onSuccess: (result) => {
          windows.close('restore')
          showRestoreResult(result, redownloadRemoved)
        },
      },
    )

  // With every file gone there is a choice to make about fetching them again; otherwise nothing to ask.
  const restoreFromMenu = () =>
    series?.chapterFileCount === 0 && series.removedChapterCount > 0 ? windows.open('restore') : restoreArchived(false)

  const readAgain = () =>
    startReread.mutate(
      { seriesId },
      {
        onSuccess: ({ startedAt, chapterId }) => {
          const total = page.progress.readable
          queryClient.setQueryData<SeriesDto>(
            seriesDetailKey(seriesId),
            (now) =>
              now && {
                ...now,
                ending: {
                  state: 'again',
                  last: null,
                  seconds: null,
                  sittings: null,
                  first: now.ending?.first ?? now.ending?.last ?? null,
                  reread: { startedAt, read: 0, total },
                },
              },
          )
          // The reader opens over the finished page, and coming back starts from the new count.
          rememberShown(seriesId, { read: 0, readable: total, nextChapterId: chapterId, page: 0 })
          navigate(`/read/${chapterId}`)
        },
      },
    )

  const stopReadingAgain = () => {
    if (!series) return
    const { displayTitle: name, coverUrl: cover } = series
    stopReread.mutate(seriesId, {
      onSuccess: ({ startedAt }) => {
        if (!startedAt) return
        notifications.undo({
          name,
          cover,
          did: staticT`Stopped reading it again`,
          onUndo: () => startReread.mutateAsync({ seriesId, startedAt }),
        })
      },
    })
  }

  /** On the Read button: right after the reader it may still name the chapter that was just read, so it asks first. */
  const openNext = (event: MouseEvent) => {
    const { held, skip } = page.reading
    if (!held || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return
    event.preventDefault()
    void continueAfterReader(queryClient, seriesId).then((next) => {
      if (next) navigate(`/read/${next.chapterId}`)
      else skip()
    })
  }

  return {
    readAgain,
    startingAgain: startReread.isPending,
    stopReadingAgain,
    openNext,
    restoreSeries,
    refresh,
    searchMissing,
    downloadNext,
    changeReadingStatus,
    queueNext,
    queueAllWanted,
    requestQueueAllWanted,
    openArchiveDialog,
    restoreArchived,
    restoreFromMenu,
  }
}

export type SeriesActions = ReturnType<typeof useSeriesActions>

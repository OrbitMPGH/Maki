import { Suspense, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { t as staticT } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import {
  useArchiveSeries,
  useDeleteSeries,
  useRemoveArchivedFiles,
  useRestoreSeries,
  useSetRating,
} from '../../api/hooks'
import { offersPermanentDelete } from '../../api/recycleBin'
import { useLinkSeriesMetadata } from '../../api/seriesMetadata'
import { otherTitles, readableTitles } from '../../api/titles'
import type { SeriesDto } from '../../api/types'
import { LazyBoundary, LazyWindow, notifyLazyLoadFailed } from '../../components/LazyOverlay'
import { chapterLabel } from '../../components/series/chapterTable'
import { archivedFilesLeft, filesLeftBehind, filesNotRemoved } from '../../lib/filesLeftBehind'
import { ratesProvisionally } from '../../lib/rating'
import { retryableLazy } from '../../lib/retryableLazy'
import { notifications } from '../../lib/toast'
import { notify } from './shared'
import type { SeriesActions } from './useSeriesActions'
import type { SeriesPage } from './useSeriesPage'
import { type SeriesWindowsState, useOpened } from './useSeriesWindows'

const INLINE_WINDOWS = ['downloadAll', 'nextCount', 'comicInfo', 'move', 'removeOffline', 'request'] as const

const LazySeriesInlineWindows = retryableLazy(() =>
  import('./SeriesInlineWindows').then((m) => ({ default: m.SeriesInlineWindows })),
)
const LazyNotesPanel = retryableLazy(() => import('../../components/notes/NotesPanel'))
const LazyReleaseSearchModal = retryableLazy(() =>
  import('../../components/ReleaseSearchModal').then((m) => ({ default: m.ReleaseSearchModal })),
)
const LazyRenameSeriesModal = retryableLazy(() =>
  import('../../components/RenameSeriesModal').then((m) => ({ default: m.RenameSeriesModal })),
)
const LazyRemoveArchivedFilesDialog = retryableLazy(() =>
  import('../../components/series/RemoveArchivedFilesDialog').then((m) => ({ default: m.RemoveArchivedFilesDialog })),
)
const LazyArchiveSeriesDialog = retryableLazy(() =>
  import('../../components/series/ArchiveSeriesDialog').then((m) => ({ default: m.ArchiveSeriesDialog })),
)
const LazyRemoveSeriesDialog = retryableLazy(() =>
  import('../../components/series/RemoveSeriesDialog').then((m) => ({ default: m.RemoveSeriesDialog })),
)
const LazyUndoConversionModal = retryableLazy(() =>
  import('../../components/series/UndoConversionModal').then((m) => ({ default: m.UndoConversionModal })),
)
const LazyRestoreSeriesDialog = retryableLazy(() =>
  import('../../components/series/RestoreSeriesDialog').then((m) => ({ default: m.RestoreSeriesDialog })),
)
const LazyEditMetadataModal = retryableLazy(() =>
  import('../../components/series/EditMetadataModal').then((m) => ({ default: m.EditMetadataModal })),
)
const LazyMetadataHistoryModal = retryableLazy(() =>
  import('../../components/series/MetadataHistoryModal').then((m) => ({ default: m.MetadataHistoryModal })),
)
const LazyImportMatchFinder = retryableLazy(() =>
  import('../../components/import/ImportMatchFinder').then((m) => ({ default: m.ImportMatchFinder })),
)
const LazyUpgradeNowResultModal = retryableLazy(() =>
  import('../../components/series/UpgradeNowResultModal').then((m) => ({ default: m.UpgradeNowResultModal })),
)
const LazySourceCompareModal = retryableLazy(() =>
  import('../../components/SourceCompareModal').then((m) => ({ default: m.SourceCompareModal })),
)
const LazySeriesScanlationGroupsModal = retryableLazy(() =>
  import('../../components/ScanlationGroupsModal').then((m) => ({ default: m.SeriesScanlationGroupsModal })),
)

/** The windows that open over the whole page. Each one loads and mounts when it is first opened. */
export function SeriesWindows({
  page,
  series,
  windows,
  actions,
}: {
  page: SeriesPage
  series: SeriesDto
  windows: SeriesWindowsState
  actions: SeriesActions
}) {
  const { t, i18n } = useLingui()
  const navigate = useNavigate()
  const {
    chapters,
    readStateFor,
    canDownload,
    seriesId,
    canEditMetadata,
    can,
    canDelete,
    hasGroupSource,
    conversionHistory,
  } = page
  const { restoreSeries, restoreArchived, refresh } = actions
  const deleteSeries = useDeleteSeries()
  const archiveSeries = useArchiveSeries()
  const undoArchive = useRestoreSeries({ silent: true })
  const removeArchivedFiles = useRemoveArchivedFiles()
  const linkMetadata = useLinkSeriesMetadata()
  const saveLeavingRating = useSetRating({ silent: true })
  const [{ archiveRemoveFiles, leavingRating }, setArchive] = useOpened(windows, 'archive', {
    archiveRemoveFiles: false,
    leavingRating: null as number | null,
  })
  const [{ deleteSeriesFiles }, setRemoval] = useOpened(windows, 'removeSeries', { deleteSeriesFiles: false })
  // Which dialog the server answered with "the recycle bin cannot take these".
  const [binRefused, setBinRefused] = useState<'series' | 'archive' | 'archiveFiles' | null>(null)
  const onBinRefused = (dialog: 'series' | 'archive' | 'archiveFiles') => (error: unknown) => {
    if (offersPermanentDelete(error)) setBinRefused(dialog)
  }

  const inlineOpen = INLINE_WINDOWS.some((name) => windows.isOpen(name))
  const [inlineLoaded, setInlineLoaded] = useState(false)
  const [inlineAttempt, setInlineAttempt] = useState(0)
  if (inlineOpen && !inlineLoaded) setInlineLoaded(true)

  const altTitles = readableTitles(series.altTitles ?? [], i18n.locale)
  const releaseSearchTitles = [
    series.title,
    ...otherTitles(altTitles, series.originalTitle, series.title).map((x) => x.title),
  ].slice(0, 6)
  const seriesTitle = series.title
  const pickChapter = windows.shown('pickSource')
  const notesFor = windows.kept('notes')
  const notesChapter = notesFor === null ? undefined : chapters?.find((c) => c.id === notesFor)
  const notesChapterRead = notesChapter ? readStateFor(notesChapter) : null

  const removeSeries = (permanent = false) =>
    deleteSeries.mutate(
      { id: series.id, deleteFiles: deleteSeriesFiles, permanent },
      {
        onSuccess: (failedFiles) => {
          if (failedFiles > 0) notify.warn(filesLeftBehind(failedFiles))
          else notify.ok(staticT`Series removed`)
          navigate('/library')
        },
        onError: onBinRefused('series'),
      },
    )

  const removeArchivedSeriesFiles = (permanent = false) =>
    removeArchivedFiles.mutate(
      { id: series.id, permanent },
      {
        onSuccess: ({ failed }) => {
          windows.close('removeFiles')
          setBinRefused(null)
          if (failed > 0) notify.warn(filesNotRemoved(failed))
          else notify.ok(staticT`Files removed`)
        },
        onError: onBinRefused('archiveFiles'),
      },
    )

  const showArchivedToast = (filesKept: boolean) => {
    const did = staticT({ message: 'Archived', context: 'series' })
    if (!filesKept) {
      notifications.show({ color: 'var(--ok)', autoClose: 4000, message: did })
      return
    }
    notifications.undo({
      autoClose: 8000,
      name: series.displayTitle,
      cover: series.coverUrl,
      did,
      onUndo: () => undoArchive.mutateAsync({ id: series.id }),
    })
  }

  const archiveCurrent = (permanent = false) =>
    archiveSeries.mutate(
      { id: series.id, removeFiles: archiveRemoveFiles, permanent },
      {
        onSuccess: ({ failed }) => {
          windows.close('archive')
          setBinRefused(null)
          if (failed > 0) notify.warn(archivedFilesLeft(failed))
          else showArchivedToast(!archiveRemoveFiles)
          if (leavingRating != null) {
            saveLeavingRating.mutate(
              { seriesId: series.id, rating: leavingRating },
              { onError: () => notify.err(staticT`Archived, but your rating didn't save`) },
            )
          }
        },
        onError: onBinRefused('archive'),
      },
    )

  return (
    <>
      {inlineLoaded && (
        <LazyBoundary
          key={inlineAttempt}
          onError={() => {
            LazySeriesInlineWindows.reset()
            for (const name of INLINE_WINDOWS) windows.close(name)
            notifyLazyLoadFailed()
            setInlineLoaded(false)
            setInlineAttempt((n) => n + 1)
          }}
        >
          <Suspense fallback={null}>
            <LazySeriesInlineWindows page={page} series={series} windows={windows} actions={actions} />
          </Suspense>
        </LazyBoundary>
      )}

      <LazyWindow>
        {windows.isOpen('releases') && (
          <LazyReleaseSearchModal
            seriesId={seriesId}
            titles={releaseSearchTitles}
            opened
            onClose={() => windows.close('releases')}
          />
        )}
      </LazyWindow>

      <LazyWindow>
        {windows.isOpen('rename') && (
          <LazyRenameSeriesModal
            seriesId={seriesId}
            opened
            onClose={() => windows.close('rename')}
          />
        )}
      </LazyWindow>

      <LazyWindow>
        {windows.isOpen('metadataHistory') && (
          <LazyMetadataHistoryModal
            seriesId={seriesId}
            opened
            onClose={() => windows.close('metadataHistory')}
          />
        )}
      </LazyWindow>

      <LazyWindow>
        {canEditMetadata && windows.isOpen('editMetadata') && (
          <LazyEditMetadataModal
            series={series}
            opened
            onClose={() => windows.close('editMetadata')}
          />
        )}
      </LazyWindow>

      <LazyWindow>
        {canEditMetadata && windows.isOpen('linkMetadata') && (
          <LazyImportMatchFinder
            name={series.title}
            initialQuery={series.title}
            allowPaste={can('ImportLibrary')}
            picking={linkMetadata.isPending}
            onPick={(match) => {
              const { title } = match
              linkMetadata.mutate(
                { seriesId, providerId: match.providerId },
                {
                  onSuccess: () => {
                    windows.close('linkMetadata')
                    notify.ok(staticT`Linked to ${title}`)
                  },
                },
              )
            }}
            onClose={() => windows.close('linkMetadata')}
          />
        )}
      </LazyWindow>

      <LazyWindow>
        {windows.isOpen('archive') && (
          <LazyArchiveSeriesDialog
            opened
            onClose={() => {
              windows.close('archive')
              setBinRefused(null)
            }}
            title={seriesTitle}
            seriesId={series.id}
            coverUrl={series.coverUrl}
            removeFiles={archiveRemoveFiles}
            onRemoveFilesChange={(archiveRemoveFiles) => setArchive({ archiveRemoveFiles })}
            canRemoveFiles={canDelete}
            loading={archiveSeries.isPending}
            onConfirm={() => archiveCurrent()}
            onConfirmPermanent={binRefused === 'archive' ? () => archiveCurrent(true) : undefined}
            leavingRating={
              ratesProvisionally(series)
                ? {
                    value: leavingRating,
                    soFar: series.provisionalRating ?? null,
                    onChange: (leavingRating) => setArchive({ leavingRating }),
                    breakdown: series.ratingBreakdown ?? null,
                  }
                : undefined
            }
          />
        )}
      </LazyWindow>

      <LazyWindow>
        {windows.isOpen('removeFiles') && (
          <LazyRemoveArchivedFilesDialog
            opened
            onClose={() => {
              windows.close('removeFiles')
              setBinRefused(null)
            }}
            title={t`Remove the files of ${seriesTitle}?`}
            seriesId={series.id}
            coverUrl={series.coverUrl}
            loading={removeArchivedFiles.isPending}
            onConfirm={() => removeArchivedSeriesFiles()}
            onConfirmPermanent={binRefused === 'archiveFiles' ? () => removeArchivedSeriesFiles(true) : undefined}
          />
        )}
      </LazyWindow>

      <LazyWindow>
        {windows.isOpen('restore') && (
          <LazyRestoreSeriesDialog
            opened
            onClose={() => windows.close('restore')}
            seriesId={series.id}
            canDownload={canDownload}
            loading={restoreSeries.isPending}
            onRestore={restoreArchived}
          />
        )}
      </LazyWindow>

      <LazyWindow>
        {windows.isOpen('removeSeries') && (
          <LazyRemoveSeriesDialog
            opened
            onClose={() => {
              windows.close('removeSeries')
              setBinRefused(null)
            }}
            title={t`Remove ${seriesTitle}?`}
            seriesIds={[series.id]}
            coverUrl={series.coverUrl}
            deleteFiles={deleteSeriesFiles}
            onDeleteFilesChange={(deleteSeriesFiles) => setRemoval({ deleteSeriesFiles })}
            loading={deleteSeries.isPending}
            onConfirm={() => removeSeries()}
            onConfirmPermanent={binRefused === 'series' ? () => removeSeries(true) : undefined}
          />
        )}
      </LazyWindow>

      <LazyWindow>
        {hasGroupSource && windows.isOpen('scanlationGroups') && (
          <LazySeriesScanlationGroupsModal
            seriesId={seriesId}
            opened
            onClose={() => windows.close('scanlationGroups')}
            onSaved={() => {
              notify.ok(staticT`Saved. Refreshing chapters to pick up the change.`)
              refresh.mutate(seriesId)
            }}
          />
        )}
      </LazyWindow>

      <LazyWindow>
        {conversionHistory && windows.isOpen('undoConversion') && (
          <LazyUndoConversionModal
            opened
            onClose={() => windows.close('undoConversion')}
            seriesId={seriesId}
            history={conversionHistory}
          />
        )}
      </LazyWindow>

      {/* Keyed on the chapter so each open starts a fresh comparison rather than reusing the
          previous chapter's panels. */}
      <LazyWindow>
        {pickChapter && (
          <LazySourceCompareModal
            key={pickChapter.id}
            seriesId={seriesId}
            mode="pick"
            chapter={pickChapter}
            opened
            onClose={() => windows.close('pickSource')}
          />
        )}
      </LazyWindow>

      {notesChapter && (
        <Suspense fallback={null}>
          <LazyNotesPanel
            key={notesChapter.id}
            opened={windows.isOpen('notes')}
            onClose={() => windows.close('notes')}
            chapterId={notesChapter.id}
            seriesId={seriesId}
            chapterLabel={chapterLabel(notesChapter)}
            spoilerGuard={!(notesChapterRead?.read || notesChapterRead?.watched)}
          />
        </Suspense>
      )}

      <LazyWindow>
        {windows.isOpen('upgradeResult') && (
          <LazyUpgradeNowResultModal
            opened
            result={windows.kept('upgradeResult')}
            onClose={() => windows.close('upgradeResult')}
          />
        )}
      </LazyWindow>
    </>
  )
}

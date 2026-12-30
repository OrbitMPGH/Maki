import { type FormEvent, Suspense, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { plural, t as staticT } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { Button, Checkbox, NumberInput, Radio, Select, Stack, Text } from '@mantine/core'
import { errorText } from '../../api/errorText'
import {
  useArchiveSeries,
  useDeleteSeries,
  useMoveSeries,
  useRemoveArchivedFiles,
  useRestoreSeries,
  useSetRating,
  useUpdateComicInfo,
} from '../../api/hooks'
import { offersPermanentDelete } from '../../api/recycleBin'
import { useCreateSeriesRequest } from '../../api/requests'
import { useLinkSeriesMetadata } from '../../api/seriesMetadata'
import { otherTitles, readableTitles } from '../../api/titles'
import type { SeriesDto } from '../../api/types'
import { LazyOverlay } from '../../components/LazyOverlay'
import { RemoveOfflineSeriesDialog } from '../../components/OfflineRemoval'
import { RequestForm } from '../../components/RequestForm'
import { chapterLabel } from '../../components/series/chapterTable'
import { Modal } from '../../components/ui/Modal'
import { ModalFooter, ModalHeading } from '../../components/ui/ModalShell'
import { TorrentProposalCard } from '../../components/upgrades/TorrentProposalCard'
import { archivedFilesLeft, filesLeftBehind, filesNotRemoved } from '../../lib/filesLeftBehind'
import { IconFileText } from '../../lib/icons'
import { ratesProvisionally } from '../../lib/rating'
import { retryableLazy } from '../../lib/retryableLazy'
import { notifications } from '../../lib/toast'
import { removeSeriesOffline } from '../../pwa/offlineChapters'
import { notify } from './shared'
import type { SeriesActions } from './useSeriesActions'
import type { SeriesPage } from './useSeriesPage'
import { type SeriesWindowsState, useOpened } from './useSeriesWindows'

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
    missingWanted,
    canDownload,
    pendingProposal,
    seriesId,
    canEditMetadata,
    can,
    rootFolders,
    canDelete,
    offlineSaved,
    offlineBytes,
    hasGroupSource,
    conversionHistory,
  } = page
  const { searchMissing, queueAllWanted, queueNext, downloadNext, restoreSeries, restoreArchived, refresh } = actions
  const deleteSeries = useDeleteSeries()
  const archiveSeries = useArchiveSeries()
  const undoArchive = useRestoreSeries({ silent: true })
  const removeArchivedFiles = useRemoveArchivedFiles()
  const moveSeries = useMoveSeries()
  const updateComicInfo = useUpdateComicInfo()
  const linkMetadata = useLinkSeriesMetadata()
  const saveLeavingRating = useSetRating({ silent: true })
  const createRequest = useCreateSeriesRequest()
  const [nextCount, setNextCount] = useState<number | string>(10)
  const [{ replaceComicInfoTitles }, setComicInfo] = useOpened(windows, 'comicInfo', { replaceComicInfoTitles: false })
  const [{ moveTarget, moveFiles }, setMove] = useOpened(windows, 'move', { moveTarget: null as string | null, moveFiles: true })
  const [{ archiveRemoveFiles, leavingRating }, setArchive] = useOpened(windows, 'archive', {
    archiveRemoveFiles: false,
    leavingRating: null as number | null,
  })
  const [{ deleteSeriesFiles }, setRemoval] = useOpened(windows, 'removeSeries', { deleteSeriesFiles: false })
  const [{ requestStart, requestEnd, requestNote }, setRequest] = useOpened(windows, 'request', {
    requestStart: '' as number | '',
    requestEnd: '' as number | '',
    requestNote: '',
  })
  // Which dialog the server answered with "the recycle bin cannot take these".
  const [binRefused, setBinRefused] = useState<'series' | 'archive' | 'archiveFiles' | null>(null)
  const onBinRefused = (dialog: 'series' | 'archive' | 'archiveFiles') => (error: unknown) => {
    if (offersPermanentDelete(error)) setBinRefused(dialog)
  }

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
      <LazyOverlay open={windows.isOpen('downloadAll')}>{(committed, onExited) => (
      <Modal
          opened={committed && windows.isOpen('downloadAll')}
          onExitTransitionEnd={onExited}
          onClose={() => windows.close('downloadAll')}
          title={
            <ModalHeading
                title={plural(missingWanted, {
                  one: 'Download # wanted chapter?',
                  other: 'Download # wanted chapters?',
                })}
            />
          }
      >
        <Stack gap="sm">
          {canDownload && pendingProposal && (
              <>
                <Text size="sm" c="var(--ink-3)">
                  <Trans>A volume release for this series is waiting for your answer. Grabbing it instead may bring these chapters in one download.</Trans>
                </Text>
                <TorrentProposalCard proposal={pendingProposal} banner />
              </>
          )}
          <ModalFooter>
            <Button variant="default" onClick={() => windows.close('downloadAll')}>
              <Trans>Cancel</Trans>
            </Button>
            <Button
                loading={searchMissing.isPending}
                onClick={() => {
                  windows.close('downloadAll')
                  queueAllWanted()
                }}
            >
              {plural(missingWanted, { one: 'Download # chapter', other: 'Download # chapters' })}
            </Button>
          </ModalFooter>
        </Stack>
      </Modal>
      )}</LazyOverlay>

      <LazyOverlay open={windows.isOpen('nextCount')}>{(committed, onExited) => (
      <Modal
          opened={committed && windows.isOpen('nextCount')}
          onExitTransitionEnd={onExited}
          onClose={() => windows.close('nextCount')}
          title={<ModalHeading title={t`Download next chapters`} />}
      >
        <Stack
            component="form"
            gap="sm"
            onSubmit={(e: FormEvent) => {
              e.preventDefault()
              queueNext(Math.max(1, Number(nextCount) || 1))
            }}
        >
          <NumberInput
              label={t`How many`}
              description={
                <Plural value={missingWanted} one="# wanted chapter is missing" other="# wanted chapters are missing" />
              }
              min={1}
              value={nextCount}
              onChange={setNextCount}
              data-autofocus
          />
          <ModalFooter>
            <Button variant="default" onClick={() => windows.close('nextCount')}>
              <Trans>Cancel</Trans>
            </Button>
            <Button type="submit" loading={downloadNext.isPending}>
              <Trans>Download</Trans>
            </Button>
          </ModalFooter>
        </Stack>
      </Modal>
      )}</LazyOverlay>

      {windows.isOpen('releases') && (
        <Suspense fallback={null}>
          <LazyReleaseSearchModal
            seriesId={seriesId}
            titles={releaseSearchTitles}
            opened
            onClose={() => windows.close('releases')}
          />
        </Suspense>
      )}

      {windows.isOpen('rename') && (
        <Suspense fallback={null}>
          <LazyRenameSeriesModal
            seriesId={seriesId}
            opened
            onClose={() => windows.close('rename')}
          />
        </Suspense>
      )}

      <LazyOverlay open={windows.isOpen('comicInfo')}>{(committed, onExited) => (
        <Modal
          opened={committed && windows.isOpen('comicInfo')}
          onExitTransitionEnd={onExited}
          onClose={() => {
            if (!updateComicInfo.isPending) windows.close('comicInfo')
          }}
          closeOnClickOutside={!updateComicInfo.isPending}
          closeOnEscape={!updateComicInfo.isPending}
          withCloseButton={!updateComicInfo.isPending}
          title={
            <ModalHeading
              title={t`Update ComicInfo`}
              description={t`Rewrites ComicInfo.xml inside each CBZ of this series. Hardlinked archives are skipped.`}
            />
          }
        >
          <Checkbox
            mb="lg"
            label={t`Replace existing chapter titles`}
            description={t`Overwrites existing embedded titles with the current chapter title format.`}
            checked={replaceComicInfoTitles}
            disabled={updateComicInfo.isPending}
            onChange={(e) => setComicInfo({ replaceComicInfoTitles: e.currentTarget.checked })}
          />
          <ModalFooter>
            <Button
              variant="default"
              disabled={updateComicInfo.isPending}
              onClick={() => windows.close('comicInfo')}
            >
              <Trans>Cancel</Trans>
            </Button>
            <Button
              leftSection={<IconFileText size={16} />}
              loading={updateComicInfo.isPending}
              onClick={() =>
                updateComicInfo.mutate(
                  { seriesId, replaceTitles: replaceComicInfoTitles },
                  {
                    onSuccess: (r) => {
                      windows.close('comicInfo')
                      const { updated, skippedHardlinks } = r
                      const updatedText = plural(updated, { one: '# file updated', other: '# files updated' })
                      if (skippedHardlinks > 0) {
                        const skippedText = plural(skippedHardlinks, {
                          one: '# hardlinked file skipped',
                          other: '# hardlinked files skipped',
                        })
                        notify.ok(t`${updatedText}, ${skippedText}`)
                      } else {
                        notify.ok(updatedText)
                      }
                    },
                    onError: (err) => {
                      notify.err(errorText(err))
                    },
                  },
                )
              }
            >
              <Trans>Update</Trans>
            </Button>
          </ModalFooter>
        </Modal>
      )}</LazyOverlay>

      {windows.isOpen('metadataHistory') && (
        <Suspense fallback={null}>
          <LazyMetadataHistoryModal
            seriesId={seriesId}
            opened
            onClose={() => windows.close('metadataHistory')}
          />
        </Suspense>
      )}

      {canEditMetadata && windows.isOpen('editMetadata') && (
        <Suspense fallback={null}>
          <LazyEditMetadataModal
            series={series}
            opened
            onClose={() => windows.close('editMetadata')}
          />
        </Suspense>
      )}

      {canEditMetadata && windows.isOpen('linkMetadata') && (
        <Suspense fallback={null}>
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
        </Suspense>
      )}

      <LazyOverlay open={windows.isOpen('move')}>{(committed, onExited) => (
      <Modal
          opened={committed && windows.isOpen('move')}
          onExitTransitionEnd={onExited}
          onClose={() => windows.close('move')}
          title={
            <ModalHeading
                title={t`Move series`}
                description={
                  <>
                    <Trans>Re-triggers a Kavita scan of both locations either way.</Trans>{' '}
                    <Trans>Blocked while a download for this series is in flight, unless Maki isn't touching the files
                      itself.</Trans>
                  </>
                }
            />
          }
      >
        <Stack gap="md">
          <Select
              label={t`Destination root folder`}
              placeholder={t`Pick a root folder`}
              data={(rootFolders ?? [])
                  .filter((f) => f.id !== series.rootFolderId)
                  .map((f) => ({ value: String(f.id), label: f.path }))}
              value={moveTarget}
              onChange={(moveTarget) => setMove({ moveTarget })}
              comboboxProps={{ withinPortal: true }}
          />
          <Radio.Group
              label={t`Files`}
              value={moveFiles ? 'move' : 'already-moved'}
              onChange={(v) => setMove({ moveFiles: v === 'move' })}
          >
            <Stack gap={6} mt={6}>
              <Radio value="move" label={t`Move the files on disk to the new root folder`} />
              <Radio
                  value="already-moved"
                  label={t`Just point the series at the new root folder, I already moved the files`}
              />
            </Stack>
          </Radio.Group>
          <ModalFooter>
            <Button variant="default" onClick={() => windows.close('move')}>
              <Trans>Cancel</Trans>
            </Button>
            <Button
                loading={moveSeries.isPending}
                disabled={!moveTarget}
                onClick={() =>
                    moveTarget &&
                    moveSeries.mutate(
                        { seriesId, rootFolderId: Number(moveTarget), moveFiles },
                        {
                          onSuccess: () => {
                            notify.ok(staticT`Series moved`)
                            windows.close('move')
                          },
                        },
                    )
                }
            >
              <Trans>Move</Trans>
            </Button>
          </ModalFooter>
        </Stack>
      </Modal>
      )}</LazyOverlay>
      {windows.isOpen('archive') && (
        <Suspense fallback={null}>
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
        </Suspense>
      )}

      {windows.isOpen('removeFiles') && (
        <Suspense fallback={null}>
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
        </Suspense>
      )}

      {windows.isOpen('restore') && (
        <Suspense fallback={null}>
          <LazyRestoreSeriesDialog
            opened
            onClose={() => windows.close('restore')}
            seriesId={series.id}
            canDownload={canDownload}
            loading={restoreSeries.isPending}
            onRestore={restoreArchived}
          />
        </Suspense>
      )}

      <RemoveOfflineSeriesDialog
          opened={windows.isOpen('removeOffline')}
          onClose={() => windows.close('removeOffline')}
          seriesTitle={series.displayTitle}
          chapterCount={offlineSaved}
          bytes={offlineBytes}
          onConfirm={() => {
            windows.close('removeOffline')
            void removeSeriesOffline(seriesId).catch(() => {})
          }}
      />
      {windows.isOpen('removeSeries') && (
        <Suspense fallback={null}>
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
        </Suspense>
      )}

      {hasGroupSource && windows.isOpen('scanlationGroups') && (
        <Suspense fallback={null}>
          <LazySeriesScanlationGroupsModal
            seriesId={seriesId}
            opened
            onClose={() => windows.close('scanlationGroups')}
            onSaved={() => {
              notify.ok(staticT`Saved. Refreshing chapters to pick up the change.`)
              refresh.mutate(seriesId)
            }}
          />
        </Suspense>
      )}

      {conversionHistory && windows.isOpen('undoConversion') && (
        <Suspense fallback={null}>
          <LazyUndoConversionModal
            opened
            onClose={() => windows.close('undoConversion')}
            seriesId={seriesId}
            history={conversionHistory}
          />
        </Suspense>
      )}

      <LazyOverlay open={windows.isOpen('request')}>{(committed, onExited) => (
      <Modal
          opened={committed && windows.isOpen('request')}
          onExitTransitionEnd={onExited}
          onClose={() => windows.close('request')}
          title={<ModalHeading title={t`Request chapters of ${seriesTitle}`} />}
      >
        <RequestForm
            chapterStart={requestStart}
            chapterEnd={requestEnd}
            note={requestNote}
            onChapterStart={(requestStart) => setRequest({ requestStart })}
            onChapterEnd={(requestEnd) => setRequest({ requestEnd })}
            onNote={(requestNote) => setRequest({ requestNote })}
            pending={createRequest.isPending}
            label={t`Send request`}
            onCancel={() => windows.close('request')}
            onSubmit={() =>
                createRequest.mutate(
                    {
                      kind: 'Chapters',
                      seriesId,
                      chapterStart: requestStart === '' ? null : requestStart,
                      chapterEnd: requestEnd === '' ? null : requestEnd,
                      note: requestNote.trim() || null,
                    },
                    {
                      onSuccess: () => {
                        windows.close('request')
                        notify.ok(staticT`Requested, an admin will see it on the Requests page`)
                      },
                    },
                )
            }
        />
      </Modal>
      )}</LazyOverlay>

      {/* Keyed on the chapter so each open starts a fresh comparison rather than reusing the
          previous chapter's panels. */}
      {pickChapter && (
        <Suspense fallback={null}>
          <LazySourceCompareModal
            key={pickChapter.id}
            seriesId={seriesId}
            mode="pick"
            chapter={pickChapter}
            opened
            onClose={() => windows.close('pickSource')}
          />
        </Suspense>
      )}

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

      {windows.isOpen('upgradeResult') && (
        <Suspense fallback={null}>
          <LazyUpgradeNowResultModal
            opened
            result={windows.kept('upgradeResult')}
            onClose={() => windows.close('upgradeResult')}
          />
        </Suspense>
      )}
    </>
  )
}

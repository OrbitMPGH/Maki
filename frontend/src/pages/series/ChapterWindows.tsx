import { useMemo } from 'react'
import { plural } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { Skeleton, Stack, Text } from '@mantine/core'
import { BinNote } from '../../components/BinNote'
import { LazyWindow } from '../../components/LazyOverlay'
import { PermanentDeleteFallback } from '../../components/PermanentDeleteFallback'
import { ConfirmDialog } from '../../components/ui/ConfirmDialog'
import { hiddenPicksItem } from '../../components/ui/hiddenPicks'
import { retryableLazy } from '../../lib/retryableLazy'
import type { ChapterActions } from './useChapterActions'
import type { ChapterPicks, ChapterSelection } from './useChapterPicks'
import type { SeriesPage } from './useSeriesPage'
import type { SeriesWindowsState } from './useSeriesWindows'

const LazyEditChaptersModal = retryableLazy(() =>
  import('../../components/EditChaptersModal').then((m) => ({ default: m.EditChaptersModal })),
)
const LazyLinkChaptersModal = retryableLazy(() =>
  import('../../components/LinkChaptersModal').then((m) => ({ default: m.LinkChaptersModal })),
)
const LazyRelinkFilesModal = retryableLazy(() =>
  import('../../components/RelinkFilesModal').then((m) => ({ default: m.RelinkFilesModal })),
)

/** The windows that belong to the chapter table. They go with its tab. */
export function ChapterWindows({
  page,
  windows,
  picks,
  selection,
  actions,
}: {
  page: SeriesPage
  windows: SeriesWindowsState
  picks: ChapterPicks
  selection: ChapterSelection
  actions: ChapterActions
}) {
  const { t } = useLingui()
  const { chapters, seriesId, canChangeFolder } = page
  const { selectMode, exitSelectMode } = picks
  const { hiddenIds, nameOfChapter, selectedCount, hiddenNames, selectedNoteCount } = selection
  const {
    closeRemoveChapters,
    removeChapters,
    deleteChapters,
    binRefused,
    removedChapterFiles,
    closeDeleteFiles,
    deleteFilesOf,
    deleteChapterFiles,
    deleteFilesPlan,
    wasOnPicks,
  } = actions
  const deleteFileIds = windows.shown('deleteFiles')
  const shownDeleteFileIds = windows.kept('deleteFiles')
  const linkChapterIds = windows.shown('linkChapters')
  const editChapterIds = windows.shown('editChapters')
  const editChapters = useMemo(() => {
    if (!editChapterIds) return []
    const ids = new Set(editChapterIds)
    return (chapters ?? []).filter((c) => ids.has(c.id))
  }, [chapters, editChapterIds])
  const hiddenDeleteFileNames = hiddenIds.filter((id) => deleteFileIds?.includes(id)).map(nameOfChapter)

  return (
    <>
      <ConfirmDialog
          opened={windows.isOpen('removeChapters')}
          onClose={closeRemoveChapters}
          title={plural(selectedCount, { one: 'Remove # chapter?', other: 'Remove # chapters?' })}
          confirmLabel={<Plural value={selectedCount} one="Remove # chapter" other="Remove # chapters" />}
          onConfirm={() => removeChapters()}
          loading={deleteChapters.isPending}
          confirmDisabled={binRefused === 'chapters'}
          items={[
            ...hiddenPicksItem(hiddenNames),
            {
              effect: 'goes',
              label: <Plural value={selectedCount} one="# chapter" other="# chapters" />,
              note: <Trans>Everyone's read history goes too. This can't be undone.</Trans>,
            },
            ...(selectedNoteCount > 0
                ? [{
                    effect: 'goes' as const,
                    label: <Plural value={selectedNoteCount} one="# note on them" other="# notes on them" />,
                  }]
                : []),
            ...(removedChapterFiles > 0
                ? [{
                    effect: 'goes' as const,
                    label: <Plural value={removedChapterFiles} one="# file" other="# files" />,
                    note: <BinNote refused={binRefused === 'chapters'} one={removedChapterFiles === 1} />,
                  }]
                : []),
            {
              effect: 'note',
              label: <Trans>A source that still lists them adds them back</Trans>,
              note: <Trans>Without their history. Fix or remove its mapping first.</Trans>,
            },
          ]}
      >
        {binRefused === 'chapters' && (
            <PermanentDeleteFallback loading={deleteChapters.isPending} onConfirm={() => removeChapters(true)} />
        )}
      </ConfirmDialog>

      <ConfirmDialog
          opened={deleteFileIds !== null}
          onClose={closeDeleteFiles}
          title={
            (shownDeleteFileIds?.length ?? 0) > 1
                ? plural(shownDeleteFileIds!.length, {
                    one: 'Delete the files of # chapter?',
                    other: 'Delete the files of # chapters?',
                  })
                : t`Delete files?`
          }
          confirmLabel={<Trans>Delete files</Trans>}
          onConfirm={() => deleteFilesOf()}
          loading={deleteChapterFiles.isPending}
          confirmDisabled={!deleteFilesPlan || deleteFilesPlan.files === 0 || binRefused === 'files'}
          items={
            deleteFilesPlan && deleteFilesPlan.files > 0
                ? [
                    ...hiddenPicksItem(hiddenDeleteFileNames),
                    {
                      effect: 'goes',
                      label: <Plural value={deleteFilesPlan.files} one="# file" other="# files" />,
                      note: <BinNote refused={binRefused === 'files'} one={deleteFilesPlan.files === 1} />,
                    },
                    ...(deleteFilesPlan.others > 0
                        ? [{
                            effect: 'goes' as const,
                            label: (
                                <Plural
                                    value={deleteFilesPlan.others}
                                    one="# more chapter loses its file"
                                    other="# more chapters lose their file"
                                />
                            ),
                            note: (
                                <Plural
                                    value={deleteFilesPlan.others}
                                    _1="It is in the same volume file."
                                    other="They are in the same volume files."
                                />
                            ),
                          }]
                        : []),
                    {
                      effect: 'stays',
                      label: <Trans>The chapters and their read history</Trans>,
                      note: <Trans>Maki won't download them again unless you ask.</Trans>,
                    },
                  ]
                : undefined
          }
      >
        {!deleteFilesPlan ? (
            <Stack gap={6} aria-hidden>
              <Skeleton h={12} w="90%" radius="sm" />
              <Skeleton h={12} w="60%" radius="sm" />
            </Stack>
        ) : deleteFilesPlan.files === 0 ? (
            <Text size="sm" c="var(--ink-3)">
              <Trans>None of these chapters has a file on disk.</Trans>
            </Text>
        ) : (
            binRefused === 'files' && (
                <PermanentDeleteFallback loading={deleteChapterFiles.isPending} onConfirm={() => deleteFilesOf(true)} />
            )
        )}
      </ConfirmDialog>

      <LazyWindow>
        {windows.isOpen('relink') && (
          <LazyRelinkFilesModal
              seriesId={seriesId}
              opened
              onClose={() => windows.close('relink')}
              onChangeFolder={
                canChangeFolder
                    ? () => {
                        windows.close('relink')
                        windows.open('move')
                      }
                    : undefined
              }
          />
        )}
      </LazyWindow>

      <LazyWindow>
        {editChapterIds !== null && (
          <LazyEditChaptersModal
            chapters={editChapters}
            seriesChapters={chapters ?? []}
            opened
            onClose={() => {
              windows.close('editChapters')
              if (selectMode) exitSelectMode()
            }}
          />
        )}
      </LazyWindow>

      <LazyWindow>
        {linkChapterIds !== null && (
          <LazyLinkChaptersModal
            seriesId={seriesId}
            chapterIds={linkChapterIds}
            opened
            onClose={() => {
              windows.close('linkChapters')
              if (wasOnPicks(linkChapterIds)) exitSelectMode()
            }}
          />
        )}
      </LazyWindow>
    </>
  )
}

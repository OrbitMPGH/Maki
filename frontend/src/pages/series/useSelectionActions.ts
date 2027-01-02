import { plural, t as staticT } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import type { SelectionAction } from '../../components/ui/SelectionBar'
import {
  IconCircleCheck,
  IconDeviceTv,
  IconDownload,
  IconEyeCheck,
  IconEyeOff,
  IconLink,
  IconLinkOff,
  IconMinus,
  IconPencil,
  IconPlus,
  IconRowRemove,
  IconTrash,
} from '../../lib/icons'
import { notify } from './shared'
import type { ChapterActions } from './useChapterActions'
import type { ChapterPicks } from './useChapterPicks'
import type { SeriesPage } from './useSeriesPage'
import type { SeriesWindowsState } from './useSeriesWindows'

/** The buttons of the selection bar over the chapter table. */
export function useSelectionActions(page: SeriesPage, windows: SeriesWindowsState, picks: ChapterPicks, actions: ChapterActions) {
  const { t } = useLingui()
  const { chapters, canDownload, archivedReason, archived, readTracking, canEditMetadata, canDelete } = page
  const { selected, exitSelectMode } = picks
  const {
    downloadChapters,
    setChaptersState,
    applyReadState,
    setChaptersWanted,
    applyWanted,
    clearDelisted,
    keepDelisted,
    unlinkChapters,
    deleteChapters,
    deleteChapterFiles,
  } = actions
  const selectionHasDelisted = selected.size > 0 && (chapters ?? []).some((c) => c.delistedAt && selected.has(c.id))
  // The everyday three first, everything else in the menu, and the destructive pair behind one red one.
  // All of them act on `selected`, hidden picks included.
  const chapterPrimaryActions: SelectionAction[] = [
    ...(canDownload
      ? [{
          key: 'download',
          label: t`Download`,
          icon: IconDownload,
          reason: archivedReason ?? undefined,
          loading: downloadChapters.isPending,
          onRun: () => {
            if (archived) return
            downloadChapters.mutate([...selected], {
              onSuccess: (r) =>
                r.queued > 0
                  ? notify.ok(plural(r.queued, { one: 'Queued # chapter', other: 'Queued # chapters' }))
                  : notify.info(r.error ?? staticT`Nothing to queue, those chapters are already on disk`),
            })
          },
        }]
      : []),
    ...(readTracking
      ? [{
          key: 'read',
          label: t`Mark read`,
          icon: IconEyeCheck,
          loading: setChaptersState.isPending && setChaptersState.variables?.state === 'read',
          onRun: () => applyReadState([...selected], 'read'),
        }]
      : []),
    ...(canEditMetadata
      ? [{
          key: 'want',
          label: t`Want`,
          icon: IconPlus,
          loading: setChaptersWanted.isPending && setChaptersWanted.variables?.wanted === true,
          onRun: () => applyWanted([...selected], true),
        }]
      : []),
  ]
  const chapterMoreGroups: SelectionAction[][] = [
    readTracking
      ? [
          {
            key: 'unread',
            label: t`Mark unread`,
            icon: IconEyeOff,
            loading: setChaptersState.isPending && setChaptersState.variables?.state === 'unread',
            onRun: () => applyReadState([...selected], 'unread'),
          },
          {
            key: 'watched',
            label: t`Mark watched`,
            icon: IconDeviceTv,
            loading: setChaptersState.isPending && setChaptersState.variables?.state === 'watched',
            onRun: () => applyReadState([...selected], 'watched'),
          },
        ]
      : [],
    canEditMetadata
      ? [
          {
            key: 'unwant',
            label: t`Don't want`,
            icon: IconMinus,
            loading: setChaptersWanted.isPending && setChaptersWanted.variables?.wanted === false,
            onRun: () => applyWanted([...selected], false),
          },
        ]
      : [],
    canEditMetadata && selectionHasDelisted
      ? [
          {
            key: 'keepDelisted',
            label: t`Keep delisted chapters`,
            icon: IconCircleCheck,
            loading: clearDelisted.isPending,
            onRun: () => keepDelisted([...selected]),
          },
        ]
      : [],
    canEditMetadata
      ? [
          {
            key: 'edit',
            label: selected.size === 1 ? t`Edit chapter` : t`Renumber`,
            icon: IconPencil,
            onRun: () => windows.open('editChapters', [...selected]),
          },
          {
            key: 'link',
            label: t`Link to file`,
            icon: IconLink,
            onRun: () => windows.open('linkChapters', [...selected]),
          },
          {
            key: 'unlink',
            label: t`Unlink`,
            icon: IconLinkOff,
            loading: unlinkChapters.isPending,
            onRun: () =>
              unlinkChapters.mutate([...selected], {
                onSuccess: (r) => {
                  notify.ok(plural(r.unlinked, { one: 'Unlinked # chapter', other: 'Unlinked # chapters' }))
                  exitSelectMode()
                },
              }),
          },
        ]
      : [],
  ].filter((g) => g.length > 0)
  const selectionBusy =
    [...chapterPrimaryActions, ...chapterMoreGroups.flat()].some((a) => a.loading) ||
    deleteChapters.isPending ||
    deleteChapterFiles.isPending
  const chapterDangerActions: SelectionAction[] = canDelete
      ? [
          {
            key: 'deleteFiles',
            label: t`Delete files`,
            icon: IconTrash,
            onRun: () => windows.open('deleteFiles', [...selected]),
            loading: deleteChapterFiles.isPending,
          },
          {
            key: 'removeChapters',
            label: t`Remove chapters`,
            icon: IconRowRemove,
            onRun: () => windows.open('removeChapters'),
            loading: deleteChapters.isPending,
          },
        ]
      : []
  return { chapterPrimaryActions, chapterMoreGroups, chapterDangerActions, selectionBusy }
}

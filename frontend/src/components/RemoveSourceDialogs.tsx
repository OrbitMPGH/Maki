import { useEffect, useState } from 'react'
import { Button, Stack, Text } from '@mantine/core'
import { plural, t as now } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import {
  useDeleteMapping,
  useRefreshSourceSnapshots,
  useRemoveMapping,
  useSourceMappingRemoval,
} from '../api/hooks'
import { offersPermanentDelete } from '../api/recycleBin'
import type { SourceMappingDto } from '../api/types'
import { useAuth } from '../auth/AuthProvider'
import { IconFileZip, IconLinkOff, IconRefresh } from '../lib/icons'
import { forget, willLeave } from '../lib/reflow'
import { notifications } from '../lib/toast'
import { SourceIcon } from '../sourceIcons'
import { useSourceLabel } from '../sourceLabels'
import { BinNote } from './BinNote'
import { LazyWindow } from './LazyOverlay'
import { PermanentDeleteFallback } from './PermanentDeleteFallback'
import { ConfirmDialog, type ConfirmItem } from './ui/ConfirmDialog'
import { ModalNote } from './ui/ModalShell'

/** Confirmation dialogs for removing or unlinking a source mapping, loaded on demand. */
export function RemoveSourceDialogs({
  seriesId,
  seriesTitle,
  removing,
  mappings,
  sourceDisabled,
  onClose,
}: {
  seriesId: number
  seriesTitle: string
  removing: SourceMappingDto | null
  mappings: SourceMappingDto[] | undefined
  sourceDisabled: (name: string) => boolean
  onClose: () => void
}) {
  const { t } = useLingui()
  const { can } = useAuth()
  const sourceLabel = useSourceLabel()
  const deleteMapping = useDeleteMapping()
  const removeMapping = useRemoveMapping()
  const refreshSnapshots = useRefreshSourceSnapshots()

  const [deleteFiles, setDeleteFiles] = useState(false)
  const [binRefused, setBinRefused] = useState(false)
  const [fallbackOpen, setFallbackOpen] = useState(false)
  const [lastId, setLastId] = useState<number | null>(removing?.id ?? null)
  if ((removing?.id ?? null) !== lastId) {
    setLastId(removing?.id ?? null)
    if (removing) {
      setDeleteFiles(false)
      setBinRefused(false)
      setFallbackOpen(false)
    }
  }

  const removingSource = removing?.sourceName
  useEffect(() => {
    if (!removingSource) return
    const listed = [`source:${removingSource}`, `source-details:${removingSource}`]
    if (removeMapping.isPending) willLeave(...listed)
    else if (removeMapping.isError) forget(...listed)
  }, [removingSource, removeMapping.isPending, removeMapping.isError])

  const removingSourceName = removing ? sourceLabel(removing.sourceName) : undefined
  const missingSnapshots =
    mappings?.filter(
      (m) => m.id !== removing?.id && m.enabled && !sourceDisabled(m.sourceName) && !m.chapterSnapshotAt,
    ) ?? []
  const removal = useSourceMappingRemoval(removing ? { id: removing.id, seriesId } : null)
  const otherMappings = (mappings?.length ?? 1) - 1
  const missingSnapshotNames = missingSnapshots.map((m) => sourceLabel(m.sourceName)).join(', ')

  const removalItems = (): ConfirmItem[] => {
    const counted = removal.data
    // A 409 says a refresh comes first, and any failure leaves the lines without numbers.
    const count = (n: number | undefined) =>
      removal.isPending && missingSnapshots.length === 0 ? ('counting' as const) : n
    const files = counted?.detachedFiles
    const lines: ConfirmItem[] = []
    if (counted?.removedChapters === 0) {
      lines.push({ effect: 'stays', label: t`No chapter goes`, note: t`Everyone's reading progress and bookmarks stay.` })
    } else {
      lines.push({
        effect: 'goes',
        count: count(counted?.removedChapters),
        label: (n) =>
          n === undefined
            ? t`Chapters only ${removingSourceName} lists`
            : plural(n, {
                one: `# chapter only ${removingSourceName} lists`,
                other: `# chapters only ${removingSourceName} lists`,
              }),
        note: t`Everyone's reading progress, bookmarks and notes go too. This can't be undone.`,
      })
    }
    if (counted?.retainedChapters === 0) {
      lines.push({ effect: 'note', label: t`No chapter stays`, note: t`No other source lists any of them.` })
    } else {
      lines.push({
        effect: 'stays',
        count: count(counted?.retainedChapters),
        label: (n) =>
          n === undefined ? t`Other chapters stay` : plural(n, { one: '# chapter stays', other: '# chapters stay' }),
        note: t`They switch to another source where one lists them.`,
      })
    }
    const unlinked = (n: number | undefined) =>
      n === undefined ? t`Files become unlinked` : plural(n, { one: '# file becomes unlinked', other: '# files become unlinked' })
    if (files === 0) {
      lines.push({ effect: 'stays', label: t`No file changes` })
    } else if (!can('DeleteSeries')) {
      lines.push({ effect: 'stays', count: count(files), label: unlinked, note: t`They stay in the Files tab.` })
    } else {
      lines.push({
        effect: 'choice',
        icon: IconFileZip,
        count: count(files),
        label: (n) =>
          !deleteFiles
            ? unlinked(n)
            : n === undefined
              ? t`Files are deleted`
              : plural(n, { one: '# file is deleted', other: '# files are deleted' }),
        note: !deleteFiles ? t`They stay in the Files tab.` : <BinNote refused={binRefused} one={files === 1} />,
        choice: { value: deleteFiles ? 'delete' : 'keep', onChange: (value) => setDeleteFiles(value === 'delete') },
      })
    }
    lines.push({
      effect: 'note',
      icon: IconLinkOff,
      label: t`Maki won't link it again on its own`,
      note: t`Linking it by hand undoes that.`,
    })
    return lines
  }

  const removeWithCleanup = (permanent = false) =>
    removing &&
    removeMapping.mutate(
      { id: removing.id, seriesId, deleteFiles, permanent },
      {
        onSuccess: (result) => {
          const kept = result.detachedFiles - result.deletedFiles
          const failedCount = result.failedFileDeletions
          const chaptersMsg = plural(result.removedChapters, {
            one: 'Removed # unsupported chapter',
            other: 'Removed # unsupported chapters',
          })
          const filesMsg =
            kept > 0
              ? plural(kept, {
                  one: '# file left unlinked',
                  other: '# files left unlinked',
                })
              : null
          const failuresMsg =
            failedCount > 0
              ? plural(failedCount, {
                  one: '# could not be deleted',
                  other: '# could not be deleted',
                })
              : null
          notifications.show({
            message: [chaptersMsg, filesMsg, failuresMsg].filter(Boolean).join('; '),
            color: failedCount > 0 ? 'var(--warn)' : 'var(--ok)',
          })
          onClose()
        },
        onError: (error) => {
          if (offersPermanentDelete(error)) setBinRefused(true)
        },
      },
    )

  return (
    <>
      <LazyWindow>
        {removing !== null && !fallbackOpen && (
          <ConfirmDialog
            opened
            onClose={onClose}
            title={t`Remove ${removingSourceName}?`}
            media={<SourceIcon name={removing.sourceName} label={removingSourceName} size={40} />}
            context={
              otherMappings > 0 ? (
                <Plural
                  value={otherMappings}
                  one={`From ${seriesTitle}, # other source stays`}
                  other={`From ${seriesTitle}, # other sources stay`}
                />
              ) : (
                <Trans>From {seriesTitle}, its only source</Trans>
              )
            }
            items={removalItems()}
            confirmLabel={<Trans>Remove and clean up</Trans>}
            confirmDisabled={missingSnapshots.length > 0 || (binRefused && deleteFiles)}
            loading={removeMapping.isPending}
            onConfirm={() => removeWithCleanup()}
            alternative={{
              label: <Trans>Only unlink</Trans>,
              note: <Trans>Chapters and files stay as they are.</Trans>,
              onClick: () => {
                // Coming back from the second window starts over, not with the last choice.
                setDeleteFiles(false)
                setBinRefused(false)
                setFallbackOpen(true)
              },
            }}
          >
            {missingSnapshots.length > 0 && (
              <ModalNote tone="warn">
                <Stack gap="xs" align="flex-start">
                  <Text size="sm" fw={600}>
                    <Trans>One refresh required</Trans>
                  </Text>
                  <Text size="sm">
                    <Trans>
                      {missingSnapshotNames} must record a chapter snapshot before Maki can safely clean the list.
                      Later source removals use the stored snapshots and make no source requests.
                    </Trans>
                  </Text>
                  <Button
                    size="xs"
                    variant="light"
                    leftSection={<IconRefresh size={16} />}
                    loading={refreshSnapshots.isPending}
                    onClick={() => {
                      if (!removing) return
                      refreshSnapshots.mutate(
                        { seriesId, excludeMappingId: removing.id },
                        {
                          onSuccess: () =>
                            notifications.show({
                              message: now`Chapter snapshots refreshed`,
                              color: 'var(--ok)',
                            }),
                        },
                      )
                    }}
                  >
                    <Trans>Refresh chapters</Trans>
                  </Button>
                </Stack>
              </ModalNote>
            )}
            {binRefused && deleteFiles && (
              <PermanentDeleteFallback loading={removeMapping.isPending} onConfirm={() => removeWithCleanup(true)} />
            )}
          </ConfirmDialog>
        )}
      </LazyWindow>

      <LazyWindow>
        {fallbackOpen && (
          <ConfirmDialog
            opened
            onClose={() => setFallbackOpen(false)}
            title={t`Only unlink ${removingSourceName}?`}
            media={removing && <SourceIcon name={removing.sourceName} label={removingSourceName} size={40} />}
            description={
              <Trans>Its chapters and files stay as they are, and Maki won't link it again on its own.</Trans>
            }
            confirmLabel={<Trans>Remove source only</Trans>}
            loading={deleteMapping.isPending}
            onConfirm={() =>
              removing &&
              deleteMapping.mutate(
                { id: removing.id, seriesId },
                {
                  onSuccess: () => {
                    notifications.show({
                      message: now`Source removed without cleanup`,
                      color: 'var(--warn)',
                    })
                    setFallbackOpen(false)
                    onClose()
                  },
                },
              )
            }
          />
        )}
      </LazyWindow>
    </>
  )
}

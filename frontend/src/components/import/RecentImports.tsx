import { Muted, Hint, XsBtn } from '@/components/ui/Text'
import { useState } from 'react'
import { Badge, Button, Group, Stack, Text } from '@mantine/core'
import { IconArrowBackUp, IconArrowRight, IconHistory } from '@/lib/icons'
import { notifications, okToast } from '@/lib/toast'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { formatDateTime } from '@/format'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { Panel } from '../ui/Panel'
import { SectionHeader } from '../ui/SectionHeader'
import { useImportBatches, useUndoImport, type ImportBatch, type ImportBatchFolder, type ImportUndoOutcome } from '@/api/libraryImport'
import { MetaList } from '../ui/MetaList'

type UndoTarget = { batchId: string; count: number } | { folderId: number; name: string }

function reportOutcomes(outcomes: ImportUndoOutcome[]) {
  const undone = outcomes.filter((o) => o.undone).length
  if (undone > 0) { okToast(plural(undone, { one: 'Undid the import of # folder', other: 'Undid the import of # folders' })) }
  for (const o of outcomes) {
    const lines = o.undone ? (o.warnings ?? []) : [o.error ?? '']
    for (const line of lines) { notifications.show({ title: o.folderName, message: line, color: o.undone ? 'var(--warn)' : 'var(--danger)' }) }
  }
}

function UndoConfirm({ target, onClose, onUndone }:  { target: UndoTarget | null; onClose: () => void; onUndone?: () => void }) {
  const { t } = useLingui()
  const undo = useUndoImport()
  const name = target && 'name' in target ? target.name : null
  const count = target && 'count' in target ? target.count : 0
  const run = () => {
    if (!target) return
    undo.mutate('batchId' in target ? { batchId: target.batchId } : { folderId: target.folderId }, {
      onSuccess: (outcomes) => { reportOutcomes(outcomes); onUndone?.() }, onSettled: onClose,
    })
  }
  return (
    <ConfirmDialog
      opened={target !== null} onClose={onClose}
      title={ name !== null ? (t`Undo the import of ${name}?`) : (<Plural value={count} one="Undo the import of # folder?" other="Undo the import of # folders?" />) }
      confirmLabel={<Trans>Undo import</Trans>} loading={undo.isPending} onConfirm={run}
    >
      <Stack gap="xs">
        <Text size="sm">
          <Trans>
            The series and files it added go, with the CBZs Maki built from other formats, and each folder
            gets its old name back. Files you had before the import stay where they were.
          </Trans>
        </Text>
        <Muted>
          <Trans>
            A series downloaded into or read since is left as it is, and ComicInfo.xml changes Maki wrote
            inside your own CBZs stay.
          </Trans>
        </Muted>
      </Stack>
    </ConfirmDialog>
  )
}

export function UndoBatchButton({ batchId, count, onUndone }:  { batchId: string; count: number; onUndone?: () => void }) {
  const [target, setTarget] = useState<UndoTarget | null>(null)
  return (
    <>
      <XsBtn leftSection={<IconArrowBackUp />} onClick={() => setTarget({ batchId, count })}><Trans>Undo this import</Trans></XsBtn>
      <UndoConfirm target={target} onClose={() => setTarget(null)} onUndone={onUndone} />
    </>
  )
}

function FolderRow({ folder, onUndo, busy }:  { folder: ImportBatchFolder; onUndo: () => void; busy: boolean }) {
  const { originalFolderName, folderName, seriesTitle } = folder
  const undoneOn = folder.undoneAt ? formatDateTime(folder.undoneAt) : null
  return (
    <Group justify="space-between" wrap="nowrap" align="flex-start">
      <div style={{ minWidth: 0, flex: 1 }}>
        <Group gap={6} wrap="wrap">
          <Text size="sm" fw={600} style={{ overflowWrap: 'anywhere' }}> {originalFolderName} </Text>
          {folder.folderAction !== 'keep' && (<><IconArrowRight size={13} /><Text size="sm" style={{ overflowWrap: 'anywhere' }}> {folderName} </Text></>)}
          {!folder.createdSeries && (<Badge size="sm" variant="light" color="var(--brand)"><Trans>Existing series</Trans></Badge>)}
        </Group>
        <Text component="div" size="xs" c="var(--ink-3)">
          <MetaList
            items={[
              seriesTitle, <Plural key="files" value={folder.fileCount} one="# file" other="# files" />,
              folder.builtCount > 0 && (<Plural key="built" value={folder.builtCount} one="# CBZ built" other="# CBZs built" />),
            ]}
          />
        </Text>
        {undoneOn && folder.diskPending ? (<Text size="xs" c="var(--warn)"><Trans>Undone {undoneOn}, but not every file could be put back. Retry once the folder is free.</Trans></Text>) : undoneOn ? (<Hint><Trans>Undone {undoneOn}</Trans></Hint>) : folder.seriesGone ? (<Hint><Trans>The series was removed since, nothing to undo.</Trans></Hint>) : folder.linkPending ? (
          <Hint><Trans>Maki is still looking for sources. Undoing stops the search.</Trans></Hint>
        ) : null}
      </div>
      {folder.diskPending ? (
        <XsBtn leftSection={<IconArrowBackUp />} onClick={onUndo} disabled={busy} style={{ flexShrink: 0 }}><Trans>Retry</Trans></XsBtn>
      ) : (
        !folder.undoneAt && !folder.seriesGone && (
          <XsBtn leftSection={<IconArrowBackUp />} onClick={onUndo} disabled={busy} style={{ flexShrink: 0 }}><Trans>Undo</Trans></XsBtn>
        )
      )}
    </Group>
  )
}

function BatchCard({ batch, onUndo, busy }: { batch: ImportBatch; onUndo: (t: UndoTarget) => void; busy: boolean }) {
  const when = formatDateTime(batch.createdAt)
  const open = batch.folders.filter((f) => f.diskPending || (!f.undoneAt && !f.seriesGone))
  return (
    <Panel p="sm">
      <Group justify="space-between" mb="xs">
        <Text size="sm" fw={600}>
          <Trans>
            Imported {when}, <Plural value={batch.folders.length} one="# folder" other="# folders" />
          </Trans>
        </Text>
        {open.length > 1 && (
          <Button
            size="xs" variant="light" color="var(--danger)" leftSection={<IconArrowBackUp />} disabled={busy}
            onClick={() => onUndo({ batchId: batch.batchId, count: open.length })}
          >
            <Trans>Undo all</Trans>
          </Button>
        )}
      </Group>
      <Stack gap="xs">{batch.folders.map((f) => (<FolderRow key={f.id} folder={f} busy={busy} onUndo={() => onUndo({ folderId: f.id, name: f.originalFolderName })} />))}</Stack>
    </Panel>
  )
}

export function RecentImports({ rootFolderId, onUndone }: { rootFolderId: number | null; onUndone?: () => void }) {
  const { t } = useLingui()
  const { data: batches } = useImportBatches(rootFolderId)
  const [confirm, setConfirm] = useState<UndoTarget | null>(null)
  if (!batches || batches.length === 0) return null
  return (
    <Stack gap="sm">
      <SectionHeader
        icon={IconHistory} title={t`Recent imports`} count={batches.reduce((n, b) => n + b.folders.length, 0)}
        action={ <Hint><Trans>Imports can be undone for 30 days.</Trans></Hint>}
      />
      {batches.map((b) => (<BatchCard key={b.batchId} batch={b} onUndo={setConfirm} busy={confirm !== null} />))}
      <UndoConfirm target={confirm} onClose={() => setConfirm(null)} onUndone={onUndone} />
    </Stack>
  )
}

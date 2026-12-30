import { useEffect, useState } from 'react'
import { Button, Select, Stack, Text, Textarea } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { t as now, plural } from '@lingui/core/macro'
import { archivedExistsSeriesId } from '../../api/client'
import { errorText } from '../../api/errorText'
import { useLibrarySettings, useRootFolders } from '../../api/hooks'
import { chapterRangeLabel, type SeriesRequest, type useApproveSeriesRequest } from '../../api/requests'
import { useRootFolderRoute } from '../../api/rootFolderRules'
import { RestoreArchivedButton } from '../../components/discover/ArchivedRestore'
import { MONITOR_OPTIONS } from '../../components/series/SeriesActionsMenu'
import { Callout } from '../../components/ui/Callout'
import { Modal } from '../../components/ui/Modal'
import { ModalFooter, ModalHeading } from '../../components/ui/ModalShell'
import { MODAL_SIZE } from '../../components/ui/modalSizes'
import { okButtonVars } from '../../components/ui/status'
import { useLabel } from '../../i18n-context'
import { notifications } from '../../lib/toast'

/** Approves a request. The root folder is only asked for when the series is not in the library yet. */
export function ApproveRequestModal({
  request,
  onClose,
  approve,
}: {
  request: SeriesRequest | null
  onClose: () => void
  /** Reset it before opening: the window shows its last error. */
  approve: ReturnType<typeof useApproveSeriesRequest>
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { data: rootFolders } = useRootFolders()
  const noRootFolders = rootFolders?.length === 0
  const { data: librarySettings } = useLibrarySettings()

  const approvingTitle = request?.title ?? ''
  const approvingRange = chapterRangeLabel(request?.chapterStart ?? null, request?.chapterEnd ?? null)
  const [rootFolderId, setRootFolderId] = useState<string | null>(null)
  // A folder deleted elsewhere while the dialog is open leaves a stale id; it must not be submitted.
  const rootFolderValid = rootFolderId != null && !!rootFolders?.some((f) => String(f.id) === rootFolderId)
  /** Set once the admin picks a folder, so the rule's answer arriving late can't undo it. */
  const [rootFolderPinned, setRootFolderPinned] = useState(false)
  const [note, setNote] = useState('')
  const [monitorNewItems, setMonitorNewItems] = useState<string | null>(null)
  const [last, setLast] = useState(request)
  if (request !== last) {
    setLast(request)
    if (request) {
      setNote('')
      setMonitorNewItems(null)
      setRootFolderId(rootFolders && rootFolders.length > 0 ? String(rootFolders[0].id) : null)
      setRootFolderPinned(false)
    }
  }

  // A new-series request has to land somewhere; a chapter request already has its series.
  const needsRootFolder = request?.kind === 'NewSeries' && request.seriesId == null

  // A root folder rule that matches the requested series preselects its folder.
  const { data: route } = useRootFolderRoute(
    needsRootFolder ? request?.metadataProviderId : null,
    'request',
    request?.userId,
  )
  const routedFolderId = route?.rootFolderId
  useEffect(() => {
    if (!rootFolderPinned && routedFolderId != null && rootFolders?.some((f) => f.id === routedFolderId)) {
      setRootFolderId(String(routedFolderId))
    }
  }, [routedFolderId, rootFolders, rootFolderPinned])

  const archivedSeriesId = archivedExistsSeriesId(approve.error)

  const submit = () => {
    if (!request) return
    approve.mutate(
      {
        id: request.id,
        rootFolderId: needsRootFolder && rootFolderId ? Number(rootFolderId) : null,
        monitorNewItems: needsRootFolder ? (monitorNewItems ?? librarySettings?.newSeriesMonitorMode ?? undefined) : undefined,
        note: note.trim() || null,
      },
      {
        onSuccess: (result) => {
          onClose()
          notifications.show({
            message:
              result.queuedCount && result.queuedCount > 0
                ? plural(result.queuedCount, {
                    one: 'Approved, queued # chapter',
                    other: 'Approved, queued # chapters',
                  })
                : now`Approved`,
            color: 'var(--ok)',
          })
        },
      },
    )
  }

  return (
    <Modal
      opened={request !== null}
      onClose={onClose}
      size={MODAL_SIZE.default}
      title={
        <ModalHeading
          title={t`Approve request`}
          description={
            <>
              <Trans context="request and chapter range">
                {approvingTitle}: {approvingRange}
              </Trans>
            </>
          }
        />
      }
    >
      <Stack gap="sm">
        {needsRootFolder && (
          <Select
            label={t`Root folder`}
            description={noRootFolders ? t`Add a root folder first, in Settings under Library.` : t`The requester doesn't choose this.`}
            placeholder={noRootFolders ? t`No root folders yet` : t`Choose a root folder`}
            disabled={noRootFolders}
            data={rootFolders?.map((f) => ({ value: String(f.id), label: f.path })) ?? []}
            value={rootFolderId}
            onChange={(value) => {
              setRootFolderId(value)
              setRootFolderPinned(true)
            }}
          />
        )}

        {needsRootFolder && (
          <Select
            label={t`New chapters`}
            data={MONITOR_OPTIONS.map((o) => ({ value: o.value, label: renderLabel(o.label) }))}
            value={monitorNewItems ?? librarySettings?.newSeriesMonitorMode ?? 'All'}
            onChange={(v) => v && setMonitorNewItems(v)}
            allowDeselect={false}
          />
        )}

        {archivedSeriesId != null && (
          <Callout tone="warn" role="alert">
            <Stack gap="xs" align="flex-start">
              <Text size="sm">{errorText(approve.error)}</Text>
              <RestoreArchivedButton seriesId={archivedSeriesId} size="xs" onRestored={() => approve.reset()} />
            </Stack>
          </Callout>
        )}

        <Textarea
          label={t`Note (optional)`}
          placeholder={t`Shown to whoever asked`}
          value={note}
          onChange={(e) => setNote(e.currentTarget.value)}
          autosize
          minRows={2}
        />

        <ModalFooter
          status={needsRootFolder ? <Trans>Adds the series to your library, then queues the chapters.</Trans> : null}
        >
          <Button variant="default" onClick={onClose}>
            <Trans>Cancel</Trans>
          </Button>
          <Button
            color="var(--ok)"
            vars={okButtonVars}
            onClick={submit}
            loading={approve.isPending}
            disabled={needsRootFolder && !rootFolderValid}
          >
            <Trans>Approve and queue</Trans>
          </Button>
        </ModalFooter>
      </Stack>
    </Modal>
  )
}

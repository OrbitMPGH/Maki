import { errorText } from '../api/errorText'
import { useTabFade } from '../lib/useTabSwitch'
import { archivedExistsSeriesId } from '../api/client'
import { useEffect, useState, type FormEvent } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { Link } from 'react-router-dom'
import { ActionIcon, Badge, Button, Group, NumberInput, Tabs, Select, Skeleton, Stack, Text, Textarea } from '@mantine/core'
import { notifications } from '../lib/toast'
import {
  IconCheck,
  IconExternalLink,
  IconPencil,
  IconTrash,
  IconX,
} from '../lib/icons'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { t as now, plural, msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { useLibrarySettings, useRootFolders } from '../api/hooks'
import { useRootFolderRoute } from '../api/rootFolderRules'
import { MONITOR_OPTIONS } from '../components/series/SeriesActionsMenu'
import {
  chapterRangeInline,
  chapterRangeLabel,
  useApproveSeriesRequest,
  useDeleteSeriesRequest,
  useEditSeriesRequest,
  useRejectSeriesRequest,
  useSeriesRequests,
  seriesRequestsQuery,
  type RequestFilter,
  type SeriesRequest,
} from '../api/requests'
import { useAuth } from '../auth/AuthProvider'
import { RestoreArchivedButton } from '../components/discover/ArchivedRestore'
import { ConfirmDialog } from '../components/ui/ConfirmDialog'
import { Menu } from '../components/ui/Menu'
import { Modal } from '../components/ui/Modal'
import { ModalFooter, ModalHeading } from '../components/ui/ModalShell'
import { OverflowButton } from '../components/ui/OverflowButton'
import { MODAL_SIZE } from '../components/ui/modalSizes'
import { EmptyState } from '../components/ui/EmptyState'
import { ListError, StaleNote, listState } from '../components/ui/ListState'
import { PageHeader } from '../components/ui/PageHeader'
import { Panel } from '../components/ui/Panel'
import { okButtonVars } from '../components/ui/status'
import { useLabel } from '../i18n-context'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { SeriesLine } from '../components/ui/SeriesLine'
import { TimeAgo } from '../components/ui/TimeAgo'
import { Callout } from '../components/ui/Callout'
import { Tooltip } from '../components/ui/Tooltip'

const STATUS_COLOR: Record<SeriesRequest['status'], string> = {
  Pending: 'var(--warn)',
  Processing: 'var(--info)',
  Approved: 'var(--ok)',
  Rejected: 'var(--danger)',
}

/** Descriptors, not strings: this table is built once, when the module loads. */
const STATUS_LABEL: Record<SeriesRequest['status'], MessageDescriptor> = {
  Pending: msg`Pending`,
  Processing: msg`Approval in progress`,
  Approved: msg`Approved`,
  Rejected: msg`Rejected`,
}

export default function RequestsPage() {
  const { can } = useAuth()
  const isAdmin = can('Admin')
  const { t } = useLingui()
  const renderLabel = useLabel()

  const [filter, setFilter] = useState<RequestFilter>('pending')
  const requestsQuery = useSeriesRequests(filter)
  const { data: requests, error, refetch } = requestsQuery
  const phase = listState(requestsQuery)
  // The tabs hold different requests, so holding this tab's rows during a switch would show the
  // wrong ones. Fetching the other two once this one lands makes the switch instant instead.
  const queryClient = useQueryClient()
  const landed = phase === 'ready' || phase === 'empty'
  useEffect(() => {
    if (!landed) return
    for (const other of ['pending', 'resolved', 'all'] as const) {
      if (other !== filter) void queryClient.prefetchQuery({ ...seriesRequestsQuery(other), staleTime: 30_000 })
    }
  }, [landed, filter, queryClient])
  const { data: rootFolders } = useRootFolders()
  const noRootFolders = rootFolders?.length === 0
  const { data: librarySettings } = useLibrarySettings()

  const approve = useApproveSeriesRequest()
  const reject = useRejectSeriesRequest()
  const remove = useDeleteSeriesRequest()
  const edit = useEditSeriesRequest()

  /** The request an admin is approving; the root folder is only asked for when one is needed. */
  const [approving, setApproving] = useState<SeriesRequest | null>(null)
  const approvingTitle = approving?.title ?? ''
  const approvingRange = chapterRangeLabel(approving?.chapterStart ?? null, approving?.chapterEnd ?? null)
  const [rootFolderId, setRootFolderId] = useState<string | null>(null)
  // A folder deleted elsewhere while the dialog is open leaves a stale id; it must not be submitted.
  const rootFolderValid = rootFolderId != null && !!rootFolders?.some((f) => String(f.id) === rootFolderId)
  /** Set once the admin picks a folder, so the rule's answer arriving late can't undo it. */
  const [rootFolderPinned, setRootFolderPinned] = useState(false)
  const [approveNote, setApproveNote] = useState('')
  const [monitorNewItems, setMonitorNewItems] = useState<string | null>(null)

  const [rejecting, setRejecting] = useState<SeriesRequest | null>(null)
  const [removing, setRemoving] = useState<SeriesRequest | null>(null)
  const removingTitle = removing?.title ?? ''
  const [rejectNote, setRejectNote] = useState('')

  const [editing, setEditing] = useState<SeriesRequest | null>(null)
  const [editStart, setEditStart] = useState<number | ''>('')
  const [editEnd, setEditEnd] = useState<number | ''>('')

  const openEdit = (request: SeriesRequest) => {
    setEditing(request)
    setEditStart(request.chapterStart ?? '')
    setEditEnd(request.chapterEnd ?? '')
  }

  const submitEdit = () => {
    if (!editing) return
    edit.mutate(
      {
        id: editing.id,
        chapterStart: editStart === '' ? null : editStart,
        chapterEnd: editEnd === '' ? null : editEnd,
      },
      {
        onSuccess: (result) => {
          setEditing(null)
          const range = chapterRangeInline(result.chapterStart, result.chapterEnd)
          notifications.show({
            message: now`Now ${range}`,
            color: 'var(--ok)',
          })
        },
      },
    )
  }

  const openApprove = (request: SeriesRequest) => {
    approve.reset()
    setApproving(request)
    setApproveNote('')
    setMonitorNewItems(null)
    setRootFolderId(rootFolders && rootFolders.length > 0 ? String(rootFolders[0].id) : null)
    setRootFolderPinned(false)
  }

  // A new-series request has to land somewhere; a chapter request already has its series.
  const needsRootFolder = approving?.kind === 'NewSeries' && approving.seriesId == null

  // A root folder rule that matches the requested series preselects its folder.
  const { data: route } = useRootFolderRoute(
    needsRootFolder ? approving?.metadataProviderId : null,
    'request',
    approving?.userId,
  )
  const routedFolderId = route?.rootFolderId
  useEffect(() => {
    if (!rootFolderPinned && routedFolderId != null && rootFolders?.some((f) => f.id === routedFolderId)) {
      setRootFolderId(String(routedFolderId))
    }
  }, [routedFolderId, rootFolders, rootFolderPinned])

  // The modal offers Restore for this one, so the page-level alert would only repeat it.
  const archivedSeriesId = archivedExistsSeriesId(approve.error)
  const shownApproveError = approve.isError && archivedSeriesId == null ? approve.error : null

  const submitApprove = () => {
    if (!approving) return
    approve.mutate(
      {
        id: approving.id,
        rootFolderId: needsRootFolder && rootFolderId ? Number(rootFolderId) : null,
        monitorNewItems: needsRootFolder ? (monitorNewItems ?? librarySettings?.newSeriesMonitorMode ?? undefined) : undefined,
        note: approveNote.trim() || null,
      },
      {
        onSuccess: (result) => {
          setApproving(null)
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

  const submitReject = () => {
    if (!rejecting) return
    reject.mutate(
      { id: rejecting.id, note: rejectNote.trim() || null },
      {
        onSuccess: () => {
          setRejecting(null)
          notifications.show({ message: now`Request rejected`, color: 'var(--neutral)' })
        },
      },
    )
  }

  const editingTitle = editing?.title
  const editingAskedFor = chapterRangeInline(
    editing?.originalChapterStart ?? editing?.chapterStart ?? null,
    editing?.originalChapterEnd ?? editing?.chapterEnd ?? null,
  )

  const tabFade = useTabFade(filter)

  return (
    <SurfaceFrame pageStyle="operational">
      <PageHeader
        compact
        title={t`Requests`}
        description={isAdmin ? t`Approving adds the series and queues the chapters.` : undefined}
      />

      <Tabs
        value={filter}
        onChange={(v) => v && setFilter(v as RequestFilter)}
        variant="unstyled"
        classNames={{ list: 'series-tabs page-tabs', tab: 'series-tab' }}
      >
        <Tabs.List>
          <Tabs.Tab value="pending">
            <Trans>Pending</Trans>
          </Tabs.Tab>
          <Tabs.Tab value="resolved">
            <Trans>Resolved</Trans>
          </Tabs.Tab>
          <Tabs.Tab value="all">
            <Trans>All</Trans>
          </Tabs.Tab>
        </Tabs.List>
      </Tabs>

      {(shownApproveError || reject.isError || remove.isError || edit.isError) && (
        <Callout tone="danger" role="alert" mb="md">
          {errorText(shownApproveError ?? reject.error ?? remove.error ?? edit.error)}
        </Callout>
      )}

      <div className="tab-panel-stage" {...tabFade}>
        <StaleNote query={requestsQuery} />
        {phase === 'pending' ? (
          <Stack gap="xs" aria-hidden>
            {[0, 1, 2].map((i) => (
              <Panel key={i} p="sm">
                <div className="series-line requests-row" data-size="lg">
                  <Skeleton w={48} h={72} radius="var(--radius-thumb)" />
                  <div className="series-line-text">
                    <Skeleton h={14} w="45%" />
                    <Skeleton h={12} w="65%" mt={10} />
                  </div>
                </div>
              </Panel>
            ))}
          </Stack>
        ) : phase === 'offline' ? (
          <EmptyState compact framed title={t`Not available offline`} />
        ) : phase === 'error' ? (
          <ListError title={t`Couldn't load requests`} error={error} onRetry={refetch} retrying={requestsQuery.isFetching} />
        ) : phase === 'empty' ? (
          <EmptyState
            compact
            framed
            mood={filter === 'pending' && isAdmin ? 'pleased' : 'asleep'}
            title={
              filter === 'pending'
                ? t`No pending requests`
                : filter === 'resolved'
                  ? t`No resolved requests`
                  : t`No requests yet`
            }
            actionLabel={can('AddSeries') ? undefined : t`Request series`}
            actionTo="/add"
          />
        ) : (
          <Stack gap="xs">
            {requests?.map((r) => {
              // Named locals, because a placeholder Lingui numbers `{0}` tells a translator nothing.
              const askedFor = chapterRangeInline(r.originalChapterStart, r.originalChapterEnd)
              const { title, editedBy, resolvedBy, requestedBy, resolutionNote } = r
              const outcome =
                r.status === 'Processing' ? (
                  resolutionNote
                ) : resolvedBy ? (
                  r.status === 'Approved' ? (
                    <Trans>Approved by {resolvedBy}</Trans>
                  ) : (
                    <Trans>Rejected by {resolvedBy}</Trans>
                  )
                ) : (
                  renderLabel(STATUS_LABEL[r.status])
                )
              const queued =
                r.queuedCount != null && r.status === 'Approved' ? (
                  <Plural value={r.queuedCount} one="queued # chapter" other="queued # chapters" />
                ) : null
              const outcomeLine = queued ? (
                <Trans context="request outcome">
                  {outcome}, {queued}
                </Trans>
              ) : (
                outcome
              )
              return (
                <Panel key={r.id} p="sm">
                  <SeriesLine
                    size="lg"
                    className="requests-row"
                    data-card="sm"
                    seriesId={r.seriesId}
                    title={r.title}
                    coverUrl={r.coverUrl}
                    metaLines="all"
                    meta={[
                      r.year,
                      r.editedAt ? (
                        <Text key="range" span inherit c="var(--ink)" fw={600}>
                          {chapterRangeLabel(r.chapterStart, r.chapterEnd)}
                        </Text>
                      ) : (
                        chapterRangeLabel(r.chapterStart, r.chapterEnd)
                      ),
                      <Trans key="byline" context="request byline">
                        {requestedBy}, <TimeAgo value={r.created} />
                      </Trans>,
                    ]}
                    pills={
                      <>
                        {/* The Pending tab and a resolved request's own line already say it. */}
                        {(filter === 'all' || r.status === 'Processing') && (
                          <Badge size="sm" variant="light" color={STATUS_COLOR[r.status]}>
                            {renderLabel(STATUS_LABEL[r.status])}
                          </Badge>
                        )}
                        <Badge size="sm" variant="light" color="var(--neutral)">
                          {r.kind === 'NewSeries' ? t`New series` : t`Chapters`}
                        </Badge>
                      </>
                    }
                    end={
                      <>
                        {isAdmin && r.status === 'Pending' && (
                          <div className="requests-row-actions">
                            <Button
                              size="xs"
                              variant="light"
                              color="var(--ok)"
                              leftSection={<IconCheck size={16} />}
                              onClick={() => openApprove(r)}
                              aria-label={t`Approve ${title}`}
                            >
                              <Trans>Approve</Trans>
                            </Button>
                            <Button
                              size="xs"
                              variant="light"
                              color="var(--danger)"
                              leftSection={<IconX size={16} />}
                              onClick={() => {
                                setRejecting(r)
                                setRejectNote('')
                              }}
                              aria-label={t`Reject ${title}`}
                            >
                              <Trans>Reject</Trans>
                            </Button>
                          </div>
                        )}
                        <div className="requests-row-more">
                          {r.seriesId != null && (
                            <Tooltip label={t`Open series`}>
                              <ActionIcon
                                component={Link}
                                to={`/series/${r.seriesId}`}
                                variant="subtle"
                                color="var(--neutral)"
                                aria-label={t`Open ${title}`}
                              >
                                <IconExternalLink size={17} />
                              </ActionIcon>
                            </Tooltip>
                          )}
                          {((isAdmin && r.status !== 'Processing') || r.status === 'Pending') && (
                            <Menu position="bottom-end" withinPortal sheetTitle={title}>
                              <Menu.Target>
                                <OverflowButton
                                  aria-label={t`More actions for ${title}`}
                                  loading={remove.isPending && remove.variables === r.id}
                                />
                              </Menu.Target>
                              <Menu.Dropdown>
                                {isAdmin && r.status === 'Pending' && (
                                  <Menu.Item leftSection={<IconPencil size={16} />} onClick={() => openEdit(r)}>
                                    <Trans>Change the chapter range</Trans>
                                  </Menu.Item>
                                )}
                                <Menu.Item
                                  color="var(--danger)"
                                  leftSection={<IconTrash size={16} />}
                                  onClick={() => setRemoving(r)}
                                >
                                  {isAdmin ? <Trans>Delete request</Trans> : <Trans>Cancel request</Trans>}
                                </Menu.Item>
                              </Menu.Dropdown>
                            </Menu>
                          )}
                        </div>
                      </>
                    }
                  >
                    {/* The admin's range is what will be queued, so it leads, but what was actually
                        asked for has to stay visible, or a trimmed request reads as the requester's
                        own. */}
                    {r.editedAt && (
                      <Text size="xs" c="var(--ink-3)" mt={2}>
                        {editedBy ? (
                          <Trans>
                            Adjusted by {editedBy}, asked for {askedFor}
                          </Trans>
                        ) : (
                          <Trans>Adjusted, asked for {askedFor}</Trans>
                        )}
                      </Text>
                    )}

                    {r.note && (
                      <Text size="sm" mt={4} style={{ whiteSpace: 'pre-line' }}>
                        {r.note}
                      </Text>
                    )}

                    {r.status !== 'Pending' && (r.status !== 'Processing' || r.resolutionNote) && (
                      <Text size="xs" c="var(--ink-3)" mt={4}>
                        {resolutionNote && r.status !== 'Processing' ? (
                          <Trans context="request outcome">
                            {outcomeLine}. {resolutionNote}
                          </Trans>
                        ) : (
                          outcomeLine
                        )}
                      </Text>
                    )}
                  </SeriesLine>
                </Panel>
              )
            })}
          </Stack>
        )}
      </div>

      <Modal
        opened={approving !== null}
        onClose={() => setApproving(null)}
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
            value={approveNote}
            onChange={(e) => setApproveNote(e.currentTarget.value)}
            autosize
            minRows={2}
          />

          <ModalFooter
            status={needsRootFolder ? <Trans>Adds the series to your library, then queues the chapters.</Trans> : null}
          >
            <Button variant="default" onClick={() => setApproving(null)}>
              <Trans>Cancel</Trans>
            </Button>
            <Button
              color="var(--ok)"
              vars={okButtonVars}
              onClick={submitApprove}
              loading={approve.isPending}
              disabled={needsRootFolder && !rootFolderValid}
            >
              <Trans>Approve and queue</Trans>
            </Button>
          </ModalFooter>
        </Stack>
      </Modal>

      <Modal
        opened={editing !== null}
        onClose={() => setEditing(null)}
        size={MODAL_SIZE.default}
        title={
          <ModalHeading
            title={t`Edit request`}
            description={
              <Trans>
                {editingTitle}, asked for {editingAskedFor}
              </Trans>
            }
          />
        }
      >
        <Stack
          component="form"
          gap="sm"
          onSubmit={(e: FormEvent) => {
            e.preventDefault()
            submitEdit()
          }}
        >
          <Group gap="sm" align="flex-end" className="requests-form-range">
            <NumberInput
              className="requests-form-field"
              label={t`From`}
              placeholder={t`first`}
              value={editStart}
              onChange={(v) => setEditStart(typeof v === 'number' ? v : '')}
              min={0}
              step={1}
              decimalScale={3}
            />
            <NumberInput
              className="requests-form-field"
              label={t`To`}
              placeholder={t`latest`}
              value={editEnd}
              onChange={(v) => setEditEnd(typeof v === 'number' ? v : '')}
              min={0}
              step={1}
              decimalScale={3}
            />
          </Group>

          <ModalFooter status={<Trans>Leave a field blank for no bound. Approving queues exactly this range.</Trans>}>
            <Button variant="default" onClick={() => setEditing(null)}>
              <Trans>Cancel</Trans>
            </Button>
            <Button type="submit" loading={edit.isPending}>
              <Trans>Save range</Trans>
            </Button>
          </ModalFooter>
        </Stack>
      </Modal>

      <Modal
        opened={rejecting !== null}
        onClose={() => setRejecting(null)}
        size={MODAL_SIZE.narrow}
        title={<ModalHeading title={t`Reject request`} description={rejecting?.title} />}
      >
        <Stack gap="sm">
          <Textarea
            label={t`Reason (optional)`}
            placeholder={t`Shown to whoever asked`}
            value={rejectNote}
            onChange={(e) => setRejectNote(e.currentTarget.value)}
            autosize
            minRows={2}
          />
          <ModalFooter>
            <Button variant="default" onClick={() => setRejecting(null)}>
              <Trans>Cancel</Trans>
            </Button>
            <Button color="var(--danger-fill)" onClick={submitReject} loading={reject.isPending}>
              <Trans>Reject</Trans>
            </Button>
          </ModalFooter>
        </Stack>
      </Modal>

      <ConfirmDialog
        opened={removing !== null}
        onClose={() => setRemoving(null)}
        title={isAdmin ? <Trans>Delete this request?</Trans> : <Trans>Cancel this request?</Trans>}
        confirmLabel={isAdmin ? t`Delete request` : t`Cancel request`}
        loading={remove.isPending}
        onConfirm={() => removing && remove.mutate(removing.id, { onSuccess: () => setRemoving(null) })}
      >
        <Trans>The request for {removingTitle} is removed. This can't be undone.</Trans>
      </ConfirmDialog>
    </SurfaceFrame>
  )
}

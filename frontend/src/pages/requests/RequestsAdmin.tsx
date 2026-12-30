import { useState } from 'react'
import { Button } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { archivedExistsSeriesId } from '../../api/client'
import {
  useApproveSeriesRequest,
  useDeleteSeriesRequest,
  useEditSeriesRequest,
  useRejectSeriesRequest,
  type SeriesRequest,
} from '../../api/requests'
import { Menu } from '../../components/ui/Menu'
import { PageHeader } from '../../components/ui/PageHeader'
import { SurfaceFrame } from '../../components/ui/SurfaceFrame'
import { IconCheck, IconPencil, IconTrash, IconX } from '../../lib/icons'
import { ApproveRequestModal } from './ApproveRequestModal'
import { EditRequestModal } from './EditRequestModal'
import { RejectRequestModal } from './RejectRequestModal'
import { RemoveRequestDialog } from './RemoveRequestDialog'
import { RequestList } from './RequestList'
import { RequestRow } from './RequestRow'

/** Everybody's requests, and what an admin does with them. */
export function RequestsAdmin() {
  const { t } = useLingui()
  const approve = useApproveSeriesRequest()
  const reject = useRejectSeriesRequest()
  const remove = useDeleteSeriesRequest()
  const edit = useEditSeriesRequest()

  const [approving, setApproving] = useState<SeriesRequest | null>(null)
  const [rejecting, setRejecting] = useState<SeriesRequest | null>(null)
  const [removing, setRemoving] = useState<SeriesRequest | null>(null)
  const [editing, setEditing] = useState<SeriesRequest | null>(null)

  // The window offers Restore for an archived series, so the page's alert would only repeat it.
  const approveError = archivedExistsSeriesId(approve.error) == null ? approve.error : null

  return (
    <SurfaceFrame pageStyle="operational">
      <PageHeader
        compact
        title={t`Requests`}
        description={t`Approving adds the series and queues the chapters.`}
      />

      <RequestList
        deciding
        problem={approveError ?? reject.error ?? remove.error ?? edit.error}
        renderRow={(r, showStatus) => {
          const { title } = r
          return (
            <RequestRow
              key={r.id}
              request={r}
              showStatus={showStatus}
              busy={remove.isPending && remove.variables === r.id}
              actions={
                r.status === 'Pending' && (
                  <>
                    <Button
                      size="xs"
                      variant="light"
                      color="var(--ok)"
                      leftSection={<IconCheck size={16} />}
                      onClick={() => {
                        approve.reset()
                        setApproving(r)
                      }}
                      aria-label={t`Approve ${title}`}
                    >
                      <Trans>Approve</Trans>
                    </Button>
                    <Button
                      size="xs"
                      variant="light"
                      color="var(--danger)"
                      leftSection={<IconX size={16} />}
                      onClick={() => setRejecting(r)}
                      aria-label={t`Reject ${title}`}
                    >
                      <Trans>Reject</Trans>
                    </Button>
                  </>
                )
              }
              menu={
                r.status !== 'Processing' && (
                  <>
                    {r.status === 'Pending' && (
                      <Menu.Item leftSection={<IconPencil size={16} />} onClick={() => setEditing(r)}>
                        <Trans>Change the chapter range</Trans>
                      </Menu.Item>
                    )}
                    <Menu.Item
                      color="var(--danger)"
                      leftSection={<IconTrash size={16} />}
                      onClick={() => setRemoving(r)}
                    >
                      <Trans>Delete request</Trans>
                    </Menu.Item>
                  </>
                )
              }
            />
          )
        }}
      />

      <ApproveRequestModal request={approving} onClose={() => setApproving(null)} approve={approve} />
      <EditRequestModal request={editing} onClose={() => setEditing(null)} edit={edit} />
      <RejectRequestModal request={rejecting} onClose={() => setRejecting(null)} reject={reject} />
      <RemoveRequestDialog request={removing} onClose={() => setRemoving(null)} remove={remove} />
    </SurfaceFrame>
  )
}

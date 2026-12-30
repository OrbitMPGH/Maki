import { useState } from 'react'
import { Trans, useLingui } from '@lingui/react/macro'
import { useDeleteSeriesRequest, type SeriesRequest } from '../../api/requests'
import { Menu } from '../../components/ui/Menu'
import { PageHeader } from '../../components/ui/PageHeader'
import { SurfaceFrame } from '../../components/ui/SurfaceFrame'
import { IconTrash } from '../../lib/icons'
import { RemoveRequestDialog } from './RemoveRequestDialog'
import { RequestList } from './RequestList'
import { RequestRow } from './RequestRow'

/** The requests somebody is on, for a reader who is no admin. */
export function RequestsMember() {
  const { t } = useLingui()
  const remove = useDeleteSeriesRequest()
  const [removing, setRemoving] = useState<SeriesRequest | null>(null)

  return (
    <SurfaceFrame pageStyle="operational">
      <PageHeader compact title={t`Requests`} />

      <RequestList
        problem={remove.error}
        renderRow={(r, showStatus) => (
          <RequestRow
            key={r.id}
            request={r}
            showStatus={showStatus}
            busy={remove.isPending && remove.variables === r.id}
            menu={
              r.status === 'Pending' && (
                <Menu.Item color="var(--danger)" leftSection={<IconTrash size={16} />} onClick={() => setRemoving(r)}>
                  <Trans>Cancel request</Trans>
                </Menu.Item>
              )
            }
          />
        )}
      />

      <RemoveRequestDialog own request={removing} onClose={() => setRemoving(null)} remove={remove} />
    </SurfaceFrame>
  )
}

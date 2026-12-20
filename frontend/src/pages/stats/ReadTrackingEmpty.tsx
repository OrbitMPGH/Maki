import { useLingui } from '@lingui/react/macro'
import { EmptyState } from '../../components/ui/EmptyState'

export function ReadTrackingEmpty() {
  const { t } = useLingui()
  return (
    <EmptyState
      compact mood="asleep" title={t`No reading tracked yet`} description={t`Read a chapter in Maki's reader to start tracking. An admin can also connect Kavita in Settings.`}
    />
  )
}

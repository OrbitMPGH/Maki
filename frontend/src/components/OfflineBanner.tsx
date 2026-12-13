import { Anchor } from '@mantine/core'
import { IconCloudOff } from '../lib/icons'
import { Trans } from '@lingui/react/macro'
import { Link } from 'react-router-dom'
import { useConnectivity } from '../lib/connectivity'
import { pwaSupported } from '../lib/pwa/serviceWorker'
import { Note } from './ui/Note'

/** Over plain HTTP nothing is saved on the device, so there is nothing for this to point at. */
export function OfflineBanner() {
  const connectivity = useConnectivity()
  if (connectivity !== 'offline' || !pwaSupported()) return null
  return (
    <Note
      tone="warn"
      icon={IconCloudOff}
      role="status"
      mb
      action={
        <Anchor component={Link} to="/settings?tab=reading&s=offline-reading" size="sm">
          <Trans>Offline reading</Trans>
        </Anchor>
      }
    >
      <Trans>You're offline. Showing what's saved on this device.</Trans>
    </Note>
  )
}

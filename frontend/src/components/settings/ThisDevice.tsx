import type { ReactNode } from 'react'
import { Trans } from '@lingui/react/macro'
import { IconDeviceMobile } from '../../lib/icons'

/** The mark of a setting kept on this device, as the hint of a row in a group that follows the account. */
export function ThisDevice({ children }: { children?: ReactNode }) {
  return (
    <span className="this-device">
      <span className="settings-group-device">
        <IconDeviceMobile size={16} aria-hidden />
        <Trans>This device</Trans>
      </span>
      {children && <span>{children}</span>}
    </span>
  )
}

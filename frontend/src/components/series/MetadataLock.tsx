import { IconLock } from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { Tooltip } from '../ui/Tooltip'

export function MetadataLock({ size, label = false }: { size?: number; label?: boolean }) {
  const { t } = useLingui()
  if (label) { return <span className="metadata-lock-label"> <IconLock size={size ?? 12} aria-hidden /><Trans>Set by hand</Trans> </span> }
  const tip = t`Set by hand. Metadata refreshes leave it alone.`
  return (
    <Tooltip label={tip} events={{ hover: true, focus: true, touch: true }}>
      <span role="img" aria-label={tip} tabIndex={0} style={{ display: 'inline-flex', color: 'var(--ink-4)', flexShrink: 0, verticalAlign: 'middle' }}>
        <IconLock size={size ?? 16} />
      </span>
    </Tooltip>
  )
}

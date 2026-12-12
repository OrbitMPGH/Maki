import { Tooltip } from '@mantine/core'
import { IconLock } from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'

/**
 * Marks a value somebody set by hand, which metadata refreshes leave alone. `label` spells it out
 * beside a 12px icon, sized for a field label; alone the icon is 16px.
 */
export function MetadataLock({ size, label = false }: { size?: number; label?: boolean }) {
  const { t } = useLingui()
  if (label) {
    return (
      <span className="metadata-lock-label">
        <IconLock size={size ?? 12} aria-hidden />
        <Trans>Set by hand</Trans>
      </span>
    )
  }
  const tip = t`Set by hand. Metadata refreshes leave it alone.`
  return (
    <Tooltip label={tip} withArrow events={{ hover: true, focus: true, touch: true }}>
      <span
        role="img"
        aria-label={tip}
        tabIndex={0}
        style={{ display: 'inline-flex', color: 'var(--ink-4)', flexShrink: 0, verticalAlign: 'middle' }}
      >
        <IconLock size={size ?? 16} />
      </span>
    </Tooltip>
  )
}

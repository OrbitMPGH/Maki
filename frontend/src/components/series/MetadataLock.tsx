import { Tooltip } from '@mantine/core'
import { IconLock } from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'

/** Marks a value somebody set by hand, which metadata refreshes leave alone. `label` spells it out beside the icon. */
export function MetadataLock({ size = 14, label = false }: { size?: number; label?: boolean }) {
  const { t } = useLingui()
  if (label) {
    return (
      <span className="metadata-lock-label">
        <IconLock size={size} aria-hidden />
        <Trans>Set by hand</Trans>
      </span>
    )
  }
  return (
    <Tooltip label={t`Set by hand. Metadata refreshes leave it alone.`} withArrow>
      <IconLock
        size={size}
        aria-label={t`Set by hand`}
        style={{ color: 'var(--ink-4)', flexShrink: 0, verticalAlign: 'middle' }}
      />
    </Tooltip>
  )
}

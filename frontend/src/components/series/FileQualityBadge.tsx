import { Stack, Text } from '@mantine/core'
import { msg, plural } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import type { MessageDescriptor } from '@lingui/core'
import type { ChapterFileQualityDto } from '../../api/types'
import { QUALITY_TIER_COLOR, QUALITY_TIER_LABELS } from '../../api/upgrades'
import { useLabel } from '../../i18n-context'
import { IconLock } from '../../lib/icons'
import { StatusDot } from '../ui/StatusDot'
import { HoverTooltip } from './HoverTooltip'
import { LightBadge } from './lightMantine'

const FORMAT_LABEL: Partial<Record<string, MessageDescriptor>> = {
  mixed: msg`Mixed`,
  unknown: msg`Unknown`,
}

export function FileQualityBadge({ quality }: { quality: ChapterFileQualityDto | null | undefined }) {
  const renderLabel = useLabel()
  const { t } = useLingui()
  if (!quality || (quality.tier === 'unknown' && !quality.measured)) return null

  const { tier, group, pageCount, medianWidth, imageFormat, measured, score, cutoffMet, trusted } = quality
  const tierLabel = renderLabel(QUALITY_TIER_LABELS[tier])
  const tierUnknown = tier === 'unknown'
  const cutoffUnmet = cutoffMet === false
  if (tierUnknown && medianWidth == null && !cutoffUnmet && !trusted) return null

  const label = tierUnknown
    ? (medianWidth != null ? t`${medianWidth}px` : tierLabel)
    : (medianWidth != null ? t`${tierLabel}, ${medianWidth}px` : tierLabel)
  const formatLabel = imageFormat ? renderLabel(FORMAT_LABEL[imageFormat] ?? imageFormat.toUpperCase()) : null

  const accessibleParts = [
    group,
    pageCount != null ? plural(pageCount, { one: '# page', other: '# pages' }) : null,
    formatLabel ? t`Format: ${formatLabel}` : null,
    score != null ? t`Score: ${score}` : null,
    trusted ? t`Protected from upgrades` : null,
    cutoffUnmet ? t`Below the series' upgrade cutoff` : null,
    !measured ? t`Not measured yet` : null,
  ].filter(Boolean)

  return (
    <HoverTooltip
      accessibleLabel={accessibleParts.join(', ')}
      label={() => (
        <Stack gap={2}>
          {group && <Text size="xs" fw={600}>{group}</Text>}
          {pageCount != null && <Text size="xs"><Plural value={pageCount} one="# page" other="# pages" /></Text>}
          {formatLabel && <Text size="xs"><Trans>Format: {formatLabel}</Trans></Text>}
          {score != null && <Text size="xs"><Trans>Score: {score}</Trans></Text>}
          {trusted && <Text size="xs"><Trans>Protected from upgrades</Trans></Text>}
          {cutoffUnmet && <Text size="xs" c="var(--warn)"><Trans>Below the series' upgrade cutoff</Trans></Text>}
          {!measured && <Text size="xs" c="var(--ink-3)"><Trans>Not measured yet</Trans></Text>}
        </Stack>
      )}
    >
      <LightBadge
        color={QUALITY_TIER_COLOR[tier]}
        rightSection={trusted ? <IconLock size={12} aria-hidden /> : cutoffUnmet ? <StatusDot tone="warn" aria-hidden /> : undefined}
      >
        {label}
      </LightBadge>
    </HoverTooltip>
  )
}

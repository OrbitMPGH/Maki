import { Button, Group, Stack, Text } from '@mantine/core'
import { notifications } from '../../lib/toast'
import { IconDownload, IconX } from '../../lib/icons'
import { Link } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import { useQueue } from '../../api/hooks'
import {
  QUALITY_TIER_COLOR,
  QUALITY_TIER_LABELS,
  proposalCountsText,
  proposalReasonLabel,
  proposalSettledElsewhere,
  releaseSpanText,
  useDismissProposal,
  useGrabProposal,
} from '../../api/upgrades'
import type { TorrentProposalDto } from '../../api/upgrades'
import { DIRECT_PROTOCOL } from '../../api/directReleases'
import { useAuth } from '../../auth/AuthProvider'
import { useLabel } from '../../i18n-context'
import { formatBytes } from '../../format'
import { Callout } from '../ui/Callout'
import { Panel } from '../ui/Panel'
import { StatusDot } from '../ui/StatusDot'
import { Thumb } from '../ui/Thumb'
import { LightBadge } from '../series/lightMantine'

/**
 * A volume release the nightly search found but did not grab on its own, waiting for a
 * decision. `banner` is the slim form the series page puts beside the unlinked-files hint; the
 * default is the panel the Activity Upgrades tab lists, which also links to the series.
 */
export function TorrentProposalCard({
  proposal,
  banner = false,
}: {
  proposal: TorrentProposalDto
  banner?: boolean
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { can } = useAuth()
  const canDecide = can('DownloadChapters')
  const { data: queue } = useQueue()
  const grab = useGrabProposal()
  const dismiss = useDismissProposal()

  const { id, seriesId, seriesTitle, title, indexer, sizeBytes, span, reasons, tier, queueItemId } = proposal
  const spanText = releaseSpanText(span)
  const countsText = proposalCountsText(proposal)
  const tierLabel = renderLabel(QUALITY_TIER_LABELS[tier])
  const size = formatBytes(sizeBytes)
  const settled = proposalSettledElsewhere(grab.error) || proposalSettledElsewhere(dismiss.error)
  const running =
    queueItemId != null ||
    (queue?.items ?? []).some((q) => q.seriesId === seriesId && q.releaseTitle === title)

  const onGrab = () =>
    grab.mutate(
      { id, seriesId },
      {
        onSuccess: () =>
          notifications.show({
            message:
              proposal.protocol === DIRECT_PROTOCOL
                ? t`Added to the queue: ${title}`
                : t`Sent to the download client: ${title}`,
            color: 'var(--ok)',
          }),
      },
    )
  const onDismiss = () =>
    dismiss.mutate(
      { id, seriesId },
      { onSuccess: () => notifications.show({ message: t`Proposal dismissed`, color: 'var(--ok)' }) },
    )

  const body = (
    <Group justify="space-between" align="flex-start" wrap="wrap" gap="sm">
      <Stack gap={6} style={{ flex: 1, minWidth: 240 }}>
        {!banner && (
          <Text component={Link} to={`/series/${seriesId}?tab=chapters`} className="series-title" lineClamp={1}>
            {seriesTitle}
          </Text>
        )}
        <Text size="sm" fw={banner ? 600 : 400} lineClamp={2} style={{ wordBreak: 'break-word' }}>
          {title}
        </Text>
        <Group gap={6} wrap="wrap">
          <LightBadge color={QUALITY_TIER_COLOR[tier]}>{tierLabel}</LightBadge>
          <LightBadge color="var(--neutral)">{indexer}</LightBadge>
          <Text size="xs" c="var(--ink-3)" className="tnum">
            {size}
          </Text>
          {spanText && (
            <Text size="xs" c="var(--ink-3)">
              {spanText}
            </Text>
          )}
        </Group>
        <Text size="sm" c="var(--ink-2)">
          {countsText}
        </Text>
        {reasons.length > 0 && (
          <Group gap={6} wrap="wrap">
            {reasons.map((code) => (
              <LightBadge key={code} color="var(--warn)">
                {proposalReasonLabel(renderLabel, code)}
              </LightBadge>
            ))}
          </Group>
        )}
      </Stack>
      {canDecide && (
        <Group gap="xs" wrap="nowrap">
          {running ? (
            <StatusDot tone="info" live>
              <Trans>Already downloading</Trans>
            </StatusDot>
          ) : (
            <Button
              size="xs"
              variant="light"
              leftSection={<IconDownload size={16} />}
              loading={grab.isPending}
              disabled={settled || dismiss.isPending || grab.isSuccess}
              onClick={onGrab}
            >
              <Trans>Grab</Trans>
            </Button>
          )}
          <Button
            size="xs"
            variant="subtle"
            color="var(--neutral)"
            leftSection={<IconX size={16} />}
            loading={dismiss.isPending}
            disabled={settled || grab.isPending}
            onClick={onDismiss}
          >
            <Trans>Dismiss</Trans>
          </Button>
        </Group>
      )}
    </Group>
  )

  if (banner) {
    return (
      <Callout icon={IconDownload}>{body}</Callout>
    )
  }
  return (
    <Panel p="md">
      <div className="cover-panel">
        <Link to={`/series/${seriesId}?tab=chapters`} className="series-cell-link" tabIndex={-1} aria-hidden>
          <Thumb src={proposal.seriesCoverUrl} size="lg" />
        </Link>
        <div className="cover-panel-body">{body}</div>
      </div>
    </Panel>
  )
}

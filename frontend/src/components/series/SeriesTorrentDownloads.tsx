import { useState } from 'react'
import { Button, Group, Stack, Text } from '@mantine/core'
import { Link } from 'react-router-dom'
import { Trans } from '@lingui/react/macro'
import type { QueueItemDto } from '../../api/types'
import { queueCoversText, queueErrorMessage } from '../../api/queue'
import { ensureCatalogGroup } from '../../i18n'
import { useLabel } from '../../i18n-context'
import { IconDownload } from '../../lib/icons'
import { retryableLazy } from '../../lib/retryableLazy'
import { LazyWindow } from '../LazyOverlay'
import { Callout, type CalloutTone } from '../ui/Callout'
import { StatusDot } from '../ui/StatusDot'
import { isQueueActive, needsImportReview, queueStatusVisual, statusToken } from '../ui/status'
import { ProgressBar } from '../ui/ProgressBar'

const LazyImportReviewModal = retryableLazy(() =>
  Promise.all([import('../ImportReviewModal'), ensureCatalogGroup('activity').catch(() => {})]).then(([m]) => ({
    default: m.ImportReviewModal,
  })),
)

/**
 * The series' torrent grabs, which have no chapter row to show their state on. One slim banner
 * per release, tinted by status, from grab through import.
 */
export function SeriesTorrentDownloads({
  items,
  canReview,
}: {
  items: QueueItemDto[]
  canReview: boolean
}) {
  const renderLabel = useLabel()
  const [reviewing, setReviewing] = useState<number | null>(null)

  if (items.length === 0) return null

  return (
    <Stack gap="xs" mt="lg">
      {items.map((q) => {
        const visual = queueStatusVisual(q.status)
        const toneStem = statusToken(visual.color)
        const failure = queueErrorMessage(q, renderLabel)
        const covers = queueCoversText(q)
        const percent = q.pagesTotal > 0 ? Math.round((q.pagesDone / q.pagesTotal) * 100) : null
        const showProgress = q.status === 'Downloading' && percent != null
        return (
          <Callout
            key={q.id}
            tone={toneStem as CalloutTone}
            icon={IconDownload}
            actions={
              <>
                {needsImportReview(q.status) && canReview && (
                  <Button size="xs" variant="light" color="var(--warn)" onClick={() => setReviewing(q.id)}>
                    <Trans>Review</Trans>
                  </Button>
                )}
                <Button size="xs" variant="subtle" color="var(--neutral)" component={Link} to="/activity">
                  <Trans>Open Activity</Trans>
                </Button>
              </>
            }
          >
                <Stack gap={4} style={{ minWidth: 0 }}>
                  <Text size="sm" fw={600} lineClamp={2} style={{ wordBreak: 'break-word' }}>
                    {q.releaseTitle}
                  </Text>
                  <Group gap="xs" wrap="wrap">
                    <StatusDot tone={toneStem} live={isQueueActive(q.status)}>
                      {renderLabel(visual.label)}
                    </StatusDot>
                    {covers && (
                      <Text size="xs" c="var(--ink-3)">
                        {covers}
                      </Text>
                    )}
                    {/* Bar and figure wrap together, so a narrow card moves both under the status. */}
                    {showProgress && (
                      <Group gap="xs" wrap="nowrap" style={{ flex: 1, minWidth: 140, maxWidth: 290 }}>
                        <ProgressBar kind="working" value={percent} style={{ flex: 1 }} />
                        <Text size="xs" c="var(--ink-3)" className="tnum">
                          {percent}%
                        </Text>
                      </Group>
                    )}
                  </Group>
                  {failure && (
                    <Text size="xs" c="var(--ink-3)" lineClamp={2}>
                      {failure}
                    </Text>
                  )}
                </Stack>
          </Callout>
        )
      })}
      <LazyWindow>
        {reviewing !== null && (
          <LazyImportReviewModal queueItemId={reviewing} onClose={() => setReviewing(null)} />
        )}
      </LazyWindow>
    </Stack>
  )
}

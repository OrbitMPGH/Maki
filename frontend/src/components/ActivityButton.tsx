import { useCallback, useMemo, useRef } from 'react'
import { Thumb } from './ui/Thumb'
import { ActionIcon, Box, Button, Group, Popover, ScrollArea, Stack, Text, UnstyledButton, VisuallyHidden } from '@mantine/core'
import { useDisclosure } from '@mantine/hooks'
import { IconAlertOctagon, IconCircleCheck, IconDownload } from '../lib/icons'
import { Link, useNavigate } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { useQueue, useQueuePause, useQueueSummary } from '../api/hooks'
import { queueDownloading, queueHold, queueItemLabel, queueProgressText } from '../api/queue'
import type { QueueItemDto } from '../api/types'
import { useLabel } from '../i18n-context'
import { useSourceLabel } from '../sourceLabels'
import { CountIndicator } from './ui/CountIndicator'
import { isQueueActive, needsImportReview, queueStatusVisual } from './ui/status'
import { MetaList } from './ui/MetaList'
import { ListError, SkeletonRows } from './ui/ListState'
import { Tooltip } from './ui/Tooltip'
import { ProgressBar } from './ui/ProgressBar'

const WORKING = new Set(['FetchingPages', 'Downloading', 'Validating', 'Packaging', 'Importing'])
const MAX_ROWS = 8

/**
 * The shell's Activity icon. With nothing in flight it is a plain link to `/activity`; while
 * something is downloading or waiting on an import decision it opens a dropdown of those items
 * instead, with the page one click further.
 */
export function ActivityButton({ position = 'bottom-end' }: { position?: 'bottom-end' | 'top-start' }) {
  const { t } = useLingui()
  const [opened, { open, close, toggle }] = useDisclosure(false)
  const triggerRef = useRef<HTMLDivElement>(null)
  const { data: summary } = useQueueSummary()
  const active = summary?.active ?? 0
  const downloading = queueDownloading(summary)
  // A download waiting on an import decision outranks work in progress: progress finishes on its
  // own, this does not, and the count is the only thing telling anyone it is there.
  const review = summary?.awaitingImport ?? 0
  const failed = summary?.failed ?? 0
  const count = review > 0 ? review : downloading
  const hasActivity = active > 0 || review > 0
  // Once opened, keep the popover alive until dismissed so the last finishing download settles
  // gracefully into an empty state instead of slamming shut under the user's cursor.
  const interactive = hasActivity || opened

  const handleClose = useCallback(() => {
    const restoreFocus = !hasActivity && triggerRef.current?.contains(document.activeElement)
    close()
    // When the button swaps back to a Link on dismiss, keep keyboard focus on the trigger.
    if (restoreFocus) {
      requestAnimationFrame(() => triggerRef.current?.querySelector<HTMLElement>('a, button')?.focus())
    }
  }, [close, hasActivity])

  const accessibleName =
    review > 0
      ? plural(review, {
          one: 'Activity, # download waiting for an import decision',
          other: 'Activity, # downloads waiting for an import decision',
        })
      : downloading > 0
        ? plural(downloading, {
            one: 'Activity, # download in progress',
            other: 'Activity, # downloads in progress',
          })
        : active > 0
          ? plural(active, {
              one: 'Activity, # download queued',
              other: 'Activity, # downloads queued',
            })
          : t`Activity`

  const icon = (
    <Tooltip
      label={
        review > 0 ? (
          <Plural value={review} one="# download waiting for an import decision"
            other="# downloads waiting for an import decision" />
        ) : downloading > 0 ? (
          <Plural value={downloading} one="# download in progress" other="# downloads in progress" />
        ) : active > 0 ? (
          <Plural value={active} one="# download queued" other="# downloads queued" />
        ) : (
          <Trans>Activity</Trans>
        )
      }
      disabled={opened}
    >
      <CountIndicator ref={triggerRef} count={count} tone={review > 0 ? 'warn' : 'brand'}>
        {interactive ? (
          <ActionIcon
            variant="subtle"
            color="var(--neutral)"
            aria-label={accessibleName}
            onClick={() => (opened ? handleClose() : toggle())}
          >
            <IconDownload size={19} />
          </ActionIcon>
        ) : (
          <ActionIcon component={Link} to="/activity" variant="subtle" color="var(--neutral)" aria-label={accessibleName}>
            <IconDownload size={19} />
          </ActionIcon>
        )}
      </CountIndicator>
    </Tooltip>
  )

  return (
    <Popover
      width={380}
      position={position}
      withArrow
      // Same reason as the bell: the icon sits in the fixed sidebar and header.
      floatingStrategy="fixed"
      opened={opened}
      onChange={(next) => (next ? open() : handleClose())}
    >
      <Popover.Target>{icon}</Popover.Target>
      <Popover.Dropdown p={0} aria-labelledby={undefined} aria-label={t`Activity`}>
        <ActivityDropdown downloading={downloading} failed={failed} onClose={handleClose} />
      </Popover.Dropdown>
    </Popover>
  )
}

/** Its own component so the queue page and pause state are only fetched while the dropdown is open. */
function ActivityDropdown({ downloading, failed, onClose }: { downloading: number; failed: number; onClose: () => void }) {
  const { t } = useLingui()
  const navigate = useNavigate()
  const queueQuery = useQueue()
  const { data: queue, isPending } = queueQuery
  const pause = useQueuePause().data

  const items = useMemo(() => {
    const live = (queue?.items ?? []).filter((q) => isQueueActive(q.status) || needsImportReview(q.status))
    const rank = (q: QueueItemDto) => (WORKING.has(q.status) ? 0 : needsImportReview(q.status) ? 1 : 2)
    return [...live].sort((a, b) => rank(a) - rank(b))
  }, [queue])
  const shown = items.slice(0, MAX_ROWS)
  const rest = items.length - shown.length

  function go(path: string) {
    onClose()
    navigate(path)
  }

  return (
    <>
      <Group justify="space-between" px="sm" py={8} wrap="nowrap">
        <Text fw={650} size="sm">
          <Trans>Activity</Trans>
        </Text>
        {downloading > 0 && (
          <Text size="xs" c="var(--ink-3)" className="tnum">
            <Plural value={downloading} one="# in progress" other="# in progress" />
          </Text>
        )}
      </Group>

      {isPending ? (
        <Box px="sm" pb="sm" aria-busy className="delayed-fallback">
          <VisuallyHidden>
            <Trans>Loading…</Trans>
          </VisuallyHidden>
          <SkeletonRows rows={3} height={52} gap={6} />
        </Box>
      ) : queueQuery.isError && !queue ? (
        <Box px="sm" pb="sm">
          <ListError
            title={t`Couldn't load the queue`}
            error={queueQuery.error}
            onRetry={queueQuery.refetch}
            retrying={queueQuery.isFetching}
          />
        </Box>
      ) : shown.length === 0 ? (
        <Stack align="center" gap={6} px="sm" py="lg" className="activity-settled">
          {failed > 0 ? (
            <>
              <IconAlertOctagon size={22} color="var(--danger)" aria-hidden />
              <Text size="xs" c="var(--danger)">
                <Plural value={failed} one="# download failed" other="# downloads failed" />
              </Text>
            </>
          ) : (
            <>
              <IconCircleCheck size={22} color="var(--ok)" aria-hidden />
              <Text size="xs" c="var(--ink-3)">
                <Trans>All downloads finished</Trans>
              </Text>
            </>
          )}
        </Stack>
      ) : (
        <ScrollArea.Autosize mah={380} type="auto">
          <Stack gap={0}>
            {shown.map((item) => (
              <ActivityRow
                key={item.id}
                item={item}
                held={queueHold(pause, item)}
                onOpen={() => go(`/series/${item.seriesId}`)}
              />
            ))}
          </Stack>
          {rest > 0 && (
            <Text size="xs" c="var(--ink-3)" px="sm" pb={8}>
              <Plural value={rest} one="and # more" other="and # more" />
            </Text>
          )}
        </ScrollArea.Autosize>
      )}

      <Box px="sm" py={8} style={{ borderTop: '1px solid var(--mantine-color-default-border)' }}>
        <Button size="xs" variant="light" fullWidth onClick={() => go('/activity')}>
          <Trans>Open Activity</Trans>
        </Button>
      </Box>
    </>
  )
}

function ActivityRow({
  item,
  held,
  onOpen,
}: {
  item: QueueItemDto
  held: 'paused' | 'disk' | null
  onOpen: () => void
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const sourceLabel = useSourceLabel()
  const working = WORKING.has(item.status)
  const waiting = item.status === 'Queued' || item.status === 'RateLimited'
  const status =
    waiting && held === 'paused'
      ? t`Paused`
      : waiting && held === 'disk'
        ? t`Waiting for disk space`
        : renderLabel(queueStatusVisual(item.status).label)
  const source = item.status === 'Resolving' ? null : sourceLabel(item.sourceName)

  return (
    <UnstyledButton onClick={onOpen} px="sm" py={8} className="inbox-row">
      <Group gap="xs" wrap="nowrap" align="flex-start">
        <Thumb src={item.seriesCoverUrl} size="sm" data-series-cover={item.seriesId} style={{ marginTop: 2 }} />
        <Stack gap={2} style={{ minWidth: 0, flex: 1 }}>
          <Text className="series-title">
            {item.seriesTitle}
          </Text>
          <Text size="xs" c="var(--ink-3)" lineClamp={1}>
            <MetaList inline items={[queueItemLabel(item), source]} />
          </Text>
          {working && item.pagesTotal > 0 ? (
            <Group gap="xs" wrap="nowrap">
              <ProgressBar
                kind="working"
                value={item.pagesDone}
                max={item.pagesTotal}
                moving={item.status === 'Downloading'}
                style={{ flex: 1 }}
              />
              <Text fz="var(--type-micro)" lh={1.5} c="var(--ink-3)" className="tnum">
                {queueProgressText(item)}
              </Text>
            </Group>
          ) : (
            <Text fz="var(--type-micro)" lh={1.5} c={needsImportReview(item.status) ? 'var(--warn)' : 'var(--ink-4)'}>
              {status}
            </Text>
          )}
        </Stack>
      </Group>
    </UnstyledButton>
  )
}

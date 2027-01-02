import '../styles/header-panels.css'
import { useCallback, useMemo, useRef } from 'react'
import { ActionIcon, Box, Button, FocusTrap, Loader, Popover, ScrollArea, Stack, Text, VisuallyHidden } from '@mantine/core'
import { useDisclosure } from '@mantine/hooks'
import { IconAlertOctagon, IconCircleCheck, IconDownload, IconPlayerPause, IconPlayerPlay } from '../lib/icons'
import { Link } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { usePauseQueue, useQueue, useQueueEta, useQueuePause, useQueueSummary, useResumeQueue } from '../api/hooks'
import { useNeedsYou, type NeedsYouEntry } from '../api/needsYou'
import { queueDownloading, queueEtaText, queueHold, queueItemLabel, queueProgressText } from '../api/queue'
import type { QueueItemDto, QueueSummaryDto } from '../api/types'
import { useAuth } from '../auth/AuthProvider'
import { useLabel } from '../i18n-context'
import { downloadCount, stuckDownloads } from '../lib/downloadIcon'
import { useSourceLabel } from '../sourceLabels'
import { NeedsYouShort } from './needsYou/NeedsYouShort'
import { useNeedsYouActions } from './needsYou/useNeedsYouActions'
import { CountIndicator } from './ui/CountIndicator'
import { isQueueActive, queueStatusVisual } from './ui/status'
import { ListError, SkeletonRows } from './ui/ListState'
import { Tooltip } from './ui/Tooltip'
import { ProgressBar } from './ui/ProgressBar'
import { SeriesLine } from './ui/SeriesLine'

const WORKING = new Set(['FetchingPages', 'Downloading', 'Validating', 'Packaging', 'Importing'])
const MAX_ROWS = 4

/**
 * The shell's Activity icon. An arc goes round it while something downloads, and it only counts what waits for
 * this person. With nothing going on it is a plain link to `/activity`; otherwise it opens a panel with what is
 * stuck and what runs, with the page one click further.
 */
export function ActivityButton({ position = 'bottom-end' }: { position?: 'bottom-end' | 'top-start' }) {
  const { t } = useLingui()
  const [opened, { open, close }] = useDisclosure(false)
  const triggerRef = useRef<HTMLDivElement>(null)
  const { data: summary } = useQueueSummary()
  const manages = useAuth().can('ManageDownloadQueue')
  const needs = useNeedsYou('activity', manages).data
  const actions = useNeedsYouActions()
  const paused = useQueuePause().data?.all != null
  const active = summary?.active ?? 0
  const downloading = queueDownloading(summary)

  // The pause has a button of its own in the panel's head.
  const stuck = useMemo(
    () => (needs ?? []).filter((entry) => !entry.retryAt && entry.kind !== 'downloads-paused'),
    [needs],
  )
  const { failed, blocked, waiting } = stuckDownloads(stuck)
  const { count, tone } = downloadCount({ failed, blocked, waiting })
  const goingOn = active > 0 || stuck.length > 0 || paused
  // Once opened, keep the popover alive until dismissed so the last finishing download settles
  // gracefully into an empty state instead of slamming shut under the user's cursor.
  const interactive = goingOn || opened

  const handleClose = useCallback(() => {
    const from = document.activeElement
    const restoreFocus = !goingOn && (triggerRef.current?.contains(from) || from?.closest('.header-panel'))
    close()
    // When the button swaps back to a Link on dismiss, the panel can't give it the focus. A press elsewhere keeps its own.
    if (restoreFocus) {
      requestAnimationFrame(() => {
        const at = document.activeElement
        if (at === from || at === document.body) triggerRef.current?.querySelector<HTMLElement>('a, button')?.focus()
      })
    }
  }, [close, goingOn])

  const problems = [
    failed > 0 && plural(failed, { one: '# failed', other: '# failed' }),
    blocked > 0 && plural(blocked, { one: '# is stuck', other: '# are stuck' }),
    waiting > 0 && plural(waiting, { one: '# waits for a decision', other: '# wait for a decision' }),
  ].filter((part) => part !== false)
  const state =
    problems.length > 0
      ? problems.join(', ')
      : paused
        ? t`Downloads paused`
        : downloading > 0
          ? plural(downloading, { one: '# download in progress', other: '# downloads in progress' })
          : active > 0
            ? plural(active, { one: '# download queued', other: '# downloads queued' })
            : null
  const accessibleName = state ? t`Activity, ${state}` : t`Activity`

  const glyph = (
    <>
      {paused ? <IconPlayerPause size={19} /> : <IconDownload size={19} />}
      {downloading > 0 && (
        <Loader type="oval" size="var(--activity-arc)" color="var(--info)" className="activity-arc mv-fade" aria-hidden />
      )}
    </>
  )

  return (
    <>
      <Popover
        width={380}
        position={position}
        withArrow
        // Same reason as the bell: the icon sits in the fixed sidebar and header.
        floatingStrategy="fixed"
        trapFocus
        returnFocus
        opened={opened}
        onChange={(next) => (next ? open() : handleClose())}
      >
        <Popover.Target>
          <Tooltip label={state ?? t`Activity`} disabled={opened}>
            <CountIndicator ref={triggerRef} count={count} tone={tone}>
              {interactive ? (
                <ActionIcon
                  variant="subtle"
                  color="var(--neutral)"
                  aria-label={accessibleName}
                  onClick={() => (opened ? handleClose() : open())}
                >
                  {glyph}
                </ActionIcon>
              ) : (
                <ActionIcon component={Link} to="/activity" variant="subtle" color="var(--neutral)" aria-label={accessibleName}>
                  {glyph}
                </ActionIcon>
              )}
            </CountIndicator>
          </Tooltip>
        </Popover.Target>
        <Popover.Dropdown p={0} className="header-panel" aria-labelledby={undefined} aria-label={t`Activity`}>
          {/* Not on the pause button: its tip would take the first Escape. */}
          <FocusTrap.InitialFocus />
          <DownloadsPanel
            summary={summary}
            stuck={stuck}
            paused={paused}
            manages={manages}
            actions={actions}
            onClose={handleClose}
          />
        </Popover.Dropdown>
      </Popover>
      {actions.windows}
    </>
  )
}

/** Its own component so the queue page and the time left are only fetched while the panel is open. */
function DownloadsPanel({
  summary,
  stuck,
  paused,
  manages,
  actions,
  onClose,
}: {
  summary: QueueSummaryDto | undefined
  stuck: NeedsYouEntry[]
  paused: boolean
  manages: boolean
  actions: ReturnType<typeof useNeedsYouActions>
  onClose: () => void
}) {
  const { t } = useLingui()
  const active = summary?.active ?? 0
  const queued = summary?.queued ?? 0
  const failed = summary?.failed ?? 0
  const downloading = queueDownloading(summary)
  const queueQuery = useQueue()
  const { data: queue, isPending } = queueQuery
  const pause = useQueuePause().data
  const eta = useQueueEta(active > 0).data
  const left = active > 0 && eta && !eta.held && eta.queueSeconds != null ? queueEtaText(eta.queueSeconds) : null

  const running = useMemo(() => {
    const rank = (q: QueueItemDto) => (WORKING.has(q.status) ? 0 : 1)
    return (queue?.items ?? [])
      .filter((q) => isQueueActive(q.status) && q.status !== 'Queued')
      .sort((a, b) => rank(a) - rank(b))
      .slice(0, MAX_ROWS)
  }, [queue])
  const settled = running.length === 0 && queued === 0 && stuck.length === 0

  return (
    <>
      <div className="header-panel-head">
        <span className="header-panel-title">
          {paused ? (
            <>
              <Trans>Downloads paused</Trans>
              {downloading > 0 && (
                <span className="header-panel-note" data-under>
                  <Plural value={downloading} one="# still finishing" other="# still finishing" />
                </span>
              )}
            </>
          ) : downloading > 0 ? (
            <Plural value={downloading} one="# downloading" other="# downloading" />
          ) : queued > 0 ? (
            <Plural value={queued} one="# download queued" other="# downloads queued" />
          ) : (
            <Trans>Activity</Trans>
          )}
        </span>
        {left && !paused && <span className="header-panel-note">{left}</span>}
        {manages && (active > 0 || paused) && <PauseButton paused={paused} />}
      </div>

      <ScrollArea.Autosize mah="min(480px, calc(100dvh - 200px))" type="auto">
        {stuck.length > 0 && <NeedsYouShort entries={stuck} actions={actions} onLeave={onClose} />}
        {isPending ? (
          <Box px="sm" pb="sm" aria-busy className="delayed-fallback">
            <VisuallyHidden>
              <Trans>Loading…</Trans>
            </VisuallyHidden>
            <SkeletonRows rows={2} height={48} gap={16} />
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
        ) : settled ? (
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
          running.length > 0 && (
            <Stack gap={0} className="header-panel-rows">
              {running.map((item) => (
                <ActivityRow key={item.id} item={item} held={queueHold(pause, item)} onOpen={onClose} />
              ))}
            </Stack>
          )
        )}
      </ScrollArea.Autosize>

      <div className="header-panel-foot">
        <span className="header-panel-note">
          <WaitingLine queued={queued} series={summary?.waitingSeries} after={running.length > 0} />
        </span>
        <Button component={Link} to="/activity" size="xs" variant="subtle" onClick={onClose}>
          <Trans>Open Activity</Trans>
        </Button>
      </div>
    </>
  )
}

/** Everything, until somebody resumes. For a source or a time there is the page. */
function PauseButton({ paused }: { paused: boolean }) {
  const { t } = useLingui()
  const pause = usePauseQueue()
  const resume = useResumeQueue()
  const label = paused ? t`Resume downloads` : t`Pause downloads`
  return (
    <Tooltip label={label}>
      <ActionIcon
        variant="subtle"
        color="var(--neutral)"
        aria-label={label}
        loading={pause.isPending || resume.isPending}
        onClick={() => (paused ? resume.mutate(undefined) : pause.mutate({}))}
      >
        {paused ? <IconPlayerPlay size={18} /> : <IconPlayerPause size={18} />}
      </ActionIcon>
    </Tooltip>
  )
}

/** "Then 496 downloads from 5 series". */
function WaitingLine({ queued, series, after }: { queued: number; series: number | undefined; after: boolean }) {
  const { t } = useLingui()
  if (queued === 0) return null
  const downloads = plural(queued, { one: '# download', other: '# downloads' })
  if (!series) return after ? t`Then ${downloads}` : t`${downloads} waiting`
  const from = plural(series, { one: '# series', other: '# series' })
  return after ? t`Then ${downloads} from ${from}` : t`${downloads} from ${from} waiting`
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
  const counted = WORKING.has(item.status) && item.pagesTotal > 0
  const status =
    item.status === 'RateLimited' && held === 'paused'
      ? t`Paused`
      : item.status === 'RateLimited' && held === 'disk'
        ? t`Waiting for disk space`
        : renderLabel(queueStatusVisual(item.status).label)
  const source = item.status === 'Resolving' ? null : sourceLabel(item.sourceName)

  return (
    <SeriesLine
      className="inbox-row"
      seriesId={item.seriesId}
      onFollow={(elsewhere) => !elsewhere && onOpen()}
      title={item.seriesTitle}
      titleLines={1}
      coverUrl={item.seriesCoverUrl}
      meta={[queueItemLabel(item), source]}
      keep={!counted && <span style={{ color: 'var(--ink-4)' }}>{status}</span>}
      bar={
        counted && (
          <ProgressBar
            kind="working"
            value={item.pagesDone}
            max={item.pagesTotal}
            moving={item.status === 'Downloading'}
          />
        )
      }
      end={counted && <span className="tnum">{queueProgressText(item)}</span>}
    />
  )
}

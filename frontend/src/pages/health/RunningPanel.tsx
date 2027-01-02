import { Button, Group, Skeleton, Stack, Text } from '@mantine/core'
import { useState, type ReactNode } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { Link } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { IconActivity, IconPlayerPause, IconPlayerPlay, IconPlayerStop } from '../../lib/icons'
import { usePauseQueue, useResumeQueue } from '../../api/hooks'
import { usePausePageConversion } from '../../api/pageConversion'
import { notifications } from '../../lib/toast'
import { useHealthAction, useHealthData, type RunningItem, type RunningWork } from '../../api/health'
import { ListError } from '../../components/ui/ListState'
import { MetaList } from '../../components/ui/MetaList'
import { ProgressBar } from '../../components/ui/ProgressBar'
import { SectionHeader } from '../../components/ui/SectionHeader'
import { Panel } from '../../components/ui/Panel'
import { StatusDot } from '../../components/ui/StatusDot'
import { formatBytes, formatNumber, formatPercent } from '../../format'
import { useLabel } from '../../i18n-context'
import { TimeAgo } from '../../components/ui/TimeAgo'

const BULK_LABEL: Record<string, MessageDescriptor> = {
  refresh: msg`Refreshing series`,
  rescan: msg`Rescanning series files`,
  refreshMetadata: msg`Refreshing series metadata`,
  searchMissing: msg`Searching for missing chapters`,
  rename: msg`Renaming series`,
  move: msg`Moving series`,
}

/** Where a row's behaviour is set, when there is one place for it. */
const RUNNING_LINK: Partial<Record<RunningItem['kind'], string>> = {
  enhance: '/settings?tab=library&s=upscaling',
  prepareAhead: '/settings?tab=library&s=upscaling',
  pageConversion: '/settings?tab=library&s=page-conversion',
  watermarkScan: '/settings?tab=library&s=watermarks',
  downloads: '/activity',
}

function RunningRow({ item }: { item: RunningItem }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const active = item.active ?? 0
  const waiting = item.waiting ?? 0
  const done = item.done ?? 0

  let title: ReactNode
  const facts: ReactNode[] = []
  switch (item.kind) {
    case 'job':
      title = item.label
      if (item.total) {
        const doneText = formatNumber(done)
        const totalText = formatNumber(item.total)
        facts.push(<Trans key="progress">{doneText} of {totalText}</Trans>)
      }
      break
    case 'enhance':
      title = t`Enhancing pages for readers`
      if (active > 0) facts.push(<Plural key="active" value={active} one="# page in progress" other="# pages in progress" />)
      if (waiting > 0) facts.push(<Plural key="waiting" value={waiting} one="# page waiting" other="# pages waiting" />)
      break
    case 'prepareAhead':
      title = t`Preparing chapters ahead`
      if (active > 0) facts.push(<Plural key="active" value={active} one="# page in progress" other="# pages in progress" />)
      if (waiting > 0) facts.push(<Plural key="waiting" value={waiting} one="# page left" other="# pages left" />)
      break
    case 'pageConversion':
      title = t`Converting pages`
      if (item.done != null)
        facts.push(<Plural key="done" value={done} one="# file done this pass" other="# files done this pass" />)
      if (waiting > 0) facts.push(<Plural key="waiting" value={waiting} one="# file left" other="# files left" />)
      break
    case 'creditScan':
      title = t`Finding credit pages`
      if (done > 0) facts.push(<Plural key="done" value={done} one="# chapter searched" other="# chapters searched" />)
      if (waiting > 0) facts.push(<Plural key="waiting" value={waiting} one="# chapter left" other="# chapters left" />)
      if (item.control === 'resume') facts.push(<Trans key="paused">Paused</Trans>)
      break
    case 'watermarkScan': {
      title = t`Finding watermarks`
      const doneText = formatNumber(done)
      facts.push(
        <Trans key="progress">
          {doneText} of <Plural value={item.total ?? 0} one="# file searched" other="# files searched" />
        </Trans>,
      )
      if (item.phase === 'holding') facts.push(<Trans key="phase">Waiting while pages are read or enhanced</Trans>)
      break
    }
    case 'downloads':
      title = t`Downloading chapters`
      facts.push(<Plural key="active" value={active} one="# in progress" other="# in progress" />)
      if (waiting > 0) facts.push(<Plural key="waiting" value={waiting} one="# queued" other="# queued" />)
      break
    case 'sourceMatch':
      title = t`Matching series to their sources`
      facts.push(<Plural key="active" value={active} one="# series" other="# series" />)
      break
    case 'bulk': {
      const label = item.detail ? BULK_LABEL[item.detail] : undefined
      title = label ? renderLabel(label) : t`Bulk series edit`
      if (item.total) {
        const doneText = formatNumber(done)
        const totalText = formatNumber(item.total)
        facts.push(<Trans key="progress">{doneText} of {totalText} series</Trans>)
      }
      break
    }
  }
  if (item.startedAtUtc) {
    // One span, so the MetaList item's flex layout keeps the space before the time.
    facts.push(
      <span key="started">
        <Trans>
          Started <TimeAgo value={item.startedAtUtc} />
        </Trans>
      </span>,
    )
  }
  const link = RUNNING_LINK[item.kind]
  const waits = item.phase === 'holding' || item.control === 'resume'

  return (
    <div className="health-running-row">
      <div className="health-running-title">
        <StatusDot tone={waits ? 'neutral' : 'info'} live={!waits}>
          <Text span size="sm" c="var(--ink-hi)" fw={600} style={{ whiteSpace: 'normal' }}>
            {title}
          </Text>
        </StatusDot>
        {item.total ? (
          <Text span size="xs" c="var(--ink-3)" className="tnum">
            {formatPercent(Math.min(done / item.total, 1))}
          </Text>
        ) : null}
      </div>
      {item.total ? <ProgressBar kind="working" value={done} max={item.total} moving={!waits} /> : null}
      <div style={{ minWidth: 0 }}>
        {(item.kind === 'pageConversion' || item.kind === 'creditScan' || item.kind === 'watermarkScan') && item.detail && (
          <Text size="xs" c="var(--ink-3)" mt={2} truncate="start" title={item.detail}>
            {item.detail}
          </Text>
        )}
        {facts.length > 0 && (
          <Text component="div" size="xs" c="var(--ink-3)" mt={2} className="tnum">
            <MetaList items={facts} />
          </Text>
        )}
      </div>
      <Group gap={4} className="health-running-actions">
        {link && (
          <Button component={Link} to={link} size="compact-xs" variant="subtle" color="var(--ink-3)">
            {item.kind === 'downloads' ? <Trans>Open activity</Trans> : <Trans>Settings</Trans>}
          </Button>
        )}
        {item.control && <RunningControl item={item} />}
      </Group>
    </div>
  )
}

/**
 * Stop for a job or a bulk edit, pause for the conversion pass or the download queue. A stopped job
 * ends at its next check and runs again on its own schedule, so the row stays until the poll drops it.
 */
function RunningControl({ item }: { item: RunningItem }) {
  const { t } = useLingui()
  const jobLabel = item.label
  const qc = useQueryClient()
  const stop = useHealthAction()
  const pauseConversion = usePausePageConversion()
  const pauseQueue = usePauseQueue()
  const resumeQueue = useResumeQueue()
  const [stopping, setStopping] = useState(false)
  const settled = {
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['health-workspace', '/running'] }),
    onError: (error: Error) => notifications.show({ color: 'var(--danger)', message: error.message }),
  }

  if (item.control === 'stop' && item.stopId) {
    const path = item.kind === 'bulk' ? `/running/bulk/${item.stopId}/stop` : `/running/jobs/${encodeURIComponent(item.stopId)}/stop`
    return (
      <Button
        size="compact-xs"
        variant="default"
        leftSection={<IconPlayerStop size={16} />}
        loading={stop.isPending}
        disabled={stopping}
        aria-label={jobLabel ? (stopping ? t`Stopping ${jobLabel}` : t`Stop ${jobLabel}`) : undefined}
        onClick={() =>
          stop.mutate(
            { path },
            {
              ...settled,
              onSuccess: () => {
                setStopping(true)
                settled.onSuccess()
              },
            },
          )
        }
      >
        {stopping ? <Trans>Stopping</Trans> : <Trans>Stop</Trans>}
      </Button>
    )
  }
  if (item.control === 'pause' && item.kind === 'pageConversion') {
    return (
      <Button
        size="compact-xs"
        variant="default"
        leftSection={<IconPlayerPause size={16} />}
        loading={pauseConversion.isPending}
        onClick={() => pauseConversion.mutate(undefined, settled)}
      >
        <Trans>Pause pass</Trans>
      </Button>
    )
  }
  if (item.kind === 'creditScan' && (item.control === 'pause' || item.control === 'resume')) {
    const pausing = item.control === 'pause'
    return (
      <Button
        size="compact-xs"
        variant="default"
        leftSection={pausing ? <IconPlayerPause size={16} /> : <IconPlayerPlay size={16} />}
        loading={stop.isPending}
        onClick={() => stop.mutate({ path: `/running/creditscan/${pausing ? 'pause' : 'resume'}` }, settled)}
      >
        {pausing ? <Trans>Pause</Trans> : <Trans>Resume</Trans>}
      </Button>
    )
  }
  if (item.kind === 'downloads' && item.control === 'pause') {
    return (
      <Button
        size="compact-xs"
        variant="default"
        leftSection={<IconPlayerPause size={16} />}
        loading={pauseQueue.isPending}
        onClick={() => pauseQueue.mutate({}, settled)}
      >
        <Trans>Pause downloads</Trans>
      </Button>
    )
  }
  if (item.kind === 'downloads' && item.control === 'resume') {
    return (
      <Button
        size="compact-xs"
        variant="default"
        leftSection={<IconPlayerPlay size={16} />}
        loading={resumeQueue.isPending}
        onClick={() => resumeQueue.mutate(undefined, settled)}
      >
        <Trans>Resume downloads</Trans>
      </Button>
    )
  }
  return null
}

/**
 * What Maki is busy with right now, so a busy processor or a large memory figure has a name.
 * Polls quickly while something runs so the counts move, and slower when idle.
 */
export function RunningPanel() {
  const { t } = useLingui()
  const running = useHealthData<RunningWork>('/running', true, (data) => (data?.items.length ? 3000 : 10_000))
  const items = running.data?.items ?? []
  const process = running.data?.process
  const cores = process?.cores ?? 0
  const percent = process && formatPercent(process.cpuPercent / 100)
  const memory = process && formatBytes(process.memoryBytes)

  return (
    <Stack gap="sm">
      <SectionHeader icon={IconActivity} title={t`Running now`} count={items.length > 0 ? items.length : undefined} />
      {running.isError && !running.data ? (
        <ListError
          title={t`Couldn't load what is running`}
          error={running.error}
          onRetry={running.refetch}
          retrying={running.isFetching}
        />
      ) : (
        <Panel p="md">
          {items.length > 0 ? (
            <div className="health-running-list">
              {items.map((item, i) => (
                <RunningRow key={item.stopId ?? `${item.kind}-${item.label ?? item.detail ?? ''}-${i}`} item={item} />
              ))}
            </div>
          ) : process ? (
            <Text size="sm" c="var(--ink-2)">
              <Trans>Nothing is running.</Trans>
            </Text>
          ) : (
            <Skeleton h={14} w={136} my={4} />
          )}
          <Text component="div" size="xs" c="var(--ink-3)" className="health-running-process tnum">
            {process ? (
              <>
                <span>
                  <Trans>
                    Processor <b>{percent}</b> <Plural value={cores} one="of # core" other="of # cores" />
                  </Trans>
                </span>
                <span>
                  <Trans>
                    Memory <b>{memory}</b>
                  </Trans>
                </span>
              </>
            ) : (
              <Skeleton h={12} w="80%" my={3} />
            )}
          </Text>
        </Panel>
      )}
    </Stack>
  )
}

import { Button, Group, Popover, Skeleton, Stack, Table, Text, VisuallyHidden } from '@mantine/core'
import { useState } from 'react'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { IconClock, IconPlayerPlay } from '../../lib/icons'
import { notifications } from '../../lib/toast'
import { useHealthAction, useHealthData, type ScheduledJob } from '../../api/health'
import { SectionHeader } from '../../components/ui/SectionHeader'
import { Panel } from '../../components/ui/Panel'
import { ListError } from '../../components/ui/ListState'
import { Modal } from '../../components/ui/Modal'
import { MODAL_SIZE } from '../../components/ui/modalSizes'
import { ModalHeading } from '../../components/ui/ModalShell'
import { TableSkeleton } from '../../components/ui/TableSkeleton'
import { StatusDot } from '../../components/ui/StatusDot'
import { formatDateTime } from '../../format'
import { relativeTime } from '../../components/ui/time'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { Tooltip } from '../../components/ui/Tooltip'

/** Jobs repeating this often are housekeeping ticks; they stay out of Up next. */
const FREQUENT_SECONDS = 5 * 60

/** How many jobs Up next names. */
const NEXT_JOBS = 4

const useScheduled = () => useHealthData<ScheduledJob[]>('/scheduled', true, 15_000)

const bySoonest = (a: ScheduledJob, b: ScheduledJob) =>
  (a.nextRunUtc ?? '\uffff').localeCompare(b.nextRunUtc ?? '\uffff') || a.label.localeCompare(b.label)

function RepeatLabel({ seconds }: { seconds: number }) {
  if (seconds % 86_400 === 0) {
    const days = seconds / 86_400
    return <Plural value={days} one="Every day" other="Every # days" />
  }
  if (seconds % 3600 === 0) {
    const hours = seconds / 3600
    return <Plural value={hours} one="Every hour" other="Every # hours" />
  }
  if (seconds % 60 === 0) {
    const minutes = seconds / 60
    return <Plural value={minutes} one="Every minute" other="Every # minutes" />
  }
  return <Plural value={seconds} one="Every second" other="Every # seconds" />
}

export function NextRun({ at }: { at: string }) {
  const { t } = useLingui()
  const soon = new Date(at).getTime() - Date.now() < 60_000
  return (
    <Tooltip label={formatDateTime(at)}>
      <span>{soon ? t`in under a minute` : relativeTime(at, 'narrow')}</span>
    </Tooltip>
  )
}

/** Run now, behind a short confirmation for a job that keeps the processor busy for an hour or more. */
function RunNowButton({
  label,
  heavy,
  quiet,
  loading,
  disabled,
  onRun,
}: {
  label: string
  heavy: boolean
  /** Beside something that matters more. */
  quiet?: boolean
  loading: boolean
  disabled: boolean
  onRun: () => void
}) {
  const { t } = useLingui()
  const [asking, setAsking] = useState(false)
  const button = (
    <Button
      size="compact-xs"
      variant={quiet ? 'subtle' : 'default'}
      color={quiet ? 'var(--ink-3)' : undefined}
      leftSection={<IconPlayerPlay size={16} />}
      loading={loading}
      disabled={disabled}
      onClick={heavy ? () => setAsking((v) => !v) : onRun}
      aria-label={t`Run now: ${label}`}
      aria-expanded={heavy ? asking : undefined}
    >
      <Trans>Run now</Trans>
    </Button>
  )
  if (!heavy) return button
  return (
    <Popover opened={asking} onChange={setAsking} position="bottom-end" withArrow width={280}>
      <Popover.Target>{button}</Popover.Target>
      <Popover.Dropdown>
        <Text size="sm">
          <Trans>This builds the search index on this server and can keep the processor busy for an hour or more.</Trans>
        </Text>
        <Group justify="flex-end" gap="xs" mt="sm">
          <Button size="xs" variant="default" onClick={() => setAsking(false)}>
            <Trans>Cancel</Trans>
          </Button>
          <Button
            size="xs"
            onClick={() => {
              setAsking(false)
              onRun()
            }}
          >
            <Trans>Start building</Trans>
          </Button>
        </Group>
      </Popover.Dropdown>
    </Popover>
  )
}

const jobPath = ({ group, name }: ScheduledJob) => `/scheduled/${encodeURIComponent(group)}/${encodeURIComponent(name)}/run`

/** Starts one job, and what its button needs to know meanwhile. */
function useRunJob() {
  const { t } = useLingui()
  const run = useHealthAction()
  const pendingPath = run.isPending ? run.variables?.path : undefined
  return (job: ScheduledJob) => {
    const { label, heavy } = job
    const path = jobPath(job)
    return {
      label,
      heavy,
      loading: pendingPath === path,
      disabled: run.isPending && pendingPath !== path,
      onRun: () =>
        run.mutate(
          { path },
          {
            onSuccess: () => {
              // useHealthAction already refetches everything under 'health-workspace', running and scheduled included.
              notifications.show({ color: 'var(--ok)', message: t`Started ${label}` })
            },
            onError: (error) => notifications.show({ color: 'var(--danger)', message: error.message }),
          },
        ),
    }
  }
}

/** The next few jobs, and the way to all of them. */
export function UpNextPanel({ onAll }: { onAll: () => void }) {
  const { t } = useLingui()
  const scheduled = useScheduled()
  const runJob = useRunJob()
  const total = scheduled.data?.length ?? 0
  const next = (scheduled.data ?? [])
    .filter((job) => !job.running && !job.paused && job.nextRunUtc && (job.intervalSeconds ?? Infinity) > FREQUENT_SECONDS)
    .sort(bySoonest)
    .slice(0, NEXT_JOBS)

  return (
    <Stack gap="sm">
      <SectionHeader
        icon={IconClock}
        title={t`Up next`}
        action={
          total > 0 && (
            <Button size="compact-sm" variant="subtle" color="var(--ink-3)" onClick={onAll}>
              <Plural value={total} one="All # job" other="All # jobs" />
            </Button>
          )
        }
      />
      {scheduled.isError && !scheduled.data ? (
        <ListError
          title={t`Couldn't load the scheduled jobs`}
          error={scheduled.error}
          onRetry={scheduled.refetch}
          retrying={scheduled.isFetching}
        />
      ) : (
        <Panel p={0} className="health-lines health-next">
          {scheduled.isPending
            ? Array.from({ length: NEXT_JOBS }, (_, i) => (
                <div key={i}>
                  <Skeleton h={12} w={`${60 - i * 8}%`} my={4} />
                </div>
              ))
            : next.map((job) => (
                <div key={`${job.group}.${job.name}`}>
                  <span className="health-next-name">{job.label}</span>
                  <div className="health-next-end">
                    <span className="health-line-end tnum">
                      <NextRun at={job.nextRunUtc!} />
                    </span>
                    <RunNowButton quiet {...runJob(job)} />
                  </div>
                </div>
              ))}
          {scheduled.data && next.length === 0 && (
            <div>
              <Trans>Nothing is scheduled.</Trans>
            </div>
          )}
        </Panel>
      )}
    </Stack>
  )
}

/**
 * Every Quartz job with its last and next run, and a way to start one now. A job that checks its own
 * hour or switch can still find nothing to do when started by hand.
 */
export function JobsWindow({ opened, onClose }: { opened: boolean; onClose: () => void }) {
  const { t } = useLingui()
  return (
    <Modal opened={opened} onClose={onClose} size={MODAL_SIZE.xwide} title={<ModalHeading title={t`Scheduled jobs`} />}>
      <JobsTable />
    </Modal>
  )
}

function JobsTable() {
  const { t } = useLingui()
  const scheduled = useScheduled()
  const runJob = useRunJob()
  const jobs = [...(scheduled.data ?? [])].sort((a, b) => Number(b.running) - Number(a.running) || bySoonest(a, b))

  if (scheduled.isError && !scheduled.data) {
    return (
      <ListError
        title={t`Couldn't load the scheduled jobs`}
        error={scheduled.error}
        onRetry={scheduled.refetch}
        retrying={scheduled.isFetching}
      />
    )
  }
  if (scheduled.isPending) return <TableSkeleton columns={5} rows={6} />
  return (
    <Panel p={0} className="table-panel">
      <Table.ScrollContainer minWidth={760}>
        <Table className="panel-table table-stack health-jobs-table" layout="fixed">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>
                <Trans>Job</Trans>
              </Table.Th>
              <Table.Th w={170}>
                <Trans>Repeats</Trans>
              </Table.Th>
              <Table.Th w={140}>
                <Trans>Last run</Trans>
              </Table.Th>
              <Table.Th w={160}>
                <Trans>Next run</Trans>
              </Table.Th>
              <Table.Th w={124}>
                <VisuallyHidden>
                  <Trans>Actions</Trans>
                </VisuallyHidden>
              </Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {jobs.map((job) => (
              <Table.Tr key={`${job.group}.${job.name}`}>
                <Table.Td data-stack="lead">
                  <Text size="sm" c="var(--ink-hi)" fw={600}>
                    {job.label}
                  </Text>
                </Table.Td>
                <Table.Td>
                  <Text size="sm" c="var(--ink-3)" truncate>
                    {job.intervalSeconds ? <RepeatLabel seconds={job.intervalSeconds} /> : <Trans>On demand</Trans>}
                  </Text>
                </Table.Td>
                <Table.Td data-label={t`Last run`}>
                  <Text size="sm" c={job.lastFailed ? 'var(--danger)' : 'var(--ink-3)'} truncate>
                    {job.lastRunUtc ? (
                      <TimeAgo
                        value={job.lastRunUtc}
                        tip={job.lastFailed ? t`Failed at ${formatDateTime(job.lastRunUtc)}` : undefined}
                      />
                    ) : (
                      <Trans>Not yet</Trans>
                    )}
                  </Text>
                </Table.Td>
                <Table.Td data-label={job.running || job.paused || !job.nextRunUtc ? undefined : t`Next run`}>
                  <Text size="sm" c="var(--ink-3)" truncate>
                    {job.running ? (
                      <StatusDot tone="info" live>
                        <Trans>Running</Trans>
                      </StatusDot>
                    ) : job.paused ? (
                      <Trans>Paused</Trans>
                    ) : job.nextRunUtc ? (
                      <NextRun at={job.nextRunUtc} />
                    ) : (
                      '-'
                    )}
                  </Text>
                </Table.Td>
                <Table.Td ta="right" data-stack="end">
                  {!job.running && <RunNowButton {...runJob(job)} />}
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Table.ScrollContainer>
    </Panel>
  )
}

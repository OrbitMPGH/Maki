import { useMemo, useState } from 'react'
import { ActionIcon, Button, Group, Popover, Stack, Text, TextInput } from '@mantine/core'
import { IconClockPlay, IconPlayerPause, IconPlayerPlay, IconWorld } from '../lib/icons'
import { notifications } from '../lib/toast'
import { Trans, useLingui } from '@lingui/react/macro'
import { usePauseQueue, useQueuePause, useResumeQueue, useResumeSeriesQueue, useSources } from '../api/hooks'
import { formatBytes, formatDateTime, formatTime } from '../format'
import { useSourceLabel } from '../sourceLabels'
import { DrillPanes } from './ui/DrillPanes'
import { DrillBack, DrillChoices, DrillRow, useDrillPages } from './ui/DrillPanel'
import { Callout } from './ui/Callout'

const ALL_SOURCES = '*'

type ResumeChoice = 'manual' | 'hour' | 'tomorrow' | 'custom'

const TOMORROW_MORNING_HOUR = 8

/** "14:00" for a time later today, the date and time for anything further out. */
function untilText(until: string): string {
  const date = new Date(until)
  return date.toDateString() === new Date().toDateString() ? formatTime(date) : formatDateTime(date)
}

function toLocalInput(date: Date): string {
  const pad = (n: number) => String(n).padStart(2, '0')
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`
}

function resumeTime(choice: ResumeChoice, custom: string): Date | null {
  const now = new Date()
  if (choice === 'hour') return new Date(now.getTime() + 60 * 60 * 1000)
  if (choice === 'tomorrow') {
    const morning = new Date(now)
    morning.setDate(morning.getDate() + 1)
    morning.setHours(TOMORROW_MORNING_HOUR, 0, 0, 0)
    return morning
  }
  if (choice === 'custom') {
    const picked = new Date(custom)
    return Number.isNaN(picked.getTime()) ? null : picked
  }
  return null
}

type PausePage = 'main' | 'scope' | 'resume'

const PAUSE_PARENTS: Record<PausePage, PausePage> = { main: 'main', scope: 'main', resume: 'main' }

/** That everything is paused, and until when, on one line for the page bar. Nothing while downloads run. */
export function QueuePauseState() {
  const { t } = useLingui()
  const all = useQueuePause().data?.all
  if (!all) return null
  const time = all.until ? untilText(all.until) : null
  return <>{time ? t`Downloads paused until ${time}` : t`Downloads paused`}</>
}

/**
 * A drill panel for pausing every scraper download, or one source's. While everything is paused the
 * button resumes instead. `iconOnly` for a phone's page header, `size="xs"` for the page bar.
 */
export function QueuePauseButton({ iconOnly = false, size }: { iconOnly?: boolean; size?: 'xs' }) {
  const { t } = useLingui()
  const sourceLabel = useSourceLabel()
  const sources = useSources().data
  const pause = usePauseQueue()
  const paused = useQueuePause().data?.all != null
  const resume = useResumeQueue()
  const pages = useDrillPages<PausePage>('main', PAUSE_PARENTS)

  const [open, setOpen] = useState(false)
  const [scope, setScope] = useState(ALL_SOURCES)
  const [choice, setChoice] = useState<ResumeChoice>('manual')
  const [custom, setCustom] = useState('')

  const scopeOptions = useMemo(
    () => [
      { value: ALL_SOURCES, label: t`All sources` },
      ...(sources ?? [])
        .map((s) => ({ value: s.name, label: sourceLabel(s.name) }))
        .sort((a, b) => a.label.localeCompare(b.label)),
    ],
    [sources, sourceLabel, t],
  )

  const resumeHint = (option: ResumeChoice): string | undefined => {
    if (option === 'manual') return t`Stays paused until you press Resume.`
    if (option === 'custom') return undefined
    const at = resumeTime(option, '')
    const time = at ? untilText(at.toISOString()) : ''
    return t`Resumes at ${time}.`
  }
  const resumeOptions = [
    { value: 'manual', label: t`Until I resume` },
    { value: 'hour', label: t`For 1 hour` },
    { value: 'tomorrow', label: t`Until tomorrow morning` },
    { value: 'custom', label: t`Until a time I choose` },
  ] as const

  const resumeAt = resumeTime(choice, custom)
  const invalid = choice === 'custom' && (resumeAt === null || resumeAt.getTime() <= Date.now())

  const openPanel = () => {
    setCustom(toLocalInput(new Date(Date.now() + 60 * 60 * 1000)))
    pages.reset()
    setOpen(true)
  }

  const submit = () =>
    pause.mutate(
      {
        source: scope === ALL_SOURCES ? undefined : scope,
        resumeAt: resumeAt?.toISOString(),
      },
      {
        onSuccess: () => setOpen(false),
        onError: () => notifications.show({ message: t`Couldn't pause the downloads`, color: 'var(--danger)' }),
      },
    )

  const resumeAll = () =>
    resume.mutate(undefined, {
      onError: () => notifications.show({ message: t`Couldn't resume the downloads`, color: 'var(--danger)' }),
    })

  const label = paused ? t`Resume downloads` : t`Pause downloads`
  const press = {
    variant: paused ? 'light' : 'default',
    loading: resume.isPending,
    'aria-expanded': paused ? undefined : open,
    onClick: () => (open ? setOpen(false) : paused ? resumeAll() : openPanel()),
  }

  return (
    <Popover
      opened={open}
      onChange={setOpen}
      position="bottom-end"
      width={320}
      shadow="md"
      trapFocus
      returnFocus
      closeOnEscape={false}
      withRoles={!paused}
    >
      <Popover.Target>
        {/* One button for both, so focus still has a place to return to when a pause closes the panel. */}
        {iconOnly ? (
          <ActionIcon {...press} size="input-sm" aria-label={label}>
            {paused ? <IconPlayerPlay size={18} /> : <IconPlayerPause size={18} />}
          </ActionIcon>
        ) : (
          <Button
            {...press}
            size={size}
            leftSection={paused ? <IconPlayerPlay size={16} /> : <IconPlayerPause size={16} />}
          >
            {label}
          </Button>
        )}
      </Popover.Target>
      <Popover.Dropdown
        p={6}
        aria-label={t`Pause downloads`}
        onKeyDown={(event) => {
          if (event.key !== 'Escape') return
          event.stopPropagation()
          if (pages.page === 'main') setOpen(false)
          else pages.back()
        }}
      >
        <DrillPanes page={pages.page} depth={pages.depth} bleed={6}>
          {pages.page === 'main' && (
            <>
              <Text size="xs" c="var(--ink-3)" px={10} pt={4} pb={6}>
                <Trans>
                  Chapters already downloading finish, and so do torrents already with the download client. Nothing
                  leaves the queue.
                </Trans>
              </Text>
              <DrillRow
                ref={pages.rowRef('scope')}
                icon={IconWorld}
                label={<Trans>What to pause</Trans>}
                value={scopeOptions.find((o) => o.value === scope)?.label}
                onClick={() => pages.open('scope')}
              />
              <DrillRow
                ref={pages.rowRef('resume')}
                icon={IconClockPlay}
                label={<Trans>Resume</Trans>}
                value={resumeOptions.find((o) => o.value === choice)?.label}
                onClick={() => pages.open('resume')}
              />
              {choice === 'custom' && (
                <div className="drill-field">
                  <TextInput
                    type="datetime-local"
                    size="xs"
                    label={t`Resume at`}
                    value={custom}
                    onChange={(e) => setCustom(e.currentTarget.value)}
                    error={invalid ? t`Pick a time in the future` : undefined}
                  />
                </div>
              )}
            </>
          )}
          {pages.page === 'scope' && (
            <>
              <DrillBack ref={pages.backRef} title={<Trans>What to pause</Trans>} onBack={pages.back} />
              <div className="drill-scroll">
                <DrillChoices
                  label={t`What to pause`}
                  value={scope}
                  options={scopeOptions}
                  onPick={(value) => {
                    setScope(value)
                    pages.back()
                  }}
                />
              </div>
            </>
          )}
          {pages.page === 'resume' && (
            <>
              <DrillBack ref={pages.backRef} title={<Trans>Resume</Trans>} onBack={pages.back} />
              <DrillChoices
                label={t`Resume`}
                value={choice}
                options={resumeOptions.map((o) => ({ ...o, hint: resumeHint(o.value) }))}
                onPick={(value) => {
                  setChoice(value as ResumeChoice)
                  pages.back()
                }}
              />
            </>
          )}
        </DrillPanes>
        <Button fullWidth mt={6} loading={pause.isPending} disabled={invalid} onClick={submit}>
          <Trans>Pause</Trans>
        </Button>
      </Popover.Dropdown>
    </Popover>
  )
}

/**
 * One line per active pause, each with its own Resume, plus one per root folder held for disk space,
 * which lifts by itself. Renders nothing while the queue is running. `disk` false leaves the folders out,
 * for a page that already says it above.
 */
export function QueuePauseBanner({ canManage, disk = true }: { canManage: boolean; disk?: boolean }) {
  const { t } = useLingui()
  const sourceLabel = useSourceLabel()
  const pause = useQueuePause().data
  const resume = useResumeQueue()
  const resumeSeries = useResumeSeriesQueue()

  const series = pause?.series ?? []
  const diskHolds = (disk ? pause?.diskHolds : undefined) ?? []
  if (!pause || (pause.all === null && pause.sources.length === 0 && series.length === 0 && diskHolds.length === 0)) {
    return null
  }

  const failed = () => notifications.show({ message: t`Couldn't resume the downloads`, color: 'var(--danger)' })
  const lines: { key: string; text: string; resume?: () => void; pending?: boolean }[] = []
  if (pause.all) {
    const time = pause.all.until ? untilText(pause.all.until) : null
    lines.push({
      key: ALL_SOURCES,
      text: time ? t`Downloads paused until ${time}` : t`Downloads paused`,
      resume: () => resume.mutate(undefined, { onError: failed }),
      pending: resume.isPending && resume.variables === undefined,
    })
  }
  for (const s of pause.sources) {
    const name = sourceLabel(s.sourceName)
    const time = s.until ? untilText(s.until) : null
    lines.push({
      key: `source:${s.sourceName}`,
      text: time ? t`${name} paused until ${time}` : t`${name} paused`,
      resume: () => resume.mutate(s.sourceName, { onError: failed }),
      pending: resume.isPending && resume.variables === s.sourceName,
    })
  }
  for (const s of series) {
    const { title } = s
    const time = s.until ? untilText(s.until) : null
    lines.push({
      key: `series:${s.seriesId}`,
      text: time ? t`Downloads for ${title} paused until ${time}` : t`Downloads for ${title} paused`,
      resume: () => resumeSeries.mutate(s.seriesId, { onError: failed }),
      pending: resumeSeries.isPending && resumeSeries.variables === s.seriesId,
    })
  }
  for (const h of diskHolds) {
    const { path } = h
    const free = formatBytes(h.freeBytes)
    const needed = formatBytes(h.minFreeBytes)
    lines.push({
      key: `disk:${h.rootFolderId}`,
      text: t`Downloads into ${path} wait for disk space: ${free} free, ${needed} wanted`,
    })
  }

  return (
    <Callout tone="warn" role="alert" icon={IconPlayerPause} mb="md">
      <Stack gap="xs">
        {lines.map((line) => (
          <Group key={line.key} justify="space-between" wrap="nowrap">
            <Text size="sm" fw={600} style={{ overflowWrap: 'anywhere' }}>
              {line.text}
            </Text>
            {canManage && line.resume && (
              <Button
                size="compact-sm"
                variant="light"
                leftSection={<IconPlayerPlay size={16} />}
                loading={line.pending}
                onClick={line.resume}
                style={{ flexShrink: 0 }}
              >
                {line.key === ALL_SOURCES ? <Trans>Resume downloads</Trans> : <Trans>Resume</Trans>}
              </Button>
            )}
          </Group>
        ))}
        <Text size="xs" c="var(--ink-3)">
          <Trans>
            Chapters already downloading finish. Torrents already handed to the download client keep downloading.
          </Trans>
        </Text>
        {diskHolds.length > 0 && (
          <Text size="xs" c="var(--ink-3)">
            <Trans>
              Held folders resume by themselves once there is room again. The threshold is set per root folder in
              Settings, Library.
            </Trans>
          </Text>
        )}
      </Stack>
    </Callout>
  )
}

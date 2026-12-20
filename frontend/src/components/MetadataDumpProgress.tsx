import { useEffect, useRef } from 'react'
import { Button, Group, Progress, Stack, Text } from '@mantine/core'
import { notifications } from '../lib/toast'
import { useQueryClient } from '@tanstack/react-query'
import { IconCheck } from '../lib/icons'
import { Trans } from '@lingui/react/macro'
import { DUMP_PROGRESS_KEY, useDumpProgress, useRefreshMetadataDump, type DumpProgress, type MetadataSettings } from '../api/hooks'
import { useHubEvent } from '../api/signalr'
import { formatBytes, formatPercent, formatReadingTime } from '../format'
import { msg, t as now } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { useLabel } from '../i18n-context'

const TOAST_ID = 'mangabaka-dump'

export function dumpPercent(progress: DumpProgress): number | null {
  if (progress.phase === 'indexing' && progress.indexProgress !== null) return progress.indexProgress * 100
  if (progress.phase !== 'downloading' || !progress.totalBytes) return null
  return Math.min(100, (progress.downloadedBytes / progress.totalBytes) * 100)
}
const DUMP_PHASE_LABELS: Record<string, MessageDescriptor> = {
  checking: msg`Checking for a new metadata snapshot`, downloading: msg`Downloading metadata database`,
  indexing: msg`Building metadata search indexes`, installing: msg`Installing metadata database`,
}

export function dumpPhaseLabel(phase: string): MessageDescriptor { return DUMP_PHASE_LABELS[phase] ?? msg`Metadata database` }

export function dumpDetail(progress: DumpProgress): string {
  if (progress.phase === 'indexing' && progress.estimatedSecondsRemaining !== null) { const eta = formatReadingTime(progress.estimatedSecondsRemaining); return now`${eta} left` }
  if (progress.phase !== 'downloading') { return now`This takes a minute or two and only happens once per snapshot.` }
  const downloaded = formatBytes(progress.downloadedBytes)
  const total = progress.totalBytes ? formatBytes(progress.totalBytes) : null
  const parts = [total ? now`${downloaded} of ${total}` : downloaded]
  if (progress.bytesPerSecond) { const speed = formatBytes(progress.bytesPerSecond); parts.push(now`${speed}/s`) }
  if (progress.estimatedSecondsRemaining !== null) { const eta = formatReadingTime(progress.estimatedSecondsRemaining); parts.push(now`${eta} left`) }
  return parts.join(', ')
}

function worthShowing(progress: DumpProgress): boolean { return progress.running && progress.phase !== 'checking' }

export function DumpProgressBar({ progress }: { progress: DumpProgress }) {
  const renderLabel = useLabel()
  const percent = dumpPercent(progress)
  const phaseLabel = renderLabel(dumpPhaseLabel(progress.phase))
  return (
    <Stack gap={6}>
      <Group justify="space-between" gap="xs" wrap="nowrap">
        <Text size="sm" fw={500}> {phaseLabel} </Text>
        {percent !== null && (<Text size="sm" c="var(--ink-3)"> {formatPercent(percent / 100)} </Text>)}
      </Group>
      {percent === null ? (<Progress.Root data-indeterminate="" role="progressbar" aria-label={phaseLabel}><Progress.Section value={0} withAria={false} /></Progress.Root>) : (<Progress value={percent} aria-label={phaseLabel} />)}
      <Text size="xs" c="var(--ink-3)"> {dumpDetail(progress)} </Text>
    </Stack>
  )
}

export function MetadataDumpStatus({ metadata, progress }:  { metadata: MetadataSettings | undefined; progress: DumpProgress | undefined }) {
  const refresh = useRefreshMetadataDump()
  const queryClient = useQueryClient()
  if (metadata?.dumpPresent) { return <Group gap={6} wrap="nowrap"><IconCheck size={16} color="var(--ok)" /><Text size="sm"><Trans>Metadata database ready</Trans></Text></Group> }
  if (progress?.running) return <DumpProgressBar progress={progress} />
  const retry = () => refresh.mutate(undefined, { onSuccess: () => void queryClient.invalidateQueries({ queryKey: DUMP_PROGRESS_KEY }) })
  return (
    <Stack gap="xs" align="flex-start">
      {progress?.lastError ? (<Text size="sm" c="var(--danger)"><Trans>The download failed: {progress.lastError}</Trans></Text>) : (<Text size="sm" c="var(--ink-3)"><Trans>The download has not started yet.</Trans></Text>)}
      <Button variant="default" size="xs" loading={refresh.isPending} onClick={retry}>{progress?.lastError ? <Trans>Try again</Trans> : <Trans>Start now</Trans>}</Button>
    </Stack>
  )
}

export default function MetadataDumpProgress({ quiet = false }: { quiet?: boolean }) {
  const queryClient = useQueryClient()
  const { data: progress } = useDumpProgress()
  const dismissedRun = useRef<string | null>(null)
  const shown = useRef(false)
  useHubEvent<DumpProgress>('dumpProgress', (payload) => {
    queryClient.setQueryData(DUMP_PROGRESS_KEY, payload)
    if (!payload.running && payload.lastInstalled) { void queryClient.invalidateQueries({ queryKey: ['settings', 'metadata'], exact: true }) }
  })
  useEffect(() => {
    if (!progress || quiet) return
    const runKey = progress.startedAt ?? 'unknown'
    if (worthShowing(progress)) {
      if (dismissedRun.current === runKey) return
      const body = {
        id: TOAST_ID, loading: true, autoClose: false as const, withCloseButton: true, onClose: () => { dismissedRun.current = runKey; shown.current = false },
        message: <DumpProgressBar progress={progress} />,
      }
      if (shown.current) { notifications.update(body) } else { shown.current = true; notifications.show(body) }
      return
    }
    if (!shown.current) return
    shown.current = false
    if (progress.lastError) {
      notifications.update({
        id: TOAST_ID, loading: false, color: 'var(--danger)', autoClose: 10000, withCloseButton: true, message: `${now`Metadata database download failed:`} ${progress.lastError}`,
      })
      return
    }
    if (progress.lastInstalled) {
      notifications.update({ id: TOAST_ID, loading: false, color: 'var(--ok)', autoClose: 8000, withCloseButton: true, message: now`Metadata database updated.`, })
      return
    }
    notifications.hide(TOAST_ID)
  }, [progress, quiet])
  return null
}

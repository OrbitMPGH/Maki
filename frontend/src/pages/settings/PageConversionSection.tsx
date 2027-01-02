import '../../styles/page-conversion.css'
import { Button, Divider, Group, Skeleton, Stack, Text } from '@mantine/core'
import { SettingsGroupTitle } from '../../components/settings/SettingsGroupTitle'
import { IconFileZip, IconPlayerPause, IconPlayerPlay, IconSettings } from '../../lib/icons'
import { Link } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { SettingsSection } from './SettingsSection'
import { SettingsSummary } from './SettingsGroup'
import { SettingRow } from '../../components/settings/SettingRow'
import { SettingSelect } from '../../components/settings/SettingControls'
import { SettingsRows, SettingsRowsBlock } from '../../components/settings/SettingsRow'
import { useInstantSave } from '../../components/settings/useInstantSave'
import { useSettingsSummary } from '../../components/pageconversion/labels'
import { formatBytes, formatDateTime, formatNumber } from '../../format'
import { EmptyState } from '../../components/ui/EmptyState'
import { ListError, listState } from '../../components/ui/ListState'
import {
  usePageConversion,
  usePausePageConversion,
  useSavePageConversionParallel,
  useStartPageConversion,
  type PageConversionStatus,
} from '../../api/pageConversion'

/** Converts stored pages to WebP, AVIF or JPEG XL: the current choice, the pass over the existing library, and the way into the wizard that changes either. */
export function PageConversionSection() {
  const { t } = useLingui()
  const statusQuery = usePageConversion()
  const status = statusQuery.data
  const phase = listState(statusQuery)
  const summarize = useSettingsSummary()

  return (
    <SettingsSection
      id="page-conversion"
      title={<Trans>Page conversion</Trans>}
      icon={IconFileZip}
      summary={
        <SettingsSummary query={statusQuery}>{() => status && <ConversionValue status={status} />}</SettingsSummary>
      }
      panelProps={{ p: 0 }}
    >
      <SettingsRowsBlock>
        {phase === 'pending' && <PageConversionSkeleton />}
        {phase === 'offline' && <EmptyState compact title={t`Not available offline`} />}
        {phase === 'error' && (
          <ListError
            title={t`Couldn't load page conversion`}
            error={statusQuery.error}
            onRetry={statusQuery.refetch}
          />
        )}
        {status && (
          <Stack>
            <Group justify="space-between" wrap="wrap" gap="sm">
              <Stack gap={2}>
                <SettingsGroupTitle>
                  <Trans>Current setting</Trans>
                </SettingsGroupTitle>
                <Text size="sm">{summarize(status.settings, status.library.ruleCount)}</Text>
                {status.settings.format && status.settings.pngLossless && (
                  <Text size="xs" c="var(--ink-3)">
                    <Trans>PNG pages are kept lossless.</Trans>
                  </Text>
                )}
                {status.settings.format && status.settings.splitHeight != null && (
                  <SplitLine height={status.settings.splitHeight} />
                )}
                {status.settings.format && status.library.overrideSeries > 0 && (
                  <Text size="xs" c="var(--ink-3)">
                    <Plural
                      value={status.library.overrideSeries}
                      one="# series has its own setting in its menu."
                      other="# series have their own setting in their menus."
                    />
                  </Text>
                )}
              </Stack>
              {status.settings.format ? (
                <Button
                  component={Link}
                  to="/settings/page-conversion"
                  variant="default"
                  size="xs"
                  leftSection={<IconSettings size={16} />}
                >
                  <Trans>Change settings</Trans>
                </Button>
              ) : (
                <Button component={Link} to="/settings/page-conversion" size="xs" variant="light" leftSection={<IconSettings size={16} />}>
                  <Trans>Set up conversion</Trans>
                </Button>
              )}
            </Group>

            {status.settings.format && (
              <>
                <Divider />
                <NewDownloads queued={status.library.queuedFiles} />
              </>
            )}

            <Divider />
            <LibraryPass status={status} />
          </Stack>
        )}
      </SettingsRowsBlock>
      {status && <ParallelLimit parallel={status.parallel} />}
    </SettingsSection>
  )
}

/** The choice, and how far the pass over the library is while there is one. */
function ConversionValue({ status }: { status: PageConversionStatus }) {
  const summarize = useSettingsSummary()
  const { settings, pass, library } = status
  const choice = summarize(settings)
  const left = library.pendingFiles
  if (!settings.format || pass.state === 'idle' || left === 0) return choice
  if (pass.state === 'running') {
    return <Plural value={left} one={`${choice}, # file to go`} other={`${choice}, # files to go`} />
  }
  return (
    // Paused by Maki itself, it goes on only once someone has seen why.
    <span className="settings-value" data-tone={pass.hold ? 'warn' : undefined}>
      <Plural value={left} one={`${choice}, paused with # file to go`} other={`${choice}, paused with # files to go`} />
    </span>
  )
}

/** The card's group titles with bars where the values go, while the status loads. */
function PageConversionSkeleton() {
  return (
    <Stack className="delayed-fallback" aria-busy>
      <Stack gap={6}>
        <SettingsGroupTitle>
          <Trans>Current setting</Trans>
        </SettingsGroupTitle>
        <Skeleton h={12} w={240} maw="100%" radius="sm" />
      </Stack>
      <Divider />
      <Stack gap={6}>
        <SettingsGroupTitle>
          <Trans>Existing library</Trans>
        </SettingsGroupTitle>
        <Skeleton h={12} w={220} maw="100%" radius="sm" />
        <Skeleton h={12} w={280} maw="100%" radius="sm" />
      </Stack>
      <Divider />
      <Stack gap={6}>
        <Skeleton h={12} w={160} radius="sm" />
        <Skeleton h={36} w={200} radius="sm" />
      </Stack>
    </Stack>
  )
}

function NewDownloads({ queued }: { queued: number }) {
  return (
    <Stack gap={2}>
      <SettingsGroupTitle>
        <Trans>New downloads</Trans>
      </SettingsGroupTitle>
      <Text size="sm" c="var(--ink-3)">
        {queued > 0 ? (
          <Plural
            value={queued}
            one="# file waiting to be converted. A chapter someone is reading is converted once they stop."
            other="# files waiting to be converted. A chapter someone is reading is converted once they stop."
          />
        ) : (
          <Trans>Downloads and torrent imports are converted in the background once they finish.</Trans>
        )}
      </Text>
    </Stack>
  )
}

function LibraryPass({ status }: { status: PageConversionStatus }) {
  const start = useStartPageConversion()
  const pause = usePausePageConversion()
  const { pass, library } = status
  const { pendingFiles, convertedFiles } = library
  const totals = pass.totals
  const off = status.settings.format === null
  const saved = formatBytes(library.savedBytes)
  const trash = formatBytes(library.trashBytes)
  const days = library.trashDays

  return (
    <Stack gap="xs">
      <Group justify="space-between" wrap="wrap" gap="sm">
        <SettingsGroupTitle>
          <Trans>Existing library</Trans>
        </SettingsGroupTitle>
        {pass.state === 'running' ? (
          <Button
            variant="default"
            size="xs"
            leftSection={<IconPlayerPause size={16} />}
            loading={pause.isPending}
            onClick={() => pause.mutate(undefined)}
          >
            <Trans>Pause</Trans>
          </Button>
        ) : (
          <Button
            variant="default"
            size="xs"
            leftSection={<IconPlayerPlay size={16} />}
            disabled={off || pendingFiles === 0}
            loading={start.isPending}
            onClick={() => start.mutate(undefined)}
          >
            {pass.state === 'paused' ? <Trans>Resume</Trans> : <Trans>Convert library</Trans>}
          </Button>
        )}
      </Group>

      <Text size="sm" c="var(--ink-3)">
        {pass.state === 'running' ? (
          <Plural
            value={pendingFiles}
            one="Converting, # file left to check."
            other="Converting, # files left to check."
          />
        ) : pass.state === 'paused' ? (
          <PausedLine hold={pass.hold} pending={pendingFiles} />
        ) : pendingFiles === 0 ? (
          <Trans>Every file has been checked.</Trans>
        ) : off ? (
          <Plural
            value={pendingFiles}
            one="# file has not been checked. Choose a format to convert it."
            other="# files have not been checked. Choose a format to convert them."
          />
        ) : (
          <Plural
            value={pendingFiles}
            one="# file has not been checked yet."
            other="# files have not been checked yet."
          />
        )}
      </Text>

      {pass.currentFile && (
        <Text size="xs" c="var(--ink-3)" truncate="end" title={pass.currentFile}>
          {pass.currentFile}
        </Text>
      )}

      {totals && <PassTotals totals={totals} running={pass.state !== 'idle'} />}

      <Text size="sm" c="var(--ink-2)">
        <Plural
          value={convertedFiles}
          one={`# file converted so far, ${saved} saved.`}
          other={`# files converted so far, ${saved} saved.`}
        />
      </Text>
      {library.trashFiles > 0 && (
        <Text size="sm" c="var(--ink-3)">
          <Plural
            value={days}
            one={`The originals (${trash}) wait in the upgrade trash for # day, then are deleted.`}
            other={`The originals (${trash}) wait in the upgrade trash for # days, then are deleted.`}
          />
        </Text>
      )}
    </Stack>
  )
}

function ParallelLimit({ parallel }: { parallel: PageConversionStatus['parallel'] }) {
  const { t } = useLingui()
  const { mutateAsync } = useSavePageConversionParallel()
  const limit = useInstantSave({ value: parallel.limit, save: (next) => mutateAsync(next) })
  const auto = parallel.default
  const data = [
    { value: 'auto', label: t`Automatic (${auto})` },
    ...Array.from({ length: parallel.max }, (_, i) => ({ value: String(i + 1), label: String(i + 1) })),
  ]

  return (
    <SettingsRows>
      <SettingRow
        label={t`Pages converted at once`}
        hint={t`Applies to the library pass and to new downloads. Higher finishes sooner but uses more of the server's CPU while it runs.`}
        cue={limit.cue}
        control={
          <SettingSelect
            data={data}
            value={limit.value === null ? 'auto' : String(limit.value)}
            onChange={(value) => limit.change(value === 'auto' ? null : Number(value))}
          />
        }
      />
    </SettingsRows>
  )
}

function PausedLine({ hold, pending }: { hold: PageConversionStatus['pass']['hold']; pending: number }) {
  if (hold === 'lowDisk') {
    return <Trans>Paused: converting the next file would leave less than 1 GB free on the library drive.</Trans>
  }
  if (hold === 'conversionOff') {
    return <Trans>Paused because page conversion was switched off.</Trans>
  }
  if (hold === 'settingsChanged') {
    return <Trans>Paused because the settings changed. Restart the pass to use them.</Trans>
  }
  return <Plural value={pending} one="Paused, # file left to check." other="Paused, # files left to check." />
}

function PassTotals({
  totals,
  running,
}: {
  totals: NonNullable<PageConversionStatus['pass']['totals']>
  running: boolean
}) {
  const saved = formatBytes(totals.savedBytes)
  const { converted, unchanged, hardlinked, failed } = totals
  const finished = totals.finishedAtUtc ? formatDateTime(totals.finishedAtUtc) : null
  return (
    <Text size="sm" c="var(--ink-3)">
      {running || !finished ? <Trans>This pass:</Trans> : <Trans>Last pass, finished {finished}:</Trans>}{' '}
      <Trans>
        {converted} converted ({saved} saved), {unchanged} left as they were, {hardlinked} hardlinked, {failed} passed
        over for now.
      </Trans>
    </Text>
  )
}

function SplitLine({ height }: { height: number }) {
  const pixels = formatNumber(height)
  return (
    <Text size="xs" c="var(--ink-3)">
      <Trans>Pages taller than {pixels} px are split.</Trans>
    </Text>
  )
}

import type { ReactNode } from 'react'
import { Anchor, Skeleton } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { Link } from 'react-router-dom'
import { useHealthData, type HealthOptions, type ScheduledJob } from '../../api/health'
import {
  useBackups,
  useCompleteSetup,
  useRootFolders,
  useSystemStatus,
  useUpdateStatus,
} from '../../api/hooks'
import { useNeedsYouSummary } from '../../api/needsYou'
import type { RootFolder } from '../../api/types'
import { isLow } from '../../components/settings/rootFolderSpace'
import { SettingRow } from '../../components/settings/SettingRow'
import { SettingsRows } from '../../components/settings/SettingsRow'
import { announceSettingsTarget } from '../../components/settings/settingsTarget'
import { FigureStrip, type Figure } from '../../components/ui/FigureStrip'
import type { ListQuery } from '../../components/ui/ListState'
import { MonoValue } from '../../components/ui/MonoValue'
import { StatusDot } from '../../components/ui/StatusDot'
import { relativeTime } from '../../components/ui/time'
import { formatBytes } from '../../format'
import { IconCompass } from '../../lib/icons'
import { latestBackup, useBackupKind } from './backups'
import { SettingsSection } from './SettingsSection'

const DAY_MS = 24 * 60 * 60 * 1000

/** "Running for 12 days", at the section's heading. */
export function ServerUptime() {
  const { data } = useSystemStatus()
  const started = data?.startTime ? new Date(data.startTime).getTime() : NaN
  if (Number.isNaN(started)) return null
  const minutes = Math.max(0, Math.floor((Date.now() - started) / 60_000))
  const hours = Math.floor(minutes / 60)
  const days = Math.floor(hours / 24)
  return (
    <span className="settings-section-status">
      <StatusDot tone="ok">
        {days > 0 ? (
          <Plural value={days} one="Running for # day" other="Running for # days" />
        ) : hours > 0 ? (
          <Plural value={hours} one="Running for # hour" other="Running for # hours" />
        ) : minutes === 0 ? (
          <Trans>Just started</Trans>
        ) : (
          <Plural value={minutes} one="Running for # minute" other="Running for # minutes" />
        )}
      </StatusDot>
    </span>
  )
}

/** The root folder with the least room left, of those that can be reached and say how much they have. */
const fullest = (folders: RootFolder[] | undefined) =>
  (folders ?? [])
    // A folder that is gone can still answer with the disk its path would be on.
    .filter((f) => f.accessible && f.freeSpace !== null)
    .reduce<RootFolder | undefined>((least, f) => (!least || f.freeSpace! < least.freeSpace! ? f : least), undefined)

/** Version, free space, last backup and server issues, from what the cards of this tab and the navigation already ask for. */
export function ServerFigures() {
  const { t } = useLingui()
  const kindLabel = useBackupKind()
  const system = useSystemStatus()
  const { data: update } = useUpdateStatus()
  const foldersQuery = useRootFolders()
  const backupsQuery = useBackups()
  const { data: health } = useHealthData<HealthOptions>('/options')
  const problems = useNeedsYouSummary()

  /** A bar until there is an answer, and "Not known" when there is none. */
  const waiting = (query: ListQuery): Pick<Figure, 'value' | 'zero'> | null =>
    query.data !== undefined
      ? null
      : { value: query.isError ? t`Not known` : <Skeleton component="span" display="block" h="0.8em" w="2.4em" my="0.125em" />, zero: true }

  const latestVersion = update?.latestVersion
  const newer = Boolean(update?.updateAvailable && !update.isDevBuild && latestVersion)
  const versionHint: ReactNode = !update ? undefined : update.isDevBuild ? (
    t`Unofficial build`
  ) : newer ? (
    <span className="settings-value" data-tone="warn">
      <Trans>{latestVersion} is available</Trans>
    </span>
  ) : update.checkedAt ? (
    t`Up to date`
  ) : (
    t`Not checked yet`
  )

  const folder = fullest(foldersQuery.data)
  const backup = latestBackup(backupsQuery.data)
  const kind = backup ? kindLabel(backup.manifest.kind) : ''
  const size = formatBytes(backup?.sizeBytes)
  // The same line Health draws.
  const old =
    backup !== undefined &&
    health !== undefined &&
    Date.now() - new Date(backup.manifest.createdUtc).getTime() > health.backupDays * DAY_MS
  const count = problems.data?.health ?? 0
  const broken = problems.data?.healthBlocked ?? false

  return (
    <FigureStrip
      flush
      figures={[
        {
          label: t`Version`,
          ...(waiting(system) ?? { value: system.data?.version }),
          hint: versionHint,
          action: t`Show updates`,
          onPress: () => announceSettingsTarget('updates'),
        },
        {
          label: t`Free space`,
          ...(waiting(foldersQuery) ??
            (folder
              ? { value: formatBytes(folder.freeSpace), zero: false, tone: isLow(folder) ? ('warn' as const) : undefined }
              : { value: t`Not known`, zero: true })),
          hint: folder && <MonoValue value={folder.path} focusable={false} />,
        },
        {
          label: t`Last backup`,
          ...(waiting(backupsQuery) ??
            (backup
              ? {
                  value: relativeTime(backup.manifest.createdUtc, 'narrow'),
                  zero: false,
                  tone: old ? ('warn' as const) : undefined,
                }
              : { value: t`None yet`, zero: true })),
          hint: backup && t`${kind}, ${size}`,
        },
        {
          // The number Health opens on.
          label: t`Health`,
          ...(waiting(problems) ??
            (count > 0
              ? {
                  value: count,
                  tone: broken ? ('danger' as const) : ('warn' as const),
                  hint: <Plural value={count} one="thing needs you" other="things need you" />,
                }
              : { value: t`Fine`, zero: false, tone: 'ok' as const })),
          action: t`Show health`,
          to: '/health',
        },
      ]}
    />
  )
}

/** Opens the first-run guide again. The app shows it for as long as setup isn't marked as done. */
export function SetupGuideSection() {
  const setup = useCompleteSetup()
  return (
    <SettingsSection id="setup-guide" title={<Trans>Setup guide</Trans>} panelProps={{ p: 0 }}>
      <SettingsRows>
        <SettingRow
          icon={IconCompass}
          label={<Trans>Setup guide</Trans>}
          value={<Trans>Run it again</Trans>}
          disabled={setup.isPending}
          onOpen={() => setup.mutate(false)}
        />
      </SettingsRows>
    </SettingsSection>
  )
}

/** Where the scheduled jobs are listed. Their number only when that list was loaded before: it isn't asked for here. */
export function ServerJobs() {
  const { data } = useHealthData<ScheduledJob[]>('/scheduled', false)
  const count = data?.length ?? 0
  return (
    <div className="settings-group-line">
      {count > 0 ? (
        <Trans>
          <Plural value={count} one="# job runs by itself." other="# jobs run by themselves." /> <Anchor component={Link} to="/health" inherit>See them on Health</Anchor>
        </Trans>
      ) : (
        <Trans>
          Scheduled jobs run by themselves. <Anchor component={Link} to="/health" inherit>See them on Health</Anchor>
        </Trans>
      )}
    </div>
  )
}

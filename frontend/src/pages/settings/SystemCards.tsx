import { useEffect, useState, useSyncExternalStore } from 'react'
import { getSkippedVersion, setSkippedVersion, subscribeSkippedVersion } from '../../lib/updateSkip'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural, t as now } from '@lingui/core/macro'
import { Link } from 'react-router-dom'
import {
  ActionIcon,
  Anchor,
  Button,
  Code,
  Divider,
  FileButton,
  Group,
  Skeleton,
  Stack,
  Switch,
  Table,
  Text,
  TextInput,
  UnstyledButton,
  VisuallyHidden,
} from '@mantine/core'
import {
  IconArchive,
  IconClock,
  IconDatabase,
  IconDownload,
  IconGauge,
  IconHistory,
  IconMegaphone,
  IconRestore,
  IconStethoscope,
  IconTrash,
  IconUpload,
} from '../../lib/icons'
import { notifications } from '../../lib/toast'
import { ConfirmDialog } from '../../components/ui/ConfirmDialog'
import { Modal } from '../../components/ui/Modal'
import { ModalFooter, ModalHeading } from '../../components/ui/ModalShell'
import { Note } from '../../components/ui/Note'
import { MODAL_SIZE } from '../../components/ui/modalSizes'
import { FigureStrip } from '../../components/ui/FigureStrip'
import { TagChip } from '../../components/ui/TagChip'
import { relativeTime } from '../../components/ui/time'
import { SettingsSection } from './SettingsSection'
import {
  useBackups,
  useBackupSettings,
  useCreateBackup,
  useDeleteBackup,
  useRestoreBackup,
  useSaveBackupSettings,
  useUploadRestore,
  downloadBackup,
  useApplyUpdate,
  useCheckForUpdatesNow,
  useImageCache,
  useRebuildImageCache,
  useSaveUpdateSettings,
  useUpdateSettings,
  useUpdateStatus,
} from '../../api/hooks'
import { formatBytes, formatDateTime, formatHour, formatNumber, formatPercent } from '../../format'
import { SettingsNumberInput } from '../../components/settings/SettingsNumberInput'
import { SettingsRowsDrill, SettingsRowsDrillPage } from '../../components/settings/SettingsRowsDrill'
import { SettingRow } from '../../components/settings/SettingRow'
import { SettingsRows, SettingsRowsBlock } from '../../components/settings/SettingsRow'
import { useInstantSave } from '../../components/settings/useInstantSave'
import { stillWaiting } from '../../components/settings/useWaitingFields'
import { useDrillPages } from '../../components/ui/DrillPanel'
import { useHealthData, useSaveHealthOptions, type HealthOptions } from '../../api/health'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { StatusDot } from '../../components/ui/StatusDot'
import { EmptyState } from '../../components/ui/EmptyState'
import { ListState } from '../../components/ui/ListState'
import { ReleaseNotesModal } from '../../components/ReleaseNotesModal'
import { ProgressBar } from '../../components/ui/ProgressBar'

type RestoreTarget = { kind: 'existing'; name: string } | { kind: 'upload'; file: File }

export function BackupSection() {
  const { t } = useLingui()
  const backupsQuery = useBackups()
  const backups = backupsQuery.data
  const { data: retentionSettings } = useBackupSettings()
  const create = useCreateBackup()
  const remove = useDeleteBackup()
  const restore = useRestoreBackup()
  const upload = useUploadRestore()
  const saveRetention = useSaveBackupSettings()
  const { mutateAsync: saveSchedule } = useSaveBackupSettings({ optimistic: true })
  const schedule = useInstantSave({
    value: retentionSettings?.scheduled ?? false,
    save: (scheduled) => saveSchedule({ scheduled }),
  })

  const kindLabel = (kind: string) => (kind === 'auto' ? t`Automatic` : kind === 'manual' ? t`Manual` : kind === 'scheduled' ? t`Scheduled` : kind)

  const [retentionDraft, setRetentionDraft] = useState<number | null>(null)
  const [target, setTarget] = useState<RestoreTarget | null>(null)
  const [deleting, setDeleting] = useState<string | null>(null)
  const [listing, setListing] = useState(false)
  const backupCount = backups?.length ?? 0
  const totalSize = formatBytes((backups ?? []).reduce((n, b) => n + b.sizeBytes, 0))
  const latest = (backups ?? []).reduce<NonNullable<typeof backups>[number] | undefined>(
    (best, b) => (!best || b.manifest.createdUtc > best.manifest.createdUtc ? b : best),
    undefined,
  )

  // Named, so the restore title extracts as `{backupName}` instead of an anonymous slot.
  const backupName =
    target?.kind === 'upload' ? target.file.name : target?.kind === 'existing' ? target.name : ''
  const deletingName = deleting ?? ''

  const retention = retentionDraft ?? retentionSettings?.retention ?? 5
  const retentionDirty = retentionSettings !== undefined && retention !== retentionSettings.retention

  const restarting = () =>
    notifications.show({
      title: now`Restore staged`,
      message: now`Maki is restarting to apply it. Reload in a moment.`,
      color: 'var(--info)',
      autoClose: false,
    })

  const confirmRestore = () => {
    if (!target) return
    const onSuccess = () => {
      setTarget(null)
      restarting()
    }
    const onError = (e: Error) =>
      notifications.show({ title: now`Restore failed`, message: e.message, color: 'var(--danger)' })

    if (target.kind === 'existing') restore.mutate(target.name, { onSuccess, onError })
    else upload.mutate(target.file, { onSuccess, onError })
  }

  return (
    <SettingsSection
      id="backup"
      title={<Trans>Backup &amp; restore</Trans>}
      description={
        <Trans>
          The database and <Code>config.json</Code>, without manga files or covers.
        </Trans>
      }
      dirty={retentionDirty}
      unsaved={retentionDirty ? [t`Backups to keep`] : []}
      saving={saveRetention.isPending}
      saveError={saveRetention.error}
      savedAt={saveRetention.isSuccess ? saveRetention.submittedAt : 0}
      onDiscard={() => {
        setRetentionDraft(null)
        saveRetention.reset()
      }}
      onSave={() => saveRetention.mutate({ retention }, { onSuccess: () => setRetentionDraft(null) })}
      panelProps={{ p: 0 }}
    >
      <SettingsRowsBlock>
        <Stack>
          <Note>
            <Trans>
              Backups hold API keys and passwords in plain text. Treat a downloaded one like a
              password.
            </Trans>
          </Note>

          <ListState
            query={backupsQuery}
            skeleton={<Skeleton h={30} radius="sm" />}
            errorTitle={t`Couldn't load backups`}
            empty={<EmptyState compact mood="asleep" title={t`No backups yet`} />}
          >
            {latest && (
              <Group justify="space-between" wrap="wrap" gap="sm">
                <Group gap="sm" wrap="nowrap" miw={0}>
                  <Text size="sm" c="var(--ink-3)">
                    <Trans>Latest</Trans>
                  </Text>
                  <Text size="sm" fw={600} style={{ whiteSpace: 'nowrap' }}>
                    <TimeAgo value={latest.manifest.createdUtc} />
                  </Text>
                  <TagChip size="sm">{kindLabel(latest.manifest.kind)}</TagChip>
                  <Text size="sm" c="var(--ink-2)">
                    {formatBytes(latest.sizeBytes)}
                  </Text>
                </Group>
                <Group gap={4} wrap="nowrap">
                  <Button
                    size="xs"
                    variant="subtle"
                    color="var(--ink-hi)"
                    onClick={() => setTarget({ kind: 'existing', name: latest.name })}
                  >
                    <Trans>Restore</Trans>
                  </Button>
                  <ActionIcon
                    variant="subtle"
                    color="var(--neutral)"
                    onClick={() => void downloadBackup(latest.name)}
                    aria-label={t`Download backup`}
                  >
                    <IconDownload size={16} />
                  </ActionIcon>
                  <Button size="xs" variant="default" leftSection={<IconArchive size={16} />} onClick={() => setListing(true)}>
                    <Trans>All backups ({backupCount})</Trans>
                  </Button>
                </Group>
              </Group>
            )}
          </ListState>

          <Divider />

          <Group>
            <Button
              onClick={() =>
                create.mutate(undefined, {
                  onSuccess: () => notifications.show({ message: now`Backup created`, color: 'var(--ok)' }),
                })
              }
              loading={create.isPending}
            >
              <Trans>Back up now</Trans>
            </Button>
            <FileButton onChange={(f) => f && setTarget({ kind: 'upload', file: f })} accept=".zip">
              {(props) => (
                <Button {...props} variant="default" leftSection={<IconUpload size={16} />}>
                  <Trans>Restore from file…</Trans>
                </Button>
              )}
            </FileButton>
          </Group>
        </Stack>
      </SettingsRowsBlock>
      <SettingsRows>
        <SettingRow
          label={t`Back up on a schedule`}
          hint={
            <Trans>
              Follows{' '}
              <Anchor component={Link} to="/settings?tab=system&s=backup-freshness" inherit>
                Backup freshness
              </Anchor>{' '}
              further down.
            </Trans>
          }
          cue={schedule.cue}
          disabled={!retentionSettings}
          control={<Switch checked={schedule.value} onChange={(e) => schedule.change(e.currentTarget.checked)} />}
        />
        <SettingRow
          label={t`Backups to keep`}
          hint={t`Per kind: automatic, manual and scheduled.`}
          disabled={!retentionSettings}
          control={<SettingsNumberInput min={1} max={50} value={retention} onChange={setRetentionDraft} />}
        />
      </SettingsRows>

      <Modal
        opened={listing}
        onClose={() => setListing(false)}
        // A restore or delete confirm opened from the list sits on top of it and takes Esc alone.
        closeOnEscape={target === null && deleting === null}
        size={MODAL_SIZE.wide}
        title={<ModalHeading title={t`Backups`} />}
      >
        <Stack gap="md">
          <Note>
            <Trans>Backups hold API keys and passwords in plain text. Treat a downloaded one like a password.</Trans>
          </Note>
          <Table.ScrollContainer minWidth={520}>
            <Table className="panel-table ops-table">
              <Table.Thead>
                <Table.Tr>
                  <Table.Th><Trans>Created</Trans></Table.Th>
                  <Table.Th><Trans>Kind</Trans></Table.Th>
                  <Table.Th><Trans>Version</Trans></Table.Th>
                  <Table.Th><Trans>Size</Trans></Table.Th>
                  <Table.Th><VisuallyHidden><Trans>Actions</Trans></VisuallyHidden></Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {(backups ?? []).map((b) => (
                  <Table.Tr key={b.name}>
                    <Table.Td style={{ whiteSpace: 'nowrap' }}><TimeAgo value={b.manifest.createdUtc} /></Table.Td>
                    <Table.Td>
                      <TagChip size="sm">{kindLabel(b.manifest.kind)}</TagChip>
                    </Table.Td>
                    <Table.Td>
                      <Text size="xs" c="var(--ink-3)">
                        {b.manifest.appVersion}
                      </Text>
                    </Table.Td>
                    <Table.Td>{formatBytes(b.sizeBytes)}</Table.Td>
                    <Table.Td>
                      <Group gap={4} justify="flex-end" wrap="nowrap">
                        <Button
                          size="xs"
                          variant="subtle"
                          color="var(--ink-hi)"
                          onClick={() => setTarget({ kind: 'existing', name: b.name })}
                        >
                          <Trans>Restore</Trans>
                        </Button>
                        <ActionIcon
                          variant="subtle"
                          color="var(--neutral)"
                          onClick={() => void downloadBackup(b.name)}
                          aria-label={t`Download backup`}
                        >
                          <IconDownload size={16} />
                        </ActionIcon>
                        <ActionIcon
                          variant="subtle"
                          color="var(--danger)"
                          onClick={() => setDeleting(b.name)}
                          aria-label={t`Delete backup`}
                        >
                          <IconTrash size={16} />
                        </ActionIcon>
                      </Group>
                    </Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>
          </Table.ScrollContainer>
        </Stack>
        <ModalFooter
          status={<Plural value={backupCount} one={`# backup, ${totalSize}`} other={`# backups, ${totalSize}`} />}
        >
          <Button onClick={() => setListing(false)}>
            <Trans>Done</Trans>
          </Button>
        </ModalFooter>
      </Modal>

      <ConfirmDialog
        opened={target !== null}
        onClose={() => setTarget(null)}
        title={t`Restore ${backupName}?`}
        icon={IconRestore}
        confirmLabel={<Trans>Restore &amp; restart</Trans>}
        loading={restore.isPending || upload.isPending}
        onConfirm={confirmRestore}
        items={[
          {
            effect: 'goes',
            label: <Trans>Changes since that backup</Trans>,
            note: <Trans>Library, settings and accounts go back to how they were.</Trans>,
          },
          {
            effect: 'stays',
            label: <Trans>The current database, for 7 days</Trans>,
            note: <Trans>As maki.db.pre-restore. Putting it back is done by hand.</Trans>,
          },
          {
            effect: 'note',
            label: <Trans>Changed passwords and removed single sign-on links come back</Trans>,
            note: <Trans>Revoked API keys stay revoked.</Trans>,
          },
          {
            effect: 'note',
            label: <Trans>Maki restarts</Trans>,
            note: <Trans>Docker and systemd start it again on their own. Otherwise start it yourself.</Trans>,
          },
        ]}
      />

      <ConfirmDialog
        opened={deleting !== null}
        onClose={() => setDeleting(null)}
        title={t`Delete ${deletingName}?`}
        confirmLabel={<Trans>Delete backup</Trans>}
        loading={remove.isPending}
        onConfirm={() => deleting && remove.mutate(deleting, { onSuccess: () => setDeleting(null) })}
      >
        <Trans>The backup file goes from disk. This can't be undone.</Trans>
      </ConfirmDialog>
    </SettingsSection>
  )
}


function ReleaseNotesButton({ version, notes, releaseUrl }: { version: string; notes: string; releaseUrl?: string | null }) {
  const [open, setOpen] = useState(false)
  return (
    <>
      <Group>
        <Button variant="default" size="xs" leftSection={<IconMegaphone size={16} />} onClick={() => setOpen(true)}>
          <Trans>What's new in {version}</Trans>
        </Button>
      </Group>
      <ReleaseNotesModal
        opened={open}
        onClose={() => setOpen(false)}
        version={version}
        notes={notes}
        releaseUrl={releaseUrl}
      />
    </>
  )
}

export function UpdatesSection() {
  const { t } = useLingui()
  const { data: settings } = useUpdateSettings()
  const { mutateAsync } = useSaveUpdateSettings()
  const check = useInstantSave({ value: settings?.checkForUpdates ?? true, save: (on) => mutateAsync(on) })
  const { data: status } = useUpdateStatus()
  const checkNow = useCheckForUpdatesNow()
  const latestVersion = status?.latestVersion
  const skippedVersion = useSyncExternalStore(subscribeSkippedVersion, getSkippedVersion)
  const isSkipped = !!status?.updateAvailable && !!latestVersion && skippedVersion === latestVersion
  const applyUpdate = useApplyUpdate()
  const checkedAtLabel = status?.checkedAt ? formatDateTime(status.checkedAt) : undefined
  const desktop = status?.runtime === 'desktop'
  const howToUpdate = status?.isDocker
    ? t`pull the new image and recreate the container`
    : t`pull the latest code and rebuild`

  return (
    <SettingsSection
      id="updates"
      title={<Trans>Updates</Trans>}
      status={
        status?.updateAvailable && !status.isDevBuild ? (
          <StatusDot tone="warn" role="status">
            <Trans>Update available</Trans>
          </StatusDot>
        ) : undefined
      }
      description={
        desktop ? (
          <Trans>Maki downloads updates in the background and installs them when you restart it.</Trans>
        ) : (
          <Trans>Updating is manual: {howToUpdate}.</Trans>
        )
      }
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow
          label={t`Check for updates`}
          cue={check.cue}
          disabled={status?.isDevBuild ? t`Unofficial build, update checks are skipped.` : !settings}
          control={
            <Switch
              checked={!status?.isDevBuild && check.value}
              onChange={(e) => check.change(e.currentTarget.checked)}
            />
          }
        />
      </SettingsRows>
      {!status?.isDevBuild && (
        <SettingsRowsBlock>
          <Stack gap="sm">
            <Group justify="space-between">
              <Text size="sm" c="var(--ink-3)">
                {status?.updateAvailable ? (
                  <Trans>Update available: {latestVersion}</Trans>
                ) : checkedAtLabel ? (
                  <Trans>Up to date, last checked {checkedAtLabel}</Trans>
                ) : (
                  <Trans>Not checked yet</Trans>
                )}
              </Text>
              <Button
                variant="default"
                size="xs"
                loading={checkNow.isPending}
                onClick={() =>
                  checkNow.mutate(undefined, {
                    onSuccess: (r) => {
                      const checkedVersion = r.latestVersion ?? ''
                      notifications.show({
                        message: r.updateAvailable
                          ? now`Maki ${checkedVersion} is available`
                          : now`Already up to date`,
                        color: r.updateAvailable ? 'var(--warn)' : 'var(--ok)',
                      })
                    },
                  })
                }
              >
                <Trans>Check now</Trans>
              </Button>
            </Group>
            {desktop && status?.updateAvailable && (
              <Group justify="space-between">
                <Text size="sm" c="var(--ink-3)">
                  {status.updateReady ? (
                    <Trans>The update is downloaded. Maki is offline for about a minute while it installs.</Trans>
                  ) : (
                    <Trans>Downloading the update in the background.</Trans>
                  )}
                </Text>
                <Button
                  size="xs"
                  disabled={!status.updateReady}
                  loading={applyUpdate.isPending}
                  onClick={() =>
                    applyUpdate.mutate(undefined, {
                      onSuccess: () =>
                        notifications.show({
                          message: now`Installing the update. This page reconnects when Maki is back.`,
                          color: 'var(--ok)',
                        }),
                    })
                  }
                >
                  <Trans>Restart to update</Trans>
                </Button>
              </Group>
            )}
            {status?.updateAvailable && latestVersion && status.releaseNotes?.trim() && (
              <ReleaseNotesButton version={latestVersion} notes={status.releaseNotes} releaseUrl={status.releaseUrl} />
            )}
            {isSkipped && (
              <Group gap={6}>
                <Text size="xs" c="var(--ink-3)">
                  <Trans>Skipped {latestVersion}</Trans>
                </Text>
                <UnstyledButton
                  fz="xs"
                  c="var(--brand-fg)"
                  td="underline"
                  onClick={() => setSkippedVersion(null)}
                >
                  <Trans>Show again</Trans>
                </UnstyledButton>
              </Group>
            )}
          </Stack>
        </SettingsRowsBlock>
      )}
    </SettingsSection>
  )
}

/**
 * The images Maki keeps on disk, and the one button that rebuilds them.
 *
 * Two different kinds of file behind one card: reader page thumbnails, which any request
 * regenerates on demand and so are only ever deleted, and series posters, which nothing regenerates
 * on its own: a poster lost to a failed download stays missing until something re-fetches it.
 * "Rebuild missing" is therefore the useful button most of the time; the forced pass exists for
 * artwork that is stale rather than broken, and costs a provider lookup and a download per series.
 */
export function ImageCacheSection() {
  const { t } = useLingui()
  const [awaitingStart, setAwaitingStart] = useState(false)
  const { data } = useImageCache(awaitingStart)
  const rebuild = useRebuildImageCache()
  const [confirmForce, setConfirmForce] = useState(false)

  const status = data?.status
  const usage = data?.usage
  const running = status?.running ?? false
  const pct =
    running && status && status.total > 0
      ? Math.min(100, Math.round((status.processed / status.total) * 100))
      : null

  const coverFileCount = usage?.coverFiles ?? 0
  const thumbnailFileCount = usage?.thumbnailFiles ?? 0
  const seriesTotalCount = usage?.seriesTotal ?? 0
  const coverBytesLabel = usage ? formatBytes(usage.coverBytes) : undefined
  const coversMissingLabel = usage ? formatNumber(usage.coversMissing) : undefined
  const thumbnailBytesLabel = usage ? formatBytes(usage.thumbnailBytes) : undefined

  const lastError = status?.lastError
  const processedCount = status?.processed ?? 0
  const totalCount = status?.total ?? 0
  const finishedAtLabel = status?.finishedAt ? formatDateTime(status.finishedAt) : undefined
  const downloadedCount = status ? formatNumber(status.downloaded) : undefined
  const failedCount = status ? formatNumber(status.failed) : undefined
  const thumbnailsClearedCount = status ? formatNumber(status.thumbnailsCleared) : undefined

  // The job is claimed a moment after the trigger returns, and a small library can be done before
  // the next poll, so the hint is dropped either when the run becomes visible or on a timeout.
  useEffect(() => {
    if (!awaitingStart) return
    if (running) {
      setAwaitingStart(false)
      return
    }
    const timer = window.setTimeout(() => setAwaitingStart(false), 20_000)
    return () => window.clearTimeout(timer)
  }, [awaitingStart, running])

  const start = (force: boolean) =>
    rebuild.mutate(force, {
      onSuccess: (r) => {
        setAwaitingStart(r.started)
        notifications.show({
          message: r.started ? now`Rebuilding image cache` : (r.message ?? now`Already running`),
          color: r.started ? 'var(--ok)' : 'var(--warn)',
        })
      },
    })

  const lastRunValue = running
    ? t`Running`
    : lastError
      ? t`Failed`
      : status?.finishedAt
        ? relativeTime(status.finishedAt, 'narrow')
        : t`Not run yet`

  const lastRunHint = running ? (
    status?.phase === 'clearing' ? (
      <Trans>Clearing cached images...</Trans>
    ) : (
      <Trans>
        Rebuilding posters, {processedCount} of {totalCount}
      </Trans>
    )
  ) : lastError ? (
    lastError
  ) : finishedAtLabel ? (
    <span title={finishedAtLabel}>
      <Trans>
        {downloadedCount} posters downloaded, {failedCount} failed, {thumbnailsClearedCount} cached
        images cleared
      </Trans>
    </span>
  ) : undefined

  return (
    <SettingsSection
      id="image-cache"
      title={<Trans>Image cache</Trans>}
    >
      <FigureStrip
        loading={!usage}
        figures={[
          {
            label: t`Posters`,
            value: coverFileCount,
            hint:
              usage && usage.coversMissing > 0
                ? plural(seriesTotalCount, {
                    one: `${coverBytesLabel}, ${coversMissingLabel} of # series has no usable poster`,
                    other: `${coverBytesLabel}, ${coversMissingLabel} of # series have no usable poster`,
                  })
                : usage && <Trans>{coverBytesLabel}, every series has one</Trans>,
          },
          {
            label: t`Reader thumbnails`,
            value: thumbnailFileCount,
            hint: thumbnailBytesLabel,
          },
          {
            label: t`Last rebuild`,
            value: lastRunValue,
            tone: running ? 'info' : lastError ? 'danger' : undefined,
            zero: !running && !lastError && !status?.finishedAt,
            hint: lastRunHint,
          },
        ]}
      />

      {(running || pct !== null) && (
        <ProgressBar
          kind={running ? 'working' : 'share'}
          value={pct}
          tone={status?.lastError ? 'danger' : undefined}
          label={t`Cache progress`}
          style={{ marginTop: 'var(--mantine-spacing-sm)' }}
        />
      )}

      <Group gap="xs" mt="md">
        <Button
          variant="default"
          size="xs"
          loading={rebuild.isPending}
          disabled={running}
          onClick={() => start(false)}
        >
          <Trans>Rebuild missing</Trans>
        </Button>
        <Button
          variant="default"
          size="xs"
          disabled={running || rebuild.isPending}
          onClick={() => setConfirmForce(true)}
        >
          <Trans>Rebuild all</Trans>
        </Button>
      </Group>

      <ConfirmDialog
        opened={confirmForce}
        onClose={() => setConfirmForce(false)}
        title={t`Rebuild every poster`}
        description={plural(seriesTotalCount, {
          one: 'This re-downloads the poster for the # series, one metadata lookup and one image each. Use "Rebuild missing" instead if you are only fixing covers that fail to load.',
          other: 'This re-downloads the poster for all # series, one metadata lookup and one image each. On a large library it runs for several minutes. Use "Rebuild missing" instead if you are only fixing covers that fail to load.',
        })}
        confirmLabel={<Trans>Rebuild all</Trans>}
        onConfirm={() => {
          setConfirmForce(false)
          start(true)
        }}
      />
    </SettingsSection>
  )
}

type HealthPage = 'main' | 'scan' | 'workers' | 'disk' | 'backup'
const HEALTH_PARENTS: Record<HealthPage, HealthPage> = {
  main: 'main',
  scan: 'main',
  workers: 'main',
  disk: 'main',
  backup: 'main',
}

/** A threshold percentage as the reader's locale writes it, keeping a decimal when it has one. */
const thresholdPercent = (value: number) => formatPercent(value / 100, Number.isInteger(value) ? 0 : 1)

/**
 * When the health scans run and where the disk and backup checks draw their lines. The checks and
 * findings themselves live on the Health page; this is only how they are scheduled and judged.
 */
export function HealthSettingsSection() {
  const { t } = useLingui()
  const { data } = useHealthData<HealthOptions>('/options')
  const save = useSaveHealthOptions()
  const { mutateAsync } = useSaveHealthOptions({ optimistic: true })
  const scanning = useInstantSave({
    value: data?.automaticScanning ?? true,
    save: (automaticScanning) => mutateAsync({ automaticScanning }),
  })
  const [draft, setDraft] = useState<Partial<Omit<HealthOptions, 'automaticScanning'>>>({})
  const pages = useDrillPages<HealthPage>('main', HEALTH_PARENTS)
  const value = data && { ...data, ...draft }
  const update = (patch: typeof draft) => setDraft((d) => ({ ...d, ...patch }))
  const names = {
    scanHour: t`Daily scan hour`,
    timeZone: t`Timezone`,
    scanWorkers: t`Pages decoded at once`,
    warningPercent: t`Low disk warning (%)`,
    errorPercent: t`Low disk error (%)`,
    warningGiB: t`Low disk warning (GiB)`,
    errorGiB: t`Low disk error (GiB)`,
    backupDays: t`Backup freshness (days)`,
  }
  const unsaved =
    data && value
      ? (Object.keys(names) as (keyof typeof names)[]).filter((key) => value[key] !== data[key]).map((key) => names[key])
      : []

  const scanText = () => {
    if (!value) return undefined
    const hour = formatHour(value.scanHour)
    const zone = value.timeZone
    return zone ? t`${hour}, ${zone}` : t`${hour}, server time`
  }
  const diskText = () => {
    if (!value) return undefined
    const warnPercent = thresholdPercent(value.warningPercent)
    const warnGiB = formatNumber(value.warningGiB)
    const errorPercent = thresholdPercent(value.errorPercent)
    const errorGiB = formatNumber(value.errorGiB)
    return t`Warn at ${warnPercent} or ${warnGiB} GiB, error at ${errorPercent} or ${errorGiB} GiB`
  }

  return (
    <SettingsSection
      id="health"
      title={<Trans>Library health</Trans>}
      dirty={unsaved.length > 0}
      unsaved={unsaved}
      saving={save.isPending}
      saveError={save.error}
      savedAt={save.isSuccess ? save.submittedAt : 0}
      onDiscard={() => {
        setDraft({})
        save.reset()
      }}
      onSave={() => save.mutate(draft, { onSuccess: () => setDraft((d) => stillWaiting(d, draft)) })}
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow
          icon={IconStethoscope}
          label={t`Analyze new files and run daily reconciliation`}
          cue={scanning.cue}
          disabled={!data}
          control={<Switch checked={scanning.value} onChange={(e) => scanning.change(e.currentTarget.checked)} />}
        />
      </SettingsRows>
      <SettingsRowsDrill page={pages.page} depth={pages.depth} targets={['backup-freshness']} onTarget={pages.reset}>
        {pages.page === 'main' && (
          <SettingsRows>
            <SettingRow
              ref={pages.rowRef('scan')}
              icon={IconClock}
              label={<Trans>Daily scan</Trans>}
              value={scanText()}
              disabled={!data}
              onOpen={() => pages.open('scan')}
            />
            <SettingRow
              ref={pages.rowRef('workers')}
              icon={IconGauge}
              label={<Trans>Pages decoded at once</Trans>}
              value={value && (value.scanWorkers === 0 ? t`Automatic` : formatNumber(value.scanWorkers))}
              disabled={!data}
              onOpen={() => pages.open('workers')}
            />
            <SettingRow
              ref={pages.rowRef('disk')}
              icon={IconDatabase}
              label={<Trans>Low disk</Trans>}
              value={diskText()}
              disabled={!data}
              onOpen={() => pages.open('disk')}
            />
            <SettingRow
              ref={pages.rowRef('backup')}
              settingId="backup-freshness"
              icon={IconHistory}
              label={<Trans>Backup freshness</Trans>}
              value={value && plural(value.backupDays, { one: 'Warn after # day', other: 'Warn after # days' })}
              disabled={!data}
              onOpen={() => pages.open('backup')}
            />
          </SettingsRows>
        )}
        {value && pages.page === 'scan' && (
          <SettingsRowsDrillPage title={<Trans>Daily scan</Trans>} backRef={pages.backRef} onBack={pages.back}>
            <SettingsRowsBlock>
              <div className="settings-field-grid" data-pairs>
                <SettingsNumberInput
                  label={names.scanHour}
                  min={0}
                  max={23}
                  value={value.scanHour}
                  onChange={(v) => update({ scanHour: v })}
                />
                <TextInput
                  label={names.timeZone}
                  description={t`Empty uses the server's timezone.`}
                  value={value.timeZone ?? ''}
                  onChange={(e) => update({ timeZone: e.currentTarget.value || null })}
                />
              </div>
            </SettingsRowsBlock>
          </SettingsRowsDrillPage>
        )}
        {value && pages.page === 'workers' && (
          <SettingsRowsDrillPage
            title={<Trans>Pages decoded at once</Trans>}
            backRef={pages.backRef}
            onBack={pages.back}
          >
            <SettingsRows>
              <SettingRow
                label={names.scanWorkers}
                hint={t`0 picks a number for this machine.`}
                control={
                  <SettingsNumberInput
                    min={0}
                    max={32}
                    value={value.scanWorkers}
                    onChange={(v) => update({ scanWorkers: v })}
                  />
                }
              />
            </SettingsRows>
          </SettingsRowsDrillPage>
        )}
        {value && pages.page === 'disk' && (
          <SettingsRowsDrillPage title={<Trans>Low disk</Trans>} backRef={pages.backRef} onBack={pages.back}>
            <SettingsRowsBlock>
              <div className="settings-field-grid" data-pairs>
                {(['warningPercent', 'errorPercent', 'warningGiB', 'errorGiB'] as const).map((key) => (
                  <SettingsNumberInput
                    key={key}
                    label={names[key]}
                    min={0}
                    value={value[key]}
                    onChange={(v) => update({ [key]: v })}
                  />
                ))}
              </div>
            </SettingsRowsBlock>
          </SettingsRowsDrillPage>
        )}
        {value && pages.page === 'backup' && (
          <SettingsRowsDrillPage title={<Trans>Backup freshness</Trans>} backRef={pages.backRef} onBack={pages.back}>
            <SettingsRows>
              <SettingRow
                label={names.backupDays}
                control={
                  <SettingsNumberInput min={0} value={value.backupDays} onChange={(v) => update({ backupDays: v })} />
                }
              />
            </SettingsRows>
          </SettingsRowsDrillPage>
        )}
      </SettingsRowsDrill>
    </SettingsSection>
  )
}

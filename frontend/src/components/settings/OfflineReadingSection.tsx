import { useEffect, useMemo, useState } from 'react'
import { SettingsGroupTitle } from './SettingsGroupTitle'
import { ActionIcon, Anchor, Badge, Button, Group, Stack, Text } from '@mantine/core'
import { IconDeviceMobileDown, IconDeviceMobileOff, IconRefresh, IconTrash } from '../../lib/icons'
import { Link } from 'react-router-dom'
import { plural } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { EmptyState } from '../ui/EmptyState'
import { useApiQuery } from '../../api/apiHelpers'
import { SERIES_LIST_KEY } from '../../api/hooks'
import type { ChapterDto, SeriesDto } from '../../api/types'
import { useAuth } from '../../auth/AuthProvider'
import { formatBytes } from '../../format'
import { useConnectivity } from '../../lib/connectivity'
import { iosNeedsInstall } from '../../lib/pwa/push'
import { pwaSupported } from '../../lib/pwa/serviceWorker'
import { estimate, isPersisted, requestPersistence, type StorageEstimate } from '../../lib/pwa/storage'
import { SettingsSection } from '../../pages/settings/SettingsSection'
import { offlineSummary } from '../../pages/settings/readingSummaries'
import type { OfflineChapter } from '../../pwa/contract'
import {
  AUTO_KEEP_CHOICES,
  browsingCopiesBytes,
  clearBrowsingCopies,
  getAutoKeep,
  removeEverythingOffline,
  removeSeriesOffline,
  saveChaptersOffline,
  setAutoKeep,
  useOfflineChapters,
  type SaveProgress,
} from '../../pwa/offlineChapters'
import { queuedProgressCount, replayProgress } from '../../pwa/progressQueue'
import { chapterLabel } from '../series/chapterTable'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { RemoveOfflineSeriesDialog, useRemoveOfflineChapter } from '../OfflineRemoval'
import { SecureContextNote } from './SecureContextNote'
import { SettingRow } from './SettingRow'
import { SettingSelect } from './SettingControls'
import { SettingsRows, SettingsRowsBlock } from './SettingsRow'
import { useInstantSave } from './useInstantSave'
import { Callout } from '../ui/Callout'
import { Tooltip } from '../ui/Tooltip'
import { ProgressBar } from '../ui/ProgressBar'

export function OfflineReadingSection() {
  const { t } = useLingui()
  const supported = pwaSupported()
  const { records } = useOfflineChapters()
  return (
    <SettingsSection
      id="offline-reading"
      title={<Trans>Offline on this device</Trans>}
      icon={IconDeviceMobileDown}
      summary={supported ? offlineSummary([...records.values()]) : t`Needs HTTPS`}
      panelProps={supported ? { p: 0 } : undefined}
    >
      {supported ? <OfflineControls /> : <SecureContextNote />}
    </SettingsSection>
  )
}

function OfflineControls() {
  const { t } = useLingui()
  const { me } = useAuth()
  const connectivity = useConnectivity()
  const { records, progress } = useOfflineChapters()
  const [usage, setUsage] = useState<StorageEstimate | null>(null)
  const [persisted, setPersisted] = useState<boolean | null>(null)
  const [keep, setKeep] = useState<number | null>(null)
  const [confirmOpen, setConfirmOpen] = useState(false)
  const [unsent, setUnsent] = useState(0)
  const [removing, setRemoving] = useState(false)
  const userId = me?.id ?? null

  // Re-measured whenever a chapter lands or goes, not on every page of a download.
  useEffect(() => {
    void estimate().then(setUsage)
    void isPersisted().then(setPersisted)
  }, [records])

  useEffect(() => {
    if (userId !== null) void getAutoKeep(userId).then(setKeep)
  }, [userId])

  const upcoming = useInstantSave({
    value: keep ?? 0,
    save: async (count) => {
      await setAutoKeep(count)
      setKeep(count)
    },
  })

  const { data: series } = useApiQuery<SeriesDto[]>(SERIES_LIST_KEY, '/series', {
    enabled: records.size > 0,
    meta: { silent: true },
  })
  const titles = useMemo(() => new Map((series ?? []).map((s) => [s.id, s.displayTitle])), [series])

  const groups = useMemo(() => {
    const bySeries = new Map<number, OfflineChapter[]>()
    for (const record of records.values()) {
      const list = bySeries.get(record.seriesId) ?? []
      list.push(record)
      bySeries.set(record.seriesId, list)
    }
    return [...bySeries.entries()].sort(([a], [b]) =>
      (titles.get(a) ?? '').localeCompare(titles.get(b) ?? ''),
    )
  }, [records, titles])

  const keepOptions = AUTO_KEEP_CHOICES.map((count) => ({
    value: String(count),
    label:
      count === 0
        ? t`Off`
        : plural(count, { one: 'The next unread chapter', other: 'The next # unread chapters' }),
  }))

  // Reading offline leaves positions to send even with no chapter saved, and only the full removal drops them.
  useEffect(() => {
    if (userId !== null) void queuedProgressCount(userId).then(setUnsent, () => {})
  }, [userId])

  async function openRemoveAll() {
    if (userId === null) return
    if (connectivity === 'online') await replayProgress()
    setUnsent(await queuedProgressCount(userId))
    setConfirmOpen(true)
  }

  async function removeAll() {
    setRemoving(true)
    try {
      await removeEverythingOffline()
      setUnsent(0)
    } finally {
      setRemoving(false)
      setConfirmOpen(false)
    }
  }

  const used = usage ? formatBytes(usage.usage) : null
  const quota = usage ? formatBytes(usage.quota) : null

  return (
    <>
      <SettingsRowsBlock>
        <Stack gap="lg">
          {iosNeedsInstall() && (
            <Callout tone="info" role="alert">
              <Trans>
                Safari clears what a website saved after seven days without a visit. Add Maki to your home
                screen and save chapters from there to keep them.
              </Trans>
            </Callout>
          )}

          <Stack gap={6}>
            <SettingsGroupTitle>
              <Trans>Storage on this device</Trans>
            </SettingsGroupTitle>
            {usage && usage.quota > 0 && (
              <ProgressBar kind="share" value={usage.usage} max={usage.quota} />
            )}
            {used && quota && (
              <Text size="xs" c="var(--ink-3)">
                <Trans>
                  {used} of {quota} used
                </Trans>
              </Text>
            )}
            <Group gap="xs" wrap="wrap">
              <Text size="xs" c="var(--ink-3)">
                {persisted ? (
                  <Trans>The browser keeps saved chapters even when space runs low.</Trans>
                ) : (
                  <Trans>The browser may clear saved chapters when the device runs low on space.</Trans>
                )}
              </Text>
              {persisted === false && (
                <Button
                  size="compact-xs"
                  variant="default"
                  onClick={() => void requestPersistence().then(setPersisted)}
                >
                  <Trans>Ask to keep them</Trans>
                </Button>
              )}
            </Group>
          </Stack>

        </Stack>
      </SettingsRowsBlock>

      <SettingsRows>
        <SettingRow
          label={t`Keep upcoming chapters`}
          hint={t`Removed once read. Chapters you save yourself stay.`}
          cue={upcoming.cue}
          disabled={keep === null}
          control={
            <SettingSelect
              className="setting-select-fit"
              data={keepOptions}
              value={String(upcoming.value)}
              onChange={(next) => upcoming.change(Number(next))}
            />
          }
        />
      </SettingsRows>

      <SettingsRowsBlock>
        <Stack gap="lg">
          <Stack gap="xs">
            <SettingsGroupTitle>
              <Trans>Saved chapters</Trans>
            </SettingsGroupTitle>
            {groups.length === 0 ? (
              <EmptyState
                compact
                title={t`Nothing is saved on this device yet`}
                description={t`Use Save for offline on a chapter or a series.`}
              />
            ) : (
              groups.map(([seriesId, list]) => (
                <SavedSeriesGroup
                  key={seriesId}
                  seriesId={seriesId}
                  title={titles.get(seriesId) ?? null}
                  records={list}
                  progress={progress}
                />
              ))
            )}
          </Stack>

          {records.size === 0 && unsent === 0 ? (
            userId !== null && <BrowsingCopies userId={userId} onCleared={() => void estimate().then(setUsage)} />
          ) : (
            <Stack gap="xs">
              {records.size > 0 && (
                <Text size="xs" c="var(--ink-3)">
                  <Trans>
                    Signing out keeps saved chapters on this device. They come back when you sign in again.
                  </Trans>
                </Text>
              )}
              <Group>
                <Button
                  variant="light"
                  color="var(--danger)"
                  leftSection={<IconDeviceMobileOff size={16} />}
                  onClick={() => void openRemoveAll()}
                >
                  <Trans>Remove everything from this device</Trans>
                </Button>
              </Group>
            </Stack>
          )}
        </Stack>
      </SettingsRowsBlock>

      <ConfirmDialog
        opened={confirmOpen}
        onClose={() => setConfirmOpen(false)}
        title={<Trans>Remove everything from this device?</Trans>}
        confirmLabel={<Trans>Remove everything</Trans>}
        loading={removing}
        onConfirm={() => void removeAll()}
        items={[
          ...(unsent > 0
            ? [
                {
                  effect: 'goes' as const,
                  label: (
                    <Plural
                      value={unsent}
                      one="# reading position not sent yet"
                      other="# reading positions not sent yet"
                    />
                  ),
                  note: unsent === 1 ? <Trans>It is lost for good.</Trans> : <Trans>They are lost for good.</Trans>,
                },
              ]
            : []),
          {
            effect: 'goes',
            label: <Trans>Saved chapters, pages and offline settings on this device</Trans>,
          },
          { effect: 'stays', label: <Trans>Everything on the server</Trans> },
        ]}
      />
    </>
  )
}

/** With no chapter saved and nothing left to send, the copies that browsing leaves are all there is to remove, and it makes them again. */
function BrowsingCopies({ userId, onCleared }: { userId: number; onCleared: () => void }) {
  const [bytes, setBytes] = useState<number | null>(null)
  const [clearing, setClearing] = useState(false)

  useEffect(() => {
    void browsingCopiesBytes(userId).then(setBytes, () => setBytes(0))
  }, [userId])

  async function clear() {
    setClearing(true)
    try {
      await clearBrowsingCopies(userId)
      setBytes(await browsingCopiesBytes(userId))
      onCleared()
    } finally {
      setClearing(false)
    }
  }

  const size = bytes ? formatBytes(bytes) : null
  return (
    <Group justify="space-between" wrap="nowrap">
      {/* Measuring a full cache takes a moment, and until then neither sentence is true. */}
      <Text size="sm" c="var(--ink-3)" style={bytes === null ? { visibility: 'hidden' } : undefined}>
        {size ? <Trans>Page copies for browsing offline, {size}</Trans> : <Trans>No page copies for browsing offline</Trans>}
      </Text>
      <Button size="xs" variant="default" flex="none" loading={clearing} disabled={!bytes} onClick={() => void clear()}>
        <Trans>Clear</Trans>
      </Button>
    </Group>
  )
}

function SavedSeriesGroup({
  seriesId,
  title,
  records,
  progress,
}: {
  seriesId: number
  title: string | null
  records: OfflineChapter[]
  progress: ReadonlyMap<number, SaveProgress>
}) {
  const { t, i18n } = useLingui()
  const { data: chapters } = useApiQuery<ChapterDto[]>(['chapters', seriesId], `/chapter?seriesId=${seriesId}`, {
    meta: { silent: true },
  })
  const order = useMemo(() => {
    const map = new Map<number, { index: number; label: string }>()
    ;(chapters ?? []).forEach((c, index) => map.set(c.id, { index, label: chapterLabel(c) }))
    return map
  }, [chapters, i18n.locale])
  const sorted = [...records].sort(
    (a, b) => (order.get(a.chapterId)?.index ?? a.chapterId) - (order.get(b.chapterId)?.index ?? b.chapterId),
  )
  const bytes = records.reduce((sum, r) => sum + r.bytes, 0)
  const size = formatBytes(bytes)
  const seriesTitle = title ?? t`Series ${seriesId}`
  const [confirmSeries, setConfirmSeries] = useState(false)
  // One chapter goes at once with Undo; a whole series asks first.
  const removeChapter = useRemoveOfflineChapter()

  return (
    <Stack gap={4}>
      <Group justify="space-between" wrap="nowrap" gap="xs">
        <Group gap="xs" wrap="nowrap" style={{ minWidth: 0 }}>
          <Anchor component={Link} to={`/series/${seriesId}`} className="series-title" underline="hover">
            {seriesTitle}
          </Anchor>
          <Text size="xs" c="var(--ink-3)" style={{ flexShrink: 0 }}>
            {size}
          </Text>
        </Group>
        <Tooltip label={t`Remove this series from the device`}>
          <ActionIcon
            variant="subtle"
            color="var(--danger)"
            onClick={() => setConfirmSeries(true)}
            aria-label={t`Remove ${seriesTitle} from this device`}
          >
            <IconTrash size={16} />
          </ActionIcon>
        </Tooltip>
      </Group>
      {sorted.map((record) => {
        const label = order.get(record.chapterId)?.label ?? t`Chapter ${record.chapterId}`
        const saving = progress.get(record.chapterId)
        return (
          <Group key={record.chapterId} justify="space-between" wrap="nowrap" gap="xs" pl="sm">
            <Group gap="xs" wrap="nowrap" style={{ minWidth: 0 }}>
              <Text size="sm" truncate>
                {label}
              </Text>
              {record.reason === 'auto' && (
                <Tooltip label={t`Saved by Keep upcoming chapters, removed once read`}>
                  <Badge size="xs" variant="light" color="var(--neutral)">
                    <Trans>Automatic</Trans>
                  </Badge>
                </Tooltip>
              )}
            </Group>
            <Group gap={6} wrap="nowrap" style={{ flexShrink: 0 }}>
              <OfflineStateText record={record} saving={saving} />
              {record.state === 'error' && (
                <Tooltip label={t`Try again`}>
                  <ActionIcon
                    variant="subtle"
                    color="var(--neutral)"
                    onClick={() => void saveChaptersOffline([{ chapterId: record.chapterId, seriesId }])}
                    aria-label={t`Save ${label} again`}
                  >
                    <IconRefresh size={16} />
                  </ActionIcon>
                </Tooltip>
              )}
              <ActionIcon
                variant="subtle"
                color="var(--danger)"
                onClick={() => removeChapter(record.chapterId, label, seriesTitle)}
                aria-label={t`Remove ${label} from this device`}
              >
                <IconTrash size={16} />
              </ActionIcon>
            </Group>
          </Group>
        )
      })}
      <RemoveOfflineSeriesDialog
        opened={confirmSeries}
        onClose={() => setConfirmSeries(false)}
        seriesTitle={seriesTitle}
        chapterCount={records.length}
        bytes={bytes}
        onConfirm={() => {
          setConfirmSeries(false)
          void removeSeriesOffline(seriesId).catch(() => {})
        }}
      />
    </Stack>
  )
}

function OfflineStateText({ record, saving }: { record: OfflineChapter; saving: SaveProgress | undefined }) {
  if (record.state === 'error') {
    return (
      <Text size="xs" c="var(--danger)">
        <Trans>Not saved</Trans>
      </Text>
    )
  }
  if (record.state === 'saving' || record.state === 'stale') {
    const done = saving?.done ?? 0
    const total = saving?.total ?? record.pageCount
    return (
      <Text size="xs" c="var(--info)" className="tnum">
        {total > 0 ? (
          <Trans>
            Saving {done}/{total}
          </Trans>
        ) : (
          <Trans>Waiting</Trans>
        )}
      </Text>
    )
  }
  const size = formatBytes(record.bytes)
  return (
    <Text size="xs" c="var(--ink-3)" className="tnum">
      {size}
    </Text>
  )
}

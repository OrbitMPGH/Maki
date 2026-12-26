import { useEffect, useId, useMemo, useRef, useState } from 'react'
import { SettingsGroupTitle } from './SettingsGroupTitle'
import { SettingRow } from './SettingRow'
import { SettingSelect } from './SettingControls'
import { SettingsRows, SettingsRowsBlock } from './SettingsRow'
import { useInstantSave } from './useInstantSave'
import {
  ActionIcon,
  Button,
  Group,
  NumberInput,
  SegmentedControl,
  Skeleton,
  Stack,
  Switch,
  Text,
} from '@mantine/core'
import { IconTrash } from '../../lib/icons'
import {
  useDeleteReadingGoal,
  useProgressSettings,
  useProgressSummary,
  useSaveProgressSettings,
  useSaveReadingGoal,
} from '../../api/hooks'
import type { ProgressSettings, ReadingGoal } from '../../api/hooks'
import { useLingui } from '@lingui/react'
import { Trans, useLingui as useLinguiMacro } from '@lingui/react/macro'
import { msg, plural } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { useAuth } from '../../auth/AuthProvider'
import { SettingsSection } from '../../pages/settings/SettingsSection'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { EmptyState } from '../ui/EmptyState'
import { ListError, listState } from '../ui/ListState'

/**
 * Descriptors, not strings: this table is built once when the module loads, so a rendered string
 * here would be stuck in whichever language was active at that moment. `usePeriodOptions` and
 * `useMetricOptions` render them at the call site.
 */
const PERIOD_DEFS: { value: ReadingGoal['period']; label: MessageDescriptor }[] = [
  { value: 'Day', label: msg`Every day` },
  { value: 'Week', label: msg`Every week` },
  { value: 'Month', label: msg`Every month` },
  { value: 'Year', label: msg`Every year` },
]

const METRIC_DEFS: { value: ReadingGoal['metric']; label: MessageDescriptor }[] = [
  { value: 'Chapters', label: msg`chapters` },
  { value: 'Minutes', label: msg`minutes read` },
  { value: 'SeriesFinished', label: msg`series finished` },
]

function goalAmount(goal: ReadingGoal): string {
  switch (goal.metric) {
    case 'Chapters':
      return plural(goal.target, { one: '# chapter', other: '# chapters' })
    case 'Minutes':
      return plural(goal.target, { one: '# minute read', other: '# minutes read' })
    default:
      return plural(goal.target, { one: '# series finished', other: '# series finished' })
  }
}

function usePeriodOptions() {
  const { _, i18n } = useLingui()
  return useMemo(
    () => PERIOD_DEFS.map((p) => ({ value: p.value, label: _(p.label) })),
    [_, i18n.locale],
  )
}

function useMetricOptions() {
  const { _, i18n } = useLingui()
  return useMemo(
    () => METRIC_DEFS.map((m) => ({ value: m.value, label: _(m.label) })),
    [_, i18n.locale],
  )
}

// UTC is stored explicitly. An empty zone means "never chosen", which the seeding below and the
// server's X-Maki-TimeZone handling both fill with the browser's zone.
const UTC_ZONE = 'UTC'

/** What the browser thinks the user's zone is, used to prefill and as the "detect" value. */
function browserTimeZone(): string {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone ?? ''
  } catch {
    return ''
  }
}

/** The card's switches, time zone field and goal builder as bars while the settings load. */
function ProgressSkeleton() {
  return (
    <Stack gap="md" className="delayed-fallback" aria-busy>
      <Group gap="sm" wrap="nowrap">
        <Skeleton h={20} w={36} radius="xl" />
        <Skeleton h={12} w={220} radius="sm" />
      </Group>
      <Group gap="sm" wrap="nowrap" align="flex-start">
        <Skeleton h={20} w={36} radius="xl" />
        <Stack gap={8}>
          <Skeleton h={12} w={180} radius="sm" />
          <Skeleton h={10} w={380} maw="100%" radius="sm" />
        </Stack>
      </Group>
      <Stack gap={6}>
        <Skeleton h={12} w={90} radius="sm" />
        <Skeleton h={36} radius="sm" />
        <Skeleton h={10} w={200} radius="sm" />
      </Stack>
      <Stack gap="xs">
        <Skeleton h={12} w={110} radius="sm" />
        <Skeleton h={10} w={70} radius="sm" />
        <Skeleton h={36} w={860} maw="100%" radius="sm" />
        <Skeleton h={36} w={96} radius="sm" />
      </Stack>
    </Stack>
  )
}

export function ProgressSection() {
  const { t } = useLinguiMacro()
  const periods = usePeriodOptions()
  const metrics = useMetricOptions()
  const settingsQuery = useProgressSettings()
  const settings = settingsQuery.data
  const { data: summary } = useProgressSummary()
  const save = useSaveProgressSettings()
  const saveGoal = useSaveReadingGoal()
  const deleteGoal = useDeleteReadingGoal()

  const [period, setPeriod] = useState<ReadingGoal['period']>('Day')
  const [metric, setMetric] = useState<ReadingGoal['metric']>('Chapters')
  const [target, setTarget] = useState<number | string>(3)
  const [deletingGoal, setDeletingGoal] = useState<ReadingGoal | null>(null)
  const newGoalId = useId()

  // Seed the time zone from the browser the first time somebody opens this, so streaks land on the
  // right day without anybody having to think about it. Only when it is genuinely unset, never
  // overwrite a zone the user chose.
  const zoneSeeded = useRef(false)
  useEffect(() => {
    if (zoneSeeded.current || save.isError) return
    if (settings && settings.timeZone === '' && browserTimeZone()) {
      zoneSeeded.current = true
      save.mutate({ timeZone: browserTimeZone() })
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [settings?.timeZone])

  if (!settings) {
    const phase = listState(settingsQuery)
    return (
      <SettingsSection id="progress" title={<Trans>Progress & achievements</Trans>}>
        {phase === 'error' ? (
          <ListError
            title={t`Couldn't load your progress settings`}
            error={settingsQuery.error}
            onRetry={settingsQuery.refetch}
          />
        ) : phase === 'offline' ? (
          <EmptyState compact title={t`Not available offline`} />
        ) : (
          <ProgressSkeleton />
        )}
      </SettingsSection>
    )
  }

  return (
    <SettingsSection id="progress" title={<Trans>Progress & achievements</Trans>} panelProps={{ p: 0 }}>
      <ProgressRows settings={settings} />
      <SettingsRowsBlock>
        <Stack gap="xs">
          <SettingsGroupTitle>
            <Trans>Reading goals</Trans>
          </SettingsGroupTitle>
          {(summary?.goals ?? []).map((goal) => (
            <Group key={goal.id} justify="space-between" wrap="nowrap">
              <Text size="sm">
                {periods.find((p) => p.value === goal.period)?.label}: {goalAmount(goal)}
              </Text>
              <ActionIcon
                variant="subtle"
                color="var(--danger)"
                onClick={() => setDeletingGoal(goal)}
                aria-label={t`Remove goal`}
              >
                <IconTrash size={16} />
              </ActionIcon>
            </Group>
          ))}

          <div role="group" aria-labelledby={newGoalId}>
            <Text id={newGoalId} size="xs" c="var(--ink-3)" mb={4}>
              <Trans>New goal</Trans>
            </Text>
            <Group gap="xs" align="flex-end" wrap="wrap">
              <SegmentedControl
                data={periods}
                value={period}
                onChange={(v) => setPeriod(v as ReadingGoal['period'])}
                aria-label={t`Goal period`}
                disabled={!settings.enabled}
              />
              <NumberInput
                value={target}
                onChange={setTarget}
                min={1}
                w={100}
                aria-label={t`Goal target`}
                disabled={!settings.enabled}
              />
              <SegmentedControl
                data={metrics}
                value={metric}
                onChange={(v) => setMetric(v as ReadingGoal['metric'])}
                aria-label={t`Goal metric`}
                disabled={!settings.enabled}
              />
              <Button
                variant="light"
                disabled={!settings.enabled || Number(target) < 1}
                onClick={() => saveGoal.mutate({ period, metric, target: Number(target) })}
              >
                <Trans>Set goal</Trans>
              </Button>
            </Group>
          </div>
        </Stack>
      </SettingsRowsBlock>

      <ConfirmDialog
        opened={deletingGoal !== null}
        onClose={() => setDeletingGoal(null)}
        title={<Trans>Remove this reading goal?</Trans>}
        confirmLabel={<Trans>Remove goal</Trans>}
        loading={deleteGoal.isPending}
        onConfirm={() =>
          deletingGoal && deleteGoal.mutate(deletingGoal.id, { onSuccess: () => setDeletingGoal(null) })
        }
      >
        <Stack gap="xs">
          {deletingGoal && (
            <Text size="sm" fw={600}>
              {periods.find((p) => p.value === deletingGoal.period)?.label}: {goalAmount(deletingGoal)}
            </Text>
          )}
          <Text size="sm">
            <Trans>Your reading history is not affected. You can set a new goal at any time.</Trans>
          </Text>
        </Stack>
      </ConfirmDialog>
    </SettingsSection>
  )
}

/** The settings that save at once. Their own mutation: the one above fills in the time zone by itself and still answers with a toast. */
function ProgressRows({ settings }: { settings: ProgressSettings }) {
  const { t } = useLinguiMacro()
  const { singleUser } = useAuth()
  const { mutateAsync } = useSaveProgressSettings({ silent: true })
  const enabled = useInstantSave({ value: settings.enabled, save: (next) => mutateAsync({ enabled: next }) })
  const streaks = useInstantSave({ value: settings.showStreaks, save: (showStreaks) => mutateAsync({ showStreaks }) })
  const compare = useInstantSave({
    value: settings.showOnLeaderboard,
    save: (showOnLeaderboard) => mutateAsync({ showOnLeaderboard }),
  })
  const timeZone = useInstantSave({
    value: settings.timeZone || UTC_ZONE,
    save: (next) => mutateAsync({ timeZone: next }),
  })
  const zone = browserTimeZone()
  const off = !enabled.value && t`Needs progress tracking.`

  return (
    <SettingsRows>
      <SettingRow
        label={t`Track progress and achievements`}
        cue={enabled.cue}
        control={<Switch checked={enabled.value} onChange={(e) => enabled.change(e.currentTarget.checked)} />}
      />
      <SettingRow
        label={t`Show reading streaks`}
        hint={t`One missed day a week is forgiven, and today never breaks a streak.`}
        cue={streaks.cue}
        disabled={off}
        control={<Switch checked={streaks.value} onChange={(e) => streaks.change(e.currentTarget.checked)} />}
      />
      {!singleUser && (
        <SettingRow
          label={t`Compare with other users on this instance`}
          hint={t`Never shows which series you read.`}
          cue={compare.cue}
          disabled={off}
          control={<Switch checked={compare.value} onChange={(e) => compare.change(e.currentTarget.checked)} />}
        />
      )}
      <SettingRow
        label={t`Time zone`}
        hint={t`Decides when your reading day ends.`}
        cue={timeZone.cue}
        disabled={off}
        control={
          <SettingSelect
            className="setting-select-fit"
            data={[
              { value: UTC_ZONE, label: t`UTC` },
              ...(zone && zone !== UTC_ZONE ? [{ value: zone, label: t`${zone} (this browser)` }] : []),
              ...(timeZone.value !== zone && timeZone.value !== UTC_ZONE
                ? [{ value: timeZone.value, label: timeZone.value }]
                : []),
            ]}
            value={timeZone.value}
            onChange={timeZone.change}
          />
        }
      />
    </SettingsRows>
  )
}

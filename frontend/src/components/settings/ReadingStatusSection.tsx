import { Switch } from '@mantine/core'
import { useState } from 'react'
import { Trans, useLingui } from '@lingui/react/macro'
import { useReadingStatusSettings, useSaveReadingStatusSettings, type ReadingStatusSettings } from '../../api/hooks'
import { IconClockPause } from '../../lib/icons'
import { SettingsSummary } from '../../pages/settings/SettingsGroup'
import { SettingsSection } from '../../pages/settings/SettingsSection'
import { stoppedSummary } from '../../pages/settings/readingSummaries'
import { EmptyState } from '../ui/EmptyState'
import { ListError, SkeletonRows, listState } from '../ui/ListState'
import { SettingRow } from './SettingRow'
import { SettingsNumberInput } from './SettingsNumberInput'
import { SettingsRows } from './SettingsRow'
import { useInstantSave } from './useInstantSave'
import { stillWaiting } from './useWaitingFields'

const DEFAULT_HOLD_DAYS = 30
const DEFAULT_DROP_DAYS = 90

type Rule = keyof ReadingStatusSettings

/** The two optional rules that move a series to On hold or Dropped after a stretch without reading. */
export function ReadingStatusSection() {
  const { t } = useLingui()
  const query = useReadingStatusSettings()
  const { data } = query
  const save = useSaveReadingStatusSettings({ silent: true })
  // Only the days wait for Save; a rule turns on and off at once.
  const [draft, setDraft] = useState<Partial<Record<Rule, number>>>({})

  const card = {
    id: 'reading-status',
    title: <Trans>When I stop reading a series</Trans>,
    icon: IconClockPause,
    summary: <SettingsSummary query={query}>{() => data && stoppedSummary(data)}</SettingsSummary>,
  }

  if (!data) {
    const phase = listState(query)
    return (
      <SettingsSection {...card}>
        {phase === 'error' ? (
          <ListError
            title={t`Couldn't load your reading status rules`}
            error={query.error}
            onRetry={query.refetch}
            retrying={query.isFetching}
          />
        ) : phase === 'offline' ? (
          <EmptyState compact title={t`Not available offline`} />
        ) : (
          <div className="delayed-fallback" aria-busy>
            <SkeletonRows rows={2} height={64} gap={16} />
          </div>
        )}
      </SettingsSection>
    )
  }

  const holdDays = t`Days until on hold`
  const dropDays = t`Days until dropped`
  const waits = (rule: Rule) => data[rule] !== null && draft[rule] !== undefined && draft[rule] !== data[rule]
  const unsaved = [waits('autoHoldDays') && holdDays, waits('autoDropDays') && dropDays].filter((name) => name !== false)
  const clear = (rule: Rule) => setDraft((d) => ({ ...d, [rule]: undefined }))
  const days = (rule: Rule, label: string) =>
    data[rule] !== null && (
      <SettingRow
        label={label}
        control={
          <SettingsNumberInput
            min={1}
            max={3650}
            value={draft[rule] ?? data[rule]}
            onChange={(next) => setDraft((d) => ({ ...d, [rule]: next }))}
          />
        }
      />
    )

  return (
    <SettingsSection
      {...card}
      dirty={unsaved.length > 0}
      unsaved={unsaved}
      saving={save.isPending}
      saveError={save.error}
      savedAt={save.isSuccess ? save.submittedAt : 0}
      onDiscard={() => {
        setDraft({})
        save.reset()
      }}
      onSave={() =>
        save.mutate(
          {
            ...(waits('autoHoldDays') && { autoHoldDays: draft.autoHoldDays }),
            ...(waits('autoDropDays') && { autoDropDays: draft.autoDropDays }),
          },
          { onSuccess: () => setDraft((d) => stillWaiting(d, draft)) },
        )
      }
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <RuleRow
          settings={data}
          rule="autoHoldDays"
          fallback={DEFAULT_HOLD_DAYS}
          label={t`Put a series on hold when I stop reading it`}
          hint={t`Only for series with unread chapters downloaded. A series you are caught up on is left alone.`}
          onSwitch={() => clear('autoHoldDays')}
        />
        {days('autoHoldDays', holdDays)}
        <RuleRow
          settings={data}
          rule="autoDropDays"
          fallback={DEFAULT_DROP_DAYS}
          label={t`Drop a series when I stop reading it`}
          hint={t`Applies to series you are reading and ones the on-hold rule paused. A series you put on hold yourself is never dropped.`}
          onSwitch={() => clear('autoDropDays')}
        />
        {days('autoDropDays', dropDays)}
      </SettingsRows>
    </SettingsSection>
  )
}

/** A rule is off while it has no days, so its switch writes them. Its own mutation, so the heading's Save does not spin for it. */
function RuleRow({
  settings,
  rule,
  fallback,
  label,
  hint,
  onSwitch,
}: {
  settings: ReadingStatusSettings
  rule: Rule
  fallback: number
  label: string
  hint: string
  onSwitch: () => void
}) {
  const { mutateAsync } = useSaveReadingStatusSettings({ atOnce: true })
  const { value, change, cue } = useInstantSave<number | null>({
    value: settings[rule],
    save: (days) => mutateAsync({ [rule]: days }),
  })
  return (
    <SettingRow
      label={label}
      hint={hint}
      cue={cue}
      control={
        <Switch
          checked={value !== null}
          onChange={(e) => {
            onSwitch()
            change(e.currentTarget.checked ? fallback : null)
          }}
        />
      }
    />
  )
}

import '../../styles/settings-reading.css'
import { useContext, useEffect, useId, useMemo, useRef, useState, type CSSProperties, type FormEvent } from 'react'
import { SettingRow } from './SettingRow'
import { SettingSelect } from './SettingControls'
import { SettingsRows, SettingsRowsBlock, SettingsRowsState } from './SettingsRow'
import { SettingsRowsDrill, SettingsRowsDrillPage } from './SettingsRowsDrill'
import { useReportUnsaved } from './SaveButton'
import { SettingsDrillHostContext } from './settingsPlace'
import { useInstantSave } from './useInstantSave'
import { Button, NumberInput, SegmentedControl, Stack, Switch, Text, UnstyledButton } from '@mantine/core'
import { IconCheck, IconPlus, IconTrash, IconTrophy } from '../../lib/icons'
import {
  useDeleteReadingGoal,
  useProgressSettings,
  useProgressSummary,
  useReadingHeatmap,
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
import { trackingSummary } from '../../pages/settings/readingSummaries'
import { formatNumber } from '../../format'
import { goalLeft, paceText, readingPace, todayIn } from './goalPace'
import { useLabel } from '../../i18n-context'
import { GOAL_LABELS, metricProgress } from '../../lib/readingMetrics'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { useDrillPages } from '../ui/DrillPanel'
import { Modal } from '../ui/Modal'
import { ModalFooter, ModalHeading } from '../ui/ModalShell'
import { MODAL_SIZE } from '../ui/modalSizes'
import { progressLength } from '../ui/progressLength'
import { useUnsaved } from '../ui/closeGuard'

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

export function ProgressSection() {
  const { t } = useLinguiMacro()
  const settingsQuery = useProgressSettings()
  const settings = settingsQuery.data
  const save = useSaveProgressSettings()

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

  return (
    <SettingsSection id="progress" title={<Trans>Progress & achievements</Trans>} panelProps={{ p: 0 }}>
      <SettingsRowsState query={settingsQuery} errorTitle={t`Couldn't load your progress settings`}>
        {settings && <ProgressPages settings={settings} />}
      </SettingsRowsState>
    </SettingsSection>
  )
}

type Page = 'main' | 'settings' | 'goal'
const FIRST_GOAL = { period: 'Day', metric: 'Chapters', target: 3 } satisfies Pick<ReadingGoal, 'period' | 'metric' | 'target'>

function ProgressPages({ settings }: { settings: ProgressSettings }) {
  const { t } = useLinguiMacro()
  const pages = useDrillPages<Page>('main', { main: 'main', settings: 'main', goal: 'main' })
  const { rows, tracking } = useProgressRows(settings)
  const summary = useProgressSummary()

  // Kept here and not on its page, so a look at another one leaves it as it was typed.
  const [period, setPeriod] = useState<ReadingGoal['period']>(FIRST_GOAL.period)
  const [metric, setMetric] = useState<ReadingGoal['metric']>(FIRST_GOAL.metric)
  const [target, setTarget] = useState<number | string>(FIRST_GOAL.target)
  // Without tracking there is no way to set one, so nothing is lost either.
  const typed =
    tracking.value && (period !== FIRST_GOAL.period || metric !== FIRST_GOAL.metric || target !== FIRST_GOAL.target)
  const inGroup = useContext(SettingsDrillHostContext) !== null
  const clearGoal = () => {
    setPeriod(FIRST_GOAL.period)
    setMetric(FIRST_GOAL.metric)
    setTarget(FIRST_GOAL.target)
  }
  useReportUnsaved(typed)
  const saveGoal = useSaveReadingGoal()
  const periods = usePeriodOptions()
  const metrics = useMetricOptions()

  const paceId = useId()
  const { data: readingDays } = useReadingHeatmap(undefined, tracking.value && pages.page === 'goal')
  const today = todayIn(settings.timeZone)
  const paceOf = (m: ReadingGoal['metric']) => (tracking.value && readingDays ? readingPace(readingDays, today, period, m) : null)
  const pace = paceOf(metric)
  // The line keeps its place while another kind of goal is looked at that has none.
  const hasPace = pace !== null || paceOf('Chapters') !== null

  const [openId, setOpenId] = useState<number | null>(null)
  const goals = summary.data?.goals ?? []
  const lastOpen = useRef<ReadingGoal | null>(null)
  const openGoal = goals.find((goal) => goal.id === openId)
  if (openGoal) lastOpen.current = openGoal

  return (
    <>
      <SettingsRowsDrill
        page={pages.page}
        depth={pages.depth}
        onTarget={pages.reset}
        // With a goal half made, a link to the card goes to that.
        targetPages={inGroup && typed ? { progress: 'goal' } : undefined}
        onTargetPage={pages.open}
      >
        {pages.page === 'main' && (
          <>
            <div className="goal-cells" style={{ '--cells': Math.min(4, goals.length + 1) } as CSSProperties}>
              {goals.map((goal) => (
                <GoalCell key={goal.id} goal={goal} off={!tracking.value} onOpen={() => setOpenId(goal.id)} />
              ))}
              {summary.isError && !summary.data ? (
                <div className="goal-cell">
                  <span className="goal-cell-text">
                    <span className="settings-summary-failed">
                      <Trans>Couldn't load your goals</Trans>
                    </span>
                    <Button variant="default" size="xs" onClick={() => void summary.refetch()} loading={summary.isFetching}>
                      <Trans>Retry</Trans>
                    </Button>
                  </span>
                </div>
              ) : (
                <UnstyledButton
                  ref={pages.rowRef('goal')}
                  className="goal-cell goal-cell-add"
                  disabled={!tracking.value}
                  onClick={() => pages.open('goal')}
                >
                  <span className="goal-add" aria-hidden>
                    <IconPlus size={20} />
                  </span>
                  <span className="goal-cell-text">
                    <span className="goal-cell-name">
                      <Trans>Add a goal</Trans>
                    </span>
                    {!tracking.value ? (
                      <span className="goal-cell-count">
                        <Trans>Needs progress tracking</Trans>
                      </span>
                    ) : (
                      typed && (
                        <span className="save-control-hint">
                          <Trans>Not saved</Trans>
                        </span>
                      )
                    )}
                  </span>
                </UnstyledButton>
              )}
            </div>
            <SettingsRows>
              <SettingRow
                ref={pages.rowRef('settings')}
                icon={IconTrophy}
                label={t`Track progress and achievements`}
                hint={tracking.value ? trackingSummary(settings) : t`Goals, levels and achievements need it.`}
                cue={tracking.cue}
                value={null}
                onOpen={() => pages.open('settings')}
                aside={(props) => (
                  <Switch
                    {...props}
                    checked={tracking.value}
                    onChange={(e) => tracking.change(e.currentTarget.checked)}
                  />
                )}
              />
            </SettingsRows>
          </>
        )}
        {pages.page === 'settings' && (
          <SettingsRowsDrillPage title={<Trans>Progress</Trans>} backRef={pages.backRef} onBack={pages.back}>
            {rows}
          </SettingsRowsDrillPage>
        )}
        {pages.page === 'goal' && (
          <SettingsRowsDrillPage
            title={<Trans>Add a goal</Trans>}
            backRef={pages.backRef}
            onBack={pages.back}
            settingId="progress"
          >
            <SettingsRowsBlock>
              <div className="goal-form-room">
                <div className="goal-form">
                  <SegmentedControl
                    data={periods}
                    value={period}
                    onChange={(v) => setPeriod(v as ReadingGoal['period'])}
                    aria-label={t`Goal period`}
                    disabled={!tracking.value}
                  />
                  <NumberInput
                    value={target}
                    onChange={setTarget}
                    min={1}
                    w={100}
                    aria-label={t`Goal target`}
                    aria-describedby={pace === null ? undefined : paceId}
                    disabled={!tracking.value}
                  />
                  {hasPace && (
                    <p id={paceId} className="goal-pace" aria-live="polite">
                      {pace !== null && paceText(pace, period, metric)}
                    </p>
                  )}
                  <SegmentedControl
                    data={metrics}
                    value={metric}
                    onChange={(v) => setMetric(v as ReadingGoal['metric'])}
                    aria-label={t`Goal metric`}
                    disabled={!tracking.value}
                  />
                  <div className="goal-form-actions">
                    <Button
                      variant="light"
                      disabled={!tracking.value || Number(target) < 1}
                      loading={saveGoal.isPending}
                      onClick={() =>
                        saveGoal.mutate(
                          { period, metric, target: Number(target) },
                          {
                            onSuccess: () => {
                              clearGoal()
                              pages.back()
                            },
                          },
                        )
                      }
                    >
                      <Trans>Set goal</Trans>
                    </Button>
                    {typed && (
                      <Button variant="subtle" color="var(--neutral)" disabled={saveGoal.isPending} onClick={clearGoal}>
                        <Trans>Discard</Trans>
                      </Button>
                    )}
                  </div>
                </div>
              </div>
            </SettingsRowsBlock>
          </SettingsRowsDrillPage>
        )}
      </SettingsRowsDrill>
      <Modal
        opened={openGoal !== undefined}
        onClose={() => setOpenId(null)}
        size={MODAL_SIZE.narrow}
        title={
          <ModalHeading
            title={periods.find((p) => p.value === lastOpen.current?.period)?.label}
            description={metrics.find((m) => m.value === lastOpen.current?.metric)?.label}
          />
        }
      >
        {lastOpen.current && (
          <GoalEditor
            key={lastOpen.current.id}
            goal={lastOpen.current}
            enabled={settings.enabled}
            today={today}
            onClose={() => setOpenId(null)}
          />
        )}
      </Modal>
    </>
  )
}

/** One goal: how far this day, week, month or year is, and the way to change it. */
function GoalCell({ goal, off, onOpen }: { goal: ReadingGoal; off: boolean; onOpen: () => void }) {
  const { t } = useLinguiMacro()
  const renderLabel = useLabel()
  const reached = goal.progress >= goal.target
  const period = renderLabel(GOAL_LABELS[goal.period])
  const read = formatNumber(goal.progress)
  const wanted = metricProgress(goal.metric, goal.target)
  const says = reached ? t`${period}: ${read} of ${wanted}, reached` : t`${period}: ${read} of ${wanted}`
  return (
    <UnstyledButton
      className="goal-cell"
      data-off={off || undefined}
      onClick={onOpen}
      aria-label={off ? t`${says}. Needs progress tracking` : says}
    >
      <span
        className="goal-ring"
        data-reached={reached || undefined}
        style={{ '--part': `${progressLength(goal.progress, goal.target)}%` } as CSSProperties}
        aria-hidden
      >
        {reached ? <IconCheck size={20} /> : <span data-long={read.length > 3 || undefined}>{read}</span>}
      </span>
      <span className="goal-cell-text">
        <span className="goal-cell-name">{period}</span>
        <span className="goal-cell-count tnum">
          {off ? (
            <Trans>Needs progress tracking</Trans>
          ) : (
            <Trans>
              {read} of {wanted}
            </Trans>
          )}
        </span>
      </span>
    </UnstyledButton>
  )
}

/** Only the target changes: the server keeps one goal for each period and kind. */
function GoalEditor({
  goal,
  enabled,
  today,
  onClose,
}: {
  goal: ReadingGoal
  enabled: boolean
  today: string
  onClose: () => void
}) {
  const { t } = useLinguiMacro()
  const periods = usePeriodOptions()
  const saveGoal = useSaveReadingGoal()
  const deleteGoal = useDeleteReadingGoal()
  const [target, setTarget] = useState<number | string>(goal.target)
  const [asking, setAsking] = useState(false)
  const changed = target !== goal.target
  useUnsaved(changed)
  const left = enabled && Number(target) >= 1 ? goalLeft(goal, Number(target), today) : null
  return (
    <Stack
      component="form"
      onSubmit={(e: FormEvent) => {
        e.preventDefault()
        if (!enabled || !changed || Number(target) < 1) return
        saveGoal.mutate({ period: goal.period, metric: goal.metric, target: Number(target) }, { onSuccess: onClose })
      }}
    >
      <NumberInput
        label={t`Goal target`}
        value={target}
        onChange={setTarget}
        min={1}
        disabled={!enabled}
        description={enabled ? left : t`Needs progress tracking.`}
        inputWrapperOrder={['label', 'input', 'description', 'error']}
      />
      <ModalFooter
        status={
          <Button variant="subtle" color="var(--danger)" leftSection={<IconTrash size={16} />} onClick={() => setAsking(true)}>
            <Trans>Remove goal</Trans>
          </Button>
        }
      >
        <Button variant="default" onClick={onClose}>
          <Trans>Cancel</Trans>
        </Button>
        <Button type="submit" loading={saveGoal.isPending} disabled={!enabled || !changed || Number(target) < 1}>
          <Trans>Save</Trans>
        </Button>
      </ModalFooter>
      <ConfirmDialog
        opened={asking}
        onClose={() => setAsking(false)}
        title={<Trans>Remove this reading goal?</Trans>}
        confirmLabel={<Trans>Remove goal</Trans>}
        loading={deleteGoal.isPending}
        onConfirm={() =>
          deleteGoal.mutate(goal.id, {
            onSuccess: () => {
              setAsking(false)
              onClose()
            },
          })
        }
      >
        <Stack gap="xs">
          <Text size="sm" fw={600}>
            {periods.find((p) => p.value === goal.period)?.label}: {goalAmount(goal)}
          </Text>
          <Text size="sm">
            <Trans>Your reading history is not affected. You can set a new goal at any time.</Trans>
          </Text>
        </Stack>
      </ConfirmDialog>
    </Stack>
  )
}

/** The settings that save at once. Their own mutation: the one above fills in the time zone by itself and still answers with a toast. */
function useProgressRows(settings: ProgressSettings) {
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

  const rows = (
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
  return { rows, tracking: enabled }
}

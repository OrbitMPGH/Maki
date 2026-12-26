import { EmptyState } from '../../components/ui/EmptyState'
import { Note } from '../../components/ui/Note'
import { errorText } from '../../api/errorText'
import { useEffect, useReducer, useRef, useState } from 'react'
import { ApiError } from '../../api/client'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { plural, t as now } from '@lingui/core/macro'
import { ActionIcon, Button, Checkbox, Group, MultiSelect, SegmentedControl, Stack, Switch, Text, TextInput } from '@mantine/core'
import {
  IconAdjustments,
  IconAlertTriangle,
  IconBook,
  IconBooks,
  IconCalendar,
  IconCircleCheck,
  IconClock,
  IconCompass,
  IconDownload,
  IconEyeOff,
  IconFolderSearch,
  IconGauge,
  IconLanguage,
  IconLightning,
  IconListCheck,
  IconMoon,
  IconPlus,
  IconRefresh,
  IconRoute,
  IconRuler,
  IconSearch,
  IconShield,
  IconSortAscending,
  IconSortAscendingNumbers,
  IconTrash,
  IconTrophy,
  IconUsers,
  IconX,
} from '../../lib/icons'
import { SettingsRowsDrill, SettingsRowsDrillPage } from '../../components/settings/SettingsRowsDrill'
import { useDrillPages } from '../../components/ui/DrillPanel'
import { formatHour, formatList, formatNumber } from '../../format'
import { notifications } from '../../lib/toast'
import { SettingsSection } from './SettingsSection'
import { PriorityList } from '../../components/PriorityList'
import { baseLanguage } from '../../sourceIcons'
import { SourceTiles } from './SourceTiles'
import { SettingsSummary } from './SettingsGroup'
import type { WizardRequest } from './ManageSourcesModal'
import { LazyOverlay } from '../../components/LazyOverlay'
import { retryableLazy } from '../../lib/retryableLazy'
import { Link, useSearchParams } from 'react-router-dom'
import {
  useUpgradeProfiles,
  useRunUpgradeScan,
  useSaveUpgradeSettings,
  useUpgradeSettings,
  type UpgradeSettings,
} from '../../api/upgrades'
import { savedToast, useSliceSync } from './sharedRecord'
import {
  useConnectionSettings,
  useDownloadClientKinds,
  useDownloadSettings,
  useIndexerList,
  useIndexerOptions,
  useIndexerSettings,
  useReadFileCleanupSettings,
  useSaveDownloadSettings,
  useSaveIndexerOptions,
  useSaveReadFileCleanupSettings,
  useSaveSourceLanguages,
  useSaveSourceProxy,
  useSourceProxy,
  useTestSourceProxy,
  type SourceOrderMode,
  useSourceLanguages,
  useSourcePriority,
  useSources,
} from '../../api/hooks'
import { ConnectionSettingsCard } from '../../components/ConnectionSettingsCard'
import { ConnectionStatus, ConnectionTestDetail, ConnectionTestFoot } from '../../components/ConnectionSettingsCardStatus'
import { IndexerFieldRow } from '../../components/settings/IndexerForm'
import { FieldAction } from '../../components/settings/FieldAction'
import { indexerBackendName, useIndexerForm } from '../../components/settings/useIndexerForm'
import { useDownloadClientFields } from '../../components/settings/downloadClientFields'
import { TorrentLifecycleFields } from '../../components/settings/TorrentLifecycleFields'
import { NewSettingPill } from '../../components/settings/NewSettingPill'
import { useInFold, useInPlace } from '../../components/settings/serviceRows'
import { saveCueSays } from '../../components/settings/SaveCue'
import { SettingRow } from '../../components/settings/SettingRow'
import { SettingSelect, SettingStepper, STEPPER_SETTLE_MS } from '../../components/settings/SettingControls'
import { SettingsRows, SettingsRowsBlock } from '../../components/settings/SettingsRow'
import { useInstantSave } from '../../components/settings/useInstantSave'
import { useWaitingFields } from '../../components/settings/useWaitingFields'
import { volumeWaits, type VolumeWait } from '../../components/settings/volumeWaits'
import { Callout } from '../../components/ui/Callout'
import { StatusDot } from '../../components/ui/StatusDot'
import { useNewControlMark } from './newSettings'
import { useTorrentLifecycleForm } from '../../components/settings/useTorrentLifecycleForm'
import { SettingsNumberInput } from '../../components/settings/SettingsNumberInput'
import { SettingsHelp } from '../../components/settings/SettingsHelp'
import { languageName } from '../../api/titles'
import { Tooltip } from '../../components/ui/Tooltip'

const LazyManageSourcesModal = retryableLazy(() =>
  import('./ManageSourcesModal').then((m) => ({ default: m.ManageSourcesModal })),
)

/** One field of a settings record on a row that saves it at once. */
function useRecordRow<T extends object, K extends keyof T>(
  record: T | undefined,
  key: K,
  fallback: T[K],
  save: (patch: Partial<T>) => Promise<unknown>,
) {
  return useInstantSave<T[K]>({
    value: record ? record[key] : fallback,
    save: (value) => save({ [key]: value } as unknown as Partial<T>),
  })
}

export function SourceLanguageSection() {
  const { t } = useLingui()
  const query = useSourceLanguages()
  const { data: languages } = query
  const { mutateAsync } = useSaveSourceLanguages({ atOnce: true })
  const { value, change, cue } = useInstantSave({
    value: { order: languages?.order ?? [], disabled: languages?.disabled ?? [] },
    save: mutateAsync,
    settleMs: STEPPER_SETTLE_MS,
  })
  const { order, disabled } = value
  // Adding or removing a language unmounts the button that did it, so focus moves to the
  // language's other button: its remove button once added, its add button once removed.
  const listRef = useRef<HTMLDivElement>(null)
  const refocus = useRef<string | null>(null)
  useEffect(() => {
    const target = refocus.current
    if (!target) return
    refocus.current = null
    listRef.current?.querySelector<HTMLElement>(target)?.focus()
  })

  const noneEnabled = languages !== undefined && order.every((c) => disabled.includes(c))

  return (
    <SettingsSection
      id="languages"
      title={<Trans>Languages</Trans>}
      description={<Trans>Most preferred first.</Trans>}
      cue={cue}
      icon={IconLanguage}
      summary={
        <SettingsSummary query={query}>
          {() => {
            const names = query
              .data!.order.filter((code) => !query.data!.disabled.includes(code))
              .map((code) => languageName(code) ?? code)
            const more = names.length - 3
            return formatList(
              more > 0 ? [...names.slice(0, 3), plural(more, { one: '# more', other: '# more' })] : names,
            )
          }}
        </SettingsSummary>
      }
    >
      {languages && (
        <Stack gap="sm" ref={listRef}>
          <PriorityList
            dense
            items={order.filter((code) => !disabled.includes(code))}
            disabled={[]}
            onChange={(enabled) =>
              change({ order: [...enabled, ...order.filter((code) => disabled.includes(code))], disabled })
            }
            renderLabel={(code) => languageName(code) ?? code}
            toggleLabel={(code) => {
              const name = languageName(code) ?? code
              return t`Enable ${name}`
            }}
            renderAction={(code, name) => {
              const removeLabel = t`Remove ${name}`
              return (
                <ActionIcon
                  variant="subtle"
                  color="var(--neutral)"
                  aria-label={removeLabel}
                  disabled={order.filter((c) => !disabled.includes(c)).length <= 1}
                  data-language-remove={code}
                  onClick={() => {
                    refocus.current = `[data-language-add="${code}"]`
                    change({ order, disabled: [...disabled, code] })
                  }}
                  draggable={false}
                >
                  <IconX size={16} />
                </ActionIcon>
              )
            }}
          />
          {disabled.length > 0 && (
            <Stack gap="xs">
              <Text size="sm" c="var(--ink-3)">
                <Trans>Add a language</Trans>
              </Text>
              <Group gap="xs">
                {order
                  .filter((code) => disabled.includes(code))
                  .map((code) => {
                    const name = languageName(code) ?? code
                    return (
                      <Button
                        key={code}
                        variant="default"
                        size="xs"
                        leftSection={<IconPlus size={16} />}
                        data-language-add={code}
                        aria-label={t`Add ${name}`}
                        onClick={() => {
                          refocus.current = `[data-language-remove="${code}"]`
                          // An added language goes last among the ones that are on, where the eye expects it.
                          const enabled = order.filter((c) => !disabled.includes(c))
                          const rest = order.filter((c) => disabled.includes(c) && c !== code)
                          change({ order: [...enabled, code, ...rest], disabled: disabled.filter((c) => c !== code) })
                        }}
                      >
                        {name}
                      </Button>
                    )
                  })}
              </Group>
            </Stack>
          )}
        </Stack>
      )}
      {noneEnabled && (
        <Note tone="danger" mt>
          <Trans>At least one language must stay enabled.</Trans>
        </Note>
      )}
    </SettingsSection>
  )
}

// The server accepts 0 (no limit) or 10 to 1440, so 1 to 9 snaps up to 10.
const MIN_ITEM_TIMEOUT_MINUTES = 10
const clampItemTimeout = (minutes: number) =>
  minutes > 0 && minutes < MIN_ITEM_TIMEOUT_MINUTES ? MIN_ITEM_TIMEOUT_MINUTES : minutes

type SourcePage = 'main' | 'volumes'
const SOURCE_PARENTS: Record<SourcePage, SourcePage> = { main: 'main', volumes: 'main' }

export function SourcePrioritySection() {
  const { t } = useLingui()
  const sourcesQuery = useSources(true, true)
  const { data: sources } = sourcesQuery
  const { data: priority } = useSourcePriority()
  const pages = useDrillPages<SourcePage>('main', SOURCE_PARENTS)
  const volumesMark = useNewControlMark('volume-first', 'volume-substitution')
  const [managing, setManaging] = useState(false)
  const [managed, setManaged] = useState<string | null>(null)
  const [wizard, setWizard] = useState<WizardRequest | null>(null)
  // `sources=manage` opens Manage sources and `sources=edit:custom-{id}` that source's wizard on
  // top, for the health page and other links. The parameter is dropped once read, so closing the
  // modal doesn't reopen it.
  const [searchParams, setSearchParams] = useSearchParams()
  const sourcesParam = searchParams.get('sources')
  useEffect(() => {
    if (!sourcesParam) return
    const edit = /^edit:custom-(.+)$/.exec(sourcesParam)
    if (sourcesParam === 'manage' || edit) {
      setManaged(null)
      setWizard(edit ? { editId: edit[1] } : null)
      setManaging(true)
    }
    setSearchParams((params) => {
      params.delete('sources')
      return params
    }, { replace: true })
  }, [sourcesParam, setSearchParams])
  const { data: settings } = useDownloadSettings()
  const { mutateAsync } = useSaveDownloadSettings({ atOnce: true })
  const sourceOrder = useRecordRow(settings, 'sourceOrder', 'manual', mutateAsync)
  const scoutOnMatch = useRecordRow(settings, 'scoutOnMatch', false, mutateAsync)
  const sourceDiscovery = useRecordRow(settings, 'sourceDiscovery', true, mutateAsync)
  const volumeFirst = useRecordRow(settings, 'volumeFirst', false, mutateAsync)
  const volumeSubstitution = useRecordRow(settings, 'volumeSubstitution', false, mutateAsync)

  const byName = new Map((sources ?? []).map((s) => [s.name, s]))
  const enabled = priority
    ? priority.order.filter((name) => !priority.disabled.includes(name))
    : (sources ?? []).filter((s) => s.enabled).map((s) => s.name)
  const languageCount = new Set(
    enabled.flatMap((name) => (byName.get(name)?.supportedLanguages ?? []).map(baseLanguage)),
  ).size
  const manage = (source: string | null) => {
    setManaged(source)
    setManaging(true)
  }
  const wholeVolumes = !settings
    ? undefined
    : settings.volumeFirst && settings.volumeSubstitution
      ? t`Releases first, and instead of chapters`
      : settings.volumeFirst
        ? t`Releases first`
        : settings.volumeSubstitution
          ? t`Instead of chapters`
          : t`Only when you ask`

  return (
    <SettingsSection
      id="sources"
      title={<Trans>Sources</Trans>}
      actions={
        <Button size="xs" variant="light" leftSection={<IconAdjustments size={16} />} onClick={() => manage(null)}>
          <Trans>Manage sources</Trans>
        </Button>
      }
      panelProps={{ p: 0 }}
    >
      <SettingsRowsDrill
        page={pages.page}
        depth={pages.depth}
        targets={['source-discovery']}
        onTarget={pages.reset}
        targetPages={{ 'volume-first': 'volumes', 'volume-substitution': 'volumes' }}
        onTargetPage={pages.open}
      >
        {pages.page === 'main' && (
          <>
            <SourceTiles
              query={sourcesQuery}
              enabled={enabled}
              ranked={sourceOrder.value === 'manual'}
              onOpen={manage}
              languages={languageCount}
            />
            <SettingsRows>
              <SettingRow
                icon={IconSortAscending}
                label={t`Pick a source by`}
                hint={
                  enabled.includes('madokami')
                    ? t`Madokami's digital chapters go first unless another source measures better, except on a series set to manual priority.`
                    : undefined
                }
                cue={sourceOrder.cue}
                disabled={!settings}
                control={
                  <SegmentedControl
                    data={[
                      { value: 'manual', label: t`Your priority order` },
                      { value: 'quality', label: t`Best measured quality` },
                    ]}
                    value={sourceOrder.value}
                    onChange={(value) => sourceOrder.change(value as SourceOrderMode)}
                  />
                }
              />
              <SettingRow
                icon={IconRuler}
                label={t`Measure sources when a series is added`}
                hint={t`Samples a few pages from every linked source.`}
                cue={scoutOnMatch.cue}
                disabled={!settings}
                control={<Switch checked={scoutOnMatch.value} onChange={(e) => scoutOnMatch.change(e.currentTarget.checked)} />}
              />
              <SettingRow
                settingId="source-discovery"
                icon={IconCompass}
                label={t`Look for new sources`}
                hint={t`Every half hour, searches a few series on each site for sources they are not linked to yet.`}
                cue={sourceDiscovery.cue}
                disabled={!settings}
                control={
                  <Switch checked={sourceDiscovery.value} onChange={(e) => sourceDiscovery.change(e.currentTarget.checked)} />
                }
              />
              <div className="settings-rows-group" {...volumesMark}>
                <SettingRow
                  ref={pages.rowRef('volumes')}
                  icon={IconBooks}
                  label={
                    <>
                      {t`Whole volumes`}
                      <NewSettingPill id="volume-first" />
                    </>
                  }
                  disabled={!settings}
                  value={wholeVolumes}
                  onOpen={() => pages.open('volumes')}
                />
              </div>
            </SettingsRows>
          </>
        )}
        {pages.page === 'volumes' && (
          <SettingsRowsDrillPage title={<Trans>Whole volumes</Trans>} backRef={pages.backRef} onBack={pages.back}>
            <SettingsRows>
              <SettingRow
                settingId="volume-first"
                icon={IconBooks}
                label={t`Look for volume releases first`}
                hint={t`Before downloading from sources, a new series looks for a volume release. While it waits for approval (up to 48 hours) or downloads (up to 72 hours), sources skip the chapters it covers. Needs Prowlarr or Jackett, or a linked source that hosts volumes, and a quality profile that upgrades to volumes. Downloads you start yourself are never held.`}
                cue={volumeFirst.cue}
                disabled={!settings}
                control={<Switch checked={volumeFirst.value} onChange={(e) => volumeFirst.change(e.currentTarget.checked)} />}
              />
              <SettingRow
                settingId="volume-substitution"
                icon={IconBook}
                label={t`Download a volume instead of its chapters`}
                hint={t`Used when a linked source such as Madokami has a better copy as a volume. It may bring more chapters than you asked for. Series set to manual priority are left out.`}
                cue={volumeSubstitution.cue}
                disabled={!settings}
                control={
                  <Switch
                    checked={volumeSubstitution.value}
                    onChange={(e) => volumeSubstitution.change(e.currentTarget.checked)}
                  />
                }
              />
            </SettingsRows>
          </SettingsRowsDrillPage>
        )}
      </SettingsRowsDrill>
      <LazyOverlay
        open={managing}
        onFailed={() => {
          LazyManageSourcesModal.reset()
          setManaging(false)
          setWizard(null)
        }}
      >
        {(committed) => (
          <LazyManageSourcesModal
            opened={managing && committed}
            onClose={() => {
              setManaging(false)
              setWizard(null)
            }}
            wizard={wizard}
            initialSource={managed}
          />
        )}
      </LazyOverlay>
    </SettingsSection>
  )
}

type QueuePage = 'main' | 'speed' | 'auto' | 'smart'
const QUEUE_PARENTS: Record<QueuePage, QueuePage> = { main: 'main', speed: 'main', auto: 'main', smart: 'main' }

/** The server's range refusals, by the page that holds the field. */
type QueueField =
  | 'itemTimeoutMinutes'
  | 'bulkHoldThreshold'
  | 'strayChapterLimit'
  | 'smartDownloadChaptersLeft'
  | 'smartDownloadChapters'

/** Each range code the server refuses a queue save with: the field it belongs to and the page that edits it. */
const QUEUE_RANGE_ERRORS: Record<string, { page: QueuePage; field: QueueField }> = {
  'error.settings.downloadTimeoutRange': { page: 'speed', field: 'itemTimeoutMinutes' },
  'error.settings.bulkHoldRange': { page: 'auto', field: 'bulkHoldThreshold' },
  'error.settings.strayChapterRange': { page: 'auto', field: 'strayChapterLimit' },
  'error.settings.smartChaptersLeftRange': { page: 'smart', field: 'smartDownloadChaptersLeft' },
  'error.settings.smartChaptersRange': { page: 'smart', field: 'smartDownloadChapters' },
}

export function DownloadQueueSection() {
  const { t } = useLingui()
  const { data: settings } = useDownloadSettings()
  const save = useSaveDownloadSettings({ silent: true })
  const { mutateAsync } = useSaveDownloadSettings({ atOnce: true })
  const strayMark = useNewControlMark('stray-chapters')
  const pages = useDrillPages<QueuePage>('main', QUEUE_PARENTS)

  const adaptiveRefresh = useRecordRow(settings, 'adaptiveRefresh', true, mutateAsync)
  const concurrentChapters = useInstantSave({
    value: settings?.concurrentChapters ?? 2,
    save: (count) => mutateAsync({ concurrentChapters: count }),
    settleMs: STEPPER_SETTLE_MS,
  })
  // One number on screen, two fields on the wire: 0 means retry is off, and turning it off keeps the
  // stored cap so switching it back on doesn't forget what it was.
  const retries = useInstantSave({
    value: settings ? (settings.retryEnabled ? settings.retryMaxAttempts : 0) : 5,
    save: (count) => mutateAsync({ retryEnabled: count > 0, ...(count > 0 && { retryMaxAttempts: count }) }),
    settleMs: STEPPER_SETTLE_MS,
  })

  const fields = useWaitingFields<Record<QueueField, number>>(
    settings,
    {
      itemTimeoutMinutes: 120,
      bulkHoldThreshold: 5,
      strayChapterLimit: 20,
      smartDownloadChaptersLeft: 5,
      smartDownloadChapters: 10,
    },
    {
      itemTimeoutMinutes: t`Time limit per chapter`,
      bulkHoldThreshold: t`Auto-queue limit`,
      strayChapterLimit: t`Stray chapter limit`,
      smartDownloadChaptersLeft: t`Fetch more when unread chapters drop to`,
      smartDownloadChapters: t`Chapters to fetch each time`,
    },
  )
  const { values } = fields
  // The reason shows on its field while the field still holds the value the server refused.
  const fieldError = (code: string) => {
    const { field } = QUEUE_RANGE_ERRORS[code]
    return save.error instanceof ApiError && save.error.code === code && save.variables?.[field] === values[field]
      ? save.error.message
      : undefined
  }
  /** What the field is about, or why the server refused what it holds. */
  const fieldHint = (code: string, hint?: string) => {
    const error = fieldError(code)
    return error ? <span className="setting-field-error">{error}</span> : hint
  }

  // The rows say what is stored, not what is being typed on their pages.
  const speedText = () => {
    const { concurrentChapters: atOnce, retryEnabled, retryMaxAttempts, itemTimeoutMinutes } = settings!
    const chapters = plural(atOnce, { one: '# chapter at once', other: '# chapters at once' })
    const attempts = retryEnabled
      ? plural(retryMaxAttempts, { one: 'up to # attempt', other: 'up to # attempts' })
      : t`no retries`
    const limit =
      itemTimeoutMinutes === 0 ? t`no time limit` : plural(itemTimeoutMinutes, { one: '# minute each', other: '# minutes each' })
    return t`${chapters}, ${attempts}, ${limit}`
  }
  const autoText = () => {
    const { bulkHoldThreshold, strayChapterLimit } = settings!
    const queued =
      bulkHoldThreshold === 0
        ? t`Every new chapter`
        : plural(bulkHoldThreshold, { one: 'Up to # new chapter', other: 'Up to # new chapters' })
    const left =
      strayChapterLimit === 0
        ? t`no jump left out`
        : plural(strayChapterLimit, { one: 'jumps over # left out', other: 'jumps over # left out' })
    return t`${queued}, ${left}`
  }
  const smartText = () => {
    const unreadLeft = formatNumber(settings!.smartDownloadChaptersLeft)
    return plural(settings!.smartDownloadChapters, {
      one: `Fetch # chapter at ${unreadLeft} unread`,
      other: `Fetch # chapters at ${unreadLeft} unread`,
    })
  }

  return (
    <SettingsSection
      id="downloads"
      title={<Trans>Download queue</Trans>}
      dirty={fields.unsaved.length > 0}
      unsaved={fields.unsaved}
      saving={save.isPending}
      saveError={save.error}
      savedAt={save.isSuccess ? save.submittedAt : 0}
      onDiscard={() => {
        save.reset()
        fields.discard()
      }}
      onSave={() => {
        const sent = { ...fields.changes }
        if (sent.itemTimeoutMinutes !== undefined) sent.itemTimeoutMinutes = clampItemTimeout(sent.itemTimeoutMinutes)
        fields.set(sent)
        save.mutate(sent, {
          onSuccess: () => fields.saved(sent),
          onError: (error) => {
            const page = error instanceof ApiError && error.code ? QUEUE_RANGE_ERRORS[error.code]?.page : undefined
            if (page && page !== pages.page) pages.open(page)
          },
        })
      }}
      panelProps={{ p: 0 }}
    >
      <SettingsRowsDrill
        page={pages.page}
        depth={pages.depth}
        targetPages={{ 'stray-chapters': 'auto', 'smart-download': 'smart' }}
        onTargetPage={pages.open}
      >
        {pages.page === 'main' && (
          <SettingsRows>
            <SettingRow
              ref={pages.rowRef('speed')}
              icon={IconGauge}
              label={t`Speed and retries`}
              disabled={!settings}
              value={settings && speedText()}
              onOpen={() => pages.open('speed')}
            />
            <div className="settings-rows-group" {...strayMark}>
              <SettingRow
                ref={pages.rowRef('auto')}
                icon={IconListCheck}
                label={
                  <>
                    {t`What is queued by itself`}
                    <NewSettingPill id="stray-chapters" />
                  </>
                }
                disabled={!settings}
                value={settings && autoText()}
                onOpen={() => pages.open('auto')}
              />
            </div>
            <SettingRow
              ref={pages.rowRef('smart')}
              settingId="smart-download"
              icon={IconLightning}
              label={t`Smart download`}
              disabled={!settings}
              value={settings && smartText()}
              onOpen={() => pages.open('smart')}
            />
          </SettingsRows>
        )}
        {pages.page === 'speed' && (
          <SettingsRowsDrillPage title={<Trans>Speed and retries</Trans>} backRef={pages.backRef} onBack={pages.back}>
            <SettingsRows>
              <SettingRow
                icon={IconDownload}
                label={t`Chapters at once`}
                cue={concurrentChapters.cue}
                disabled={!settings}
                control={
                  <SettingStepper
                    min={1}
                    max={8}
                    value={concurrentChapters.value}
                    onChange={concurrentChapters.change}
                    format={formatNumber}
                  />
                }
              />
              <SettingRow
                icon={IconRefresh}
                label={t`Retries`}
                cue={retries.cue}
                disabled={!settings}
                control={
                  <SettingStepper
                    min={0}
                    max={20}
                    value={retries.value}
                    onChange={retries.change}
                    format={(count) => (count === 0 ? t`Off` : formatNumber(count))}
                  />
                }
              />
              <SettingRow
                icon={IconClock}
                label={t`Time limit per chapter`}
                hint={fieldHint('error.settings.downloadTimeoutRange', t`In minutes. 0 means no limit.`)}
                disabled={!settings}
                control={
                  <SettingsNumberInput
                    min={0}
                    max={1440}
                    value={values.itemTimeoutMinutes}
                    onChange={(next) => fields.set({ itemTimeoutMinutes: next })}
                    settle={clampItemTimeout}
                    error={Boolean(fieldError('error.settings.downloadTimeoutRange'))}
                  />
                }
              />
            </SettingsRows>
          </SettingsRowsDrillPage>
        )}
        {pages.page === 'auto' && (
          <SettingsRowsDrillPage title={<Trans>What is queued by itself</Trans>} backRef={pages.backRef} onBack={pages.back}>
            <SettingsRows>
              <SettingRow
                icon={IconListCheck}
                label={t`Auto-queue limit`}
                hint={fieldHint(
                  'error.settings.bulkHoldRange',
                  t`The most new chapters queued at once. Bigger batches stay wanted for you to download by hand. 0 means always queue.`,
                )}
                disabled={!settings}
                control={
                  <SettingsNumberInput
                    min={0}
                    max={1000}
                    value={values.bulkHoldThreshold}
                    onChange={(next) => fields.set({ bulkHoldThreshold: next })}
                    error={Boolean(fieldError('error.settings.bulkHoldRange'))}
                  />
                }
              />
              <SettingRow
                settingId="stray-chapters"
                icon={IconSortAscendingNumbers}
                label={t`Stray chapter limit`}
                hint={fieldHint(
                  'error.settings.strayChapterRange',
                  t`Leaves out a chapter whose number jumps more than this past the series' total and the chapter before it, like chapter 9000 of a 52-chapter series. Set it to 0 to keep every chapter.`,
                )}
                disabled={!settings}
                control={
                  <SettingsNumberInput
                    min={0}
                    max={1000}
                    value={values.strayChapterLimit}
                    onChange={(next) => fields.set({ strayChapterLimit: next })}
                    error={Boolean(fieldError('error.settings.strayChapterRange'))}
                  />
                }
              />
              <SettingRow
                icon={IconMoon}
                label={t`Check quiet series less often`}
                cue={adaptiveRefresh.cue}
                disabled={!settings}
                control={
                  <Switch checked={adaptiveRefresh.value} onChange={(e) => adaptiveRefresh.change(e.currentTarget.checked)} />
                }
              />
            </SettingsRows>
          </SettingsRowsDrillPage>
        )}
        {pages.page === 'smart' && (
          <SettingsRowsDrillPage
            title={<Trans>Smart download</Trans>}
            backRef={pages.backRef}
            onBack={pages.back}
            settingId="smart-download"
          >
            <SettingsRowsBlock>
              <SettingsHelp>
                <Trans>Turned on per series in its monitoring options.</Trans>
              </SettingsHelp>
            </SettingsRowsBlock>
            <SettingsRows>
              <SettingRow
                label={t`Fetch more when unread chapters drop to`}
                hint={fieldHint('error.settings.smartChaptersLeftRange')}
                disabled={!settings}
                control={
                  <SettingsNumberInput
                    min={1}
                    max={10}
                    value={values.smartDownloadChaptersLeft}
                    onChange={(next) => fields.set({ smartDownloadChaptersLeft: next })}
                    error={Boolean(fieldError('error.settings.smartChaptersLeftRange'))}
                  />
                }
              />
              <SettingRow
                label={t`Chapters to fetch each time`}
                hint={fieldHint('error.settings.smartChaptersRange')}
                disabled={!settings}
                control={
                  <SettingsNumberInput
                    min={1}
                    max={20}
                    value={values.smartDownloadChapters}
                    onChange={(next) => fields.set({ smartDownloadChapters: next })}
                    error={Boolean(fieldError('error.settings.smartChaptersRange'))}
                  />
                }
              />
            </SettingsRows>
          </SettingsRowsDrillPage>
        )}
      </SettingsRowsDrill>
    </SettingsSection>
  )
}

export function ReadFileCleanupSection() {
  const { t } = useLingui()
  const query = useReadFileCleanupSettings()
  const { data: settings } = query
  const save = useSaveReadFileCleanupSettings({ silent: true })
  const { mutateAsync } = useSaveReadFileCleanupSettings({ atOnce: true })
  const keepLast = useRecordRow(settings, 'keepLast', true, mutateAsync)
  // Turning it on deletes files, so that switch waits for Save as the days do.
  const fields = useWaitingFields<{ enabled: boolean; days: number }>(
    settings,
    { enabled: false, days: 7 },
    { enabled: t`Delete read chapters for every series`, days: t`Days after reading` },
  )
  const { values } = fields

  return (
    <SettingsSection
      id="read-cleanup"
      title={<Trans>Clean up read chapters</Trans>}
      description={<Trans>Deletes a chapter's file once everyone has read it. The chapter and its history stay.</Trans>}
      icon={IconTrash}
      summary={
        <SettingsSummary query={query}>
          {() =>
            query.data!.enabled
              ? plural(query.data!.days, { one: '# day after reading', other: '# days after reading' })
              : t`Off`
          }
        </SettingsSummary>
      }
      dirty={fields.unsaved.length > 0}
      unsaved={fields.unsaved}
      saving={save.isPending}
      saveError={save.error}
      savedAt={save.isSuccess ? save.submittedAt : 0}
      onDiscard={() => {
        save.reset()
        fields.discard()
      }}
      onSave={() => {
        const sent = fields.changes
        save.mutate(sent, { onSuccess: () => fields.saved(sent) })
      }}
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <SettingRow
          icon={IconTrash}
          label={t`Delete read chapters for every series`}
          disabled={!settings}
          control={<Switch checked={values.enabled} onChange={(e) => fields.set({ enabled: e.currentTarget.checked })} />}
        />
        <SettingRow
          icon={IconClock}
          label={t`Days after reading`}
          disabled={!settings}
          control={
            <SettingsNumberInput min={1} max={365} value={values.days} onChange={(days) => fields.set({ days })} />
          }
        />
        <SettingRow
          icon={IconBook}
          label={t`Keep each reader's last read chapter`}
          cue={keepLast.cue}
          disabled={!settings}
          control={<Switch checked={keepLast.value} onChange={(e) => keepLast.change(e.currentTarget.checked)} />}
        />
      </SettingsRows>
    </SettingsSection>
  )
}

export function FlareSolverrCard() {
  const { t } = useLingui()
  const inFold = useInFold()
  const { data: sources } = useSources()
  const about = t`Gets past Cloudflare for the sources that need it.`
  const needing = sources?.filter((s) => s.enabled && s.needsFlareSolverr).length
  return (
    <ConnectionSettingsCard
      name="flaresolverr"
      title="FlareSolverr"
      description={inFold ? undefined : about}
      icon={IconShield}
      hint={
        needing === undefined
          ? about
          : needing === 0
            ? t`None of your sources needs it.`
            : plural(needing, {
                one: 'Lets # of your sources through Cloudflare.',
                other: 'Lets # of your sources through Cloudflare.',
              })
      }
      unneeded={needing === 0}
      fields={[{ key: 'url', label: t`URL`, placeholder: 'http://localhost:8191' }]}
    />
  )
}

export function MadokamiCard() {
  const { t } = useLingui()
  const inFold = useInFold()
  const { data: sources } = useSources()
  const about = t`The Madokami source signs in with this account.`
  const off = sources !== undefined && !sources.some((s) => s.name === 'madokami' && s.enabled)
  return (
    <ConnectionSettingsCard
      name="madokami"
      title="Madokami"
      description={inFold ? undefined : about}
      icon={IconBook}
      hint={off ? t`Only for the Madokami source, which is off.` : about}
      unneeded={off}
      fields={[
        { key: 'username', label: t`Username` },
        { key: 'password', label: t`Password`, secret: true },
      ]}
    />
  )
}

/** The one proxy chosen sources go through: their browser, FlareSolverr and Maki's own requests alike. */
export function SourceProxyCard() {
  const { t } = useLingui()
  const { data: saved } = useSourceProxy()
  const { data: sources } = useSources()
  const save = useSaveSourceProxy()
  const test = useTestSourceProxy()
  const [url, setUrl] = useState('')
  const [chosen, setChosen] = useState<string[]>([])
  const [discarded, discard] = useReducer((n: number) => n + 1, 0)

  useSliceSync(
    saved,
    (slice) => {
      setUrl(slice.url ?? '')
      setChosen(slice.sources)
    },
    discarded,
  )

  // Suwayomi sources fetch from the Suwayomi server; a proxy for them belongs there.
  const options = (sources ?? [])
    .filter((s) => s.provider !== 'suwayomi')
    .map((s) => ({ value: s.name, label: s.displayName }))
    .sort((a, b) => a.label.localeCompare(b.label))
  const nameOf = (name: string) => options.find((o) => o.value === name)?.label ?? name
  const visible = new Set(options.map((o) => o.value))
  const shown = chosen.filter((name) => visible.has(name))

  const dirty =
    saved !== undefined &&
    (url.trim() !== (saved.url ?? '') ||
      shown.length !== saved.sources.filter((name) => visible.has(name)).length ||
      shown.some((name) => !saved.sources.includes(name)))

  const inFold = useInFold()
  const about = <Trans>Sends the chosen sources through a proxy, for sites that block your connection.</Trans>
  const carried = saved?.sources.filter((name) => visible.has(name)).length ?? 0

  const testSource = shown[0]
  const runTest = () => {
    if (!testSource) return
    const name = nameOf(testSource)
    test.mutate(
      { url: url.trim() || null, source: testSource },
      {
        onSuccess: (result) => {
          if (result.allowsPrivate) {
            notifications.show({
              message: now`The proxy reached ${name}, but it also connects to private addresses. Set it to refuse them.`,
              color: 'var(--warn)',
            })
          } else if (result.allowsPrivate === null) {
            notifications.show({
              message: now`The proxy reached ${name}. Maki could not tell whether it refuses private addresses.`,
              color: 'var(--ok)',
            })
          } else {
            notifications.show({ message: now`The proxy reached ${name}`, color: 'var(--ok)' })
          }
        },
      },
    )
  }

  const testButton = (
    <Tooltip label={t`Pick a source to test against`} disabled={Boolean(testSource)}>
      <span>
        <Button variant="default" loading={test.isPending} disabled={!testSource || !url.trim()} onClick={runTest}>
          <Trans>Test</Trans>
        </Button>
      </span>
    </Tooltip>
  )

  return (
    <SettingsSection
      id="source-proxy"
      title={<Trans>Source proxy</Trans>}
      description={inFold ? undefined : about}
      icon={IconRoute}
      hint={
        saved?.url && carried > 0
          ? plural(carried, { one: '# source goes through it.', other: '# sources go through it.' })
          : saved?.url && sources
            ? t`No source goes through it yet.`
            : about
      }
      status={saved && <ConnectionStatus testKey="sourceproxy" configured={Boolean(saved.url)} />}
      dirty={dirty}
      saving={save.isPending}
      onDiscard={discard}
      onSave={() =>
        save.mutate(
          { url: url.trim() || null, sources: shown },
          { onSuccess: savedToast },
        )
      }
    >
      <Stack gap="sm">
        <Group align="flex-end" wrap="wrap" className="settings-field-row">
          <TextInput
            autoComplete="off"
            label={t`URL`}
            description={t`FlareSolverr must be able to reach this address too.`}
            placeholder="http://192.168.1.20:3128"
            value={url}
            onChange={(e) => setUrl(e.currentTarget.value)}
            style={{ flex: 1, minWidth: 180 }}
          />
          {!inFold && <FieldAction>{testButton}</FieldAction>}
        </Group>
        {!inFold && <ConnectionTestDetail testKey="sourceproxy" mt={0} />}
        <MultiSelect
          label={t`Sources`}
          placeholder={shown.length === 0 ? t`None` : undefined}
          data={options}
          value={shown}
          onChange={setChosen}
          searchable
          clearable
          nothingFoundMessage={t`No matching source`}
        />
      </Stack>
      {inFold && <ConnectionTestFoot testKey="sourceproxy">{testButton}</ConnectionTestFoot>}
    </SettingsSection>
  )
}

export function DownloadClientCard() {
  const { t } = useLingui()
  const fields = useDownloadClientFields()
  const lifecycle = useTorrentLifecycleForm()
  const { data: saved } = useConnectionSettings<{ kind: string | null; url: string | null }>('downloadclient')
  const { data: kinds } = useDownloadClientKinds()
  const client = saved?.url ? kinds?.find((k) => k.kind === saved.kind)?.name : undefined
  return (
    <ConnectionSettingsCard
      name="downloadclient"
      title={t`Download client`}
      icon={IconDownload}
      hint={client ? t`Sends torrents to ${client}.` : t`Downloads the torrents Maki picks.`}
      fields={fields}
      extra={lifecycle.group}
    >
      <TorrentLifecycleFields form={lifecycle} />
    </ConnectionSettingsCard>
  )
}

const BYTES_PER_MB = 1024 * 1024

type UpgradePage = 'main' | 'schedule' | 'trash'
const UPGRADE_PARENTS: Record<UpgradePage, UpgradePage> = { main: 'main', schedule: 'main', trash: 'main' }

/** No default profile, as a choice in a list, whose values are text. */
const NO_PROFILE = 'none'

export function UpgradeScanSection() {
  const { t } = useLingui()
  const { data: settings } = useUpgradeSettings()
  const { data: profiles } = useUpgradeProfiles()
  const save = useSaveUpgradeSettings({ silent: true })
  const { mutateAsync } = useSaveUpgradeSettings({ atOnce: true })
  const scan = useRunUpgradeScan()
  const pages = useDrillPages<UpgradePage>('main', UPGRADE_PARENTS)

  const enabled = useRecordRow(settings, 'enabled', false, mutateAsync)
  const defaultProfileId = useRecordRow(settings, 'defaultProfileId', null, mutateAsync)
  const scanIncognito = useRecordRow(settings, 'scanIncognito', true, mutateAsync)
  const unreadOnly = useRecordRow(settings, 'unreadOnly', false, mutateAsync)

  const fields = useWaitingFields<
    Pick<UpgradeSettings, 'scanHour' | 'maxPerDay' | 'maxProbesPerRun' | 'quietPeriodDays' | 'trashRetentionDays'>
  >(
    settings,
    { scanHour: 4, maxPerDay: 25, maxProbesPerRun: 50, quietPeriodDays: 7, trashRetentionDays: 14 },
    {
      scanHour: t`Daily scan hour`,
      maxPerDay: t`Max upgrades per day`,
      maxProbesPerRun: t`Release checks per scan`,
      quietPeriodDays: t`Quiet period`,
      trashRetentionDays: t`Trash retention`,
    },
  )
  const { values } = fields

  const defaultProfile = (profiles ?? []).find((p) => p.id === defaultProfileId.value)
  // As stored: what is being typed shows on its own page.
  const scanTime = formatHour(settings?.scanHour ?? values.scanHour)
  const scannedOrSkipped = [
    { value: 'scan', label: t`Scanned` },
    { value: 'skip', label: t`Skipped` },
  ]
  const runScan = () =>
    scan.mutate(undefined, {
      onSuccess: () => {
        notifications.show({
          message: now`Scan started`,
          color: 'var(--ok)',
        })
      },
      onError: (error) => {
        notifications.show({
          message:
            error instanceof ApiError && error.status === 409 ? now`A scan is already running` : now`Couldn't start the scan`,
          color: 'var(--danger)',
        })
      },
    })

  return (
    <SettingsSection
      id="upgrades"
      title={<Trans>Upgrade scan</Trans>}
      actions={
        <Button size="xs" variant="light" leftSection={<IconSearch size={16} />} loading={scan.isPending} onClick={runScan}>
          <Trans>Scan now</Trans>
        </Button>
      }
      dirty={fields.unsaved.length > 0}
      unsaved={fields.unsaved}
      saving={save.isPending}
      saveError={save.error}
      savedAt={save.isSuccess ? save.submittedAt : 0}
      onDiscard={() => {
        save.reset()
        fields.discard()
      }}
      onSave={() => {
        const sent = fields.changes
        save.mutate(sent, { onSuccess: () => fields.saved(sent) })
      }}
      panelProps={{ p: 0 }}
    >
      <SettingsRowsDrill page={pages.page} depth={pages.depth} targets={['upgrade-unread-only']} onTarget={pages.reset}>
        {pages.page === 'main' && (
          <SettingsRows>
            <SettingRow
              icon={IconCalendar}
              label={t`Run the daily scan`}
              hint={
                settings &&
                (settings.maxPerDay === 0
                  ? t`At ${scanTime}, with no daily cap.`
                  : plural(settings.maxPerDay, {
                      one: `At ${scanTime}, at most # file.`,
                      other: `At ${scanTime}, at most # files.`,
                    }))
              }
              cue={enabled.cue}
              disabled={!settings}
              control={<Switch checked={enabled.value} onChange={(e) => enabled.change(e.currentTarget.checked)} />}
            />
            <SettingRow
              icon={IconTrophy}
              label={t`Default profile`}
              hint={defaultProfile?.description}
              cue={defaultProfileId.cue}
              disabled={!settings || !profiles}
              control={
                <SettingSelect
                  data={[
                    { value: NO_PROFILE, label: t`None` },
                    ...(profiles ?? []).map((p) => ({ value: String(p.id), label: p.name })),
                  ]}
                  value={defaultProfileId.value == null ? NO_PROFILE : String(defaultProfileId.value)}
                  onChange={(value) => defaultProfileId.change(value === NO_PROFILE ? null : Number(value))}
                />
              }
            />
            <SettingRow
              ref={pages.rowRef('schedule')}
              icon={IconClock}
              label={t`Schedule and limits`}
              disabled={!settings}
              value={
                settings &&
                (settings.maxPerDay === 0
                  ? t`${scanTime}, no daily cap`
                  : plural(settings.maxPerDay, {
                    one: `${scanTime}, # upgrade a day`,
                    other: `${scanTime}, # upgrades a day`,
                  }))
              }
              onOpen={() => pages.open('schedule')}
            />
            <SettingRow
              ref={pages.rowRef('trash')}
              icon={IconTrash}
              label={t`Replaced files`}
              disabled={!settings}
              value={
                settings &&
                (settings.trashRetentionDays === 0
                  ? t`Deleted at the next cleanup`
                  : plural(settings.trashRetentionDays, { one: 'Kept # day', other: 'Kept # days' }))
              }
              onOpen={() => pages.open('trash')}
            />
            <SettingRow
              icon={IconEyeOff}
              label={t`Incognito series`}
              hint={t`Skipping leaves out series set to No scrobble or Full incognito.`}
              cue={scanIncognito.cue}
              disabled={!settings}
              control={
                <SettingSelect
                  data={scannedOrSkipped}
                  value={scanIncognito.value ? 'scan' : 'skip'}
                  onChange={(value) => scanIncognito.change(value === 'scan')}
                />
              }
            />
            <SettingRow
              settingId="upgrade-unread-only"
              icon={IconBook}
              label={t`Read chapters`}
              hint={t`Skipping gives no upgrades to a chapter everyone reading the series has finished. Upgrade now still works on it.`}
              cue={unreadOnly.cue}
              disabled={!settings}
              control={
                <SettingSelect
                  data={scannedOrSkipped}
                  value={unreadOnly.value ? 'skip' : 'scan'}
                  onChange={(value) => unreadOnly.change(value === 'skip')}
                />
              }
            />
          </SettingsRows>
        )}
        {pages.page === 'schedule' && (
          <SettingsRowsDrillPage
            title={<Trans>Schedule and limits</Trans>}
            backRef={pages.backRef}
            onBack={pages.back}
          >
            <SettingsRowsBlock>
              <div className="settings-field-grid" data-pairs>
                <SettingsNumberInput
                  label={t`Daily scan hour`}
                  description={t`Server local time, 0 to 23.`}
                  min={0}
                  max={23}
                  value={values.scanHour}
                  onChange={(next) => fields.set({ scanHour: next })}
                />
                <SettingsNumberInput
                  label={t`Max upgrades per day`}
                  description={t`0 means no cap.`}
                  min={0}
                  max={1000}
                  value={values.maxPerDay}
                  onChange={(next) => fields.set({ maxPerDay: next })}
                />
                <SettingsNumberInput
                  label={t`Release checks per scan`}
                  min={1}
                  max={500}
                  value={values.maxProbesPerRun}
                  onChange={(next) => fields.set({ maxProbesPerRun: next })}
                />
                <SettingsNumberInput
                  label={t`Quiet period`}
                  description={t`Days to skip a chapter after it was added or last upgraded.`}
                  min={0}
                  max={365}
                  value={values.quietPeriodDays}
                  onChange={(next) => fields.set({ quietPeriodDays: next })}
                />
              </div>
            </SettingsRowsBlock>
          </SettingsRowsDrillPage>
        )}
        {pages.page === 'trash' && (
          <SettingsRowsDrillPage title={<Trans>Replaced files</Trans>} backRef={pages.backRef} onBack={pages.back}>
            <SettingsRowsBlock>
              <SettingsNumberInput
                label={t`Trash retention`}
                description={t`Days to keep replaced files. 0 deletes them at the next cleanup.`}
                min={0}
                max={365}
                value={values.trashRetentionDays}
                onChange={(next) => fields.set({ trashRetentionDays: next })}
              />
            </SettingsRowsBlock>
          </SettingsRowsDrillPage>
        )}
      </SettingsRowsDrill>
    </SettingsSection>
  )
}

type VolumePage = 'main' | 'seeders' | 'autoGrab' | 'ceiling' | 'limits'
const VOLUME_PARENTS: Record<VolumePage, VolumePage> = {
  main: 'main',
  seeders: 'main',
  autoGrab: 'main',
  ceiling: 'main',
  limits: 'main',
}

export function VolumeReleasesSection() {
  const { t } = useLingui()
  const inPlace = useInPlace()
  const query = useUpgradeSettings()
  const { data: settings } = query
  const { data: indexer } = useIndexerSettings()
  const { data: client } = useConnectionSettings<{ url: string | null }>('downloadclient')
  const save = useSaveUpgradeSettings({ silent: true })
  const { mutateAsync } = useSaveUpgradeSettings({ atOnce: true })
  const seedersMark = useNewControlMark('minimum-seeders')
  const autoApproveMark = useNewControlMark('auto-approve-volumes')
  const pages = useDrillPages<VolumePage>('main', VOLUME_PARENTS)
  const searchRow = useRef<HTMLDivElement>(null)

  const volumeSearch = useRecordRow(settings, 'volumeSearch', true, mutateAsync)
  const missingSearch = useRecordRow(settings, 'missingSearch', true, mutateAsync)
  const autoApprove = useRecordRow(settings, 'autoApprove', false, mutateAsync)

  const fields = useWaitingFields(
    settings && {
      torrentMinSeeders: settings.torrentMinSeeders,
      autoGrabMb: settings.torrentAutoGrabMaxBytes / BYTES_PER_MB,
      autoApproveMb: settings.autoApproveMaxBytes / BYTES_PER_MB,
      volumeMissingTolerance: settings.volumeMissingTolerance,
      volumeSearchesPerRun: settings.volumeSearchesPerRun,
      proposalExpiryDays: settings.proposalExpiryDays,
    },
    {
      torrentMinSeeders: 1,
      autoGrabMb: 500,
      autoApproveMb: 12288,
      volumeMissingTolerance: 3,
      volumeSearchesPerRun: 10,
      proposalExpiryDays: 30,
    },
    {
      torrentMinSeeders: t`Minimum seeders`,
      autoGrabMb: t`Auto-grab size limit`,
      autoApproveMb: t`Automatic approval size limit`,
      volumeMissingTolerance: t`Missing chapters allowed per volume`,
      volumeSearchesPerRun: t`Volume searches per run`,
      proposalExpiryDays: t`Proposal expiry`,
    },
  )
  const { values } = fields
  const autoGrabText = formatNumber(values.autoGrabMb)
  const autoApproveText = formatNumber(values.autoApproveMb)
  const missingText = formatNumber(values.volumeMissingTolerance)
  const perRunText = formatNumber(values.volumeSearchesPerRun)

  const waits = volumeWaits({
    indexer: indexer && Boolean(indexer.url && indexer.apiKey),
    client: client && Boolean(client.url),
    scan: settings?.enabled,
    volumeSearch: settings && volumeSearch.value,
  })
  const searching = settings && (settings.volumeSearch || settings.missingSearch)
  const wait = searching ? waits?.[0] : undefined
  const noVolumeSearch = !settings || (!volumeSearch.value && t`Needs Search for volume releases.`)

  return (
    <SettingsSection
      id="volume-releases"
      title={<Trans>Volume releases</Trans>}
      icon={IconBooks}
      hint={
        wait === 'indexer' ? (
          <Trans>
            Torrents need one.{' '}
            <Link className="service-way" to="/settings?tab=downloads&s=indexer">
              Set up an indexer
            </Link>
          </Trans>
        ) : wait === 'client' ? (
          <Trans>
            Torrents need one.{' '}
            <Link className="service-way" to="/settings?tab=downloads&s=downloadclient">
              Set up a download client
            </Link>
          </Trans>
        ) : (
          t`Finds whole volumes, and chapters no source has, as torrents.`
        )
      }
      summary={
        <SettingsSummary query={query}>
          {() => {
            if (!searching) return t`Off`
            if (wait) {
              return (
                <StatusDot tone="warn">
                  {wait === 'indexer'
                    ? t`Needs an indexer`
                    : wait === 'client'
                      ? t`Needs a download client`
                      : t`Waits for the daily scan`}
                </StatusDot>
              )
            }
            return query.data!.volumeSearch ? t`On` : t`Only for chapters no source has`
          }}
        </SettingsSummary>
      }
      status={
        !inPlace &&
        waits &&
        waits.length > 0 && (
          <StatusDot tone="warn" role="status">
            <Plural value={waits.length} one="Waiting for # thing" other="Waiting for # things" />
          </StatusDot>
        )
      }
      dirty={fields.unsaved.length > 0}
      unsaved={fields.unsaved}
      saving={save.isPending}
      saveError={save.error}
      savedAt={save.isSuccess ? save.submittedAt : 0}
      onDiscard={() => {
        save.reset()
        fields.discard()
      }}
      onSave={() => {
        const sent = fields.changes
        const { autoGrabMb, autoApproveMb, ...rest } = sent
        save.mutate(
          {
            ...rest,
            ...(autoGrabMb !== undefined && { torrentAutoGrabMaxBytes: Math.round(autoGrabMb * BYTES_PER_MB) }),
            ...(autoApproveMb !== undefined && { autoApproveMaxBytes: Math.round(autoApproveMb * BYTES_PER_MB) }),
          },
          { onSuccess: () => fields.saved(sent) },
        )
      }}
      panelProps={{ p: 0 }}
    >
      {waits && <VolumeWaits waits={waits} />}
      <SettingsRowsDrill
        page={pages.page}
        depth={pages.depth}
        targets={['missing-chapter-search', 'minimum-seeders', 'auto-approve-volumes']}
        onTarget={pages.reset}
      >
        {pages.page === 'main' && (
          <SettingsRows>
            {/* The New tab shows this switch beside automatic approval, which needs it. */}
            <div className="settings-rows-group" ref={searchRow} {...autoApproveMark}>
              <SettingRow
                icon={IconSearch}
                label={t`Search for volume releases`}
                cue={volumeSearch.cue}
                disabled={!settings}
                control={
                  <Switch checked={volumeSearch.value} onChange={(e) => volumeSearch.change(e.currentTarget.checked)} />
                }
              />
            </div>
            {settings && (
              <DailyScanRow
                waiting={volumeSearch.value && !settings.enabled}
                on={settings.enabled}
                onTurnOn={() => {
                  void searchRow.current?.querySelector<HTMLElement>('input')?.focus({ preventScroll: true })
                }}
              />
            )}
            <SettingRow
              settingId="missing-chapter-search"
              icon={IconFolderSearch}
              label={t`Search releases for chapters no source has`}
              hint={t`Each series is searched at most once a week, even with the daily scan off.`}
              cue={missingSearch.cue}
              disabled={!settings}
              control={
                <Switch checked={missingSearch.value} onChange={(e) => missingSearch.change(e.currentTarget.checked)} />
              }
            />
            <SettingRow
              ref={pages.rowRef('seeders')}
              settingId="minimum-seeders"
              icon={IconUsers}
              label={t`Minimum seeders`}
              disabled={!settings}
              value={formatNumber(values.torrentMinSeeders)}
              onOpen={() => pages.open('seeders')}
            />
            <SettingRow
              ref={pages.rowRef('autoGrab')}
              icon={IconDownload}
              label={t`Auto-grab size limit`}
              value={t`${autoGrabText} MB`}
              disabled={noVolumeSearch}
              onOpen={() => pages.open('autoGrab')}
            />
            <SettingRow
              settingId="auto-approve-volumes"
              icon={IconCircleCheck}
              label={t`Approve volume releases automatically`}
              hint={t`Anything Maki is unsure about still waits for you.`}
              cue={autoApprove.cue}
              disabled={noVolumeSearch}
              control={
                <Switch checked={autoApprove.value} onChange={(e) => autoApprove.change(e.currentTarget.checked)} />
              }
            />
            <SettingRow
              ref={pages.rowRef('ceiling')}
              icon={IconRuler}
              label={t`Automatic approval size limit`}
              value={t`Up to ${autoApproveText} MB`}
              disabled={noVolumeSearch || (!autoApprove.value && t`Needs automatic approval.`)}
              onOpen={() => pages.open('ceiling')}
            />
            <SettingRow
              ref={pages.rowRef('limits')}
              icon={IconGauge}
              label={t`Search limits`}
              value={plural(values.proposalExpiryDays, {
                one: `${missingText} missing, ${perRunText} a run, proposals kept # day`,
                other: `${missingText} missing, ${perRunText} a run, proposals kept # days`,
              })}
              disabled={noVolumeSearch}
              onOpen={() => pages.open('limits')}
            />
          </SettingsRows>
        )}
        {pages.page === 'seeders' && (
          <SettingsRowsDrillPage
            title={<Trans>Minimum seeders</Trans>}
            backRef={pages.backRef}
            onBack={pages.back}
            {...seedersMark}
          >
            <SettingsRowsBlock>
              <SettingsNumberInput
                label={
                  <>
                    {t`Minimum seeders`}
                    <NewSettingPill id="minimum-seeders" />
                  </>
                }
                description={t`Releases with fewer seeders are never grabbed or approved on their own. You can still grab them from the release search.`}
                min={1}
                max={10000}
                decimalScale={0}
                value={values.torrentMinSeeders}
                onChange={(next) => fields.set({ torrentMinSeeders: next })}
              />
            </SettingsRowsBlock>
          </SettingsRowsDrillPage>
        )}
        {pages.page === 'autoGrab' && (
          <SettingsRowsDrillPage
            title={<Trans>Auto-grab size limit</Trans>}
            backRef={pages.backRef}
            onBack={pages.back}
          >
            <SettingsRowsBlock>
              <SettingsNumberInput
                label={t`Auto-grab size limit`}
                suffix={t` MB`}
                description={t`Larger releases become proposals you approve by hand.`}
                min={0}
                max={102400}
                decimalScale={0}
                value={values.autoGrabMb}
                onChange={(next) => fields.set({ autoGrabMb: next })}
              />
            </SettingsRowsBlock>
          </SettingsRowsDrillPage>
        )}
        {pages.page === 'ceiling' && (
          <SettingsRowsDrillPage
            title={<Trans>Automatic approval size limit</Trans>}
            backRef={pages.backRef}
            onBack={pages.back}
          >
            <SettingsRowsBlock>
              <Stack gap="md">
                <SettingsHelp>
                  <Trans>
                    Grabs a proposed digital release within the size limit on its own when the only reasons to wait are a missing volume range, chapters you don't have, or the auto-grab size. It only replaces files the release is at least as good as, and they go to the trash. Checked on the next daily run or Search now.
                  </Trans>
                </SettingsHelp>
                <SettingsNumberInput
                  label={t`Automatic approval size limit`}
                  suffix={t` MB`}
                  description={t`The 12288 MB default is about 50 digital volumes.`}
                  min={100}
                  max={204800}
                  decimalScale={0}
                  value={values.autoApproveMb}
                  onChange={(next) => fields.set({ autoApproveMb: next })}
                />
              </Stack>
            </SettingsRowsBlock>
          </SettingsRowsDrillPage>
        )}
        {pages.page === 'limits' && (
          <SettingsRowsDrillPage title={<Trans>Search limits</Trans>} backRef={pages.backRef} onBack={pages.back}>
            <SettingsRowsBlock>
              <div className="settings-field-grid" data-pairs>
                <SettingsNumberInput
                  label={t`Missing chapters allowed per volume`}
                  min={0}
                  max={50}
                  value={values.volumeMissingTolerance}
                  onChange={(next) => fields.set({ volumeMissingTolerance: next })}
                />
                <SettingsNumberInput
                  label={t`Volume searches per run`}
                  min={1}
                  max={200}
                  value={values.volumeSearchesPerRun}
                  onChange={(next) => fields.set({ volumeSearchesPerRun: next })}
                />
                <SettingsNumberInput
                  label={t`Proposal expiry`}
                  description={t`Days before a proposal you haven't approved expires.`}
                  min={1}
                  max={365}
                  value={values.proposalExpiryDays}
                  onChange={(next) => fields.set({ proposalExpiryDays: next })}
                />
              </div>
            </SettingsRowsBlock>
          </SettingsRowsDrillPage>
        )}
      </SettingsRowsDrill>
    </SettingsSection>
  )
}

/** What a torrent search still needs. The daily scan has its own row under the one search that waits for it. */
function VolumeWaits({ waits }: { waits: VolumeWait[] }) {
  const missing = [
    waits.includes('indexer') && { id: 'indexer', label: <Trans>No indexer</Trans> },
    waits.includes('client') && { id: 'downloadclient', label: <Trans>No download client</Trans> },
  ].filter((entry) => entry !== false)
  if (missing.length === 0) return null
  return (
    <SettingsRowsBlock>
      <Callout tone="warn">
        <ul className="setting-waits">
          {missing.map(({ id, label }) => (
            <li key={id}>
              <span id={`waits-${id}`}>{label}</span>
              <Button
                component={Link}
                to={`/settings?tab=downloads&s=${id}`}
                size="xs"
                variant="default"
                aria-describedby={`waits-${id}`}
              >
                <Trans>Set up</Trans>
              </Button>
            </li>
          ))}
        </ul>
        <Trans>Linked sources that host volumes, like Madokami, work without them.</Trans>
      </Callout>
    </SettingsRowsBlock>
  )
}

/** Shows while the search for volumes waits for the scan, and stays for the answer once it is turned on here. */
function DailyScanRow({ waiting, on, onTurnOn }: { waiting: boolean; on: boolean; onTurnOn: () => void }) {
  const { t } = useLingui()
  const { mutateAsync } = useSaveUpgradeSettings({ atOnce: true })
  const { value, change, cue } = useInstantSave({ value: on, save: (enabled: boolean) => mutateAsync({ enabled }) })
  if (!waiting && !saveCueSays(cue) && value === on) return null
  return (
    <div className="settings-rows-group setting-wait-row" data-on={value || undefined}>
      <SettingRow
        icon={value ? IconCircleCheck : IconAlertTriangle}
        label={value ? t`The daily scan is on` : t`The daily scan is off`}
        hint={value ? undefined : t`Search for volume releases waits for it.`}
        cue={cue}
        control={(props) => (
          <Button
            {...props}
            aria-labelledby={undefined}
            aria-label={t`Turn on the daily scan`}
            size="xs"
            variant="default"
            disabled={value}
            onClick={() => {
              change(true)
              onTurnOn()
            }}
          >
            <Trans>Turn on</Trans>
          </Button>
        )}
      />
    </div>
  )
}

/** The indexer and category filter of the active backend, which saves through its own endpoint beside the connection. */
function useIndexerOptionsForm() {
  const { data: connection } = useIndexerSettings()
  const backend = connection?.backend
  const { data: options } = useIndexerOptions(backend)
  const save = useSaveIndexerOptions()
  const [selectedIndexers, setSelectedIndexers] = useState<Set<string>>(new Set())
  const [categories, setCategories] = useState<string[]>([])
  const [discarded, discard] = useReducer((n: number) => n + 1, 0)

  useEffect(() => {
    if (options) {
      setSelectedIndexers(new Set((options.indexerIds ?? '').split(',').filter(Boolean)))
      setCategories((options.categories ?? '').split(',').filter(Boolean))
    }
  }, [options, discarded])

  const sortedIds = (ids: Iterable<string>) => [...ids].sort().join(',')
  const dirty =
    options !== undefined &&
    (sortedIds(selectedIndexers) !== sortedIds((options.indexerIds ?? '').split(',').filter(Boolean)) ||
      categories.join(',') !== (options.categories ?? ''))

  return {
    selectedIndexers,
    setSelectedIndexers,
    categories,
    setCategories,
    dirty,
    saving: save.isPending,
    reset: discard,
    commit: () =>
      backend === undefined
        ? Promise.resolve()
        : save.mutateAsync({
            backend,
            indexerIds: sortedIds(selectedIndexers) || null,
            categories: categories.join(',') || null,
          }),
  }
}

export function IndexerSection() {
  const { t } = useLingui()
  const form = useIndexerForm()
  const options = useIndexerOptionsForm()
  const optionsDirty = options.dirty && !form.switching
  const selectedName = indexerBackendName(form.selected)
  const { data: connection } = useIndexerSettings()
  const testKey = form.selected ? (`indexer:${form.selected}` as const) : undefined
  const inFold = useInFold()
  const service = connection?.url ? indexerBackendName(connection.backend) : null

  return (
    <SettingsSection
      id="indexer"
      title={t`Indexer`}
      icon={IconSearch}
      hint={service ? t`Finds releases through ${service}.` : t`Finds releases through Prowlarr or Jackett.`}
      status={
        connection && <ConnectionStatus testKey={testKey} configured={!form.switching && Boolean(connection.url)} />
      }
      dirty={form.dirty || optionsDirty}
      saving={form.saving || options.saving}
      onSave={() => {
        const jobs = [form.dirty && form.commit(), optionsDirty && options.commit()].filter(
          (j) => j instanceof Promise,
        )
        Promise.all(jobs).then(savedToast, () => {})
      }}
      onDiscard={() => {
        form.reset()
        options.reset()
      }}
    >
      <IndexerFieldRow
        form={form}
        test={!inFold}
        status={!inFold && <ConnectionTestDetail testKey={testKey} mt={0} />}
      />
      {form.switching ? (
        <Text size="sm" c="var(--ink-3)" mt="md">
          <Trans>Save to switch to {selectedName}.</Trans>
        </Text>
      ) : (
        <IndexerOptionsSection form={options} />
      )}
      {inFold && (
        <ConnectionTestFoot testKey={testKey}>
          <Button variant="default" loading={form.testing} disabled={!form.loaded} onClick={form.test}>
            <Trans>Test</Trans>
          </Button>
        </ConnectionTestFoot>
      )}
    </SettingsSection>
  )
}

function IndexerOptionsSection({ form }: { form: ReturnType<typeof useIndexerOptionsForm> }) {
  const { t } = useLingui()
  const { data: connection } = useIndexerSettings()
  const configured = Boolean(connection?.url && connection?.apiKey)
  const backendName = indexerBackendName(connection?.backend)
  const { data: indexers, error: indexersError } = useIndexerList(connection?.backend, configured)
  const indexersErrorMessage = indexersError != null ? errorText(indexersError) : null
  const { selectedIndexers, setSelectedIndexers, categories, setCategories } = form

  const categoryData = [
    ...new Map(
      (indexers ?? [])
        .flatMap((i) => i.categories)
        .map((c) => [String(c.id), { value: String(c.id), label: `${c.name} (${c.id})` }]),
    ).values(),
    // keep saved categories selectable even when no indexer advertises them
    ...categories
      .filter((c) => !(indexers ?? []).some((i) => i.categories.some((x) => String(x.id) === c)))
      .map((c) => ({ value: c, label: c })),
  ].sort((a, b) => Number(a.value) - Number(b.value))

  return (
    <Stack gap="sm" mt="md">
      {configured && (
        <Text size="sm" c="var(--ink-3)">
          <Trans>Nothing selected searches them all.</Trans>
        </Text>
      )}
      {configured && indexersErrorMessage != null && (
        <Note tone="danger">
          <Trans>Could not load indexers from {backendName}: {indexersErrorMessage}</Trans>
        </Note>
      )}
      {configured && indexers && (
        <Stack gap="sm">
          <Stack gap={6}>
            {indexers.map((indexer) => {
              const { id, name, enabled } = indexer
              return (
                <Checkbox
                  key={id}
                  label={enabled ? name : t`${name} (disabled in ${backendName})`}
                  checked={selectedIndexers.has(id)}
                  onChange={(e) => {
                    const checked = e.currentTarget.checked
                    setSelectedIndexers((prev) => {
                      const next = new Set(prev)
                      if (checked) next.add(id)
                      else next.delete(id)
                      return next
                    })
                  }}
                />
              )
            })}
            {indexers.length === 0 && (
              <EmptyState compact mood="asleep" title={t`No indexers configured in ${backendName}`} />
            )}
          </Stack>
          <MultiSelect
            label={t`Categories`}
            placeholder={categories.length === 0 ? t`All categories` : undefined}
            data={categoryData}
            value={categories}
            onChange={setCategories}
            searchable
            clearable
          />
        </Stack>
      )}
    </Stack>
  )
}

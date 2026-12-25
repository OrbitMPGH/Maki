import { EmptyState } from '../../components/ui/EmptyState'
import { Note } from '../../components/ui/Note'
import { errorText } from '../../api/errorText'
import { useEffect, useReducer, useRef, useState } from 'react'
import { ApiError } from '../../api/client'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { plural, t as now } from '@lingui/core/macro'
import { ActionIcon, Button, Checkbox, Group, Input, MultiSelect, SegmentedControl, Stack, Switch, Text, TextInput } from '@mantine/core'
import {
  IconAdjustments,
  IconBook,
  IconCircleCheck,
  IconClock,
  IconDownload,
  IconEyeOff,
  IconGauge,
  IconLightning,
  IconListCheck,
  IconPlus,
  IconRefresh,
  IconSearch,
  IconSortAscendingNumbers,
  IconTrash,
  IconTrophy,
  IconUsers,
  IconX,
} from '../../lib/icons'
import { SettingsDrill, SettingsDrillPage } from '../../components/settings/SettingsDrill'
import { DrillBack, DrillChoices, DrillRow, useDrillPages } from '../../components/ui/DrillPanel'
import { formatHour, formatNumber } from '../../format'
import { notifications } from '../../lib/toast'
import { SettingsSection } from './SettingsSection'
import { PriorityList } from '../../components/PriorityList'
import { SourceIcon, baseLanguage } from '../../sourceIcons'
import type { WizardRequest } from './ManageSourcesModal'
import { LazyOverlay } from '../../components/LazyOverlay'
import { retryableLazy } from '../../lib/retryableLazy'
import { useSearchParams } from 'react-router-dom'
import {
  useUpgradeProfiles,
  useRunUpgradeScan,
  useSaveUpgradeSettings,
  useUpgradeSettings,
} from '../../api/upgrades'
import { savedToast, useSliceSync } from './sharedRecord'
import {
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
import { ConnectionStatus, ConnectionTestDetail } from '../../components/ConnectionSettingsCardStatus'
import { IndexerFieldRow } from '../../components/settings/IndexerForm'
import { FieldAction } from '../../components/settings/FieldAction'
import { indexerBackendName, useIndexerForm } from '../../components/settings/useIndexerForm'
import { useDownloadClientFields } from '../../components/settings/downloadClientFields'
import { TorrentLifecycleFields } from '../../components/settings/TorrentLifecycleFields'
import { NewSettingPill } from '../../components/settings/NewSettingPill'
import { useNewControlMark } from './newSettings'
import { useTorrentLifecycleForm } from '../../components/settings/useTorrentLifecycleForm'
import { SettingsNumberInput } from '../../components/settings/SettingsNumberInput'
import { SettingsHelp } from '../../components/settings/SettingsHelp'
import { languageName } from '../../api/titles'
import { Tooltip } from '../../components/ui/Tooltip'

const LazyManageSourcesModal = retryableLazy(() =>
  import('./ManageSourcesModal').then((m) => ({ default: m.ManageSourcesModal })),
)

export function SourceLanguageSection() {
  const { t } = useLingui()
  const { data: languages } = useSourceLanguages()
  const save = useSaveSourceLanguages()
  const [order, setOrder] = useState<string[] | null>(null)
  const [disabled, setDisabled] = useState<string[] | null>(null)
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

  useEffect(() => {
    if (languages) {
      setOrder(languages.order)
      setDisabled(languages.disabled)
    }
  }, [languages])

  const key = (list: string[]) => [...list].sort().join(',')
  const dirty =
    order !== null &&
    disabled !== null &&
    languages !== undefined &&
    (order.join(',') !== languages.order.join(',') || key(disabled) !== key(languages.disabled))
  const noneEnabled = order !== null && disabled !== null && order.every((c) => disabled.includes(c))

  return (
    <SettingsSection
      id="languages"
      title={<Trans>Languages</Trans>}
      description={<Trans>Most preferred first.</Trans>}
      dirty={dirty}
      saving={save.isPending}
      saveDisabled={noneEnabled}
      onDiscard={() => {
        if (!languages) return
        setOrder(languages.order)
        setDisabled(languages.disabled)
      }}
      onSave={() =>
        order &&
        disabled &&
        save.mutate(
          { order, disabled, available: languages?.available ?? [] },
          { onSuccess: () => notifications.show({ message: now`Saved`, color: 'var(--ok)' }) },
        )
      }
    >
      {order && disabled && (
        <Stack gap="sm" ref={listRef}>
          <PriorityList
            dense
            items={order.filter((code) => !disabled.includes(code))}
            disabled={[]}
            onChange={(enabled) => setOrder([...enabled, ...order.filter((code) => disabled.includes(code))])}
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
                    setDisabled([...disabled, code])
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
                          setOrder([...enabled, code, ...rest])
                          setDisabled(disabled.filter((c) => c !== code))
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

export function SourcePrioritySection() {
  const { t } = useLingui()
  const { data: sources } = useSources()
  const { data: priority } = useSourcePriority()
  const [managing, setManaging] = useState(false)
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
      setWizard(edit ? { editId: edit[1] } : null)
      setManaging(true)
    }
    setSearchParams((params) => {
      params.delete('sources')
      return params
    }, { replace: true })
  }, [sourcesParam, setSearchParams])
  const { data: settings } = useDownloadSettings()
  const save = useSaveDownloadSettings()
  const [sourceOrder, setSourceOrder] = useState<SourceOrderMode>('manual')
  const [scoutOnMatch, setScoutOnMatch] = useState(false)
  const [volumeFirst, setVolumeFirst] = useState(false)
  const [sourceDiscovery, setSourceDiscovery] = useState(true)
  const [volumeSubstitution, setVolumeSubstitution] = useState(false)
  const volumeSubstitutionMark = useNewControlMark('volume-substitution')
  const volumeFirstMark = useNewControlMark('volume-first')
  const sourceDiscoveryMark = useNewControlMark('source-discovery')
  const [discarded, discard] = useReducer((n: number) => n + 1, 0)

  useSliceSync(
    settings && {
      sourceOrder: settings.sourceOrder,
      scoutOnMatch: settings.scoutOnMatch,
      volumeFirst: settings.volumeFirst,
      sourceDiscovery: settings.sourceDiscovery,
      volumeSubstitution: settings.volumeSubstitution,
    },
    (slice) => {
      setSourceOrder(slice.sourceOrder)
      setScoutOnMatch(slice.scoutOnMatch)
      setVolumeFirst(slice.volumeFirst)
      setSourceDiscovery(slice.sourceDiscovery)
      setVolumeSubstitution(slice.volumeSubstitution)
    },
    discarded,
  )

  const dirty =
    settings !== undefined &&
    (sourceOrder !== settings.sourceOrder ||
      scoutOnMatch !== settings.scoutOnMatch ||
      volumeFirst !== settings.volumeFirst ||
      sourceDiscovery !== settings.sourceDiscovery ||
      volumeSubstitution !== settings.volumeSubstitution)

  const byName = new Map((sources ?? []).map((s) => [s.name, s]))
  const enabled = priority
    ? priority.order.filter((name) => !priority.disabled.includes(name))
    : (sources ?? []).filter((s) => s.enabled).map((s) => s.name)
  const enabledCount = enabled.length
  const total = sources?.length ?? priority?.order.length ?? 0
  const languageCount = new Set(
    enabled.flatMap((name) => (byName.get(name)?.supportedLanguages ?? []).map(baseLanguage)),
  ).size
  const more = enabledCount - 5

  return (
    <SettingsSection
      id="sources"
      title={<Trans>Sources</Trans>}
      actions={
        <Button size="xs" variant="light" leftSection={<IconAdjustments size={16} />} onClick={() => setManaging(true)}>
          <Trans>Manage sources</Trans>
        </Button>
      }
      dirty={dirty}
      saving={save.isPending}
      onDiscard={discard}
      onSave={() =>
        save.mutate({ sourceOrder, scoutOnMatch, volumeFirst, sourceDiscovery, volumeSubstitution }, { onSuccess: savedToast })
      }
    >
      <Input.Wrapper
        label={t`Pick a source by`}
        description={
          enabled.includes('madokami')
            ? t`Madokami's digital chapters go first unless another source measures better, except on a series set to manual priority.`
            : undefined
        }
        descriptionProps={{ mt: 6 }}
        mb="sm"
      >
        <SegmentedControl
          mt={4}
          aria-label={t`Pick a source by`}
          data={[
            { value: 'manual', label: t`Your priority order` },
            { value: 'quality', label: t`Best measured quality` },
          ]}
          value={sourceOrder}
          onChange={(value) => setSourceOrder(value as SourceOrderMode)}
        />
      </Input.Wrapper>
      <Switch
        label={t`Measure sources when a series is added`}
        description={t`Samples a few pages from every linked source.`}
        checked={scoutOnMatch}
        onChange={(e) => setScoutOnMatch(e.currentTarget.checked)}
        mb="sm"
      />
      <div id="setting-source-discovery" {...sourceDiscoveryMark}>
        <Switch
          label={
            <>
              {t`Look for new sources`}
              <NewSettingPill id="source-discovery" />
            </>
          }
          description={t`Every half hour, searches a few series on each site for sources they are not linked to yet.`}
          checked={sourceDiscovery}
          onChange={(e) => setSourceDiscovery(e.currentTarget.checked)}
          mb="sm"
        />
      </div>
      <div id="setting-volume-first" {...volumeFirstMark}>
        <Switch
          label={
            <>
              {t`Look for volume releases first`}
              <NewSettingPill id="volume-first" />
            </>
          }
          description={t`Before downloading from sources, a new series looks for a volume release. While it waits for approval (up to 48 hours) or downloads (up to 72 hours), sources skip the chapters it covers. Needs Prowlarr or Jackett, or a linked source that hosts volumes, and a quality profile that upgrades to volumes. Downloads you start yourself are never held.`}
          checked={volumeFirst}
          onChange={(e) => setVolumeFirst(e.currentTarget.checked)}
          mb="sm"
        />
      </div>
      <div id="setting-volume-substitution" {...volumeSubstitutionMark}>
        <Switch
          label={
            <>
              {t`Download a volume instead of its chapters`}
              <NewSettingPill id="volume-substitution" />
            </>
          }
          description={t`Used when a linked source such as Madokami has a better copy as a volume. It may bring more chapters than you asked for. Series set to manual priority are left out.`}
          checked={volumeSubstitution}
          onChange={(e) => setVolumeSubstitution(e.currentTarget.checked)}
          mb="lg"
        />
      </div>
      {(sources || priority) && (
        <Group gap={14} wrap="wrap">
          {enabledCount > 0 && (
            <div className="source-stack">
              {enabled.slice(0, 5).map((name) => (
                <SourceIcon key={name} name={name} label={byName.get(name)?.displayName} size={28} />
              ))}
              {more > 0 && <span className="source-stack-more">+{more}</span>}
            </div>
          )}
          <Text size="sm" c="var(--ink-2)">
            <Trans>
              <b>{enabledCount}</b> of <Plural value={total} one="# source" other="# sources" /> enabled
            </Trans>
          </Text>
          <span className="source-summary-sep" />
          <Text size="sm" c="var(--ink-2)">
            <Plural value={languageCount} one="Covers # language" other="Covers # languages" />
          </Text>
        </Group>
      )}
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
          />
        )}
      </LazyOverlay>
    </SettingsSection>
  )
}

type QueuePage = 'main' | 'concurrent' | 'retry' | 'timeout' | 'autoQueue' | 'stray' | 'smart'
const QUEUE_PARENTS: Record<QueuePage, QueuePage> = {
  main: 'main',
  concurrent: 'main',
  retry: 'main',
  timeout: 'main',
  autoQueue: 'main',
  stray: 'main',
  smart: 'main',
}

/** The server's range refusals, by the page that holds the field. */
type QueueField =
  | 'concurrentChapters'
  | 'retryMaxAttempts'
  | 'itemTimeoutMinutes'
  | 'bulkHoldThreshold'
  | 'strayChapterLimit'
  | 'smartDownloadChaptersLeft'
  | 'smartDownloadChapters'

/** Each range code the server refuses a queue save with: the field it belongs to and the page that edits it. */
const QUEUE_RANGE_ERRORS: Record<string, { page: QueuePage; field: QueueField }> = {
  'error.settings.concurrentDownloadsRange': { page: 'concurrent', field: 'concurrentChapters' },
  'error.settings.retryAttemptsRange': { page: 'retry', field: 'retryMaxAttempts' },
  'error.settings.downloadTimeoutRange': { page: 'timeout', field: 'itemTimeoutMinutes' },
  'error.settings.bulkHoldRange': { page: 'autoQueue', field: 'bulkHoldThreshold' },
  'error.settings.strayChapterRange': { page: 'stray', field: 'strayChapterLimit' },
  'error.settings.smartChaptersLeftRange': { page: 'smart', field: 'smartDownloadChaptersLeft' },
  'error.settings.smartChaptersRange': { page: 'smart', field: 'smartDownloadChapters' },
}
const QUEUE_RANGE_CODES = Object.keys(QUEUE_RANGE_ERRORS)

export function DownloadQueueSection() {
  const { t } = useLingui()
  const { data: settings } = useDownloadSettings()
  const save = useSaveDownloadSettings(QUEUE_RANGE_CODES)
  const [concurrentChapters, setConcurrentChapters] = useState<number>(2)
  // One number on screen, two fields on the wire: 0 means retry is off, and turning it off keeps the
  // stored cap so switching it back on doesn't forget what it was.
  const [retryAttempts, setRetryAttempts] = useState<number>(5)
  const [itemTimeoutMinutes, setItemTimeoutMinutes] = useState<number>(120)
  const [bulkHoldThreshold, setBulkHoldThreshold] = useState<number>(5)
  const [strayChapterLimit, setStrayChapterLimit] = useState<number>(20)
  const strayMark = useNewControlMark('stray-chapters')
  const [adaptiveRefresh, setAdaptiveRefresh] = useState(true)
  const [smartDownloadChaptersLeft, setSmartDownloadChaptersLeft] = useState<number>(5)
  const [smartDownloadChapters, setSmartDownloadChapters] = useState<number>(10)
  const [discarded, discard] = useReducer((n: number) => n + 1, 0)
  const pages = useDrillPages<QueuePage>('main', QUEUE_PARENTS)

  useSliceSync(
    settings && {
      concurrentChapters: settings.concurrentChapters,
      retryAttempts: settings.retryEnabled ? settings.retryMaxAttempts : 0,
      itemTimeoutMinutes: settings.itemTimeoutMinutes,
      bulkHoldThreshold: settings.bulkHoldThreshold,
      strayChapterLimit: settings.strayChapterLimit,
      adaptiveRefresh: settings.adaptiveRefresh,
      smartDownloadChaptersLeft: settings.smartDownloadChaptersLeft,
      smartDownloadChapters: settings.smartDownloadChapters,
    },
    (slice) => {
      setConcurrentChapters(slice.concurrentChapters)
      setRetryAttempts(slice.retryAttempts)
      setItemTimeoutMinutes(slice.itemTimeoutMinutes)
      setBulkHoldThreshold(slice.bulkHoldThreshold)
      setStrayChapterLimit(slice.strayChapterLimit)
      setAdaptiveRefresh(slice.adaptiveRefresh)
      setSmartDownloadChaptersLeft(slice.smartDownloadChaptersLeft)
      setSmartDownloadChapters(slice.smartDownloadChapters)
    },
    discarded,
  )

  const dirty =
    settings !== undefined &&
    (Number(concurrentChapters) !== settings.concurrentChapters ||
      Number(retryAttempts) !== (settings.retryEnabled ? settings.retryMaxAttempts : 0) ||
      Number(itemTimeoutMinutes) !== settings.itemTimeoutMinutes ||
      Number(bulkHoldThreshold) !== settings.bulkHoldThreshold ||
      Number(strayChapterLimit) !== settings.strayChapterLimit ||
      adaptiveRefresh !== settings.adaptiveRefresh ||
      Number(smartDownloadChaptersLeft) !== settings.smartDownloadChaptersLeft ||
      Number(smartDownloadChapters) !== settings.smartDownloadChapters)

  const retries = Number(retryAttempts)
  const timeout = Number(itemTimeoutMinutes)
  const autoQueue = Number(bulkHoldThreshold)
  const strayLimit = Number(strayChapterLimit)
  const unreadLeft = formatNumber(Number(smartDownloadChaptersLeft))
  const current: Record<QueueField, number> = {
    concurrentChapters: Number(concurrentChapters),
    retryMaxAttempts: retries,
    itemTimeoutMinutes: clampItemTimeout(timeout),
    bulkHoldThreshold: autoQueue,
    strayChapterLimit: strayLimit,
    smartDownloadChaptersLeft: Number(smartDownloadChaptersLeft),
    smartDownloadChapters: Number(smartDownloadChapters),
  }
  // The reason shows on its field while the field still holds the value the server refused.
  const fieldError = (code: string) => {
    const range = QUEUE_RANGE_ERRORS[code]
    return save.error instanceof ApiError && save.error.code === code && save.variables?.[range.field] === current[range.field]
      ? save.error.message
      : undefined
  }

  return (
    <SettingsSection
      id="downloads"
      title={<Trans>Download queue</Trans>}
      dirty={dirty}
      saving={save.isPending}
      onDiscard={() => {
        save.reset()
        discard()
      }}
      onSave={() => {
        save.mutate(
          {
            concurrentChapters: Number(concurrentChapters),
            retryEnabled: retries > 0,
            ...(retries > 0 && { retryMaxAttempts: retries }),
            itemTimeoutMinutes: clampItemTimeout(timeout),
            bulkHoldThreshold: autoQueue,
            strayChapterLimit: strayLimit,
            adaptiveRefresh,
            smartDownloadChaptersLeft: Number(smartDownloadChaptersLeft),
            smartDownloadChapters: Number(smartDownloadChapters),
          },
          {
            onSuccess: savedToast,
            onError: (error) => {
              const page = error instanceof ApiError && error.code ? QUEUE_RANGE_ERRORS[error.code]?.page : undefined
              if (page && page !== pages.page) pages.open(page)
            },
          },
        )
      }}
    >
      <Stack gap="sm">
        <Switch
          label={t`Check quiet series less often`}
          checked={adaptiveRefresh}
          onChange={(e) => setAdaptiveRefresh(e.currentTarget.checked)}
        />
        <SettingsDrill page={pages.page} depth={pages.depth} targets={['stray-chapters', 'smart-download']} onTarget={pages.reset}>
          {pages.page === 'main' && (
            <>
              <DrillRow
                ref={pages.rowRef('concurrent')}
                icon={IconDownload}
                label={<Trans>Chapters at once</Trans>}
                value={formatNumber(Number(concurrentChapters))}
                onClick={() => pages.open('concurrent')}
              />
              <DrillRow
                ref={pages.rowRef('retry')}
                icon={IconRefresh}
                label={<Trans>Retries</Trans>}
                value={retries === 0 ? t`Off` : plural(retries, { one: 'Up to # attempt', other: 'Up to # attempts' })}
                onClick={() => pages.open('retry')}
              />
              <DrillRow
                ref={pages.rowRef('timeout')}
                icon={IconClock}
                label={<Trans>Time limit per chapter</Trans>}
                value={timeout === 0 ? t`No limit` : plural(timeout, { one: '# minute', other: '# minutes' })}
                onClick={() => pages.open('timeout')}
              />
              <DrillRow
                ref={pages.rowRef('autoQueue')}
                icon={IconListCheck}
                label={<Trans>Auto-queue limit</Trans>}
                value={
                  autoQueue === 0
                    ? t`Always queue`
                    : plural(autoQueue, { one: 'Up to # chapter', other: 'Up to # chapters' })
                }
                onClick={() => pages.open('autoQueue')}
              />
              <DrillRow
                ref={pages.rowRef('stray')}
                id="setting-stray-chapters"
                {...strayMark}
                icon={IconSortAscendingNumbers}
                label={
                  <>
                    <Trans>Stray chapter limit</Trans>
                    <NewSettingPill id="stray-chapters" />
                  </>
                }
                value={
                  strayLimit === 0
                    ? t`Keep every chapter`
                    : plural(strayLimit, { one: 'Jumps over # chapter', other: 'Jumps over # chapters' })
                }
                onClick={() => pages.open('stray')}
              />
              <DrillRow
                ref={pages.rowRef('smart')}
                id="setting-smart-download"
                icon={IconLightning}
                label={<Trans>Smart download</Trans>}
                value={plural(Number(smartDownloadChapters), {
                  one: `Fetch # chapter at ${unreadLeft} unread`,
                  other: `Fetch # chapters at ${unreadLeft} unread`,
                })}
                onClick={() => pages.open('smart')}
              />
            </>
          )}
          {pages.page === 'concurrent' && (
            <SettingsDrillPage>
              <DrillBack ref={pages.backRef} title={<Trans>Chapters at once</Trans>} onBack={pages.back} />
              <SettingsNumberInput
                label={t`Concurrent chapter downloads`}
                min={1}
                max={8}
                value={concurrentChapters}
                onChange={setConcurrentChapters}
                error={fieldError('error.settings.concurrentDownloadsRange')}
              />
            </SettingsDrillPage>
          )}
          {pages.page === 'retry' && (
            <SettingsDrillPage>
              <DrillBack ref={pages.backRef} title={<Trans>Retries</Trans>} onBack={pages.back} />
              <SettingsNumberInput
                label={t`Retry attempts for a failed download`}
                description={t`0 turns retry off.`}
                min={0}
                max={20}
                value={retryAttempts}
                onChange={setRetryAttempts}
                error={fieldError('error.settings.retryAttemptsRange')}
              />
            </SettingsDrillPage>
          )}
          {pages.page === 'timeout' && (
            <SettingsDrillPage>
              <DrillBack ref={pages.backRef} title={<Trans>Time limit per chapter</Trans>} onBack={pages.back} />
              <SettingsNumberInput
                label={t`Time limit per chapter`}
                description={t`In minutes. 0 means no limit.`}
                min={0}
                max={1440}
                value={itemTimeoutMinutes}
                onChange={setItemTimeoutMinutes}
                settle={clampItemTimeout}
                error={fieldError('error.settings.downloadTimeoutRange')}
              />
            </SettingsDrillPage>
          )}
          {pages.page === 'autoQueue' && (
            <SettingsDrillPage>
              <DrillBack ref={pages.backRef} title={<Trans>Auto-queue limit</Trans>} onBack={pages.back} />
              <SettingsNumberInput
                label={t`Auto-queue limit`}
                description={t`The most new chapters queued at once. Bigger batches stay wanted for you to download by hand. 0 means always queue.`}
                min={0}
                max={1000}
                value={bulkHoldThreshold}
                onChange={setBulkHoldThreshold}
                error={fieldError('error.settings.bulkHoldRange')}
              />
            </SettingsDrillPage>
          )}
          {pages.page === 'stray' && (
            <SettingsDrillPage>
              <DrillBack ref={pages.backRef} title={<Trans>Stray chapter limit</Trans>} onBack={pages.back} />
              <SettingsNumberInput
                label={t`Stray chapter limit`}
                description={t`Leaves out a chapter whose number jumps more than this past the series' total and the chapter before it, like chapter 9000 of a 52-chapter series. Set it to 0 to keep every chapter.`}
                min={0}
                max={1000}
                value={strayChapterLimit}
                onChange={setStrayChapterLimit}
                error={fieldError('error.settings.strayChapterRange')}
              />
            </SettingsDrillPage>
          )}
          {pages.page === 'smart' && (
            <SettingsDrillPage>
              <DrillBack ref={pages.backRef} title={<Trans>Smart download</Trans>} onBack={pages.back} />
              <SettingsHelp>
                <Trans>Turned on per series in its monitoring options.</Trans>
              </SettingsHelp>
              <div className="settings-field-grid" data-pairs>
                <SettingsNumberInput
                  label={t`Fetch more when unread chapters drop to`}
                  min={1}
                  max={10}
                  value={smartDownloadChaptersLeft}
                  onChange={setSmartDownloadChaptersLeft}
                  error={fieldError('error.settings.smartChaptersLeftRange')}
                />
                <SettingsNumberInput
                  label={t`Chapters to fetch each time`}
                  min={1}
                  max={20}
                  value={smartDownloadChapters}
                  onChange={setSmartDownloadChapters}
                  error={fieldError('error.settings.smartChaptersRange')}
                />
              </div>
            </SettingsDrillPage>
          )}
        </SettingsDrill>
      </Stack>
    </SettingsSection>
  )
}

type CleanupPage = 'main' | 'days'
const CLEANUP_PARENTS: Record<CleanupPage, CleanupPage> = { main: 'main', days: 'main' }

export function ReadFileCleanupSection() {
  const { t } = useLingui()
  const { data: settings } = useReadFileCleanupSettings()
  const save = useSaveReadFileCleanupSettings()
  const [enabled, setEnabled] = useState(false)
  const [days, setDays] = useState<number>(7)
  const [keepLast, setKeepLast] = useState(true)
  const [discarded, discard] = useReducer((n: number) => n + 1, 0)
  const pages = useDrillPages<CleanupPage>('main', CLEANUP_PARENTS)

  useSliceSync(
    settings,
    (slice) => {
      setEnabled(slice.enabled)
      setDays(slice.days)
      setKeepLast(slice.keepLast)
    },
    discarded,
  )

  const dirty =
    settings !== undefined &&
    (enabled !== settings.enabled || Number(days) !== settings.days || keepLast !== settings.keepLast)

  return (
    <SettingsSection
      id="read-cleanup"
      title={<Trans>Clean up read chapters</Trans>}
      description={<Trans>Deletes a chapter's file once everyone has read it. The chapter and its history stay.</Trans>}
      dirty={dirty}
      saving={save.isPending}
      onDiscard={discard}
      onSave={() =>
        save.mutate({ enabled, days: Number(days), keepLast }, { onSuccess: savedToast })
      }
    >
      <Stack gap="sm">
        <Switch
          label={t`Delete read chapters for every series`}
          checked={enabled}
          onChange={(e) => setEnabled(e.currentTarget.checked)}
        />
        <Switch
          label={t`Keep each reader's last read chapter`}
          checked={keepLast}
          onChange={(e) => setKeepLast(e.currentTarget.checked)}
        />
        <SettingsDrill page={pages.page} depth={pages.depth}>
          {pages.page === 'main' && (
            <DrillRow
              ref={pages.rowRef('days')}
              icon={IconClock}
              label={<Trans>Days after reading</Trans>}
              value={plural(Number(days), { one: '# day', other: '# days' })}
              onClick={() => pages.open('days')}
            />
          )}
          {pages.page === 'days' && (
            <SettingsDrillPage>
              <DrillBack ref={pages.backRef} title={<Trans>Days after reading</Trans>} onBack={pages.back} />
              <SettingsNumberInput
                label={t`Days after reading`}
                min={1}
                max={365}
                value={days}
                onChange={setDays}
              />
            </SettingsDrillPage>
          )}
        </SettingsDrill>
      </Stack>
    </SettingsSection>
  )
}

export function FlareSolverrCard() {
  const { t } = useLingui()
  return (
    <ConnectionSettingsCard
      name="flaresolverr"
      title="FlareSolverr"
      description={t`Gets past Cloudflare for the sources that need it.`}
      fields={[{ key: 'url', label: t`URL`, placeholder: 'http://localhost:8191' }]}
    />
  )
}

export function MadokamiCard() {
  const { t } = useLingui()
  return (
    <ConnectionSettingsCard
      name="madokami"
      title="Madokami"
      description={t`The Madokami source signs in with this account.`}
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

  return (
    <SettingsSection
      id="source-proxy"
      title={<Trans>Source proxy</Trans>}
      description={<Trans>Sends the chosen sources through a proxy, for sites that block your connection.</Trans>}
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
          <FieldAction>
            <Tooltip label={t`Pick a source to test against`} disabled={Boolean(testSource)}>
              <span>
                <Button variant="default" loading={test.isPending} disabled={!testSource || !url.trim()} onClick={runTest}>
                  <Trans>Test</Trans>
                </Button>
              </span>
            </Tooltip>
          </FieldAction>
        </Group>
        <ConnectionTestDetail testKey="sourceproxy" mt={0} />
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
    </SettingsSection>
  )
}

export function DownloadClientCard() {
  const { t } = useLingui()
  const fields = useDownloadClientFields()
  const lifecycle = useTorrentLifecycleForm()
  return (
    <ConnectionSettingsCard
      name="downloadclient"
      title={t`Download client`}
      fields={fields}
      extra={lifecycle.group}
    >
      <TorrentLifecycleFields form={lifecycle} />
    </ConnectionSettingsCard>
  )
}

const BYTES_PER_MB = 1024 * 1024

type UpgradePage = 'main' | 'profile' | 'schedule' | 'trash' | 'incognito' | 'read'
const UPGRADE_PARENTS: Record<UpgradePage, UpgradePage> = {
  main: 'main',
  profile: 'main',
  schedule: 'main',
  trash: 'main',
  incognito: 'main',
  read: 'main',
}

export function UpgradeScanSection() {
  const { t } = useLingui()
  const { data: settings } = useUpgradeSettings()
  const { data: profiles } = useUpgradeProfiles()
  const save = useSaveUpgradeSettings()
  const scan = useRunUpgradeScan()
  const [enabled, setEnabled] = useState(false)
  const [defaultProfileId, setDefaultProfileId] = useState<number | null>(null)
  const [scanHour, setScanHour] = useState<number>(4)
  const [maxPerDay, setMaxPerDay] = useState<number>(25)
  const [maxProbesPerRun, setMaxProbesPerRun] = useState<number>(50)
  const [quietPeriodDays, setQuietPeriodDays] = useState<number>(7)
  const [trashRetentionDays, setTrashRetentionDays] = useState<number>(14)
  const [scanIncognito, setScanIncognito] = useState(true)
  const [unreadOnly, setUnreadOnly] = useState(false)
  const [discarded, discard] = useReducer((n: number) => n + 1, 0)
  const pages = useDrillPages<UpgradePage>('main', UPGRADE_PARENTS)
  const unreadOnlyMark = useNewControlMark('upgrade-unread-only')

  useSliceSync(
    settings && {
      enabled: settings.enabled,
      defaultProfileId: settings.defaultProfileId,
      scanHour: settings.scanHour,
      maxPerDay: settings.maxPerDay,
      maxProbesPerRun: settings.maxProbesPerRun,
      quietPeriodDays: settings.quietPeriodDays,
      trashRetentionDays: settings.trashRetentionDays,
      scanIncognito: settings.scanIncognito,
      unreadOnly: settings.unreadOnly,
    },
    (slice) => {
      setEnabled(slice.enabled)
      setDefaultProfileId(slice.defaultProfileId)
      setScanHour(slice.scanHour)
      setMaxPerDay(slice.maxPerDay)
      setMaxProbesPerRun(slice.maxProbesPerRun)
      setQuietPeriodDays(slice.quietPeriodDays)
      setTrashRetentionDays(slice.trashRetentionDays)
      setScanIncognito(slice.scanIncognito)
      setUnreadOnly(slice.unreadOnly)
    },
    discarded,
  )

  const dirty =
    settings !== undefined &&
    (enabled !== settings.enabled ||
      defaultProfileId !== settings.defaultProfileId ||
      Number(scanHour) !== settings.scanHour ||
      Number(maxPerDay) !== settings.maxPerDay ||
      Number(maxProbesPerRun) !== settings.maxProbesPerRun ||
      Number(quietPeriodDays) !== settings.quietPeriodDays ||
      Number(trashRetentionDays) !== settings.trashRetentionDays ||
      scanIncognito !== settings.scanIncognito ||
      unreadOnly !== settings.unreadOnly)

  const defaultProfile = (profiles ?? []).find((p) => p.id === defaultProfileId)
  const scanTime = formatHour(Number(scanHour))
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
      dirty={dirty}
      saving={save.isPending}
      onDiscard={discard}
      onSave={() =>
        save.mutate(
          {
            enabled,
            defaultProfileId,
            scanHour: Number(scanHour),
            maxPerDay: Number(maxPerDay),
            maxProbesPerRun: Number(maxProbesPerRun),
            quietPeriodDays: Number(quietPeriodDays),
            trashRetentionDays: Number(trashRetentionDays),
            scanIncognito,
            unreadOnly,
          },
          { onSuccess: savedToast },
        )
      }
    >
      <Stack gap="sm">
        <Switch label={t`Run the daily scan`} checked={enabled} onChange={(e) => setEnabled(e.currentTarget.checked)} />
        <SettingsDrill page={pages.page} depth={pages.depth} targets={['upgrade-unread-only']} onTarget={pages.reset}>
          {pages.page === 'main' && (
            <>
              <DrillRow
                ref={pages.rowRef('profile')}
                icon={IconTrophy}
                label={<Trans>Default profile</Trans>}
                value={defaultProfileId == null ? t`None` : defaultProfile?.name}
                onClick={() => pages.open('profile')}
              />
              <DrillRow
                ref={pages.rowRef('schedule')}
                icon={IconClock}
                label={<Trans>Schedule and limits</Trans>}
                value={
                  Number(maxPerDay) === 0
                    ? t`${scanTime}, no daily cap`
                    : plural(Number(maxPerDay), {
                        one: `${scanTime}, # upgrade a day`,
                        other: `${scanTime}, # upgrades a day`,
                      })
                }
                onClick={() => pages.open('schedule')}
              />
              <DrillRow
                ref={pages.rowRef('trash')}
                icon={IconTrash}
                label={<Trans>Replaced files</Trans>}
                value={
                  Number(trashRetentionDays) === 0
                    ? t`Deleted at the next cleanup`
                    : plural(Number(trashRetentionDays), { one: 'Kept # day', other: 'Kept # days' })
                }
                onClick={() => pages.open('trash')}
              />
              <DrillRow
                ref={pages.rowRef('incognito')}
                icon={IconEyeOff}
                label={<Trans>Incognito series</Trans>}
                value={scanIncognito ? t`Scanned` : t`Skipped`}
                onClick={() => pages.open('incognito')}
              />
              <DrillRow
                ref={pages.rowRef('read')}
                id="setting-upgrade-unread-only"
                {...unreadOnlyMark}
                icon={IconBook}
                label={
                  <>
                    <Trans>Read chapters</Trans>
                    <NewSettingPill id="upgrade-unread-only" />
                  </>
                }
                value={unreadOnly ? t`Skipped` : t`Scanned`}
                onClick={() => pages.open('read')}
              />
            </>
          )}
          {pages.page === 'profile' && (
            <SettingsDrillPage>
              <DrillBack ref={pages.backRef} title={<Trans>Default profile</Trans>} onBack={pages.back} />
              <div className="settings-drill-choices">
                <DrillChoices
                  label={t`Default profile`}
                  value={defaultProfileId == null ? '' : String(defaultProfileId)}
                  options={[
                    { value: '', label: t`None` },
                    ...(profiles ?? []).map((p) => ({ value: String(p.id), label: p.name, hint: p.description ?? undefined })),
                  ]}
                  onPick={(value) => setDefaultProfileId(value ? Number(value) : null)}
                />
              </div>
            </SettingsDrillPage>
          )}
          {pages.page === 'schedule' && (
            <SettingsDrillPage>
              <DrillBack ref={pages.backRef} title={<Trans>Schedule and limits</Trans>} onBack={pages.back} />
              <div className="settings-field-grid" data-pairs>
                <SettingsNumberInput
                  label={t`Daily scan hour`}
                  description={t`Server local time, 0 to 23.`}
                  min={0}
                  max={23}
                  value={scanHour}
                  onChange={setScanHour}
                />
                <SettingsNumberInput
                  label={t`Max upgrades per day`}
                  description={t`0 means no cap.`}
                  min={0}
                  max={1000}
                  value={maxPerDay}
                  onChange={setMaxPerDay}
                />
                <SettingsNumberInput
                  label={t`Release checks per scan`}
                  min={1}
                  max={500}
                  value={maxProbesPerRun}
                  onChange={setMaxProbesPerRun}
                />
                <SettingsNumberInput
                  label={t`Quiet period`}
                  description={t`Days to skip a chapter after it was added or last upgraded.`}
                  min={0}
                  max={365}
                  value={quietPeriodDays}
                  onChange={setQuietPeriodDays}
                />
              </div>
            </SettingsDrillPage>
          )}
          {pages.page === 'trash' && (
            <SettingsDrillPage>
              <DrillBack ref={pages.backRef} title={<Trans>Replaced files</Trans>} onBack={pages.back} />
              <SettingsNumberInput
                label={t`Trash retention`}
                description={t`Days to keep replaced files. 0 deletes them at the next cleanup.`}
                min={0}
                max={365}
                value={trashRetentionDays}
                onChange={setTrashRetentionDays}
              />
            </SettingsDrillPage>
          )}
          {pages.page === 'incognito' && (
            <SettingsDrillPage>
              <DrillBack ref={pages.backRef} title={<Trans>Incognito series</Trans>} onBack={pages.back} />
              <div className="settings-drill-choices">
                <DrillChoices
                  label={t`Incognito series`}
                  value={scanIncognito ? 'scan' : 'skip'}
                  options={[
                    { value: 'scan', label: t`Scanned` },
                    { value: 'skip', label: t`Skipped`, hint: t`Series set to No scrobble or Full incognito are left out.` },
                  ]}
                  onPick={(value) => setScanIncognito(value === 'scan')}
                />
              </div>
            </SettingsDrillPage>
          )}
          {pages.page === 'read' && (
            <SettingsDrillPage {...unreadOnlyMark}>
              <DrillBack ref={pages.backRef} title={<Trans>Read chapters</Trans>} onBack={pages.back} />
              <div className="settings-drill-choices">
                <DrillChoices
                  label={t`Read chapters`}
                  value={unreadOnly ? 'skip' : 'scan'}
                  options={[
                    { value: 'scan', label: t`Scanned` },
                    {
                      value: 'skip',
                      label: t`Skipped`,
                      hint: t`A chapter everyone reading the series has finished gets no upgrades, from sources or volume releases. Upgrade now still works on it.`,
                    },
                  ]}
                  onPick={(value) => setUnreadOnly(value === 'skip')}
                />
              </div>
            </SettingsDrillPage>
          )}
        </SettingsDrill>
      </Stack>
    </SettingsSection>
  )
}

type VolumePage = 'main' | 'seeders' | 'autoGrab' | 'approve' | 'limits'
const VOLUME_PARENTS: Record<VolumePage, VolumePage> = {
  main: 'main',
  seeders: 'main',
  autoGrab: 'main',
  approve: 'main',
  limits: 'main',
}

export function VolumeReleasesSection() {
  const { t } = useLingui()
  const { data: settings } = useUpgradeSettings()
  const save = useSaveUpgradeSettings()
  const [volumeSearch, setVolumeSearch] = useState(true)
  const [autoGrabMb, setAutoGrabMb] = useState<number>(500)
  const [volumeMissingTolerance, setVolumeMissingTolerance] = useState<number>(3)
  const [volumeSearchesPerRun, setVolumeSearchesPerRun] = useState<number>(10)
  const [proposalExpiryDays, setProposalExpiryDays] = useState<number>(30)
  const [autoApprove, setAutoApprove] = useState(false)
  const [autoApproveMb, setAutoApproveMb] = useState<number>(12288)
  const [missingSearch, setMissingSearch] = useState(true)
  const [minSeeders, setMinSeeders] = useState<number>(1)
  const missingMark = useNewControlMark('missing-chapter-search')
  const seedersMark = useNewControlMark('minimum-seeders')
  const autoApproveMark = useNewControlMark('auto-approve-volumes')
  const [discarded, discard] = useReducer((n: number) => n + 1, 0)

  useSliceSync(
    settings && {
      missingSearch: settings.missingSearch,
      torrentMinSeeders: settings.torrentMinSeeders,
      autoApprove: settings.autoApprove,
      autoApproveMaxBytes: settings.autoApproveMaxBytes,
      volumeSearch: settings.volumeSearch,
      torrentAutoGrabMaxBytes: settings.torrentAutoGrabMaxBytes,
      volumeMissingTolerance: settings.volumeMissingTolerance,
      volumeSearchesPerRun: settings.volumeSearchesPerRun,
      proposalExpiryDays: settings.proposalExpiryDays,
    },
    (slice) => {
      setVolumeSearch(slice.volumeSearch)
      setAutoGrabMb(slice.torrentAutoGrabMaxBytes / BYTES_PER_MB)
      setVolumeMissingTolerance(slice.volumeMissingTolerance)
      setVolumeSearchesPerRun(slice.volumeSearchesPerRun)
      setProposalExpiryDays(slice.proposalExpiryDays)
      setAutoApprove(slice.autoApprove)
      setAutoApproveMb(slice.autoApproveMaxBytes / BYTES_PER_MB)
      setMissingSearch(slice.missingSearch)
      setMinSeeders(slice.torrentMinSeeders)
    },
    discarded,
  )

  const autoGrabBytes = Math.round(Number(autoGrabMb) * BYTES_PER_MB)
  const autoApproveBytes = Math.round(Number(autoApproveMb) * BYTES_PER_MB)
  const pages = useDrillPages<VolumePage>('main', VOLUME_PARENTS)
  const autoGrabText = formatNumber(Number(autoGrabMb))
  const autoApproveText = formatNumber(Number(autoApproveMb))
  const missingText = formatNumber(Number(volumeMissingTolerance))
  const perRunText = formatNumber(Number(volumeSearchesPerRun))

  const dirty =
    settings !== undefined &&
    (volumeSearch !== settings.volumeSearch ||
      autoGrabBytes !== settings.torrentAutoGrabMaxBytes ||
      Number(volumeMissingTolerance) !== settings.volumeMissingTolerance ||
      Number(volumeSearchesPerRun) !== settings.volumeSearchesPerRun ||
      Number(proposalExpiryDays) !== settings.proposalExpiryDays ||
      autoApprove !== settings.autoApprove ||
      autoApproveBytes !== settings.autoApproveMaxBytes ||
      missingSearch !== settings.missingSearch ||
      Number(minSeeders) !== settings.torrentMinSeeders)

  return (
    <SettingsSection
      id="volume-releases"
      title={<Trans>Volume releases</Trans>}
      description={<Trans>Needs an indexer and a download client, or a linked source that hosts volumes, like Madokami.</Trans>}
      dirty={dirty}
      saving={save.isPending}
      onDiscard={discard}
      onSave={() =>
        save.mutate(
          {
            volumeSearch,
            torrentAutoGrabMaxBytes: autoGrabBytes,
            volumeMissingTolerance: Number(volumeMissingTolerance),
            volumeSearchesPerRun: Number(volumeSearchesPerRun),
            proposalExpiryDays: Number(proposalExpiryDays),
            autoApprove,
            autoApproveMaxBytes: autoApproveBytes,
            missingSearch,
            torrentMinSeeders: Number(minSeeders),
          },
          { onSuccess: savedToast },
        )
      }
    >
      <div {...autoApproveMark}>
        <Switch
          label={t`Search for volume releases`}
          description={t`Also needs the daily scan on.`}
          checked={volumeSearch}
          onChange={(e) => setVolumeSearch(e.currentTarget.checked)}
          mb="md"
        />
      </div>
      <div id="setting-missing-chapter-search" {...missingMark}>
        <Switch
          label={
            <>
              {t`Search releases for chapters no source has`}
              <NewSettingPill id="missing-chapter-search" />
            </>
          }
          description={t`Each series is searched at most once a week, even with the daily scan off.`}
          checked={missingSearch}
          onChange={(e) => setMissingSearch(e.currentTarget.checked)}
          mb="sm"
        />
      </div>
      <SettingsDrill
        page={pages.page}
        depth={pages.depth}
        targets={['minimum-seeders', 'auto-approve-volumes']}
        onTarget={pages.reset}
      >
        {pages.page === 'main' && (
          <>
            <DrillRow
              ref={pages.rowRef('seeders')}
              id="setting-minimum-seeders"
              {...seedersMark}
              icon={IconUsers}
              label={
                <>
                  <Trans>Minimum seeders</Trans>
                  <NewSettingPill id="minimum-seeders" />
                </>
              }
              value={formatNumber(Number(minSeeders))}
              onClick={() => pages.open('seeders')}
            />
            <DrillRow
              ref={pages.rowRef('autoGrab')}
              icon={IconDownload}
              label={<Trans>Auto-grab size limit</Trans>}
              value={t`${autoGrabText} MB`}
              disabled={!volumeSearch}
              onClick={() => pages.open('autoGrab')}
            />
            <DrillRow
              ref={pages.rowRef('approve')}
              id="setting-auto-approve-volumes"
              {...autoApproveMark}
              icon={IconCircleCheck}
              label={
                <>
                  <Trans>Approve automatically</Trans>
                  <NewSettingPill id="auto-approve-volumes" />
                </>
              }
              active={autoApprove}
              value={autoApprove ? t`Up to ${autoApproveText} MB` : t`Off`}
              disabled={!volumeSearch}
              onClick={() => pages.open('approve')}
            />
            <DrillRow
              ref={pages.rowRef('limits')}
              icon={IconGauge}
              label={<Trans>Search limits</Trans>}
              value={plural(Number(proposalExpiryDays), {
                one: `${missingText} missing, ${perRunText} a run, proposals kept # day`,
                other: `${missingText} missing, ${perRunText} a run, proposals kept # days`,
              })}
              disabled={!volumeSearch}
              onClick={() => pages.open('limits')}
            />
          </>
        )}
        {pages.page === 'seeders' && (
          <SettingsDrillPage {...seedersMark}>
            <DrillBack ref={pages.backRef} title={<Trans>Minimum seeders</Trans>} onBack={pages.back} />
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
              value={minSeeders}
              onChange={setMinSeeders}
            />
          </SettingsDrillPage>
        )}
        {pages.page === 'autoGrab' && (
          <SettingsDrillPage>
            <DrillBack ref={pages.backRef} title={<Trans>Auto-grab size limit</Trans>} onBack={pages.back} />
            <SettingsNumberInput
              label={t`Auto-grab size limit`}
              suffix={t` MB`}
              description={t`Larger releases become proposals you approve by hand.`}
              min={0}
              max={102400}
              decimalScale={0}
              value={autoGrabMb}
              onChange={setAutoGrabMb}
              disabled={!volumeSearch}
            />
          </SettingsDrillPage>
        )}
        {pages.page === 'approve' && (
          <SettingsDrillPage {...autoApproveMark}>
            <DrillBack ref={pages.backRef} title={<Trans>Approve automatically</Trans>} onBack={pages.back} />
            <Switch
              label={
                <>
                  {t`Approve volume releases automatically`}
                  <NewSettingPill id="auto-approve-volumes" />
                </>
              }
              description={t`Grabs a proposed digital release within the size ceiling on its own when the only reasons to wait are a missing volume range, chapters you don't have, or the auto-grab size. Anything Maki is unsure about still waits for you. It only replaces files the release is at least as good as, and they go to the trash. Checked on the next daily run or Search now.`}
              checked={autoApprove}
              onChange={(e) => setAutoApprove(e.currentTarget.checked)}
              disabled={!volumeSearch}
            />
            <SettingsNumberInput
              label={t`Automatic approval size ceiling (MB)`}
              description={t`Never approve a release larger than this on your behalf. The 12288 MB default is about 50 digital volumes.`}
              min={100}
              max={204800}
              decimalScale={0}
              value={autoApproveMb}
              onChange={setAutoApproveMb}
              disabled={!volumeSearch || !autoApprove}
              maw="22rem"
            />
          </SettingsDrillPage>
        )}
        {pages.page === 'limits' && (
          <SettingsDrillPage>
            <DrillBack ref={pages.backRef} title={<Trans>Search limits</Trans>} onBack={pages.back} />
            <div className="settings-field-grid">
              <SettingsNumberInput
                label={t`Missing chapters allowed per volume`}
                min={0}
                max={50}
                value={volumeMissingTolerance}
                onChange={setVolumeMissingTolerance}
                disabled={!volumeSearch}
              />
              <SettingsNumberInput
                label={t`Volume searches per run`}
                min={1}
                max={200}
                value={volumeSearchesPerRun}
                onChange={setVolumeSearchesPerRun}
                disabled={!volumeSearch}
              />
              <SettingsNumberInput
                label={t`Proposal expiry`}
                description={t`Days before a proposal you haven't approved expires.`}
                min={1}
                max={365}
                value={proposalExpiryDays}
                onChange={setProposalExpiryDays}
                disabled={!volumeSearch}
              />
            </div>
          </SettingsDrillPage>
        )}
      </SettingsDrill>
    </SettingsSection>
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

  return (
    <SettingsSection
      id="indexer"
      title={t`Indexer`}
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
        status={<ConnectionTestDetail testKey={testKey} mt={0} />}
      />
      {form.switching ? (
        <Text size="sm" c="var(--ink-3)" mt="md">
          <Trans>Save to switch to {selectedName}.</Trans>
        </Text>
      ) : (
        <IndexerOptionsSection form={options} />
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

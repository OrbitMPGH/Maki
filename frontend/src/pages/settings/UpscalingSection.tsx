import { useEffect, useRef, useState, type ReactNode } from 'react'
import { SettingsGroupTitle } from '../../components/settings/SettingsGroupTitle'
import {
  ActionIcon,
  Anchor,
  Badge,
  Button,
  Checkbox,
  Divider,
  Group,
  Modal,
  Select,
  Skeleton,
  Stack,
  Switch,
  Text,
  Tooltip,
} from '@mantine/core'
import { IconClockPlay, IconDatabase, IconDownload, IconGauge, IconPackage, IconRefresh, IconTrash } from '../../lib/icons'
import { notifications } from '../../lib/toast'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import { SettingsSection } from './SettingsSection'
import { SettingsNumberInput } from '../../components/settings/SettingsNumberInput'
import { SETTINGS_TARGET_EVENT, SettingsDrill, SettingsDrillPage } from '../../components/settings/SettingsDrill'
import { DrillBack, DrillRow, useDrillPages } from '../../components/ui/DrillPanel'
import { ModalFooter, ModalHeading } from '../../components/ui/ModalShell'
import { MODAL_SIZE } from '../../components/ui/modalSizes'
import { formatBytes, formatDecimal, formatList, formatNumber } from '../../format'
import { useLabel } from '../../i18n-context'
import { enhanceMethodInfo, type ModelRating } from '../reader/enhanceMethods'
import {
  gpuShortName,
  useClearUpscaleCache,
  useDeleteUpscaleModel,
  useDownloadUpscaleModel,
  useInstallGpuRuntime,
  useRecalibrateUpscaling,
  useRemoveGpuRuntime,
  useSaveUpscaling,
  useUpscaleBenchmark,
  useUpscaling,
  type PrepareAheadSettings,
  type PreparedState,
  type UpscaleCatalogEntry,
  type UpscaleCpuEngine,
  type UpscaleDevice,
  type UpscaleEngineState,
  type UpscaleGpu,
  type UpscaleGpuKind,
  type UpscaleModelEngine,
  type UpscalingSettings,
} from '../../api/upscaling'
import { MetaList } from '../../components/ui/MetaList'
import { EmptyState } from '../../components/ui/EmptyState'
import { ListError, SkeletonRows, listState } from '../../components/ui/ListState'
import { NewSettingPill } from '../../components/settings/NewSettingPill'
import { useNewControlMark } from './newSettings'
import { UpscalingSetupSummary, UpscalingSetupWizard } from './UpscalingSectionSetup'
import { GPU_KINDS, NOTICES_URL, RUNTIME_FAILURES, useGpuLabel, useGpuProblem } from './UpscalingSectionGpu'

const MB = 1024 ** 2

const sameModels = (a: string[], b: string[]) => a.length === b.length && a.every((id) => b.includes(id))

/** Models added since the last release, by the id of their Settings registry entry. */
const NEW_MODELS: Record<string, string> = { 'waifu2x-artscan-n2': 'upscaling-artscan-n2' }

const PREPARE_DEFAULTS: PrepareAheadSettings = { enabled: false, days: 14, series: 8, chapters: 1, mb: 4096 }

/** The Advanced modal's controls: a deep link to one of them opens the modal. */
const ADVANCED_TARGETS = ['upscaling-device', 'upscaling-cpu-engine', 'upscaling-jpeg-xl']

const samePrepare = (a?: PrepareAheadSettings, b?: PrepareAheadSettings) =>
  (a === undefined && b === undefined) ||
  (a !== undefined &&
    b !== undefined &&
    a.enabled === b.enabled &&
    a.days === b.days &&
    a.series === b.series &&
    a.chapters === b.chapters &&
    a.mb === b.mb)

type Page = 'main' | 'cache' | 'prepare'
const PARENTS: Record<Page, Page> = { main: 'main', cache: 'main', prepare: 'main' }

/**
 * Server-side page upscaling: which ONNX models readers may use, and how much CPU and disk they get. Turning it on
 * the first time opens the setup wizard; after that a summary of what setup chose leads the card, with the device,
 * engine, threads and JPEG XL in an Advanced modal. The models open in a modal; the page cache and prepare-ahead are
 * drill rows.
 */
export function UpscalingSection() {
  const { t } = useLingui()
  const label = useLabel()
  const [wizard, setWizard] = useState<{ opened: boolean; rerun: boolean }>({ opened: false, rerun: false })
  const stateQuery = useUpscaling(wizard.opened)
  const state = stateQuery.data
  const phase = listState(stateQuery)
  const save = useSaveUpscaling()
  const [draft, setDraft] = useState<UpscalingSettings | null>(null)
  const [modelsOpen, setModelsOpen] = useState(false)
  const [advancedOpen, setAdvancedOpen] = useState(false)
  const pages = useDrillPages<Page>('main', PARENTS)
  const openAdvanced = useRef(() => setAdvancedOpen(true))
  useEffect(() => {
    const listener = (event: Event) => {
      if (ADVANCED_TARGETS.includes((event as CustomEvent<string>).detail)) openAdvanced.current()
    }
    document.addEventListener(SETTINGS_TARGET_EVENT, listener)
    return () => document.removeEventListener(SETTINGS_TARGET_EVENT, listener)
  }, [])

  const saved = state?.settings
  const current = draft ?? saved
  const dirty =
    draft !== null &&
    saved !== undefined &&
    (draft.enabled !== saved.enabled ||
      draft.threads !== saved.threads ||
      draft.cacheMb !== saved.cacheMb ||
      draft.jpegXl !== saved.jpegXl ||
      draft.device !== saved.device ||
      draft.cpuEngine !== saved.cpuEngine ||
      !samePrepare(draft.prepare, saved.prepare) ||
      !sameModels(draft.models, saved.models))
  const update = (changes: Partial<UpscalingSettings>) => {
    if (current) setDraft({ ...current, ...changes })
  }
  const engine = state?.engine
  // With no GPU, Runs on would offer nothing and is not drawn, so the New tab must not point at it.
  const showDevice = !!engine?.openVino && engine.gpus.length > 0
  const showCpuEngine = !!engine?.openVino
  const engineIds = [...(showDevice ? ['upscaling-device'] : []), ...(showCpuEngine ? ['upscaling-cpu-engine'] : [])]
  // Setup, prepare ahead, Advanced and the models only appear once upscaling is on, so until then the New tab shows the switch.
  const offMark = useNewControlMark('upscaling-setup', 'prepare-ahead', 'upscaling-jpeg-xl', ...engineIds, ...Object.values(NEW_MODELS))
  const setupMark = useNewControlMark('upscaling-setup', 'upscaling-jpeg-xl', ...engineIds)
  const deviceMark = useNewControlMark('upscaling-device')
  const cpuEngineMark = useNewControlMark('upscaling-cpu-engine')
  const prepareMark = useNewControlMark('prepare-ahead')
  const modelsMark = useNewControlMark(...Object.values(NEW_MODELS))
  const setupDone = state?.setup?.state === 'done'
  const runSetup = () => {
    setAdvancedOpen(false)
    setWizard({ opened: true, rerun: true })
  }

  const nameOf = (id: string) => {
    const info = enhanceMethodInfo(`server:${id}`)
    return info ? label(info.label) : id
  }
  const ticked = current ? (state?.catalog ?? []).filter((m) => current.models.includes(m.id)) : []
  const jpegXlOn = current?.jpegXl !== false && saved?.jpegXlAvailable !== false
  const prepare = current?.prepare ?? PREPARE_DEFAULTS
  const prepared = saved?.prepare?.enabled ? state?.prepared : undefined

  return (
    <SettingsSection
      id="upscaling"
      title={<Trans>Server upscaling</Trans>}
      description={<Trans>Sharpens soft pages in the reader with models that run on this server.</Trans>}
      dirty={dirty}
      saving={save.isPending}
      // The server refuses an empty model list (error.upscaling.noModel).
      saveDisabled={draft !== null && draft.models.length === 0}
      onSave={() => {
        if (!draft) return
        save.mutate(draft, {
          onSuccess: () => {
            setDraft(null)
            notifications.show({ message: now`Saved`, color: 'var(--ok)' })
          },
        })
      }}
      onDiscard={() => setDraft(null)}
    >
      {phase === 'pending' && (
        <Stack className="delayed-fallback" aria-busy>
          <Group gap="sm" wrap="nowrap" align="flex-start">
            <Skeleton h={20} w={36} radius="xl" />
            <Stack gap={6} style={{ flex: 1 }}>
              <Skeleton h={12} w={180} radius="sm" />
              <Skeleton h={10} w="70%" radius="sm" />
            </Stack>
          </Group>
          <SkeletonRows rows={3} height={44} />
        </Stack>
      )}
      {phase === 'offline' && <EmptyState compact title={t`Not available offline`} />}
      {phase === 'error' && (
        <ListError
          title={t`Couldn't load the upscaling settings`}
          error={stateQuery.error}
          onRetry={stateQuery.refetch}
        />
      )}
      {current && state && (
        <Stack>
          <div {...(current.enabled ? {} : offMark)}>
            <Switch
              label={t`Enable server upscaling`}
              description={
                current.enabled || setupDone || !state.setup
                  ? t`Upscaled pages are kept in a disk cache. Nothing runs until a reader turns Enhance on.`
                  : t`Turning this on opens a short setup that finds the fastest way to upscale on this server. Nothing runs until a reader turns Enhance on.`
              }
              checked={current.enabled}
              onChange={(e) => {
                const on = e.currentTarget.checked
                // The first time, setup turns it on; closing setup leaves it off.
                if (on && state.setup && !setupDone && !saved?.enabled) setWizard({ opened: true, rerun: false })
                else update({ enabled: on })
              }}
            />
          </div>

          {current.enabled && (
            <>
              <Divider />
              {state.setup && (
                <UpscalingSetupSummary
                  state={state}
                  onRunSetup={runSetup}
                  onAdvanced={() => setAdvancedOpen(true)}
                  markProps={setupMark}
                />
              )}
              <Group justify="space-between" wrap="wrap" gap="md" {...modelsMark}>
                <Stack gap={2} className="settings-summary">
                  <SettingsGroupTitle>
                    <Trans>Models readers can pick</Trans>
                  </SettingsGroupTitle>
                  <Text size="sm" c="var(--ink-3)">
                    {ticked.length > 0 ? formatList(ticked.map((m) => nameOf(m.id))) : <Trans>None ticked</Trans>}
                  </Text>
                </Stack>
                <Button
                  variant="default"
                  size="sm"
                  leftSection={<IconPackage size={16} />}
                  onClick={() => setModelsOpen(true)}
                  style={{ flexShrink: 0 }}
                >
                  <Trans>Manage models</Trans>
                </Button>
              </Group>

              <SettingsDrill
                page={pages.page}
                depth={pages.depth}
                targets={['prepare-ahead', ...ADVANCED_TARGETS]}
                onTarget={pages.reset}
              >
                {pages.page === 'main' && (
                  <>
                    <DrillRow
                      ref={pages.rowRef('cache')}
                      icon={IconDatabase}
                      label={<Trans>Page cache</Trans>}
                      value={
                        <CacheSummary
                          bytes={state.cache.bytes - (state.prepared?.bytes ?? 0)}
                          files={state.cache.files}
                          limitMb={saved?.cacheMb ?? current.cacheMb}
                        />
                      }
                      onClick={() => pages.open('cache')}
                    />
                    {saved?.prepare && (
                      <DrillRow
                        ref={pages.rowRef('prepare')}
                        id="setting-prepare-ahead"
                        {...prepareMark}
                        icon={IconClockPlay}
                        label={
                          <>
                            <Trans>Prepare ahead</Trans>
                            <NewSettingPill id="prepare-ahead" />
                          </>
                        }
                        active={prepare.enabled}
                        value={
                          !prepare.enabled ? (
                            <Trans>Off</Trans>
                          ) : prepared ? (
                            <Plural value={prepared.chapters} one="On, # chapter held" other="On, # chapters held" />
                          ) : (
                            <Trans>On</Trans>
                          )
                        }
                        onClick={() => pages.open('prepare')}
                      />
                    )}
                  </>
                )}
                {pages.page === 'cache' && (
                  <SettingsDrillPage>
                    <DrillBack ref={pages.backRef} title={<Trans>Page cache</Trans>} onBack={pages.back} />
                    <SettingsNumberInput
                      label={t`Cache size (MB)`}
                      description={t`The oldest pages are dropped past this.`}
                      min={128}
                      value={current.cacheMb}
                      onChange={(cacheMb) => update({ cacheMb })}
                    />
                    <CacheUsage
                      bytes={state.cache.bytes - (state.prepared?.bytes ?? 0)}
                      files={state.cache.files}
                      limitMb={saved?.cacheMb ?? current.cacheMb}
                    />
                  </SettingsDrillPage>
                )}
                {pages.page === 'prepare' && (
                  <SettingsDrillPage {...prepareMark}>
                    <DrillBack ref={pages.backRef} title={<Trans>Prepare ahead</Trans>} onBack={pages.back} />
                    <PrepareAhead value={prepare} onChange={(next) => update({ prepare: next })} prepared={prepared} />
                  </SettingsDrillPage>
                )}
              </SettingsDrill>
            </>
          )}

          {!current.enabled && (
            <Text size="sm" c="var(--ink-3)">
              <Trans>
                The models are third-party files under their own licences. The non-commercial ones bind anyone who
                receives them.
              </Trans>{' '}
              <Anchor href={NOTICES_URL} target="_blank" rel="noreferrer" size="sm">
                <Trans>Third-party notices</Trans>
              </Anchor>
            </Text>
          )}
        </Stack>
      )}

      {current && state && (
        <Modal
          opened={advancedOpen}
          onClose={() => setAdvancedOpen(false)}
          size={MODAL_SIZE.default}
          closeButtonProps={{ 'aria-label': t`Close` }}
          title={
            <ModalHeading
              title={t`Advanced`}
              description={t`Setup chooses these. A value set here stays until you change it or run setup again.`}
            />
          }
        >
          <Stack gap="md">
            {showDevice && engine && (
              <div id="setting-upscaling-device" {...deviceMark}>
                <RunsOn
                  engine={engine}
                  value={current.device ?? 'auto'}
                  saved={saved?.device ?? 'auto'}
                  onChange={(device) => update({ device })}
                />
              </div>
            )}
            {showCpuEngine && engine && (
              <div id="setting-upscaling-cpu-engine" {...cpuEngineMark}>
                <CpuEngine
                  engine={engine}
                  value={current.cpuEngine ?? 'auto'}
                  saved={saved?.cpuEngine ?? 'auto'}
                  onChange={(cpuEngine) => update({ cpuEngine })}
                  nameOf={nameOf}
                />
              </div>
            )}
            <SettingsNumberInput
              label={t`Threads per page`}
              min={1}
              max={current.maxThreads ?? saved?.maxThreads}
              value={current.threads}
              onChange={(threads) => update({ threads })}
            />
            <div id="setting-upscaling-jpeg-xl">
              <Switch
                label={
                  <>
                    {t`JPEG XL for colour pages`}
                    <NewSettingPill id="upscaling-jpeg-xl" />
                  </>
                }
                description={
                  saved?.jpegXlAvailable === false
                    ? t`Not available: this build of Maki has no JPEG XL library, so colour pages are WebP.`
                    : t`Smaller files and smooth dark gradients where WebP shows blocks. Browsers that can't show JPEG XL, such as Edge, get WebP. Grey pages are always WebP.`
                }
                disabled={saved?.jpegXlAvailable === false}
                checked={jpegXlOn}
                onChange={(e) => update({ jpegXl: e.currentTarget.checked })}
              />
            </div>
          </Stack>
          <ModalFooter status={dirty ? <Trans>Save the card to apply your changes.</Trans> : undefined}>
            {state.setup && (
              <Button variant="default" leftSection={<IconRefresh size={16} />} onClick={runSetup}>
                {setupDone ? <Trans>Run setup again</Trans> : <Trans>Run setup</Trans>}
              </Button>
            )}
            <Button onClick={() => setAdvancedOpen(false)}>
              <Trans>Done</Trans>
            </Button>
          </ModalFooter>
        </Modal>
      )}

      {state && (
        <UpscalingSetupWizard
          opened={wizard.opened}
          rerun={wizard.rerun}
          state={state}
          onClose={() => setWizard((w) => ({ ...w, opened: false }))}
          onFinished={(saved) => {
            // Setup saved these; anything else edited on the card stays a draft.
            setDraft((d) =>
              d ? { ...d, enabled: saved.enabled, device: saved.device, cpuEngine: saved.cpuEngine, models: saved.models } : null,
            )
            setWizard((w) => ({ ...w, opened: false }))
          }}
        />
      )}

      {current && state && (
        <Modal
          opened={modelsOpen}
          onClose={() => setModelsOpen(false)}
          size={MODAL_SIZE.wide}
          keepMounted
          title={
            <ModalHeading
              title={t`Upscaling models`}
              description={t`Saving a ticked model that isn't downloaded yet starts its download.`}
            />
          }
        >
          <Stack gap="md">
            <div className="upscale-models">
              <div className="upscale-models-head" aria-hidden>
                <span>
                  <Trans>Model</Trans>
                </span>
                <span>
                  <Trans>Speed</Trans>
                </span>
                <span>
                  <Trans>Quality</Trans>
                </span>
                <span>
                  <Trans>Sample page</Trans>
                </span>
                <span>
                  <Trans>Status</Trans>
                </span>
                <span />
              </div>
              {state.catalog.map((model) => (
                <ModelRow
                  key={model.id}
                  model={model}
                  gpu={model.gpuOnly ? gpuFor(model.id, current.device ?? 'auto', engine) : null}
                  checked={current.models.includes(model.id)}
                  onToggle={(on) =>
                    update({
                      models: on ? [...current.models, model.id] : current.models.filter((id) => id !== model.id),
                    })
                  }
                />
              ))}
            </div>
            <Text size="sm" c="var(--ink-3)">
              <Trans>
                The models are third-party files under their own licences. The non-commercial ones bind anyone who
                receives them.
              </Trans>{' '}
              <Anchor href={NOTICES_URL} target="_blank" rel="noreferrer" size="sm">
                <Trans>Third-party notices</Trans>
              </Anchor>
            </Text>
          </Stack>
          <ModalFooter status={dirty ? <Trans>Save the card to apply your picks.</Trans> : undefined}>
            <Button onClick={() => setModelsOpen(false)}>
              <Trans>Done</Trans>
            </Button>
          </ModalFooter>
        </Modal>
      )}
    </SettingsSection>
  )
}

/**
 * Where a GPU-only model stands: whether an Intel GPU the device setting would use is there (so it can be ticked), and
 * once it is enabled, what its GPU checks wait on.
 */
interface ModelGpu {
  usable: boolean
  cpuChosen: boolean
  waiting: UpscaleModelEngine['waiting']
}

function gpuFor(id: string, device: UpscaleDevice, engine: UpscaleEngineState | undefined): ModelGpu {
  const usable = !!engine?.openVino && gpusFor(device, engine.gpus).some((g) => g.problem === null)
  const running = engine?.models.find((m) => m.model === id)
  return { usable, cpuChosen: device === 'cpu', waiting: running?.engine === 'none' ? (running.waiting ?? 'checking') : null }
}

/** The GPUs a device value would use: Automatic only takes a discrete card. */
function gpusFor(value: UpscaleDevice, gpus: UpscaleGpu[]) {
  if (value === 'cpu') return []
  const kind: UpscaleGpuKind = value === 'gpu:integrated' ? 'integrated' : 'discrete'
  return gpus.filter((g) => g.kind === kind)
}

/** The device pages run on: Automatic, each Intel GPU found, or the CPU. */
function RunsOn({
  engine,
  value,
  saved,
  onChange,
}: {
  engine: UpscaleEngineState
  value: UpscaleDevice
  saved: UpscaleDevice
  onChange: (value: UpscaleDevice) => void
}) {
  const { t } = useLingui()
  const label = useLabel()
  const gpuLabel = useGpuLabel()
  const problemOf = useGpuProblem()
  const install = useInstallGpuRuntime()
  const remove = useRemoveGpuRuntime()
  const runtime = engine.gpuRuntime
  const kinds = [...new Map(engine.gpus.map((g) => [g.kind, g])).values()]
  const data = [
    { value: 'auto', label: t`Automatic` },
    ...kinds.map((g) => ({ value: `gpu:${g.kind}`, label: gpuLabel(g), disabled: g.problem !== null })),
    { value: 'cpu', label: t`CPU` },
  ]
  const missing = value !== 'auto' && value !== 'cpu' && !data.some((d) => d.value === value)
  if (missing) {
    data.splice(data.length - 1, 0, {
      value,
      label: label(GPU_KINDS[value === 'gpu:integrated' ? 'integrated' : 'discrete']),
      disabled: true,
    })
  }

  const wanted = gpusFor(value, engine.gpus)
  const troubled = wanted.find((g) => g.problem) ?? (value === 'auto' ? engine.gpus.find((g) => g.problem) : undefined)
  let description: ReactNode = null
  if (runtime?.state === 'installing') {
    const percent = runtime.percent ?? 0
    description = t`Downloading Intel's GPU runtime, ${percent}%. Pages run on the CPU until it is ready.`
  } else if (runtime?.state === 'failed') {
    description = (
      <>
        {label(RUNTIME_FAILURES[runtime.problem ?? ''] ?? RUNTIME_FAILURES.downloadFailed)}{' '}
        <Button variant="subtle" size="compact-xs" loading={install.isPending} onClick={() => install.mutate(undefined)}>
          <Trans>Try again</Trans>
        </Button>
      </>
    )
  } else if (troubled?.problem) {
    description = problemOf(gpuLabel(troubled), troubled.problem)
  } else if (missing) {
    description = t`The chosen GPU was not found, so pages run on the CPU.`
  } else if (wanted.length > 0 && (runtime?.state === 'missing' || runtime?.state === 'notNeeded')) {
    description = t`The first use downloads Intel's GPU runtime, about 110 MB.`
  } else if (
    value === 'cpu' &&
    saved === 'cpu' &&
    runtime?.state === 'installed' &&
    runtime.source === 'download' &&
    runtime.bytes !== null
  ) {
    const size = formatBytes(runtime.bytes)
    description = (
      <>
        <Trans>Intel's GPU runtime is installed ({size}).</Trans>{' '}
        <Button
          variant="subtle"
          size="compact-xs"
          color="var(--danger)"
          loading={remove.isPending}
          onClick={() => remove.mutate(undefined)}
        >
          <Trans>Remove</Trans>
        </Button>
      </>
    )
  }

  return (
    <Select
      label={
        <>
          {t`Runs on`}
          <NewSettingPill id="upscaling-device" />
        </>
      }
      description={description}
      styles={{ wrapper: { maxWidth: 260 } }}
      data={data}
      value={value}
      onChange={(next) => next && onChange(next as UpscaleDevice)}
      allowDeselect={false}
    />
  )
}

/** The engine that runs pages on the CPU, chosen by measuring both on Automatic. */
function CpuEngine({
  engine,
  value,
  saved,
  onChange,
  nameOf,
}: {
  engine: UpscaleEngineState
  value: UpscaleCpuEngine
  saved: UpscaleCpuEngine
  onChange: (value: UpscaleCpuEngine) => void
  nameOf: (id: string) => string
}) {
  const { t } = useLingui()
  const recalibrate = useRecalibrateUpscaling()
  const forced = engine.forced !== null
  const measuring = engine.calibration === 'running' || engine.calibration === 'due'
  const measured = engine.models.filter((m) => m.measured !== null && m.engine !== 'openvino-gpu')
  let description: string | undefined
  if (forced) {
    description = t`Set by MAKI_UPSCALE_ENGINE.`
  } else if (measuring) {
    description = t`Measuring which engine is faster on this server.`
  } else if (value === 'auto' && saved === 'auto' && measured.length > 0) {
    // The measured winner and the models it runs, one sentence per engine.
    const lines: string[] = []
    const openVino = measured.filter((m) => m.engine === 'openvino-cpu')
    const onnx = measured.filter((m) => m.engine === 'onnxruntime')
    if (openVino.length > 0) {
      const models = formatList(openVino.map((m) => nameOf(m.model)))
      lines.push(t`Using OpenVINO for ${models}.`)
    }
    if (onnx.length > 0) {
      const models = formatList(onnx.map((m) => nameOf(m.model)))
      lines.push(t`Using ONNX Runtime for ${models}.`)
    }
    description = lines.join(' ')
  }

  return (
    <Select
      label={
        <>
          {t`CPU engine`}
          <NewSettingPill id="upscaling-cpu-engine" />
        </>
      }
      description={description}
      styles={{ wrapper: { maxWidth: 260 } }}
      data={[
        { value: 'auto', label: t`Automatic` },
        { value: 'onnxruntime', label: 'ONNX Runtime' },
        { value: 'openvino', label: 'OpenVINO' },
      ]}
      value={forced ? engine.forced : value}
      disabled={forced}
      onChange={(next) => next && onChange(next as UpscaleCpuEngine)}
      allowDeselect={false}
      inputContainer={(input) =>
        value === 'auto' && !forced ? (
          <Group gap="xs" wrap="nowrap">
            <div style={{ flex: '0 1 260px', minWidth: 0 }}>{input}</div>
            <Button
              variant="subtle"
              size="xs"
              loading={recalibrate.isPending}
              disabled={measuring}
              onClick={() => recalibrate.mutate(undefined)}
              style={{ flexShrink: 0 }}
            >
              <Trans>Measure again</Trans>
            </Button>
          </Group>
        ) : (
          input
        )
      }
    />
  )
}

function StatusBadge({ status, bundled }: { status: UpscaleCatalogEntry['status']; bundled?: boolean }) {
  if (bundled && status === 'ready') {
    return (
      <Badge size="sm" variant="light" color="var(--ok)">
        <Trans>Included</Trans>
      </Badge>
    )
  }
  switch (status) {
    case 'ready':
      return (
        <Badge size="sm" variant="light" color="var(--ok)">
          <Trans>Ready</Trans>
        </Badge>
      )
    case 'downloading':
      return (
        <Badge size="sm" variant="light" color="var(--info)">
          <Trans>Downloading</Trans>
        </Badge>
      )
    case 'failed':
      return (
        <Badge size="sm" variant="light" color="var(--danger)">
          <Trans>Failed</Trans>
        </Badge>
      )
    default:
      return (
        <Badge size="sm" variant="light" color="var(--neutral)">
          <Trans>Missing</Trans>
        </Badge>
      )
  }
}

/** One model as a two-line table row: name, ratings, speed test, status and its file action, then its details. */
function ModelRow({
  model,
  gpu,
  checked,
  onToggle,
}: {
  model: UpscaleCatalogEntry
  /** Null unless the model runs only on a GPU. */
  gpu: ModelGpu | null
  checked: boolean
  onToggle: (on: boolean) => void
}) {
  const { t } = useLingui()
  const label = useLabel()
  const download = useDownloadUpscaleModel()
  const remove = useDeleteUpscaleModel()
  const benchmark = useUpscaleBenchmark()
  const info = enhanceMethodInfo(`server:${model.id}`)
  const name = info ? label(info.label) : model.id
  const hint = info ? label(info.hint) : null
  const size = model.bytes === null ? null : formatBytes(model.bytes)
  const ready = model.status === 'ready'
  const seconds = benchmark.data ? formatDecimal(benchmark.data.seconds) : null
  const ran = benchmark.data
  const device =
    ran?.engine === 'openvino-gpu' && ran.device
      ? gpuShortName(ran.device)
      : ran?.engine === 'openvino-cpu'
        ? t`the CPU with OpenVINO`
        : t`the CPU`
  const testedLabel = ran?.engine ? t`${seconds} s per sample page on ${device}. Test ${name} again` : t`${seconds} s per sample page. Test ${name} again`
  const newId = NEW_MODELS[model.id]
  // The settings registry check reads these marks spelled out, so a new model's row names its entry literally.
  const artScanMark = useNewControlMark('upscaling-artscan-n2')
  const artScan = model.id === 'waifu2x-artscan-n2'
  const deleteLabel = t`Delete ${name}`
  const downloadLabel = model.status === 'failed' ? t`Try downloading ${name} again` : t`Download ${name}`
  // A GPU-only model that can't be ticked yet says why; a ticked one says why readers still get the fallback.
  const blocked = gpu !== null && !gpu.usable && !checked
  let gpuNote: { text: string; tone: 'quiet' | 'danger' } | null = null
  if (gpu && (blocked || gpu.waiting === 'noGpu')) {
    gpuNote = {
      text: gpu.cpuChosen
        ? t`Runs only on an Intel GPU, and Runs on is set to CPU.`
        : t`Runs only on an Intel GPU, and this server has none Maki can use.`,
      tone: 'quiet',
    }
  } else if (gpu?.waiting === 'checking') {
    gpuNote = {
      text: t`The GPU checks for this model have not passed yet. They start with the first page or a speed test, and readers get the browser fallback until then.`,
      tone: 'quiet',
    }
  } else if (gpu?.waiting === 'failed') {
    gpuNote = { text: t`The GPU failed a check for this model, so readers get the browser fallback.`, tone: 'danger' }
  }

  return (
    <div className="upscale-model" id={artScan ? 'setting-upscaling-artscan-n2' : undefined} {...(artScan ? artScanMark : {})}>
      <Group gap="xs" wrap="nowrap" className="upscale-model-name">
        <Checkbox
          label={
            <>
              {name}
              {artScan ? <NewSettingPill id="upscaling-artscan-n2" /> : newId && <NewSettingPill id={newId} />}
            </>
          }
          checked={checked}
          disabled={blocked}
          onChange={(e) => onToggle(e.currentTarget.checked)}
        />
        {info?.recommended && (
          <Badge size="sm" variant="light" color="var(--brand)">
            <Trans>Recommended</Trans>
          </Badge>
        )}
      </Group>
      {info?.speed && info.quality ? (
        <Ratings speed={info.speed} quality={info.quality} />
      ) : (
        <>
          <span />
          <span />
        </>
      )}
      <span>
        <Tooltip label={testedLabel} disabled={!seconds}>
          <Button
            variant={seconds ? 'subtle' : 'default'}
            size="xs"
            leftSection={<IconGauge size={16} />}
            disabled={!ready || (gpu !== null && (!gpu.usable || (gpu.waiting !== null && gpu.waiting !== 'checking')))}
            loading={benchmark.isPending}
            onClick={() => benchmark.mutate(model.id)}
            aria-label={seconds ? testedLabel : t`Test speed of ${name}`}
          >
            {seconds ? <Trans>{seconds} s</Trans> : <Trans>Test</Trans>}
          </Button>
        </Tooltip>
      </span>
      <span>
        <StatusBadge status={model.status} bundled={model.bundled} />
      </span>
      <span className="upscale-model-action">
        {model.bundled ? null : ready ? (
          <Tooltip label={deleteLabel}>
            <ActionIcon
              variant="subtle"
              color="var(--danger)"
              aria-label={deleteLabel}
              loading={remove.isPending}
              onClick={() => remove.mutate(model.id)}
            >
              <IconTrash size={16} />
            </ActionIcon>
          </Tooltip>
        ) : (
          <Tooltip label={downloadLabel}>
            <ActionIcon
              variant="subtle"
              aria-label={downloadLabel}
              disabled={model.status === 'downloading' || blocked}
              loading={download.isPending}
              onClick={() => download.mutate(model.id)}
            >
              <IconDownload size={16} />
            </ActionIcon>
          </Tooltip>
        )}
      </span>
      <div className="upscale-model-meta">
        <Text component="div" size="xs" c="var(--ink-3)">
          <MetaList
            items={[
              hint,
              size,
              model.license,
              <Anchor key="author" href={model.source} target="_blank" rel="noreferrer" size="xs">
                {model.author}
              </Anchor>,
            ]}
          />
        </Text>
        {model.status === 'failed' && model.error && (
          <Text size="xs" c="var(--danger-fg)">
            {model.error}
          </Text>
        )}
        {gpuNote && (
          <Text size="xs" c={gpuNote.tone === 'danger' ? 'var(--danger-fg)' : 'var(--ink-3)'}>
            {gpuNote.text}
          </Text>
        )}
      </div>
    </div>
  )
}

function Ratings({ speed, quality }: { speed: ModelRating; quality: ModelRating }) {
  const { t } = useLingui()
  const speeds = { 1: t`Very slow`, 2: t`Slow`, 3: t`Medium`, 4: t`Fast`, 5: t`Very fast` }
  const qualities = { 1: t`Basic`, 2: t`Fair`, 3: t`Good`, 4: t`High`, 5: t`Best` }
  return (
    <>
      <Rating label={t`Speed`} value={speed} word={speeds[speed]} />
      <Rating label={t`Quality`} value={quality} word={qualities[quality]} />
    </>
  )
}

function Rating({ label, value, word }: { label: string; value: ModelRating; word: string }) {
  return (
    <Group gap={6} wrap="nowrap" aria-label={`${label}: ${word}`} role="img">
      <Text size="xs" c="var(--ink-3)" aria-hidden className="upscale-model-rating-label">
        {label}
      </Text>
      <Group gap={3} wrap="nowrap" aria-hidden>
        {[1, 2, 3, 4, 5].map((step) => (
          <span
            key={step}
            style={{
              width: 7,
              height: 7,
              borderRadius: '50%',
              background: step <= value ? 'var(--brand)' : 'var(--border-strong)',
            }}
          />
        ))}
      </Group>
      <Text size="xs" c="var(--ink-2)" aria-hidden>
        {word}
      </Text>
    </Group>
  )
}

function PrepareAhead({
  value,
  onChange,
  prepared,
}: {
  value: PrepareAheadSettings
  onChange: (value: PrepareAheadSettings) => void
  prepared?: PreparedState
}) {
  const { t } = useLingui()
  const set = (changes: Partial<PrepareAheadSettings>) => onChange({ ...value, ...changes })
  return (
    <>
      <Switch
        label={
          <>
            {t`Prepare chapters ahead`}
            <NewSettingPill id="prepare-ahead" />
          </>
        }
        description={t`Upscales the next chapters of series set to Reading while nobody is reading. Only series with Enhance on Always and a server model count; Auto is left out.`}
        checked={value.enabled}
        onChange={(e) => set({ enabled: e.currentTarget.checked })}
      />
      {value.enabled && (
        <>
          <div className="settings-field-grid">
            <SettingsNumberInput
              label={t`Read within (days)`}
              description={t`Series read longer ago are left alone.`}
              min={1}
              max={365}
              value={value.days}
              onChange={(days) => set({ days })}
            />
            <SettingsNumberInput
              label={t`Series per reader`}
              description={t`The most recently read ones go first.`}
              min={1}
              max={100}
              value={value.series}
              onChange={(series) => set({ series })}
            />
            <SettingsNumberInput
              label={t`Chapters per series`}
              description={t`From the chapter you would open next.`}
              min={1}
              max={3}
              value={value.chapters}
              onChange={(chapters) => set({ chapters })}
            />
            <SettingsNumberInput
              label={t`Space (MB)`}
              description={t`Prepared pages are kept until read, apart from the cache size.`}
              min={256}
              value={value.mb}
              onChange={(mb) => set({ mb })}
            />
          </div>
          {prepared && <PreparedUsage prepared={prepared} limitMb={value.mb} />}
        </>
      )}
    </>
  )
}

function PreparedUsage({ prepared, limitMb }: { prepared: PreparedState; limitMb: number }) {
  const used = `${formatNumber(Math.round(prepared.bytes / MB))} MB`
  const limit = `${formatNumber(limitMb)} MB`
  const chapters = prepared.chapters
  const waiting = prepared.waiting
  return (
    <Text size="sm">
      <Plural value={chapters} one={`# chapter held, ${used} of ${limit}`} other={`# chapters held, ${used} of ${limit}`} />
      {waiting > 0 && (
        <>
          {' · '}
          <Plural value={waiting} one="# page still to make" other="# pages still to make" />
        </>
      )}
    </Text>
  )
}

function CacheSummary({ bytes, files, limitMb }: { bytes: number; files: number; limitMb: number }) {
  const used = `${formatNumber(Math.round(bytes / MB))} MB`
  const limit = `${formatNumber(limitMb)} MB`
  return <Plural value={files} one={`${used} of ${limit}, # page`} other={`${used} of ${limit}, # pages`} />
}

function CacheUsage({ bytes, files, limitMb }: { bytes: number; files: number; limitMb: number }) {
  const clear = useClearUpscaleCache()
  return (
    <Group justify="space-between" wrap="wrap" gap="sm">
      <Text size="sm">
        <CacheSummary bytes={bytes} files={files} limitMb={limitMb} />
      </Text>
      <Button
        variant="light"
        color="var(--danger)"
        size="xs"
        leftSection={<IconTrash size={16} />}
        disabled={files === 0}
        loading={clear.isPending}
        onClick={() => clear.mutate(undefined)}
      >
        <Trans>Clear cache</Trans>
      </Button>
    </Group>
  )
}

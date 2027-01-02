import { useState, type ReactNode } from 'react'
import { ActionIcon, Anchor, Badge, Button, Checkbox, Group, Skeleton, Stack, Switch, Text } from '@mantine/core'
import {
  IconClockPlay,
  IconDatabase,
  IconDownload,
  IconGauge,
  IconPackage,
  IconRefresh,
  IconServer,
  IconTrash,
  IconWand,
} from '../../lib/icons'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { SettingsSection } from './SettingsSection'
import { SettingsSummary } from './SettingsGroup'
import { SettingsNumberInput } from '../../components/settings/SettingsNumberInput'
import { useSettingsTarget } from '../../components/settings/settingsTarget'
import { SettingsRowsDrill, SettingsRowsDrillPage } from '../../components/settings/SettingsRowsDrill'
import { SettingRow } from '../../components/settings/SettingRow'
import { SettingSelect } from '../../components/settings/SettingControls'
import { SettingsRows, SettingsRowsBlock } from '../../components/settings/SettingsRow'
import { useInstantSave } from '../../components/settings/useInstantSave'
import { stillWaiting } from '../../components/settings/useWaitingFields'
import { useDrillPages } from '../../components/ui/DrillPanel'
import { Modal } from '../../components/ui/Modal'
import { Panel } from '../../components/ui/Panel'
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
  type UpscalingPatch,
} from '../../api/upscaling'
import { MetaList } from '../../components/ui/MetaList'
import { EmptyState } from '../../components/ui/EmptyState'
import { ListError, SkeletonRows, listState } from '../../components/ui/ListState'
import { NewSettingPill } from '../../components/settings/NewSettingPill'
import { useNewControlMark } from './newSettings'
import { UpscalingSetupSummary, UpscalingSetupWizard } from './UpscalingSectionSetup'
import { GPU_KINDS, NOTICES_URL, RUNTIME_FAILURES, gpuInUse, useGpuLabel, useGpuProblem } from './UpscalingSectionGpu'
import { Tooltip } from '../../components/ui/Tooltip'

const MB = 1024 ** 2

const sameModels = (a: string[], b: string[]) => a.length === b.length && a.every((id) => b.includes(id))

/** Models added since the last release, by the id of their Settings registry entry. */
const NEW_MODELS: Record<string, string> = { 'maki-2x-pro': 'upscaling-maki-2x-pro' }

const PREPARE_DEFAULTS: PrepareAheadSettings = { enabled: false, days: 14, series: 8, chapters: 1, mb: 4096 }

/** The Advanced modal's controls: a deep link to one of them opens the modal. */
const ADVANCED_TARGETS = ['upscaling-device', 'upscaling-cpu-engine', 'upscaling-jpeg-xl']

/** What waits for Save: a save of these downloads models, fetches a runtime, stops a measurement or empties the cache. */
type Draft = Pick<UpscalingPatch, 'models' | 'threads' | 'cacheMb' | 'device' | 'cpuEngine'> & {
  prepare?: Partial<Omit<PrepareAheadSettings, 'enabled'>>
}

type Page = 'main' | 'cache' | 'prepare'
const PARENTS: Record<Page, Page> = { main: 'main', cache: 'main', prepare: 'main' }

/**
 * Server-side page upscaling: which ONNX models readers may use, and how much CPU and disk they get. Turning it on
 * the first time opens the setup wizard; after that a summary of what setup chose leads the card, with the device,
 * engine, threads and JPEG XL in an Advanced modal. The models open in a modal; the page cache and prepare-ahead open
 * pages. The three switches save at once, everything else with the card.
 */
export function UpscalingSection() {
  const { t } = useLingui()
  const label = useLabel()
  const [wizard, setWizard] = useState<{ opened: boolean; rerun: boolean }>({ opened: false, rerun: false })
  const stateQuery = useUpscaling(wizard.opened)
  const state = stateQuery.data
  const phase = listState(stateQuery)
  const save = useSaveUpscaling()
  const { mutateAsync } = useSaveUpscaling({ optimistic: true })
  const [draft, setDraft] = useState<Draft>({})
  const [modelsOpen, setModelsOpen] = useState(false)
  const [advancedOpen, setAdvancedOpen] = useState(false)
  const pages = useDrillPages<Page>('main', PARENTS)
  // Never claimed: what holds the card opens it too, and scrolls to it.
  useSettingsTarget((id) => {
    if (ADVANCED_TARGETS.includes(id)) setAdvancedOpen(true)
    return false
  })

  const saved = state?.settings
  const current = saved && { ...saved, ...draft, prepare: { ...(saved.prepare ?? PREPARE_DEFAULTS), ...draft.prepare } }
  const storedPrepare = saved?.prepare ?? PREPARE_DEFAULTS
  const unsaved =
    saved && current
      ? [
          !sameModels(current.models, saved.models) && t`Models readers can pick`,
          current.cacheMb !== saved.cacheMb && t`Cache size (MB)`,
          current.prepare.days !== storedPrepare.days && t`Read within (days)`,
          current.prepare.series !== storedPrepare.series && t`Series per reader`,
          current.prepare.chapters !== storedPrepare.chapters && t`Chapters per series`,
          current.prepare.mb !== storedPrepare.mb && t`Space (MB)`,
          current.device !== saved.device && t`Runs on`,
          current.cpuEngine !== saved.cpuEngine && t`CPU engine`,
          current.threads !== saved.threads && t`Threads per page`,
        ].filter((name) => name !== false)
      : []
  const dirty = unsaved.length > 0
  const update = (changes: Draft) => setDraft((d) => ({ ...d, ...changes }))
  const enabled = useInstantSave({ value: saved?.enabled ?? false, save: (on) => mutateAsync({ enabled: on }) })
  const prepareAhead = useInstantSave({
    value: storedPrepare.enabled,
    save: (on) => mutateAsync({ prepare: { enabled: on } }),
  })
  const jpegXl = useInstantSave({ value: saved?.jpegXl !== false, save: (on) => mutateAsync({ jpegXl: on }) })
  const engine = state?.engine
  // With no GPU, Runs on would offer nothing and is not drawn, so the New tab must not point at it.
  const showDevice = !!engine?.openVino && engine.gpus.length > 0
  const showCpuEngine = !!engine?.openVino
  const engineIds = [...(showDevice ? ['upscaling-device'] : []), ...(showCpuEngine ? ['upscaling-cpu-engine'] : [])]
  // Setup, prepare ahead, Advanced and the models only appear once upscaling is on, so until then the New tab shows the switch.
  const offMark = useNewControlMark('upscaling-setup', 'prepare-ahead', 'upscaling-jpeg-xl', ...engineIds, ...Object.values(NEW_MODELS))
  const setupMark = useNewControlMark('upscaling-setup', 'upscaling-jpeg-xl', ...engineIds)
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
  const prepared = saved?.prepare?.enabled ? state?.prepared : undefined
  const stored = saved ? (state?.catalog ?? []).filter((m) => saved.models.includes(m.id)).map((m) => nameOf(m.id)) : []
  const model = stored[0]
  const others = stored.length - 1
  const device = gpuInUse(engine) ?? t`CPU`

  return (
    <SettingsSection
      id="upscaling"
      title={<Trans>Server upscaling</Trans>}
      icon={IconWand}
      summary={
        <SettingsSummary query={stateQuery}>
          {() => {
            if (!saved?.enabled) return <Trans>Off</Trans>
            const running = !model ? (
              <Trans key="on">On</Trans>
            ) : others > 0 ? (
              <Plural
                key="on"
                value={others}
                one={`${model} and # more on ${device}`}
                other={`${model} and # more on ${device}`}
              />
            ) : (
              <Trans key="on">
                {model} on {device}
              </Trans>
            )
            const noSetup = state?.setup && !setupDone && (
              <span key="setup" className="settings-value" data-tone="warn">
                <Trans>Not set up</Trans>
              </span>
            )
            return noSetup ? <MetaList inline items={[noSetup, running]} /> : running
          }}
        </SettingsSummary>
      }
      description={<Trans>Sharpens soft pages in the reader with models that run on this server.</Trans>}
      dirty={dirty}
      unsaved={unsaved}
      saving={save.isPending}
      saveError={save.error}
      savedAt={save.isSuccess ? save.submittedAt : 0}
      // The server refuses an empty model list (error.upscaling.noModel).
      saveDisabled={current?.models.length === 0}
      onSave={() => save.mutate(draft, { onSuccess: () => setDraft((d) => stillWaiting(d, draft)) })}
      onDiscard={() => {
        setDraft({})
        save.reset()
      }}
      panelProps={{ p: 0 }}
    >
      {phase !== 'ready' && (
        <SettingsRowsBlock>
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
        </SettingsRowsBlock>
      )}
      {current && state && (
        <>
          <SettingsRows>
            <div {...(enabled.value ? {} : offMark)}>
              <SettingRow
                icon={IconServer}
                label={t`Enable server upscaling`}
                hint={
                  enabled.value || setupDone || !state.setup
                    ? t`Upscaled pages are kept in a disk cache. Nothing runs until a reader turns Enhance on.`
                    : t`Turning this on opens a short setup that finds the fastest way to upscale on this server. Nothing runs until a reader turns Enhance on.`
                }
                cue={enabled.cue}
                control={
                  <Switch
                    checked={enabled.value}
                    onChange={(e) => {
                      const on = e.currentTarget.checked
                      // The first time, setup turns it on; closing setup leaves it off.
                      if (on && state.setup && !setupDone) setWizard({ opened: true, rerun: false })
                      else enabled.change(on)
                    }}
                  />
                }
              />
            </div>
          </SettingsRows>

          {enabled.value && (
            <>
              {state.setup && (
                <SettingsRowsBlock>
                  <UpscalingSetupSummary
                    state={state}
                    onRunSetup={runSetup}
                    onAdvanced={() => setAdvancedOpen(true)}
                    markProps={setupMark}
                  />
                </SettingsRowsBlock>
              )}
              <SettingsRows>
                <div {...modelsMark}>
                  <SettingRow
                    icon={IconPackage}
                    label={<Trans>Models readers can pick</Trans>}
                    value={ticked.length > 0 ? formatList(ticked.map((m) => nameOf(m.id))) : <Trans>None ticked</Trans>}
                    onOpen={() => setModelsOpen(true)}
                  />
                </div>
              </SettingsRows>

              <SettingsRowsDrill
                page={pages.page}
                depth={pages.depth}
                targets={['prepare-ahead', ...ADVANCED_TARGETS]}
                onTarget={pages.reset}
              >
                {pages.page === 'main' && (
                  <SettingsRows>
                    <SettingRow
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
                      onOpen={() => pages.open('cache')}
                    />
                    {saved?.prepare && (
                      <SettingRow
                        ref={pages.rowRef('prepare')}
                        settingId="prepare-ahead"
                        icon={IconClockPlay}
                        label={<Trans>Prepare ahead</Trans>}
                        value={
                          !prepareAhead.value ? (
                            <Trans>Off</Trans>
                          ) : prepared ? (
                            <Plural value={prepared.chapters} one="On, # chapter held" other="On, # chapters held" />
                          ) : (
                            <Trans>On</Trans>
                          )
                        }
                        onOpen={() => pages.open('prepare')}
                      />
                    )}
                  </SettingsRows>
                )}
                {pages.page === 'cache' && (
                  <SettingsRowsDrillPage title={<Trans>Page cache</Trans>} backRef={pages.backRef} onBack={pages.back}>
                    <SettingsRows>
                      <SettingRow
                        label={t`Cache size (MB)`}
                        hint={t`The oldest pages are dropped past this.`}
                        control={
                          <SettingsNumberInput min={128} value={current.cacheMb} onChange={(cacheMb) => update({ cacheMb })} />
                        }
                      />
                    </SettingsRows>
                    <SettingsRowsBlock>
                      <CacheUsage
                        bytes={state.cache.bytes - (state.prepared?.bytes ?? 0)}
                        files={state.cache.files}
                        limitMb={saved?.cacheMb ?? current.cacheMb}
                      />
                    </SettingsRowsBlock>
                  </SettingsRowsDrillPage>
                )}
                {pages.page === 'prepare' && (
                  <SettingsRowsDrillPage
                    title={<Trans>Prepare ahead</Trans>}
                    backRef={pages.backRef}
                    onBack={pages.back}
                    {...prepareMark}
                  >
                    <SettingsRows>
                      <SettingRow
                        label={
                          <>
                            {t`Prepare chapters ahead`}
                            <NewSettingPill id="prepare-ahead" />
                          </>
                        }
                        hint={t`Upscales the next chapters of series set to Reading while nobody is reading. Only series with Enhance on Always and a server model count; Auto is left out.`}
                        cue={prepareAhead.cue}
                        control={
                          <Switch checked={prepareAhead.value} onChange={(e) => prepareAhead.change(e.currentTarget.checked)} />
                        }
                      />
                    </SettingsRows>
                    {prepareAhead.value && (
                      <SettingsRowsBlock>
                        <PrepareLimits
                          value={current.prepare}
                          onChange={(changes) => update({ prepare: { ...draft.prepare, ...changes } })}
                          prepared={prepared}
                        />
                      </SettingsRowsBlock>
                    )}
                  </SettingsRowsDrillPage>
                )}
              </SettingsRowsDrill>
            </>
          )}

          {!enabled.value && (
            <SettingsRowsBlock>
              <Text size="sm" c="var(--ink-3)">
                <Trans>
                  The models are third-party files under their own licences. The non-commercial ones bind anyone who
                  receives them.
                </Trans>{' '}
                <Anchor href={NOTICES_URL} target="_blank" rel="noreferrer" size="sm">
                  <Trans>Third-party notices</Trans>
                </Anchor>
              </Text>
            </SettingsRowsBlock>
          )}
        </>
      )}

      {current && state && (
        <Modal
          opened={advancedOpen}
          onClose={() => setAdvancedOpen(false)}
          // What is set here waits on the card for Save.
          dirty={false}
          size={MODAL_SIZE.default}
          closeButtonProps={{ 'aria-label': t`Close` }}
          title={
            <ModalHeading
              title={t`Advanced`}
              description={t`Setup chooses these. A value set here stays until you change it or run setup again.`}
            />
          }
        >
          <Panel p={0}>
            <SettingsRows>
              {showDevice && engine && (
                <RunsOn
                  engine={engine}
                  value={current.device ?? 'auto'}
                  saved={saved?.device ?? 'auto'}
                  onChange={(device) => update({ device })}
                />
              )}
              {showCpuEngine && engine && (
                <CpuEngine
                  engine={engine}
                  value={current.cpuEngine ?? 'auto'}
                  saved={saved?.cpuEngine ?? 'auto'}
                  onChange={(cpuEngine) => update({ cpuEngine })}
                  nameOf={nameOf}
                />
              )}
              <SettingRow
                label={t`Threads per page`}
                control={
                  <SettingsNumberInput
                    min={1}
                    max={saved?.maxThreads}
                    value={current.threads}
                    onChange={(threads) => update({ threads })}
                  />
                }
              />
              <SettingRow
                settingId="upscaling-jpeg-xl"
                label={t`JPEG XL for colour pages`}
                hint={t`Smaller files and smooth dark gradients where WebP shows blocks. Browsers that can't show JPEG XL, such as Edge, get WebP. Grey pages are always WebP.`}
                cue={jpegXl.cue}
                disabled={
                  saved?.jpegXlAvailable === false &&
                  t`Not available: this build of Maki has no JPEG XL library, so colour pages are WebP.`
                }
                control={
                  <Switch
                    checked={jpegXl.value && saved?.jpegXlAvailable !== false}
                    onChange={(e) => jpegXl.change(e.currentTarget.checked)}
                  />
                }
              />
            </SettingsRows>
          </Panel>
          <ModalFooter status={dirty ? <Trans>Save to apply your changes.</Trans> : undefined}>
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
          onFinished={() => {
            // Setup saved these; anything else edited on the card stays a draft.
            setDraft((d) => {
              const rest = { ...d }
              delete rest.device
              delete rest.cpuEngine
              delete rest.models
              return rest
            })
            setWizard((w) => ({ ...w, opened: false }))
          }}
        />
      )}

      {current && state && (
        <Modal
          opened={modelsOpen}
          onClose={() => setModelsOpen(false)}
          dirty={false}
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
          <ModalFooter status={dirty ? <Trans>Save to apply your picks.</Trans> : undefined}>
            <Button onClick={() => setModelsOpen(false)}>
              <Trans>Done</Trans>
            </Button>
          </ModalFooter>
        </Modal>
      )}
    </SettingsSection>
  )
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
    <SettingRow
      settingId="upscaling-device"
      label={t`Runs on`}
      hint={description}
      control={<SettingSelect data={data} value={value} onChange={(next) => onChange(next as UpscaleDevice)} />}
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
  if (measuring) {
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
    <SettingRow
      settingId="upscaling-cpu-engine"
      label={t`CPU engine`}
      hint={
        value === 'auto' ? (
          <>
            {description}{' '}
            <Button
              variant="subtle"
              size="compact-xs"
              loading={recalibrate.isPending}
              disabled={measuring}
              onClick={() => recalibrate.mutate(undefined)}
            >
              <Trans>Measure again</Trans>
            </Button>
          </>
        ) : undefined
      }
      disabled={forced && t`Set by MAKI_UPSCALE_ENGINE.`}
      control={
        <SettingSelect
          data={[
            { value: 'auto', label: t`Automatic` },
            { value: 'onnxruntime', label: 'ONNX Runtime' },
            { value: 'openvino', label: 'OpenVINO' },
          ]}
          value={forced ? engine.forced : value}
          onChange={(next) => onChange(next as UpscaleCpuEngine)}
        />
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
  checked,
  onToggle,
}: {
  model: UpscaleCatalogEntry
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
  const deleteLabel = t`Delete ${name}`
  const downloadLabel = model.status === 'failed' ? t`Try downloading ${name} again` : t`Download ${name}`

  return (
    <div className="upscale-model">
      <Group gap="xs" wrap="nowrap" className="upscale-model-name">
        <Checkbox
          label={
            <>
              {name}
              {newId && <NewSettingPill id={newId} />}
            </>
          }
          checked={checked}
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
            disabled={!ready}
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
              disabled={model.status === 'downloading'}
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

function PrepareLimits({
  value,
  onChange,
  prepared,
}: {
  value: PrepareAheadSettings
  onChange: (changes: Partial<Omit<PrepareAheadSettings, 'enabled'>>) => void
  prepared?: PreparedState
}) {
  const { t } = useLingui()
  return (
    <Stack gap="md">
      <div className="settings-field-grid" data-pairs>
        <SettingsNumberInput
          label={t`Read within (days)`}
          description={t`Series read longer ago are left alone.`}
          min={1}
          max={365}
          value={value.days}
          onChange={(days) => onChange({ days })}
        />
        <SettingsNumberInput
          label={t`Series per reader`}
          description={t`The most recently read ones go first.`}
          min={1}
          max={100}
          value={value.series}
          onChange={(series) => onChange({ series })}
        />
        <SettingsNumberInput
          label={t`Chapters per series`}
          description={t`From the chapter you would open next.`}
          min={1}
          max={3}
          value={value.chapters}
          onChange={(chapters) => onChange({ chapters })}
        />
        <SettingsNumberInput
          label={t`Space (MB)`}
          description={t`Prepared pages are kept until read, apart from the cache size.`}
          min={256}
          value={value.mb}
          onChange={(mb) => onChange({ mb })}
        />
      </div>
      {prepared && <PreparedUsage prepared={prepared} limitMb={value.mb} />}
    </Stack>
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

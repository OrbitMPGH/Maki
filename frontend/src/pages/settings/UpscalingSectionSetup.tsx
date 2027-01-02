import { useEffect, useId, useRef, useState, type ReactNode } from 'react'
import { Anchor, Badge, Button, Checkbox, Group, Loader, Radio, Stack, Text } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import {
  IconAdjustments,
  IconCheck,
  IconCpu,
  IconDownload,
  IconGraphicsCard,
  IconInfoCircle,
  IconLightning,
  IconPlayerPause,
  IconRefresh,
  IconGauge,
  IconWand,
  IconX,
  type Icon,
} from '../../lib/icons'
import { notifications } from '../../lib/toast'
import { randomUUID } from '../../lib/uuid'
import { Callout, type CalloutTone } from '../../components/ui/Callout'
import { Modal } from '../../components/ui/Modal'
import { Note } from '../../components/ui/Note'
import { StepStrip } from '../../components/ui/StepStrip'
import { ModalFooter, ModalHeading } from '../../components/ui/ModalShell'
import { MODAL_SIZE } from '../../components/ui/modalSizes'
import { MetaList } from '../../components/ui/MetaList'
import { NewSettingPill } from '../../components/settings/NewSettingPill'
import { formatBytes, formatDecimal, formatList, formatSeconds } from '../../format'
import { useLabel } from '../../i18n-context'
import { enhanceMethodInfo, type ModelRating } from '../reader/enhanceMethods'
import { DEFAULT_MODEL, GPU_MODEL, NOTICES_URL, RUNTIME_FAILURES, leadingModel, useGpuLabel, useGpuProblem } from './UpscalingSectionGpu'
import {
  cancelSetupMeasure,
  gpuDisplayName,
  useApplySetup,
  useRescanGpus,
  useSkipSetupMeasure,
  useStartSetupMeasure,
  type UpscaleEngineState,
  type UpscaleGpu,
  type UpscaleGpuKind,
  type UpscaleMeasure,
  type UpscaleMeasureResult,
  type UpscaleMeasureStep,
  type UpscaleSetupDevice,
  type UpscalingSettings,
  type UpscalingState,
} from '../../api/upscaling'
import { ProgressBar } from '../../components/ui/ProgressBar'

/** The GPU setup would offer: a usable discrete card first, else usable integrated graphics. */
function offeredGpu(gpus: UpscaleGpu[]) {
  return gpus.find((g) => g.kind === 'discrete' && g.problem === null) ?? gpus.find((g) => g.kind === 'integrated' && g.problem === null)
}

/** The PCI addresses of the GPUs the device step offers: the card and, beside a discrete one, the integrated graphics it names. */
function offeredAddresses(state: UpscalingState): string[] {
  if (state.engine?.platform === 'arm') return []
  return (state.engine?.gpus ?? []).filter((g) => g.problem === null && g.pci).map((g) => g.pci!)
}

function deviceOf(gpu: UpscaleGpu): UpscaleSetupDevice {
  return gpu.kind === 'integrated' ? 'gpu:integrated' : 'gpu:discrete'
}

/** The device setup starts on: what it chose before when that can still be used, else a usable discrete card, else the CPU. */
function initialDevice(state: UpscalingState, rerun: boolean): UpscaleSetupDevice {
  const gpus = state.engine?.gpus ?? []
  const previous = rerun ? state.setup?.device : null
  if (previous === 'cpu') return 'cpu'
  if (previous && offeredGpu(gpus) && deviceOf(offeredGpu(gpus)!) === previous) return previous
  const discrete = gpus.find((g) => g.kind === 'discrete' && g.problem === null)
  return discrete && state.engine?.platform !== 'arm' ? 'gpu:discrete' : 'cpu'
}

const STEPS = ['device', 'measure', 'models', 'finish'] as const

/**
 * The upscaling setup: the device, then measuring it (the engine and its settings are picked there), then the models,
 * then a recap that saves and turns upscaling on. Closing it before the last step changes nothing. Each measurement is a
 * run with an id the wizard picks, so closing, unmounting or leaving the page stops it even before its start answers,
 * and a reopened wizard always starts afresh.
 */
export function UpscalingSetupWizard({
  opened,
  rerun,
  state,
  onClose,
  onFinished,
}: {
  opened: boolean
  /** Opened from the card after setup, or on an install from before it: the last button reads Save. */
  rerun: boolean
  state: UpscalingState
  onClose: () => void
  /** The settings setup saved. */
  onFinished: (saved: UpscalingSettings) => void
}) {
  const { t } = useLingui()
  const [step, setStep] = useState(0)
  const [device, setDevice] = useState<UpscaleSetupDevice>(() => initialDevice(state, rerun))
  const [models, setModels] = useState<string[] | null>(null)
  const [runId, setRunId] = useState<string | null>(null)
  const [offered, setOffered] = useState<string[]>([])
  const start = useStartSetupMeasure()
  const apply = useApplySetup()
  const measure = runId && state.setup?.measure?.id === runId ? state.setup.measure : null
  const wasOpened = useRef(false)
  const live = useRef<string | null>(null)

  const stopRun = () => {
    const id = live.current
    live.current = null
    setRunId(null)
    if (id) void cancelSetupMeasure(id).catch(() => {})
  }

  useEffect(() => {
    if (opened && !wasOpened.current) {
      setStep(0)
      setDevice(initialDevice(state, rerun))
      setModels(null)
      setRunId(null)
    }
    wasOpened.current = opened
  }, [opened, rerun, state])

  // A run left behind by an unmount or a closing page is stopped; the server's lease ends any that slip through.
  useEffect(() => {
    const onHide = () => {
      if (live.current) void cancelSetupMeasure(live.current).catch(() => {})
    }
    window.addEventListener('pagehide', onHide)
    return () => {
      window.removeEventListener('pagehide', onHide)
      onHide()
    }
  }, [])

  const close = () => {
    stopRun()
    onClose()
  }
  const recommended = device === 'gpu:discrete' ? GPU_MODEL : DEFAULT_MODEL
  const ticked = models ?? [
    ...new Set([DEFAULT_MODEL, recommended, ...(rerun ? state.settings.models : [])]),
  ].filter((id) => state.catalog.some((m) => m.id === id))
  const result = measure?.state === 'done' ? measure.result : null

  const goMeasure = (next: UpscaleSetupDevice) => {
    const previous = live.current
    const id = randomUUID()
    live.current = id
    setRunId(id)
    setDevice(next)
    setModels(null)
    if (previous) void cancelSetupMeasure(previous).catch(() => {})
    start.mutate({ device: next, runId: id })
    setStep(1)
  }
  const next = () => {
    if (step === 0) {
      setOffered(offeredAddresses(state))
      if (!measure || measure.state === 'failed' || measure.device !== device) goMeasure(device)
      else setStep(1)
      return
    }
    if (step < 3) {
      setStep(step + 1)
      return
    }
    apply.mutate(
      { device, models: ticked, offered, runId },
      {
        onSuccess: (saved) => {
          live.current = null
          notifications.show({ message: rerun ? t`Saved` : t`Server upscaling is on`, color: 'var(--ok)' })
          onFinished(saved.settings)
        },
      },
    )
  }
  const back = () => {
    if (step === 1 && measure?.state !== 'done') stopRun()
    setStep(Math.max(0, step - 1))
  }

  const labels = [t`Device`, t`Measure`, t`Models`, t`Finish`]
  const body =
    step === 0 ? (
      <DeviceStep state={state} value={device} onChange={setDevice} />
    ) : step === 1 ? (
      <MeasureStep
        state={state}
        measure={measure}
        startFailed={start.isError && !measure}
        onRetry={() => goMeasure(device)}
        onUseCpu={() => goMeasure('cpu')}
      />
    ) : step === 2 && result ? (
      <ModelsStep state={state} result={result} recommended={recommended} ticked={ticked} onChange={setModels} />
    ) : result ? (
      <FinishStep state={state} result={result} models={ticked} rerun={rerun} />
    ) : null

  const status =
    step === 0 ? (
      <Trans>Nothing changes until the last step.</Trans>
    ) : step === 1 && measure?.state === 'running' && device === 'cpu' ? (
      <Trans>A reader's page always goes first. Measuring pauses while someone reads.</Trans>
    ) : step === 2 && ticked.length === 0 ? (
      <Trans>Tick at least one model.</Trans>
    ) : undefined
  const nextDisabled =
    (step === 1 && measure?.state !== 'done') || (step === 2 && ticked.length === 0) || (step > 1 && !result)
  const finishLabel = rerun ? <Trans>Save</Trans> : <Trans>Turn on upscaling</Trans>

  return (
    <Modal
      opened={opened}
      onClose={close}
      size={MODAL_SIZE.wide}
      closeButtonProps={{ 'aria-label': t`Close` }}
      title={<ModalHeading title={<Trans>Set up server upscaling</Trans>} />}
    >
      <Stack gap="md">
        <StepStrip
          label={t`Steps`}
          steps={STEPS.map((_, i) => ({ label: labels[i], state: i < step ? 'done' : i === step ? 'current' : 'todo' }))}
        />
        {body}
      </Stack>
      <ModalFooter status={status}>
        {step > 0 ? (
          <Button variant="default" onClick={back}>
            <Trans>Back</Trans>
          </Button>
        ) : (
          <Button variant="default" onClick={close}>
            <Trans>Cancel</Trans>
          </Button>
        )}
        <Button onClick={next} disabled={nextDisabled} loading={apply.isPending || (step === 0 && start.isPending)}>
          {step === 3 ? finishLabel : <Trans>Next</Trans>}
        </Button>
      </ModalFooter>
    </Modal>
  )
}

function Facts({ items }: { items: [Icon, ReactNode][] }) {
  return (
    <ul className="upscale-facts">
      {items.map(([FactIcon, text], i) => (
        <li key={i}>
          <FactIcon size={16} />
          <span>{text}</span>
        </li>
      ))}
    </ul>
  )
}

function CardHead({ icon: CardIcon, name, badge, indicator }: { icon: Icon; name: ReactNode; badge?: ReactNode; indicator?: boolean }) {
  return (
    <span className="upscale-device-head">
      <span className="upscale-setup-tile upscale-device-dim">
        <CardIcon size={18} />
      </span>
      <span className="upscale-device-name">
        <span className="upscale-device-dim">{name}</span>
        {badge}
      </span>
      {indicator && <Radio.Indicator />}
    </span>
  )
}

/** One device the admin can pick, a radio of the device group. */
function DeviceChoice({
  value,
  icon,
  name,
  badge,
  children,
}: {
  value: UpscaleSetupDevice
  icon: Icon
  name: ReactNode
  badge?: ReactNode
  children: ReactNode
}) {
  return (
    <Radio.Card value={value} className="upscale-device">
      <CardHead icon={icon} name={name} badge={badge} indicator />
      {children}
    </Radio.Card>
  )
}

/** Why the GPU card cannot be picked, with the fix, when no Intel GPU can be used. */
function useGpuUnavailable(engine: UpscaleEngineState | undefined) {
  const { t } = useLingui()
  const gpuLabel = useGpuLabel()
  const problemOf = useGpuProblem()
  const gpus = engine?.gpus ?? []
  const platform = engine?.platform ?? 'linux'
  const unixFix = t`On Unraid, install the Intel GPU TOP plugin first.`
  if (platform === 'arm') {
    return { badge: t`Not available`, tone: 'neutral', text: t`GPU upscaling needs an Intel GPU in an x64 server. This server is Arm.`, recheck: false }
  }
  if (platform === 'other') {
    return { badge: t`Not available`, tone: 'neutral', text: t`GPU upscaling runs on Linux servers only.`, recheck: false }
  }
  if (engine?.forced === 'onnxruntime') {
    return { badge: t`Not available`, tone: 'neutral', text: t`MAKI_UPSCALE_ENGINE is set to onnxruntime, which keeps pages off the GPU.`, recheck: false }
  }
  if (!engine?.openVino) {
    return { badge: t`Not available`, tone: 'neutral', text: t`This build of Maki has no OpenVINO, which GPU upscaling needs.`, recheck: false }
  }
  const troubled = gpus.find((g) => g.kind === 'discrete') ?? gpus[0]
  if (!troubled) {
    return {
      badge: t`Not found`,
      tone: 'neutral',
      text: `${t`No Intel GPU was found. If this server has one, pass /dev/dri into the container and check again.`} ${unixFix}`,
      recheck: true,
    }
  }
  if (troubled.problem === 'noAccess') {
    return {
      badge: t`Not accessible`,
      tone: 'warn',
      text: `${t`Maki found an Intel GPU but cannot open it. Pass /dev/dri into the container.`} ${unixFix}`,
      recheck: true,
    }
  }
  if (troubled.problem === 'disabled') {
    return { badge: t`Turned off`, tone: 'neutral', text: t`MAKI_UPSCALE_GPU is set to 0.`, recheck: false }
  }
  return {
    badge: t`Can't be used`,
    tone: 'danger',
    text: problemOf(gpuLabel(troubled), troubled.problem ?? 'failed'),
    recheck: troubled.problem === 'noDriver',
  }
}

const BADGE_COLOURS: Record<string, string> = { warn: 'var(--warn)', danger: 'var(--danger)', neutral: 'var(--neutral)' }

function DeviceStep({
  state,
  value,
  onChange,
}: {
  state: UpscalingState
  value: UpscaleSetupDevice
  onChange: (value: UpscaleSetupDevice) => void
}) {
  const { t } = useLingui()
  const gpuLabel = useGpuLabel()
  const rescan = useRescanGpus()
  const [checked, setChecked] = useState(false)
  const engine = state.engine
  const gpus = engine?.gpus ?? []
  const offered = engine?.platform === 'arm' ? undefined : offeredGpu(gpus)
  const unavailable = useGpuUnavailable(engine)
  const otherIntegrated =
    offered?.kind === 'discrete' ? gpus.find((g) => g.kind === 'integrated' && g.problem === null) : undefined
  const runtimeIn = engine?.gpuRuntime?.state === 'installed'
  const downloadFact = runtimeIn
    ? t`Intel's GPU runtime is already installed.`
    : t`Needs Intel's GPU runtime: about a 110 MB download from Intel's releases on GitHub, 430 MB on disk.`
  const unavailableTitle = useId()

  const gpuChoice = offered && (
    <DeviceChoice
      value={deviceOf(offered)}
      icon={IconGraphicsCard}
      name={gpuLabel(offered)}
      badge={
        offered.kind === 'discrete' ? (
          <Badge size="sm" variant="light" color="var(--brand)">
            <Trans>Recommended</Trans>
          </Badge>
        ) : undefined
      }
    >
      <Facts
        items={
          offered.kind === 'discrete'
            ? [
                [IconLightning, t`A page takes a fraction of a second.`],
                [IconCpu, t`The CPU stays almost idle, so the rest of the server is not slowed.`],
                [IconDownload, downloadFact],
              ]
            : [
                [IconCpu, t`Shares memory with the CPU. Maki never chooses integrated graphics on its own.`],
                [IconDownload, downloadFact],
              ]
        }
      />
    </DeviceChoice>
  )

  // Not a radio: it can't be picked, but its reason and Check again stay readable and reachable.
  const gpuUnavailable = !offered && (
    <section className="upscale-device" data-disabled="" aria-labelledby={unavailableTitle}>
      <span id={unavailableTitle}>
        <CardHead
          icon={IconGraphicsCard}
          name={<Trans>Intel GPU</Trans>}
          badge={
            <Badge size="sm" variant="light" color={BADGE_COLOURS[unavailable.tone]}>
              {unavailable.badge}
            </Badge>
          }
        />
      </span>
      <div className="upscale-device-dim">
        <Facts
          items={[
            [IconLightning, t`A page takes a fraction of a second.`],
            [IconCpu, t`The CPU stays almost idle, so the rest of the server is not slowed.`],
          ]}
        />
      </div>
      <Stack gap={8} align="flex-start">
        <Text size="xs" c="var(--ink-2)">
          {unavailable.text}
        </Text>
        {unavailable.recheck && (
          <Group gap="xs">
            <Button
              variant="default"
              size="xs"
              leftSection={<IconRefresh size={16} />}
              loading={rescan.isPending}
              onClick={() => rescan.mutate(undefined, { onSuccess: () => setChecked(true) })}
            >
              <Trans>Check again</Trans>
            </Button>
            {checked && !rescan.isPending && (
              <Text size="xs" c="var(--ink-3)" role="status">
                <Trans>Checked just now. Nothing changed.</Trans>
              </Text>
            )}
          </Group>
        )}
      </Stack>
    </section>
  )

  const cpuChoice = (
    <DeviceChoice value="cpu" icon={IconCpu} name={<Trans>CPU</Trans>}>
      <Facts
        items={[
          [IconLightning, t`A page takes one to several seconds.`],
          [IconCpu, t`Uses the CPU threads you allow while a page runs.`],
          [
            IconGauge,
            engine?.openVino && engine.forced !== 'onnxruntime'
              ? t`Nothing to download. Maki times two engines, ONNX Runtime and OpenVINO, and keeps the faster one.`
              : t`Nothing to download.`,
          ],
        ]}
      />
    </DeviceChoice>
  )

  const otherName = otherIntegrated ? gpuLabel(otherIntegrated) : ''
  return (
    <Stack gap="sm">
      <Radio.Group
        label={t`Where should pages be upscaled?`}
        value={value}
        onChange={(next) => onChange(next as UpscaleSetupDevice)}
        styles={{ label: { marginBottom: 'var(--mantine-spacing-sm)', fontWeight: 600, color: 'var(--ink-hi)' } }}
      >
        <div className="upscale-devices">
          {gpuUnavailable}
          {gpuChoice}
          {cpuChoice}
        </div>
      </Radio.Group>
      {otherIntegrated && (
        <Note tone="info">
          <Trans>
            {otherName} was also found. Maki never chooses integrated graphics on its own. You can pick it under Advanced.
          </Trans>
        </Note>
      )}
    </Stack>
  )
}

/** The name of the GPU a measure step runs on, for its rows and result. */
function useMeasureGpuName(state: UpscalingState, device: UpscaleSetupDevice, result?: UpscaleMeasureResult | null) {
  const gpuLabel = useGpuLabel()
  if (result?.gpuName) return gpuDisplayName(result.gpuName)
  const kind: UpscaleGpuKind = device === 'gpu:integrated' ? 'integrated' : 'discrete'
  const gpu = state.engine?.gpus.find((g) => g.kind === kind)
  return gpu ? gpuLabel(gpu) : gpuLabel({ kind, name: null })
}

function MeasureRow({ step, label, detail, result }: { step: UpscaleMeasureStep; label: string; detail: string; result?: string }) {
  const { t } = useLingui()
  const live = step.state === 'run' || step.state === 'pause'
  const mark =
    step.state === 'run' ? (
      <Loader size={14} />
    ) : step.state === 'done' ? (
      <IconCheck size={12} />
    ) : step.state === 'fail' ? (
      <IconX size={12} />
    ) : step.state === 'pause' ? (
      <IconPlayerPause size={12} />
    ) : null
  const percent = step.percent
  const right =
    step.state === 'done'
      ? result
      : step.state === 'run' && percent !== null
        ? `${percent}%`
        : step.state === 'fail'
          ? t`Failed`
          : step.state === 'pause'
            ? t`Paused`
            : undefined
  return (
    <li className="upscale-task" data-state={step.state}>
      <span className="upscale-task-mark" aria-hidden>
        {mark}
      </span>
      <span className="upscale-task-label">{label}</span>
      <span className="upscale-task-result">{right}</span>
      {(live || step.state === 'fail') && <span className="upscale-task-detail">{detail}</span>}
      {live && percent !== null && (
        <ProgressBar
          kind="working"
          value={percent}
          moving={step.state === 'run'}
          tone={step.state === 'pause' ? 'warn' : undefined}
          size={4}
          // Paused, the row prints the word in place of the percentage.
          label={step.state === 'pause' ? label : undefined}
          className="upscale-task-bar"
        />
      )}
    </li>
  )
}

function MeasureStep({
  state,
  measure,
  startFailed,
  onRetry,
  onUseCpu,
}: {
  state: UpscalingState
  measure: UpscaleMeasure | null
  startFailed: boolean
  onRetry: () => void
  onUseCpu: () => void
}) {
  const { t } = useLingui()
  const label = useLabel()
  const problemOf = useGpuProblem()
  const skip = useSkipSetupMeasure()
  const device = measure?.device ?? 'cpu'
  const gpu = device !== 'cpu'
  const gpuName = useMeasureGpuName(state, device, measure?.result)
  if (!measure && startFailed) {
    // The request's own error is already a toast; this keeps the step from waiting forever.
    return (
      <Callout
        tone="danger"
        title={<Trans>Measuring could not start</Trans>}
        role="alert"
        actions={
          <Button size="xs" onClick={onRetry}>
            <Trans>Try again</Trans>
          </Button>
        }
      >
        {null}
      </Callout>
    )
  }
  if (!measure) {
    return (
      <Group gap="sm">
        <Loader size="sm" />
        <Text size="sm" c="var(--ink-3)">
          <Trans>Starting</Trans>
        </Text>
      </Group>
    )
  }

  const pageTime = (seconds: number | null) => {
    if (seconds === null) return ''
    const time = formatSeconds(seconds)
    return t`${time} s a page`
  }
  const rows = measure.steps.map((step) => {
    switch (step.id) {
      case 'runtime': {
        const size = step.bytes !== null ? formatBytes(step.bytes) : null
        const found = step.detail === 'found'
        const installedHere = step.detail === 'installed'
        return (
          <MeasureRow
            key={step.id}
            step={step}
            label={found || installedHere ? t`Intel's GPU runtime` : t`Download Intel's GPU runtime`}
            detail={found ? t`An Intel driver is already installed, so nothing is downloaded.` : t`About 110 MB from Intel's releases on GitHub.`}
            result={found ? t`Found` : size ? t`Installed, ${size}` : t`Installed`}
          />
        )
      }
      case 'test':
        return (
          <MeasureRow
            key={step.id}
            step={step}
            label={t`Test ${gpuName}`}
            detail={t`Runs in a separate process, so a driver crash cannot stop Maki.`}
            result={t`Passed`}
          />
        )
      case 'compare':
        return (
          <MeasureRow
            key={step.id}
            step={step}
            label={t`Compare its pages with the CPU`}
            detail={t`Each page size is checked once.`}
            result={t({ message: 'Match', context: 'both came out the same' })}
          />
        )
      case 'time': {
        const seconds = step.seconds === null ? '' : formatSeconds(step.seconds)
        return (
          <MeasureRow
            key={step.id}
            step={step}
            label={t`Time a page`}
            detail={t`Maki 2x on the sample page.`}
            result={step.seconds === null ? undefined : t`${seconds} s`}
          />
        )
      }
      case 'ort':
        return (
          <MeasureRow
            key={step.id}
            step={step}
            label={t`Time ONNX Runtime`}
            detail={t`The engine Maki has always used.`}
            result={pageTime(step.seconds)}
          />
        )
      case 'openvino':
        return (
          <MeasureRow
            key={step.id}
            step={step}
            label={t`Time OpenVINO`}
            detail={t`Intel's engine. It must be at least 5% faster to be chosen.`}
            result={pageTime(step.seconds)}
          />
        )
      default:
        return (
          <MeasureRow
            key={step.id}
            step={step}
            label={t`Time OpenVINO pinned to cores`}
            detail={t`Only where the container may use every core.`}
            result={pageTime(step.seconds)}
          />
        )
    }
  })

  const result = measure.result
  const seconds = result?.seconds != null ? formatSeconds(result.seconds) : null
  const ratio = result?.ratio != null ? formatDecimal(result.ratio) : null
  const pageLine = seconds ? t`A page takes about ${seconds} s with Maki 2x.` : ''
  let box: ReactNode = null
  const callout = (tone: CalloutTone, title: ReactNode, text: ReactNode, actions?: ReactNode, icon?: Icon) => (
    <Callout tone={tone} title={title} actions={actions} role="status" icon={icon}>
      <Text size="sm" c="var(--ink-2)">
        {text}
      </Text>
    </Callout>
  )
  if (measure.state === 'failed') {
    if (measure.failedStep === 'runtime') {
      box = callout(
        'danger',
        <Trans>Intel's GPU runtime could not be installed</Trans>,
        label(RUNTIME_FAILURES[measure.problem ?? ''] ?? RUNTIME_FAILURES.downloadFailed),
        <GpuFailureActions onRetry={onRetry} onUseCpu={onUseCpu} />,
      )
    } else if (gpu) {
      box = callout(
        'danger',
        <Trans>The GPU test failed</Trans>,
        problemOf(gpuName, measure.problem ?? 'failed'),
        <GpuFailureActions onRetry={onRetry} onUseCpu={onUseCpu} />,
      )
    } else {
      box = callout(
        'danger',
        <Trans>Measuring failed</Trans>,
        measure.problem === 'timedOut' ? (
          <Trans>Measuring took too long. You can try again or continue with ONNX Runtime.</Trans>
        ) : measure.problem === 'superseded' ? (
          <Trans>The upscaling settings were saved while measuring. Try again to measure with them.</Trans>
        ) : (
          <Trans>ONNX Runtime could not be timed on this server. You can try again or continue with ONNX Runtime.</Trans>
        ),
        <>
          <Button size="xs" onClick={onRetry}>
            <Trans>Try again</Trans>
          </Button>
          <Button size="xs" variant="default" loading={skip.isPending} onClick={() => skip.mutate(measure.id)}>
            <Trans>Continue with ONNX Runtime</Trans>
          </Button>
        </>,
      )
    }
  } else if (measure.state === 'paused') {
    box = callout(
      'warn',
      <Trans>Paused while someone is reading</Trans>,
      <Trans>
        Measuring starts again when the server has been quiet for 30 seconds. You can also continue now: Maki uses ONNX
        Runtime and finishes measuring later.
      </Trans>,
      <Button size="xs" variant="default" loading={skip.isPending} onClick={() => skip.mutate(measure.id)}>
        <Trans>Continue with ONNX Runtime</Trans>
      </Button>,
      IconPlayerPause,
    )
  } else if (measure.state === 'done' && result) {
    if (result.pending) {
      box = gpu
        ? callout('warn', <Trans>Pages run on the CPU for now</Trans>, <Trans>Maki finishes testing {gpuName} in the background and switches to it then.</Trans>, undefined, IconInfoCircle)
        : callout(
            'warn',
            <Trans>Maki uses ONNX Runtime for now</Trans>,
            <Trans>Maki finishes measuring when the server is idle and switches engines if OpenVINO is faster.</Trans>,
            undefined,
            IconInfoCircle,
          )
    } else if (gpu) {
      box = callout('ok', <Trans>{gpuName} is ready</Trans>, pageLine)
    } else if (result.engine === 'openvino') {
      box = callout('ok', <Trans>Maki uses OpenVINO</Trans>, ratio ? `${t`It is ${ratio} times as fast as ONNX Runtime on this server.`} ${pageLine}` : pageLine)
    } else if (result.openVinoFailed && measure.steps.some((s) => s.id === 'openvino')) {
      box = callout(
        'warn',
        <Trans>Maki uses ONNX Runtime</Trans>,
        `${t`OpenVINO failed its test on this server.`} ${pageLine}`,
        <Button size="xs" variant="default" onClick={onRetry}>
          <Trans>Measure again</Trans>
        </Button>,
        IconInfoCircle,
      )
    } else if (measure.steps.some((s) => s.id === 'openvino')) {
      box = callout('ok', <Trans>Maki uses ONNX Runtime</Trans>, `${t`OpenVINO was not faster on this server.`} ${pageLine}`)
    } else {
      box = callout('ok', <Trans>Measured</Trans>, pageLine)
    }
  }

  return (
    <Stack gap="sm">
      <Text fw={600} c="var(--ink-hi)">
        {measure.state === 'done' ? <Trans>Measured</Trans> : gpu ? <Trans>Setting up {gpuName}</Trans> : <Trans>Measuring this server</Trans>}
      </Text>
      <ol className="upscale-tasks">{rows}</ol>
      {box}
    </Stack>
  )
}

function GpuFailureActions({ onRetry, onUseCpu }: { onRetry: () => void; onUseCpu: () => void }) {
  return (
    <>
      <Button size="xs" onClick={onRetry}>
        <Trans>Try again</Trans>
      </Button>
      <Button size="xs" variant="default" onClick={onUseCpu}>
        <Trans>Use the CPU instead</Trans>
      </Button>
    </>
  )
}

function QualityDots({ value }: { value: ModelRating }) {
  const { t } = useLingui()
  const words = { 1: t`Basic`, 2: t`Fair`, 3: t`Good`, 4: t`High`, 5: t`Best` }
  const word = words[value]
  return (
    <span className="upscale-quality" role="img" aria-label={t`Quality: ${word}`}>
      <span aria-hidden>
        <Trans>Quality</Trans>
      </span>
      <span className="upscale-quality-dots" aria-hidden>
        {[1, 2, 3, 4, 5].map((n) => (
          <i key={n} data-on={n <= value || undefined} />
        ))}
      </span>
      <span aria-hidden>{word}</span>
    </span>
  )
}

function ModelsStep({
  state,
  result,
  recommended,
  ticked,
  onChange,
}: {
  state: UpscalingState
  result: UpscaleMeasureResult
  recommended: string
  ticked: string[]
  onChange: (models: string[]) => void
}) {
  const { t } = useLingui()
  const label = useLabel()
  const gpuName = useMeasureGpuName(state, result.device, result)
  const why =
    recommended === GPU_MODEL ? (
      <Trans>
        {gpuName} is fast enough for Maki 2x Pro, the highest quality model. Maki 2x stays ticked because it is the quick one if
        pages ever fall back to the CPU.
      </Trans>
    ) : result.device === 'gpu:integrated' ? (
      <Trans>Maki 2x is the best fit for integrated graphics. Maki 2x Pro looks better and is slower.</Trans>
    ) : (
      <Trans>Maki 2x is the best fit for a CPU. Maki 2x Pro looks better and is slower.</Trans>
    )
  return (
    <Stack gap="sm">
      <Text fw={600} c="var(--ink-hi)">
        <Trans>Which models can readers pick?</Trans>
      </Text>
      <Note tone="info">{why}</Note>
      <div className="upscale-setup-models">
        {state.catalog.map((model) => {
          const info = enhanceMethodInfo(`server:${model.id}`)
          const name = info ? label(info.label) : model.id
          const on = ticked.includes(model.id)
          const size = model.bytes !== null ? formatBytes(model.bytes) : null
          const file = model.bundled
            ? t`Included with Maki`
            : model.status === 'ready'
              ? t`Downloaded`
              : size
                ? on
                  ? t`Downloads when you finish, ${size}`
                  : t`${size} download`
                : on
                  ? t`Downloads when you finish`
                  : null
          const seconds = model.id === DEFAULT_MODEL && result.seconds !== null && !result.pending ? formatSeconds(result.seconds) : null
          return (
            <div key={model.id} className="upscale-setup-model">
              <Checkbox
                checked={on}
                onChange={(e) =>
                  onChange(e.currentTarget.checked ? [...ticked, model.id] : ticked.filter((id) => id !== model.id))
                }
                label={
                  <Group gap="xs" component="span" wrap="wrap">
                    <span className="upscale-setup-model-name">{name}</span>
                    {model.id === recommended && (
                      <Badge size="sm" variant="light" color="var(--brand)">
                        <Trans>Recommended</Trans>
                      </Badge>
                    )}
                  </Group>
                }
              />
              <span className="upscale-setup-model-speed">{seconds ? <Trans>{seconds} s a page</Trans> : null}</span>
              <Text component="div" size="xs" c="var(--ink-3)" className="upscale-setup-model-meta">
                <MetaList
                  items={[
                    info ? label(info.hint) : null,
                    info?.quality ? <QualityDots key="quality" value={info.quality} /> : null,
                    file,
                    model.license,
                  ]}
                />
              </Text>
            </div>
          )
        })}
      </div>
      <Text size="sm" c="var(--ink-3)">
        <Trans>
          The models are third-party files under their own licences. The non-commercial ones bind anyone who receives them.
        </Trans>{' '}
        <Anchor href={NOTICES_URL} target="_blank" rel="noreferrer" size="sm">
          <Trans>Third-party notices</Trans>
        </Anchor>
      </Text>
    </Stack>
  )
}

function FinishStep({
  state,
  result,
  models,
  rerun,
}: {
  state: UpscalingState
  result: UpscaleMeasureResult
  models: string[]
  rerun: boolean
}) {
  const { t } = useLingui()
  const label = useLabel()
  const gpuName = useMeasureGpuName(state, result.device, result)
  const gpuLabel = useGpuLabel()
  const gpu = result.device !== 'cpu'
  const unused = !gpu ? state.engine?.gpus.find((g) => g.kind === 'discrete' && g.problem === null) : undefined
  const nameOf = (id: string) => {
    const info = enhanceMethodInfo(`server:${id}`)
    return info ? label(info.label) : id
  }
  const picked = state.catalog.filter((m) => models.includes(m.id))
  const downloads = picked.filter((m) => !m.bundled && m.status !== 'ready').map((m) => nameOf(m.id))
  const seconds = result.seconds !== null && !result.pending ? formatSeconds(result.seconds) : null
  const ratio = result.ratio !== null ? formatDecimal(result.ratio) : null
  const unusedName = unused ? gpuLabel(unused) : ''
  const downloadList = formatList(downloads)

  const runsOn = gpu
    ? result.pending
      ? [t`CPU for now`, t`Switches to ${gpuName} once Maki has finished testing it.`]
      : [gpuName, t`The CPU takes over whenever the GPU cannot be used.`]
    : [t`CPU`, unused ? t`${unusedName} is not used.` : '']
  const engine = gpu
    ? null
    : result.pending
      ? [t`ONNX Runtime for now`, t`Maki finishes measuring when the server is idle.`]
      : result.engine === 'openvino'
        ? ['OpenVINO', ratio ? t`${ratio} times as fast as ONNX Runtime on this server.` : '']
        : ['ONNX Runtime', result.openVinoFailed && state.engine?.openVino ? t`OpenVINO failed its test on this server.` : '']

  return (
    <Stack gap="sm">
      <Text fw={600} c="var(--ink-hi)">
        {rerun ? <Trans>Save this setup?</Trans> : <Trans>Ready to turn on</Trans>}
      </Text>
      <dl className="upscale-recap">
        <dt>
          <Trans>Runs on</Trans>
        </dt>
        <dd>
          {runsOn[0]}
          {runsOn[1] && <small>{runsOn[1]}</small>}
        </dd>
        {engine && (
          <>
            <dt>
              <Trans>CPU engine</Trans>
            </dt>
            <dd>
              {engine[0]}
              {engine[1] && <small>{engine[1]}</small>}
            </dd>
          </>
        )}
        <dt>
          <Trans>Models</Trans>
        </dt>
        <dd>
          {formatList(picked.map((m) => nameOf(m.id)))}
          {seconds && models.includes(DEFAULT_MODEL) && <small>{t`Maki 2x takes about ${seconds} s a page.`}</small>}
        </dd>
        <dt>
          <Trans>Next</Trans>
        </dt>
        <dd>
          <small>
            {downloads.length > 0
              ? t`${downloadList} downloads now. Nothing is upscaled until a reader turns Enhance on.`
              : t`Nothing is upscaled until a reader turns Enhance on.`}
          </small>
        </dd>
      </dl>
      <Note tone="neutral" icon={IconAdjustments}>
        <Trans>Threads, the engine and the device can be changed by hand later under Advanced.</Trans>
      </Note>
    </Stack>
  )
}

/**
 * What setup chose, on the card in place of the old Processing row: what pages run on and why, anything pending or
 * broken, with Run setup and Advanced. An install from before the wizard says setup has not run.
 */
export function UpscalingSetupSummary({
  state,
  onRunSetup,
  onAdvanced,
  markProps,
}: {
  state: UpscalingState
  onRunSetup: () => void
  onAdvanced: () => void
  markProps?: { 'data-new-control'?: string }
}) {
  const { t } = useLingui()
  const gpuLabel = useGpuLabel()
  const problemOf = useGpuProblem()
  const setup = state.setup
  const engine = state.engine
  const legacy = setup?.state !== 'done'
  const leading = leadingModel(engine)
  const onGpu = leading?.engine === 'openvino-gpu'
  const onOpenVino = leading?.engine === 'openvino-cpu'
  const gpus = engine?.gpus ?? []
  const discrete = gpus.find((g) => g.kind === 'discrete' && g.problem === null)
  const blocked = gpus.find((g) => g.problem === 'noAccess')
  const measuring = engine?.calibration === 'running' || engine?.calibration === 'due'
  const seconds = setup?.seconds != null ? formatSeconds(setup.seconds) : null
  const ratio = setup?.ratio != null ? formatDecimal(setup.ratio) : null

  let SummaryIcon: Icon = IconCpu
  let title: string
  let badge: ReactNode = null
  const lines: ReactNode[] = []
  const warnings: string[] = []

  if (onGpu && leading) {
    SummaryIcon = IconGraphicsCard
    const name = gpuDisplayName(leading.device)
    title = t`Runs on ${name}`
  } else if (onOpenVino) {
    title = t`Runs on the CPU with OpenVINO`
  } else {
    title = t`Runs on the CPU with ONNX Runtime`
  }

  if (legacy) {
    badge = (
      <Badge size="sm" variant="light" color="var(--info)">
        <Trans>Setup not run</Trans>
      </Badge>
    )
    const name = discrete && !onGpu ? gpuLabel(discrete) : ''
    lines.push(
      discrete && !onGpu
        ? t`Not measured on this server yet. ${name} is available and setup can test it.`
        : t`Not measured on this server yet. Setup checks whether another engine is faster here.`,
    )
  } else if (setup) {
    const pageLine = seconds ? t`About ${seconds} s a page with Maki 2x.` : ''
    if (setup.device !== 'cpu') {
      const kind: UpscaleGpuKind = setup.device === 'gpu:integrated' ? 'integrated' : 'discrete'
      const chosen = gpus.find((g) => g.kind === kind)
      const name = setup.gpuName ? gpuDisplayName(setup.gpuName) : gpuLabel(chosen ?? { kind, name: null })
      if (onGpu) {
        lines.push(`${pageLine} ${t`The CPU takes over whenever the GPU cannot be used.`}`.trim())
      } else if (chosen?.problem) {
        SummaryIcon = IconGraphicsCard
        warnings.push(problemOf(name, chosen.problem))
      } else if (state.settings.device === setup.device) {
        SummaryIcon = IconGraphicsCard
        title = t`Runs on the CPU until ${name} is tested`
        badge = (
          <Badge size="sm" variant="light" color="var(--warn)">
            <Trans>Test pending</Trans>
          </Badge>
        )
        lines.push(t`Maki finishes testing it in the background and switches to it then.`)
      }
    } else if (measuring || (setup.pending && !onOpenVino && state.settings.cpuEngine === 'auto' && engine?.openVino)) {
      badge = (
        <Badge size="sm" variant="light" color="var(--warn)">
          <Trans>Measuring pending</Trans>
        </Badge>
      )
      lines.push(t`Maki finishes measuring when the server is idle.`)
    } else if (onOpenVino && setup.engine === 'openvino') {
      lines.push(ratio ? `${t`OpenVINO measured ${ratio} times as fast as ONNX Runtime on this server.`} ${pageLine}`.trim() : pageLine)
    } else if (!onOpenVino && setup.engine === 'onnxruntime') {
      lines.push(setup.openVinoFailed && engine?.openVino ? `${t`OpenVINO failed its test on this server.`} ${pageLine}`.trim() : pageLine)
    }
    if (setup.device === 'cpu' && !onGpu) {
      if (blocked) {
        warnings.push(t`An Intel GPU is in this server but Maki cannot open it. Pass /dev/dri into the container, then run setup again.`)
      } else if (discrete) {
        const name = gpuLabel(discrete)
        lines.push(t`${name} is available. Run setup again to use it.`)
      }
    }
  }

  return (
    <div className="upscale-setup-box" id="setting-upscaling-setup" {...markProps}>
      <span className="upscale-setup-tile upscale-setup-tile-lg">
        <SummaryIcon size={20} />
      </span>
      <div className="upscale-setup-text">
        <div className="upscale-setup-title">
          {title}
          {badge}
          <NewSettingPill id="upscaling-setup" />
        </div>
        {lines.filter(Boolean).map((line, i) => (
          <div key={i} className="upscale-setup-line">
            {line}
          </div>
        ))}
        {warnings.map((line, i) => (
          <Note key={i} tone="warn">
            {line}
          </Note>
        ))}
      </div>
      <div className="upscale-setup-actions">
        <Button
          variant="default"
          leftSection={legacy ? <IconWand size={16} /> : <IconRefresh size={16} />}
          onClick={onRunSetup}
        >
          {legacy ? <Trans>Run setup</Trans> : <Trans>Run setup again</Trans>}
        </Button>
        <Button variant="default" leftSection={<IconAdjustments size={16} />} onClick={onAdvanced}>
          <Trans>Advanced</Trans>
        </Button>
      </div>
    </div>
  )
}

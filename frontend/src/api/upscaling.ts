import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api } from './client'

export type UpscaleModelStatus = 'missing' | 'downloading' | 'ready' | 'failed'

export interface UpscalingSettings {
  enabled: boolean
  models: string[]
  threads: number
  cacheMb: number
  maxThreads?: number
  /** Upscaled colour pages are stored as JPEG XL. Unset on an older server. */
  jpegXl?: boolean
  /** Whether the server has libjxl; without it `jpegXl` changes nothing. */
  jpegXlAvailable?: boolean
  /** Prepare chapters ahead. Unset on an older server. */
  prepare?: PrepareAheadSettings
  /** Where pages run. Unset on an older server. */
  device?: UpscaleDevice
  /** Which engine runs pages on the CPU. Unset on an older server. */
  cpuEngine?: UpscaleCpuEngine
}

export type UpscaleDevice = 'auto' | 'cpu' | 'gpu:discrete' | 'gpu:integrated'
export type UpscaleCpuEngine = 'auto' | 'onnxruntime' | 'openvino'
export type UpscaleGpuKind = 'discrete' | 'integrated'
/** Why a GPU cannot be used. */
export type UpscaleGpuProblem =
  | 'noAccess'
  | 'noDriver'
  | 'notFound'
  | 'crashed'
  | 'timedOut'
  | 'wrongOutput'
  | 'failed'
  | 'disabled'
export type UpscaleEngineName = 'onnxruntime' | 'openvino-cpu' | 'openvino-gpu' | 'none'

export interface UpscaleGpu {
  kind: UpscaleGpuKind
  /** OpenVINO's name for it, null until Intel's runtime is in and the device list has been read. */
  name: string | null
  problem: UpscaleGpuProblem | null
  /** Its PCI address, which setup records for the GPUs it offered. Unset on an older server. */
  pci?: string | null
}

/** Intel's GPU runtime, which Maki downloads the first time a GPU would be used. */
export interface UpscaleGpuRuntime {
  state: 'notNeeded' | 'missing' | 'installing' | 'installed' | 'failed'
  /** 0 to 100 while installing. */
  percent: number | null
  version: string | null
  source: 'download' | 'system' | 'folder' | null
  /** What a downloaded runtime takes on disk. */
  bytes: number | null
  /** Why the install failed. */
  problem: string | null
}

export interface UpscaleModelEngine {
  model: string
  engine: UpscaleEngineName
  /** "CPU", the GPU's name, or empty with `none`. */
  device: string
  streams: number | null
  pinned: boolean | null
  /** Calibration scores in tiles a second by candidate. */
  measured: Record<string, number> | null
  /** With `none`, why a GPU-only model is not running: its GPU checks are still running, one failed, or no GPU. */
  waiting?: 'checking' | 'failed' | 'noGpu' | null
}

export interface UpscaleEngineState {
  /** OpenVINO ships with this build of Maki. */
  openVino: boolean
  /** Set by MAKI_UPSCALE_ENGINE. */
  forced: 'onnxruntime' | 'openvino' | null
  gpus: UpscaleGpu[]
  /** Null when no Intel GPU was found. */
  gpuRuntime: UpscaleGpuRuntime | null
  /** What each enabled, downloaded model runs on now. */
  models: UpscaleModelEngine[]
  calibration: 'idle' | 'due' | 'running'
  /** Where an Intel GPU can be used: x64 Linux only. Unset on an older server. */
  platform?: 'linux' | 'arm' | 'other'
}

export type UpscaleSetupDevice = 'cpu' | 'gpu:discrete' | 'gpu:integrated'

/** One row of setup's measure step. */
export interface UpscaleMeasureStep {
  id: 'runtime' | 'test' | 'compare' | 'time' | 'ort' | 'openvino' | 'pinned'
  state: 'wait' | 'run' | 'pause' | 'done' | 'fail'
  percent: number | null
  /** A page's time, for a timing row. */
  seconds: number | null
  /** The GPU runtime's size on disk, for the runtime row. */
  bytes: number | null
  /** The runtime row: downloading, downloaded, or a driver that was already there. */
  detail: 'download' | 'installed' | 'found' | null
}

export interface UpscaleMeasureResult {
  device: UpscaleSetupDevice
  /** The CPU engine measured fastest; null on a GPU. */
  engine: 'openvino' | 'onnxruntime' | null
  /** Maki 2x's time for the sample page. */
  seconds: number | null
  /** How many times as fast OpenVINO was against ONNX Runtime, when it won. */
  ratio: number | null
  openVinoFailed: boolean
  /** Setup continued before measuring finished; it finishes in the background. */
  pending: boolean
  gpuName: string | null
}

export interface UpscaleMeasure {
  /** The run's id, chosen by the wizard that started it. */
  id: string
  device: UpscaleSetupDevice
  state: 'running' | 'paused' | 'done' | 'failed'
  steps: UpscaleMeasureStep[]
  failedStep: UpscaleMeasureStep['id'] | null
  /** A GPU problem code, a runtime failure code, "timedOut", "superseded" or "failed". */
  problem: string | null
  result: UpscaleMeasureResult | null
}

/** The setup wizard's state and what it chose. */
export interface UpscaleSetup {
  /** `none`: never run, tier off. `notRun`: on from before the wizard. `done`: setup finished. */
  state: 'none' | 'notRun' | 'done'
  device: UpscaleSetupDevice | null
  engine: 'openvino' | 'onnxruntime' | null
  seconds: number | null
  ratio: number | null
  openVinoFailed: boolean
  pending: boolean
  gpuName: string | null
  /** The model readers get while they have not picked one. */
  defaultModel: string | null
  measure: UpscaleMeasure | null
}

/** Upscale the next chapters of series being read while nobody is reading. */
export interface PrepareAheadSettings {
  enabled: boolean
  /** Series read within this many days count. */
  days: number
  /** At most this many series per reader. */
  series: number
  /** Chapters prepared in each series. */
  chapters: number
  /** Space prepared pages may take, apart from the cache size. */
  mb: number
}

export interface UpscaleCatalogEntry {
  id: string
  name?: string
  /** Null until the model's manifest has been read. */
  bytes: number | null
  license: string
  author: string
  source: string
  status: UpscaleModelStatus
  error?: string | null
  /** Ships with Maki: never downloaded, cannot be deleted. */
  bundled?: boolean
  /** Runs only on an Intel GPU: its pages are skipped while the GPU can't take them. Unset on an older server. */
  gpuOnly?: boolean
}

export interface UpscalingState {
  settings: UpscalingSettings
  catalog: UpscaleCatalogEntry[]
  cache: { bytes: number; files: number }
  queue: { pending: number; working: number }
  /** What the last prepare-ahead plan holds. Unset on an older server. */
  prepared?: PreparedState
  /** The engines. Unset on an older server. */
  engine?: UpscaleEngineState
  /** The setup wizard. Unset on an older server. */
  setup?: UpscaleSetup
}

export interface PreparedState {
  /** Chapters the plan holds. */
  chapters: number
  /** Their pages, made or not. */
  pages: number
  /** Pages still to make. */
  waiting: number
  /** What the made pages take up. */
  bytes: number
}

const key = ['upscaling']

/**
 * The upscaling settings and state. `wizardOpen` polls every second while setup measures, which is also what keeps the
 * server's run alive: one nobody polls is stopped.
 */
export function useUpscaling(wizardOpen = false) {
  return useQuery({
    queryKey: key,
    queryFn: () => api<UpscalingState>('/upscaling'),
    refetchInterval: (query) => {
      const data = query.state.data
      const busy =
        data?.catalog.some((m) => m.status === 'downloading') ||
        data?.engine?.calibration === 'running' ||
        data?.engine?.calibration === 'due' ||
        data?.engine?.gpuRuntime?.state === 'installing' ||
        data?.engine?.models.some((m) => m.waiting === 'checking')
      const measuring = data?.setup?.measure?.state === 'running' || data?.setup?.measure?.state === 'paused'
      return wizardOpen && measuring ? 1000 : busy ? 3000 : false
    },
  })
}

function useStateMutation<T>(fn: (input: T) => Promise<UpscalingState>) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: fn,
    onSuccess: (state) => {
      if (state && 'settings' in state) queryClient.setQueryData(key, state)
    },
    onSettled: () => queryClient.invalidateQueries({ queryKey: key }),
  })
}

export function useSaveUpscaling() {
  return useStateMutation((settings: UpscalingSettings) =>
    api<UpscalingState>('/upscaling/settings', { method: 'PUT', body: JSON.stringify(settings) }),
  )
}

export function useDownloadUpscaleModel() {
  return useStateMutation((id: string) =>
    api<UpscalingState>(`/upscaling/models/${encodeURIComponent(id)}/download`, { method: 'POST' }),
  )
}

export function useDeleteUpscaleModel() {
  return useStateMutation((id: string) =>
    api<UpscalingState>(`/upscaling/models/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  )
}

export function useClearUpscaleCache() {
  return useStateMutation(() => api<UpscalingState>('/upscaling/cache/clear', { method: 'POST' }))
}

export interface UpscaleBenchmark {
  seconds: number
  /** What the sample page ran on. Unset on an older server. */
  engine?: UpscaleEngineName
  /** "CPU", or the GPU's name. */
  device?: string
}

export function useUpscaleBenchmark() {
  return useMutation({
    mutationFn: (model: string) =>
      api<UpscaleBenchmark>('/upscaling/benchmark', { method: 'POST', body: JSON.stringify({ model }) }),
  })
}

/** Measures the CPU engines again in the background. */
export function useRecalibrateUpscaling() {
  return useStateMutation(() => api<UpscalingState>('/upscaling/calibrate', { method: 'POST' }))
}

/** Downloads Intel's GPU runtime now, skipping the wait after a failure. */
export function useInstallGpuRuntime() {
  return useStateMutation(() => api<UpscalingState>('/upscaling/gpu-runtime/install', { method: 'POST' }))
}

/** Deletes the downloaded GPU runtime. Only while Runs on is CPU. */
export function useRemoveGpuRuntime() {
  return useStateMutation(() => api<UpscalingState>('/upscaling/gpu-runtime', { method: 'DELETE' }))
}

/** Reads the Intel GPUs and their runtime again, for setup's Check again. */
export function useRescanGpus() {
  return useStateMutation(() => api<UpscalingState>('/upscaling/setup/rescan', { method: 'POST' }))
}

/** Starts setup's measure run `runId` on a device; `GET upscaling` reports it while it runs. */
export function useStartSetupMeasure() {
  return useStateMutation((input: { device: UpscaleSetupDevice; runId: string }) =>
    api<UpscalingState>('/upscaling/setup/measure', { method: 'POST', body: JSON.stringify(input) }),
  )
}

/** Continues without waiting for run `runId`'s measurement, which finishes in the background. */
export function useSkipSetupMeasure() {
  return useStateMutation((runId: string) =>
    api<UpscalingState>(`/upscaling/setup/measure/skip?runId=${encodeURIComponent(runId)}`, { method: 'POST' }),
  )
}

/**
 * Stops setup's run `runId`, even one whose start has not answered yet. `keepalive` lets it go out while the page is
 * closing; nothing waits for the answer.
 */
export function cancelSetupMeasure(runId: string) {
  return api<UpscalingState>(`/upscaling/setup/measure?runId=${encodeURIComponent(runId)}`, { method: 'DELETE', keepalive: true })
}

/** Saves what setup chose and turns upscaling on. */
export function useApplySetup() {
  return useStateMutation(
    (input: { device: UpscaleSetupDevice; models: string[]; offered: string[]; runId: string | null }) =>
      api<UpscalingState>('/upscaling/setup/apply', { method: 'POST', body: JSON.stringify(input) }),
  )
}

/** A GPU's name as OpenVINO reports it, plain: "Intel(R) Arc(TM) A310 LP Graphics (dGPU)" is "Intel Arc A310 LP". */
export function gpuDisplayName(name: string): string {
  return name
    .replace(/\(R\)|\(TM\)/g, '')
    .replace(/\s*\((?:dGPU|iGPU)\)\s*$/, '')
    .replace(/\s+Graphics\b/g, ' ')
    .replace(/\s+/g, ' ')
    .trim()
}

/** {@link gpuDisplayName} without the maker, for tight spots: "Arc A310 LP". */
export function gpuShortName(name: string): string {
  return gpuDisplayName(name).replace(/^Intel\s+/, '')
}

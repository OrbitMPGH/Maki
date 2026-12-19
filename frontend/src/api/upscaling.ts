import { useQueryClient } from '@tanstack/react-query'
import { apiDelete, apiPost, apiPut } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'

export type UpscaleModelStatus = 'missing' | 'downloading' | 'ready' | 'failed'
export type UpscaleDevice = 'auto' | 'cpu' | 'gpu:discrete' | 'gpu:integrated'
export type UpscaleCpuEngine = 'auto' | 'onnxruntime' | 'openvino'
export type UpscaleGpuKind = 'discrete' | 'integrated'
export type UpscaleGpuProblem =
  | 'noAccess' | 'noDriver' | 'notFound' | 'crashed' | 'timedOut' | 'wrongOutput' | 'failed' | 'disabled'
export type UpscaleEngineName = 'onnxruntime' | 'openvino-cpu' | 'openvino-gpu'
export type UpscaleSetupDevice = 'cpu' | 'gpu:discrete' | 'gpu:integrated'

export interface PrepareAheadSettings {
  enabled: boolean; days: number; series: number; chapters: number; mb: number
}

export interface UpscalingSettings {
  enabled: boolean; models: string[]; threads: number; cacheMb: number; maxThreads?: number
  jpegXl?: boolean; jpegXlAvailable?: boolean; prepare?: PrepareAheadSettings
  device?: UpscaleDevice; cpuEngine?: UpscaleCpuEngine
}

export interface UpscaleGpu {
  kind: UpscaleGpuKind; name: string | null; problem: UpscaleGpuProblem | null; pci?: string | null
}

export interface UpscaleGpuRuntime {
  state: 'notNeeded' | 'missing' | 'installing' | 'installed' | 'failed'
  percent: number | null; version: string | null; source: 'download' | 'system' | 'folder' | null
  bytes: number | null; problem: string | null
}

export interface UpscaleModelEngine {
  model: string; engine: UpscaleEngineName; device: string
  streams: number | null; pinned: boolean | null; measured: Record<string, number> | null
}

export interface UpscaleEngineState {
  openVino: boolean; forced: 'onnxruntime' | 'openvino' | null; gpus: UpscaleGpu[]
  gpuRuntime: UpscaleGpuRuntime | null; models: UpscaleModelEngine[]
  calibration: 'idle' | 'due' | 'running'; platform?: 'linux' | 'arm' | 'other'
}

export interface UpscaleMeasureStep {
  id: 'runtime' | 'test' | 'compare' | 'time' | 'ort' | 'openvino' | 'pinned'
  state: 'wait' | 'run' | 'pause' | 'done' | 'fail'
  percent: number | null; seconds: number | null; bytes: number | null
  detail: 'download' | 'installed' | 'found' | null
}

export interface UpscaleMeasureResult {
  device: UpscaleSetupDevice; engine: 'openvino' | 'onnxruntime' | null
  seconds: number | null; ratio: number | null; openVinoFailed: boolean
  pending: boolean; gpuName: string | null
}

export interface UpscaleMeasure {
  id: string; device: UpscaleSetupDevice; state: 'running' | 'paused' | 'done' | 'failed'
  steps: UpscaleMeasureStep[]; failedStep: UpscaleMeasureStep['id'] | null
  problem: string | null; result: UpscaleMeasureResult | null
}

export interface UpscaleSetup {
  state: 'none' | 'notRun' | 'done'; device: UpscaleSetupDevice | null
  engine: 'openvino' | 'onnxruntime' | null; seconds: number | null; ratio: number | null
  openVinoFailed: boolean; pending: boolean; gpuName: string | null
  defaultModel: string | null; measure: UpscaleMeasure | null
}

export interface UpscaleCatalogEntry {
  id: string; name?: string; bytes: number | null; license: string; author: string
  source: string; status: UpscaleModelStatus; error?: string | null; bundled?: boolean
}

export interface PreparedState { chapters: number; pages: number; waiting: number; bytes: number }

export interface UpscalingState {
  settings: UpscalingSettings; catalog: UpscaleCatalogEntry[]
  cache: { bytes: number; files: number }; queue: { pending: number; working: number }
  prepared?: PreparedState; engine?: UpscaleEngineState; setup?: UpscaleSetup
}

export interface UpscaleBenchmark { seconds: number; engine?: UpscaleEngineName; device?: string }

const key = ['upscaling']

/** `wizardOpen` polls every second while setup measures to keep the server run alive. */
export function useUpscaling(wizardOpen = false) {
  return useApiQuery<UpscalingState>(key, '/upscaling', {
    refetchInterval: (q) => {
      const data = q.state.data
      const busy =
        data?.catalog.some((m) => m.status === 'downloading') ||
        data?.engine?.calibration === 'running' ||
        data?.engine?.calibration === 'due' ||
        data?.engine?.gpuRuntime?.state === 'installing'
      const measuring = data?.setup?.measure?.state === 'running' || data?.setup?.measure?.state === 'paused'
      return wizardOpen && measuring ? 1000 : busy ? 3000 : false
    },
  })
}

function useStateMutation<T>(fn: (input: T) => Promise<UpscalingState>) {
  const qc = useQueryClient()
  return useApiMutation(fn, {
    onSuccess: (state) => {
      if (state && 'settings' in state) qc.setQueryData(key, state)
    },
    onSettled: () => qc.invalidateQueries({ queryKey: key }),
  })
}

export const useSaveUpscaling = () =>
  useStateMutation((settings: UpscalingSettings) => apiPut<UpscalingState>('/upscaling/settings', settings))
export const useDownloadUpscaleModel = () =>
  useStateMutation((id: string) => apiPost<UpscalingState>(`/upscaling/models/${encodeURIComponent(id)}/download`))
export const useDeleteUpscaleModel = () =>
  useStateMutation((id: string) => apiDelete<UpscalingState>(`/upscaling/models/${encodeURIComponent(id)}`))
export const useClearUpscaleCache = () =>
  useStateMutation(() => apiPost<UpscalingState>('/upscaling/cache/clear'))
export const useUpscaleBenchmark = () =>
  useApiMutation((model: string) => apiPost<UpscaleBenchmark>('/upscaling/benchmark', { model }))
export const useRecalibrateUpscaling = () =>
  useStateMutation(() => apiPost<UpscalingState>('/upscaling/calibrate'))
export const useInstallGpuRuntime = () =>
  useStateMutation(() => apiPost<UpscalingState>('/upscaling/gpu-runtime/install'))
export const useRemoveGpuRuntime = () =>
  useStateMutation(() => apiDelete<UpscalingState>('/upscaling/gpu-runtime'))
export const useRescanGpus = () =>
  useStateMutation(() => apiPost<UpscalingState>('/upscaling/setup/rescan'))
export const useStartSetupMeasure = () =>
  useStateMutation((input: { device: UpscaleSetupDevice; runId: string }) =>
    apiPost<UpscalingState>('/upscaling/setup/measure', input),
  )
export const useSkipSetupMeasure = () =>
  useStateMutation((runId: string) =>
    apiPost<UpscalingState>(`/upscaling/setup/measure/skip?runId=${encodeURIComponent(runId)}`),
  )
export const cancelSetupMeasure = (runId: string) =>
  apiDelete<UpscalingState>(`/upscaling/setup/measure?runId=${encodeURIComponent(runId)}`, undefined, { keepalive: true })
export const useApplySetup = () =>
  useStateMutation((input: { device: UpscaleSetupDevice; models: string[]; offered: string[]; runId: string | null }) =>
    apiPost<UpscalingState>('/upscaling/setup/apply', input),
  )

export function gpuDisplayName(name: string): string {
  return name
    .replace(/\(R\)|\(TM\)/g, '')
    .replace(/\s*\((?:dGPU|iGPU)\)\s*$/, '')
    .replace(/\s+Graphics\b/g, ' ')
    .replace(/\s+/g, ' ')
    .trim()
}

export const gpuShortName = (name: string): string => gpuDisplayName(name).replace(/^Intel\s+/, '')

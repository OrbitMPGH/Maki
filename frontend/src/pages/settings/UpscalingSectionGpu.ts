import { useLingui } from '@lingui/react/macro'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { useLabel } from '../../i18n-context'
import { gpuDisplayName, type UpscaleEngineState, type UpscaleGpu, type UpscaleGpuKind } from '../../api/upscaling'

export const NOTICES_URL = 'https://github.com/OrbitMPGH/Maki/blob/main/THIRD_PARTY_NOTICES.md'

/** The model readers get by default on a CPU, and the one setup times. */
export const DEFAULT_MODEL = 'maki-2x'
/** The model setup recommends on a discrete GPU. */
export const GPU_MODEL = 'maki-2x-pro'

/** What the default model runs on now, else the first one that is there. */
export const leadingModel = (engine: UpscaleEngineState | undefined) =>
  engine?.models.find((m) => m.model === DEFAULT_MODEL) ?? engine?.models[0]

/** "Intel Arc A310 LP" while pages run on a GPU, null on the CPU. */
export function gpuInUse(engine: UpscaleEngineState | undefined): string | null {
  const leading = leadingModel(engine)
  return leading?.engine === 'openvino-gpu' ? gpuDisplayName(leading.device) : null
}

/** A GPU's label before OpenVINO has named it. */
export const GPU_KINDS: Record<UpscaleGpuKind, MessageDescriptor> = {
  discrete: msg`Intel graphics card`,
  integrated: msg`Intel integrated graphics`,
}

/** Download of Intel's GPU runtime that failed, by its reason; anything else reads as a failed download. */
export const RUNTIME_FAILURES: Record<string, MessageDescriptor> = {
  noSpace: msg`Intel's GPU runtime could not be installed: the config folder needs about 700 MB free. Pages run on the CPU.`,
  checksum: msg`A download of Intel's GPU runtime did not match Intel's checksum. Pages run on the CPU.`,
  unpackFailed: msg`Intel's GPU runtime could not be unpacked. Pages run on the CPU.`,
  runtimeNotLoadable: msg`Intel's GPU runtime could not be loaded. Pages run on the CPU.`,
  downloadFailed: msg`Intel's GPU runtime could not be downloaded. Pages run on the CPU.`,
}

/** What a GPU is called: its plain name once OpenVINO has reported it, else what kind it is. */
export function useGpuLabel() {
  const label = useLabel()
  return (gpu: Pick<UpscaleGpu, 'kind' | 'name'>) => (gpu.name ? gpuDisplayName(gpu.name) : label(GPU_KINDS[gpu.kind]))
}

export function useGpuProblem() {
  const { t } = useLingui()
  return (name: string, problem: string) => {
    switch (problem) {
      case 'noAccess':
        return t`${name} can't be used: Maki has no permission to open /dev/dri.`
      case 'noDriver':
        return t`${name} can't be used: Intel's GPU runtime does not list it.`
      case 'notFound':
        return t`${name} can't be used: it is no longer found.`
      case 'crashed':
        return t`${name} can't be used: it crashed in a test run.`
      case 'timedOut':
        return t`${name} can't be used: a test run took too long. Maki tries again later.`
      case 'wrongOutput':
        return t`${name} can't be used: its pages did not match the CPU's.`
      case 'disabled':
        return t`${name} can't be used: MAKI_UPSCALE_GPU is set to 0.`
      default:
        return t`${name} can't be used: a test run failed.`
    }
  }
}


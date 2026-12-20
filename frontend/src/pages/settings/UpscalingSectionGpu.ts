import { useLingui } from '@lingui/react/macro'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { useLabel } from '../../i18n-context'
import { gpuDisplayName, type UpscaleGpu, type UpscaleGpuKind } from '../../api/upscaling'

export const NOTICES_URL = 'https://github.com/OrbitMPGH/Maki/blob/main/THIRD_PARTY_NOTICES.md'
export const DEFAULT_MODEL = 'maki-2x'
export const GPU_MODEL = 'realesrgan-av3'
export const GPU_KINDS: Record<UpscaleGpuKind, MessageDescriptor> = { discrete: msg`Intel graphics card`, integrated: msg`Intel integrated graphics`, }
export const RUNTIME_FAILURES: Record<string, MessageDescriptor> = {
  noSpace: msg`Intel's GPU runtime could not be installed: the config folder needs about 700 MB free. Pages run on the CPU.`,
  checksum: msg`A download of Intel's GPU runtime did not match Intel's checksum. Pages run on the CPU.`,
  unpackFailed: msg`Intel's GPU runtime could not be unpacked. Pages run on the CPU.`, runtimeNotLoadable: msg`Intel's GPU runtime could not be loaded. Pages run on the CPU.`,
  downloadFailed: msg`Intel's GPU runtime could not be downloaded. Pages run on the CPU.`,
}

export function useGpuLabel() { const label = useLabel(); return (gpu: Pick<UpscaleGpu, 'kind' | 'name'>) => (gpu.name ? gpuDisplayName(gpu.name) : label(GPU_KINDS[gpu.kind])) }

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

import { apiPost, apiPut } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'
import type { TorrentProposalDto } from './upgrades'

export interface TorrentLifecycleSettings {
  stallHours: number; seedRatio: number | null; seedMinutes: number | null
}

export interface SeedLimitImport { seedRatio: number | null; seedMinutes: number | null; found: boolean }

export const MAX_STALL_HOURS = 168
export const MAX_SEED_RATIO = 1000
export const MAX_SEED_MINUTES = 525_600

const LIFECYCLE_KEY = ['settings', 'downloadclient', 'lifecycle'] as const

export const useTorrentLifecycle = () =>
  useApiQuery<TorrentLifecycleSettings>(LIFECYCLE_KEY, '/settings/downloadclient/lifecycle')

export const useSaveTorrentLifecycle = () =>
  useApiMutation(
    (value: TorrentLifecycleSettings) => apiPut<TorrentLifecycleSettings>('/settings/downloadclient/lifecycle', value),
    { setQuery: LIFECYCLE_KEY },
  )

export const useImportSeedLimits = () =>
  useApiMutation(() => apiPost<SeedLimitImport>('/settings/downloadclient/lifecycle/import'), {
    invalidate: [LIFECYCLE_KEY],
  })

export const useDeclinedReleases = (enabled = true) =>
  useApiQuery<TorrentProposalDto[]>(['upgrades', 'proposals', 'dismissed'], '/upgrades/proposals?status=dismissed', { enabled })

export const useUnblockRelease = () =>
  useApiMutation((id: number) => apiPost(`/upgrades/proposals/${id}/unblock`), {
    meta: { silent: true },
    invalidate: [['upgrades', 'proposals']],
  })
